using System.Collections.Concurrent;
using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Settings;
using Orchestrarr.Core.Approvals;

namespace Orchestrarr.Core.Missions;

/// <summary>Whether a repository of the forge holds a build that Gradle runs, on its default branch.</summary>
public interface IRepositoryBuilds
{
    /// <summary>True or false; null when it could not be read.</summary>
    Task<bool?> UsesGradleAsync(string repository, CancellationToken cancellationToken);
}

/// <summary>The files that say that Gradle builds a repository, or a part of it.</summary>
public static class GradleBuild
{
    private static readonly HashSet<string> Files = new(StringComparer.Ordinal) { "build.gradle", "build.gradle.kts", "settings.gradle", "settings.gradle.kts" };

    public static bool IsBuildFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Files.Contains(path[(path.LastIndexOf('/') + 1)..]);
    }
}

/// <summary>
/// Keeps out of staging the applications that the staging machines are too slow to compile (ADR 0126): the repositories that the description says are built for Android, and
/// those whose tree holds a Gradle build. Nothing is kept out while the option is off. What was read of a repository is kept for a while.
/// </summary>
public sealed class StagingBuildGuard(IOptionStore options, IApplicationCatalog applications, IRepositoryBuilds builds, TimeProvider time)
{
    private const int Parallel = 4;
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, (bool Gradle, DateTimeOffset At)> _known = new(StringComparer.OrdinalIgnoreCase);

    public bool Enabled
    {
        get
        {
            try
            {
                return options.Get(OptionIds.RefuseAndroidBuilds) == true;
            }
            catch (StorageUnavailableException)
            {
                return false;
            }
        }
    }

    /// <summary>What is known now, without reading anything: for the table that the screens show.</summary>
    public bool Refuses(string repository) => Enabled && (applications.DeclaresAndroid(repository) || (_known.TryGetValue(repository, out var known) && known.Gradle));

    /// <summary>Reads the repositories that are not known yet, or not lately. One that cannot be read stays unknown: <see cref="WhyRefusedAsync"/> reads it again before anything starts.</summary>
    public async Task LearnAsync(IEnumerable<string> repositories, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repositories);
        if (!Enabled)
        {
            return;
        }
        var wanted = repositories.Distinct(StringComparer.OrdinalIgnoreCase).Where(repository => !applications.DeclaresAndroid(repository)).ToList();
        foreach (var batch in wanted.Chunk(Parallel))
        {
            _ = await Task.WhenAll(batch.Select(repository => UsesGradleAsync(repository, cancellationToken)));
        }
    }

    /// <summary>Why nothing of this repository is started in staging, or null. A repository that cannot be read is not started: it may be one.</summary>
    public async Task<string?> WhyRefusedAsync(string repository, CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            return null;
        }
        if (applications.DeclaresAndroid(repository))
        {
            return $"{repository}: its description says that it is built for Android";
        }
        return await UsesGradleAsync(repository, cancellationToken) switch
        {
            true => $"{repository}: it holds a Gradle build",
            null => $"{repository}: whether it holds a Gradle build could not be read",
            false => null,
        };
    }

    private async Task<bool?> UsesGradleAsync(string repository, CancellationToken cancellationToken)
    {
        if (_known.TryGetValue(repository, out var known) && time.GetUtcNow() - known.At < Fresh)
        {
            return known.Gradle;
        }
        if (await builds.UsesGradleAsync(repository, cancellationToken) is not { } gradle)
        {
            return null;
        }
        _known[repository] = (gradle, time.GetUtcNow());
        return gradle;
    }
}
