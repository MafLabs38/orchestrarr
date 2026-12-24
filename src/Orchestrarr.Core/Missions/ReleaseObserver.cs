using Orchestrarr.Core.Forge;

namespace Orchestrarr.Core.Missions;

/// <summary>The HTTP check that Portarr runs on the public address of an application, as it last said it: its status word, what it saw (<c>HTTP 302 in 28 ms</c>) and when it ran (ADR 0101).</summary>
public sealed record ProductionCheck(string Status, string? Reason, DateTimeOffset? At);

/// <summary>What the control plane reads of production for one application (from Portarr, never from a worker): its status as Portarr states it, the images that its workloads run now, and the HTTP check on its address when there is one.</summary>
public sealed record ProductionView(string AppId, string Status, IReadOnlyList<string> Images, ProductionCheck? Check = null);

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
}

/// <summary>
/// The state of a release, with the sentence that says why and the version it is about when there is one. Read by the control plane, handed to the runner, and written in the dossier as what was seen. <paramref name="CheckedAt"/> is
/// when Portarr's HTTP check on the address of the application last ran, by Portarr's own clock: the runner does not trust a "healthy" that was said before the new version was seen, so it waits for a check later than the one it first saw (ADR 0101).
/// </summary>
public sealed record MissionReleaseResponse(string State, string Detail, string? Version, DateTimeOffset? CheckedAt = null);

/// <summary>What a re-reading of the source of a problem says, after the release (ADR 0101).</summary>
public static class MissionSourceState
{
    /// <summary>The source no longer reports the problem.</summary>
    public const string Cleared = "cleared";

    /// <summary>The source still reports the problem: the release may not have corrected it, or the source has not caught up yet.</summary>
    public const string Reported = "reported";

    /// <summary>The source cannot be read whole now: nothing is said of the problem.</summary>
    public const string Unknown = "unknown";
}

/// <summary>The answer of the control plane to "does the source still report the problem?", with the sentence that says what it read. <c>Settled</c>: the problem is still reported and waiting would change nothing (what is left is what staging said it left open, and the source has caught up with what was fixed).</summary>
public sealed record MissionSourceResponse(string State, string Detail, bool Settled = false);

/// <summary>
/// Where a release by the release branch stands, from what the control plane read: the pull request that carries it, the pipeline of the release branch on the commit of the merge, the release that this pipeline published and what runs
/// in production (ADR 0098). One decision, in one place, with no clock of its own: the runner decides how long it waits.
/// </summary>
public static class ReleaseObserver
{
    // nothingShipped: why the change ships nothing (ShippedChanges: only its pipeline, or only its development dependencies), or null; a release tool publishes nothing for such a change, and that is not a failure
    public static MissionReleaseResponse Observe(string repository, ReleasePullRequest? pullRequest, ChecksState pipeline, PublishedRelease? published, ProductionView? production, string? nothingShipped = null)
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
            if (pipeline == ChecksState.Passing && nothingShipped is not null)
            {
                return NothingToShip(repository, pullRequest.Number, nothingShipped, production);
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
        return IsHealthy(production)
            ? new MissionReleaseResponse(MissionReleaseState.Verified, $"Release {published.Tag} of {repository} runs in production ({running[0]}) and Portarr says {production.Status}{Checked(production)}.", version, production.Check?.At)
            : new MissionReleaseResponse(MissionReleaseState.Waiting, $"Release {published.Tag} of {repository} runs in production ({running[0]}) but Portarr says {production.Status}{Checked(production)}.", version);
    }

