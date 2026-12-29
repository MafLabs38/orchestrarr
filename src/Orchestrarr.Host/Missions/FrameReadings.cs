using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// The frame of the merge of a repository, read from the forge each time the facts are checked (at admission, at the crossing and at the act, ADR 0063), with what its description declares: a merge is known not to deploy
/// only when the description of the repository says <c>promote.mergeDeploys: false</c>. What decided travels with the facts (their reasons), never through a state kept here.
/// </summary>
internal sealed class FrameReadings(IRepositoryFrames frames, IApplicationCatalog applications, Func<CodeView?>? code = null)
{
    /// <summary>Whether the description of the repository says that its merge is its release (<c>promote.mergeIsRelease</c>, ADR 0119): the Git world then merges nothing.</summary>
    public bool MergeIsTheRelease(string repository) => applications.Find($"repository:{repository}")?.MergeIsTheRelease == true;

    public async Task<RepositoryFrame> ReadAsync(string repository, string? changeHead, CancellationToken cancellationToken)
    {
        var declared = applications.Find($"repository:{repository}");
        var frame = await frames.ReadAsync(repository, declared?.MergeDoesNotDeploy == true, declared?.ReleaseBranch is not null, changeHead, cancellationToken);
        if (code?.Invoke() is not { } view)
        {
            return frame;
        }
        // What the product read of the repository's code can only raise the answer: a line that a GitOps controller rewrites (a Flux marker) says that a controller watches it
        var managed = view.Locations.FirstOrDefault(location => location.Managed is not null && string.Equals(location.Repository, repository, StringComparison.Ordinal));
        if (managed is not null)
        {
            return frame.Worse(new RepositoryFrame(true, false, [$"{managed.Path} holds a line that {managed.Managed} rewrites: a GitOps controller watches the repository"]));
        }
        // A repository whose code the product reads, and has not read yet (or could not): that signal is not known, so the merge is not known not to deploy
        return !view.Read && view.Scoped.Contains(repository, StringComparer.Ordinal)
            ? frame.Worse(new RepositoryFrame(null, false, ["the code of the repository has not been read yet: whether a GitOps controller rewrites it is not known"]))
            : frame;
    }
}

/// <summary>What the product read of the code of the repositories of its scope: whether it was read, the places of the versions (a line that Flux rewrites among them), the repositories it reads.</summary>
internal sealed record CodeView(bool Read, IReadOnlyList<CodeLocation> Locations, IReadOnlyList<string> Scoped);

/// <summary>A control plane with no reader of the forge: whether Gradle builds a repository is not known.</summary>
internal sealed class NoRepositoryBuilds : IRepositoryBuilds
{
    public Task<bool?> UsesGradleAsync(string repository, CancellationToken cancellationToken) => Task.FromResult<bool?>(null);
}

/// <summary>A control plane with no reader of the forge: the frame is unknown, so it counts as failing.</summary>
internal sealed class NoRepositoryFrames : IRepositoryFrames
{
    public Task<RepositoryFrame> ReadAsync(string repository, bool mergeDeclaredNotToDeploy, bool releasedByBranch, string? changeHead, CancellationToken cancellationToken) => Task.FromResult(RepositoryFrame.Unknown("no reader of the forge is configured"));
}
