using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Fleet;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions.Acts;

/// <summary>
/// What the control plane reads by itself of a change whose merge is its release (ADR 0119): its lines on the forge, and the applications it is about. A change that an agent made for rows of images names its
/// applications in the plan entry. A pull request that the problem started from (a bot's) names none: its applications are those that the source of the fleet says run the images whose version it changes, so the
/// power of each of them is read and each is read in production, as for a change of the agent.
/// </summary>
internal sealed class MergeReleaseReading(IBranchSource branches, InfrastructureCatalog infrastructure, IFleetSource fleet, TimeProvider time)
{
    // The fleet is asked again and again while a release waits: one reading serves for a moment
    private static readonly TimeSpan Kept = TimeSpan.FromSeconds(30);
    private Reading? _last;

    private sealed record Reading(DateTimeOffset At, IReadOnlyList<ImageState> Images);

    /// <summary>The files of the repository where the product read the version of an image (ADR 0028), or null when its code has not been read.</summary>
    public HashSet<string>? ImageFilesOf(string repository)
    {
        var report = infrastructure.Peek();
        return report.ReadAt is null || report.Error is not null
            ? null
            : [.. report.Index.Locations.Where(location => string.Equals(location.Repository, repository, StringComparison.Ordinal)).Select(location => location.Path)];
    }

    /// <summary>The change of the pull request, read on the forge as what its head changes since it parted from the commit of its base that the pull request records: that commit never holds the head, so the change
    /// reads the same once the pull request is merged, however it was merged (by the gateway or by a person). Null when the forge cannot be read now.</summary>
    public async Task<ImageOnlyChange?> ChangeAsync(string repository, PullRequestFacts read, CancellationToken ct)
    {
        if (read.BaseSha is not { Length: > 0 } since || await branches.CompareAsync(repository, since, read.HeadSha, ct) is not { } compared)
        {
            return null;
        }
        var kinds = infrastructure.Scope.Repositories.Where(scope => string.Equals(scope.Repository, repository, StringComparison.Ordinal)).Select(scope => scope.Kind).Distinct(StringComparer.Ordinal).ToList();
        return ImageOnlyChange.Read(compared, kinds, repository);
    }

    /// <summary>The applications that the release is about; null when they cannot be known now (the forge or the fleet cannot be read).</summary>
    public async Task<ReleasedApplications?> ApplicationsAsync(PlanEntry entry, string repository, PullRequestFacts read, CancellationToken ct)
    {
        if (!IsMoreThanRowsOfImages(entry))
        {
            return new ReleasedApplications(Named(entry), null);
        }
        return await ChangeAsync(repository, read, ct) is { } change ? await ApplicationsAsync(entry, change.Changes, ct) : null;
    }

    /// <summary>The same, for a change that was already read. An application runs an image of the change when the fleet shows it at the version that the change leaves or at the one it writes: another
    /// version of the same image is another deployment, which this change does not move.</summary>
    public async Task<ReleasedApplications?> ApplicationsAsync(PlanEntry entry, IReadOnlyList<ImageLineChange> changes, CancellationToken ct)
    {
        var named = Named(entry);
        if (!IsMoreThanRowsOfImages(entry))
        {
            return new ReleasedApplications(named, null);
        }
        if (await ImagesAsync(ct) is not { } images)
        {
            return null;
        }
        var moved = images.Where(image => ImageReference.Parse(image.Reference) is { } running && changes.Any(line => IsTheImageOf(line, running))).ToList();
        IReadOnlyList<string> ids = [.. named.Concat(moved.SelectMany(image => image.AppIds ?? [])).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        return new ReleasedApplications(ids, WhyAPersonMerges(changes, moved));
    }

    // What the fleet shows that the gateway cannot answer for, said before the merge: a workload that runs the image and is tied to no application has no grant to read; and more applications running an image
    // than the change has lines for it means that some of them are deployed from somewhere else, would never move to the new version, and the release would be read as failed although it is not
    private static string? WhyAPersonMerges(IReadOnlyList<ImageLineChange> changes, List<ImageState> moved)
    {
        if (moved.FirstOrDefault(image => image.RunByNoApplication) is { } unlinked)
        {
            return $"the fleet shows {unlinked.Reference} run by a workload that it ties to no application, whose grant cannot be read: a person merges it";
        }
        foreach (var lines in changes.GroupBy(line => line.To.Name, StringComparer.Ordinal))
        {
            var runners = moved.Where(image => ImageReference.Parse(image.Reference)?.Name == lines.Key).SelectMany(image => image.AppIds ?? []).Distinct(StringComparer.Ordinal).ToList();
            if (runners.Count > lines.Count())
            {
                return $"{runners.Count} applications run {lines.Key} at this version ({string.Join(", ", runners)}) and the pull request changes {lines.Count()} line(s) of it: some are deployed from elsewhere and would not move, so a person merges it";
            }
        }
        return null;
    }

    private static bool IsTheImageOf(ImageLineChange line, ImageReference running) =>
        string.Equals(running.Name, line.To.Name, StringComparison.Ordinal)
        && (string.Equals(running.Tag, line.From.Tag, StringComparison.Ordinal) || string.Equals(running.Tag, line.To.Tag, StringComparison.Ordinal));

    // The applications that the plan entry names: those of the rows of images (a row of an image is the row of the application that runs it); a pull request names none
    private static IReadOnlyList<string> Named(PlanEntry entry)
    {
        if (entry.IsLot)
        {
            return [.. entry.Members.Where(member => member.PullRequest is null).Select(member => member.ApplicationId).OfType<string>().Distinct(StringComparer.Ordinal)];
        }
        return IsOfAnImage(entry.ProblemClass) ? [entry.ApplicationId] : [];
    }

    // The problem is, or holds, something else than the row of an image (a pull request of a bot): the images it changes are not said by the plan entry
    private static bool IsMoreThanRowsOfImages(PlanEntry entry) =>
        entry.IsLot ? entry.Members.Any(member => member.PullRequest is not null) : !IsOfAnImage(entry.ProblemClass);

    private static bool IsOfAnImage(string? kind) => kind is nameof(ProblemKind.ImageUpdate) or nameof(ProblemKind.FloatingImage);

    // The images of the fleet and who runs them, or null when the source cannot be read now. Two readings at the same moment both ask the source: nothing is shared but the last answer
    private async Task<IReadOnlyList<ImageState>?> ImagesAsync(CancellationToken ct)
    {
        if (_last is { } kept && time.GetUtcNow() - kept.At < Kept)
        {
            return kept.Images;
        }
        try
        {
            var snapshot = await fleet.ReadAsync(ct);
            _last = new Reading(time.GetUtcNow(), snapshot.Images);
            return snapshot.Images;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}

/// <summary>The applications that a release by its merge is about, and why the gateway leaves the merge to a person whatever their grants are (null when it does not).</summary>
internal sealed record ReleasedApplications(IReadOnlyList<string> Ids, string? WhyAPersonMerges);