    /// <summary>
    /// Where a release made by the merge itself stands (ADR 0119): the pull request is merged into the branch that a GitOps controller deploys from, and each application of the problem runs, healthy as Portarr says, every image
    /// of its own that the merged files write, at the tag written there. <paramref name="written"/>: the images that the files of the change write at the commit of the merge, or null when a file could not be read.
    /// <paramref name="production"/>: what Portarr shows for each application of the problem (null: not readable now).
    /// </summary>
    public static MissionReleaseResponse ObserveMerge(string repository, int number, bool merged, bool closed, IReadOnlyList<Infrastructure.ImageReference>? written, IReadOnlyList<KeyValuePair<string, ProductionView?>> production)
    {
        ArgumentNullException.ThrowIfNull(production);
        if (!merged)
        {
            return closed
                ? new MissionReleaseResponse(MissionReleaseState.Failed, $"The pull request #{number} of {repository} was closed without being merged.", null)
                : new MissionReleaseResponse(MissionReleaseState.Waiting, $"The pull request #{number} of {repository} is not merged yet.", null);
        }
        if (written is null)
        {
            return new MissionReleaseResponse(MissionReleaseState.Waiting, $"The pull request #{number} of {repository} is merged; the files it changed cannot be read now, so what production must run is not known.", null);
        }
        var tagged = written.Where(image => image.Tag is not null).ToList();
        if (tagged.Count == 0)
        {
            return new MissionReleaseResponse(MissionReleaseState.Waiting, $"The pull request #{number} of {repository} is merged; the files it changed write no image with a tag, so nothing says what production must run.", null);
        }
        var seen = new List<string>();
        var checks = new List<DateTimeOffset?>();
        foreach (var (application, view) in production)
        {
            if (NotThereYet(application, view, tagged) is { } waiting)
            {
                return new MissionReleaseResponse(MissionReleaseState.Waiting, $"The pull request #{number} of {repository} is merged; {waiting}.", null);
            }
            seen.Add($"{application} runs {Names(view!.Images)} and Portarr says {view.Status}{Checked(view)}");
            checks.Add(view.Check?.At);
        }
        // The smoke test waits for a check later than the oldest that was seen; an application that has no check leaves nothing to wait for
        if (seen.Count == 0)
        {
            return new MissionReleaseResponse(MissionReleaseState.Waiting, $"The pull request #{number} of {repository} is merged; the problem names no application to read in production.", null);
        }
        DateTimeOffset? oldestCheck = checks.Contains(null) ? null : checks.Min();
        return new MissionReleaseResponse(MissionReleaseState.Verified, $"The pull request #{number} of {repository} is merged, which is its release: {string.Join("; ", seen)}.", string.Join(", ", tagged.Select(image => image.Tag).Distinct(StringComparer.Ordinal)), oldestCheck);
    }

    // Why an application does not run what the change writes yet, or null when it does and is healthy. The images of the application that the change writes must each run at the tag that is written, and one at least
    // must be there: an application that runs none of them is not the one that was changed
    private static string? NotThereYet(string application, ProductionView? view, List<Infrastructure.ImageReference> written)
    {
        if (view is null)
        {
            return $"what {application} runs in production cannot be read now";
        }
        var own = view.Images.Select(Infrastructure.ImageReference.Parse).OfType<Infrastructure.ImageReference>().Where(image => written.Exists(expected => expected.Name == image.Name)).ToList();
        if (own.Count == 0)
        {
            return $"{application} runs {Names(view.Images)}, none of which is an image that the change writes ({Written(written)})";
        }
        if (own.Exists(image => !written.Exists(expected => expected.Name == image.Name && string.Equals(expected.Tag, image.Tag, StringComparison.Ordinal))))
        {
            return $"it writes {Written(written)} and {application} still runs {Names(view.Images)}";
        }
        return IsHealthy(view) ? null : $"{application} runs {Names(view.Images)}, but Portarr says {view.Status}{Checked(view)}";
    }

    private static string Written(List<Infrastructure.ImageReference> images) => string.Join(", ", images.Select(image => $"{image.Name}:{image.Tag}").Distinct(StringComparer.Ordinal));

    // What Portarr's HTTP check on the address of the application saw, when it has one: the smoke test that production answers
    private static string Checked(ProductionView production) =>
        production.Check is { Reason: { Length: > 0 } reason } ? $" (its check on the address of the application: {reason})" : string.Empty;

    // No release was due: what is left to see is that production is still up, as Portarr says (the smoke test of a change that ships nothing)
    private static MissionReleaseResponse NothingToShip(string repository, int number, string why, ProductionView? production)
    {
        if (production is null)
        {
            return new MissionReleaseResponse(MissionReleaseState.Waiting, $"The change #{number} of {repository} ships nothing and published no release; what runs in production cannot be read now.", null);
        }
        return IsHealthy(production)
            ? new MissionReleaseResponse(MissionReleaseState.Verified, $"The change #{number} of {repository} {why}: no release was due and none was published. Production still runs {Names(production.Images)} and Portarr says {production.Status}{Checked(production)}.", null, production.Check?.At)
            : new MissionReleaseResponse(MissionReleaseState.Waiting, $"The change #{number} of {repository} ships nothing, but Portarr says production is {production.Status}{Checked(production)}.", null);
    }

    // The application is healthy as Portarr says, and its HTTP check on the address, when it has one, says it too: a check that sees an error on the address is not a smoke test passed
    private static bool IsHealthy(ProductionView production) => Healthy(production.Status) && (production.Check is not { Status: { Length: > 0 } check } || Healthy(check));

    private static bool Healthy(string status) => string.Equals(status, "Healthy", StringComparison.OrdinalIgnoreCase);

    // The tag of an image reference: what follows the last colon after the last slash; a reference that names a digest or has no tag has none
    internal static string? TagOf(string image)
    {
        var name = image[(image.LastIndexOf('/') + 1)..];
        var colon = name.LastIndexOf(':');
        return colon < 0 || name.Contains('@', StringComparison.Ordinal) ? null : name[(colon + 1)..];
    }

    private static string Names(IReadOnlyList<string> images) => images.Count == 0 ? "no image Portarr can see" : string.Join(", ", images);
}
