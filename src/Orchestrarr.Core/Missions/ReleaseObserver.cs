using Orchestrarr.Core.Forge;

namespace Orchestrarr.Core.Missions;

/// <summary>What the control plane reads of production for one application (from Portarr, never from a worker): its status as Portarr states it, and the images that its workloads run now.</summary>
public sealed record ProductionView(string AppId, string Status, IReadOnlyList<string> Images);

/// <summary>The reader of production. Null: the application is not known there, or Portarr does not answer now.</summary>
public interface IProductionView
{
    Task<ProductionView?> ReadAsync(string repository, CancellationToken cancellationToken);
}

/// <summary>Used when no Portarr is connected: nothing of production is known, so no release is ever verified.</summary>
public sealed class NoProductionView : IProductionView
{
    public Task<ProductionView?> ReadAsync(string repository, CancellationToken cancellationToken) => Task.FromResult<ProductionView?>(null);
}

/// <summary>The values of the state of a release on the wire (one place, read by the control plane that says them and by the runner that waits for them).</summary>
public static class MissionReleaseState
{
    /// <summary>Nothing says yet that the release failed or that it reached production: the runner asks again.</summary>
    public const string Waiting = "waiting";

    /// <summary>The release is published and production runs it, healthy, as Portarr says.</summary>
    public const string Verified = "verified";

    /// <summary>The release cannot come to pass as it is: its pipeline failed, or it published nothing, or the pull request was closed. The loop goes on with the problem, through the same process (ADR 0040).</summary>
    public const string Failed = "failed";

    /// <summary>The change touches only the pipeline, so no release was due and none was published; production runs what it ran, and Portarr says it is healthy.</summary>
    public const string NothingToShip = "nothingToShip";
}

/// <summary>The state of a release, with the sentence that says why and the version it is about when there is one. Read by the control plane, handed to the runner, and written in the dossier as what was seen.</summary>
public sealed record MissionReleaseResponse(string State, string Detail, string? Version);

/// <summary>
/// Where a release by the release branch stands, from what the control plane read: the pull request that carries it, the pipeline of the release branch on the commit of the merge, the release that this pipeline published and what runs
/// in production (ADR 0098). One decision, in one place, with no clock of its own: the runner decides how long it waits.
/// </summary>
public static class ReleaseObserver
{
    // shipsNothing: the change is to the pipeline of the repository, not to what it ships; a repository that releases by its commit types publishes nothing for it, and that is not a failure
    public static MissionReleaseResponse Observe(string repository, ReleasePullRequest? pullRequest, ChecksState pipeline, PublishedRelease? published, ProductionView? production, bool shipsNothing = false)
    {
        if (pullRequest is not { State: ReleasePullRequest.Merged, MergedAt: { } mergedAt })
        {
            return pullRequest is { State: ReleasePullRequest.Closed }
                ? new MissionReleaseResponse(MissionReleaseState.Failed, $"The pull request #{pullRequest.Number} of the release of {repository} was closed without being merged.", null)
                : new MissionReleaseResponse(MissionReleaseState.Waiting, $"The pull request of the release of {repository} is not merged yet.", null);
        }
        if (pipeline == ChecksState.Failing)
        {
            return new MissionReleaseResponse(MissionReleaseState.Failed, $"The pipeline of the release branch of {repository} failed on the merge of #{pullRequest.Number}: no release is published.", null);
        }
        // A release published before the merge is an older one: only what the pipeline of this merge published counts
        if (published is null || published.PublishedAt < mergedAt)
        {
            if (pipeline == ChecksState.Passing && shipsNothing)
            {
                return NothingToShip(repository, pullRequest.Number, production);
            }
            return pipeline == ChecksState.Passing
                ? new MissionReleaseResponse(MissionReleaseState.Failed, $"The pipeline of the release branch of {repository} passed on the merge of #{pullRequest.Number} and published no release: nothing in what it carries asks for one.", null)
                : new MissionReleaseResponse(MissionReleaseState.Waiting, $"The pipeline of the release branch of {repository} has not published the release of #{pullRequest.Number} yet.", null);
        }
        var version = published.Tag.TrimStart('v');
        if (production is null)
        {
            return new MissionReleaseResponse(MissionReleaseState.Waiting, $"Release {published.Tag} of {repository} is published; what runs in production cannot be read now.", version);
        }
        var running = production.Images.Where(image => TagOf(image) is { } tag && string.Equals(tag.TrimStart('v'), version, StringComparison.Ordinal)).ToList();
        if (running.Count == 0)
        {
            return new MissionReleaseResponse(MissionReleaseState.Waiting, $"Release {published.Tag} of {repository} is published; production still runs {Names(production.Images)}.", version);
        }
        return string.Equals(production.Status, "Healthy", StringComparison.OrdinalIgnoreCase)
            ? new MissionReleaseResponse(MissionReleaseState.Verified, $"Release {published.Tag} of {repository} runs in production ({running[0]}) and Portarr says {production.Status}.", version)
            : new MissionReleaseResponse(MissionReleaseState.Waiting, $"Release {published.Tag} of {repository} runs in production ({running[0]}) but Portarr says {production.Status}.", version);
    }

    // No release was due: what is left to see is that production is still up, as Portarr says (the smoke test of a change that ships nothing)
    private static MissionReleaseResponse NothingToShip(string repository, int number, ProductionView? production)
    {
        if (production is null)
        {
            return new MissionReleaseResponse(MissionReleaseState.Waiting, $"The change #{number} of {repository} ships nothing and published no release; what runs in production cannot be read now.", null);
        }
        return string.Equals(production.Status, "Healthy", StringComparison.OrdinalIgnoreCase)
            ? new MissionReleaseResponse(MissionReleaseState.NothingToShip, $"The change #{number} of {repository} touches only its pipeline: no release was due and none was published. Production still runs {Names(production.Images)} and Portarr says {production.Status}.", null)
            : new MissionReleaseResponse(MissionReleaseState.Waiting, $"The change #{number} of {repository} ships nothing, but Portarr says production is {production.Status}.", null);
    }

    // The tag of an image reference: what follows the last colon after the last slash; a reference that names a digest or has no tag has none
    internal static string? TagOf(string image)
    {
        var name = image[(image.LastIndexOf('/') + 1)..];
        var colon = name.LastIndexOf(':');
        return colon < 0 || name.Contains('@', StringComparison.Ordinal) ? null : name[(colon + 1)..];
    }

    private static string Names(IReadOnlyList<string> images) => images.Count == 0 ? "no image Portarr can see" : string.Join(", ", images);
}
