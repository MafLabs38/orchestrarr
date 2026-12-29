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
public sealed record MissionReleaseResponse(string State, string Detail, string? Version, DateTimeOffset? CheckedAt = null, bool RunsAgain = false);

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
    /// <summary>
    /// Where the release of a repository that builds several applications stands (ADR 0125): each of <paramref name="production"/> is judged as the application of a repository that has only one, and the release is verified when all of them are.
    /// What is not verified yet is what is said: an application that runs the version does not hide another that does not.
    /// </summary>
    public static MissionReleaseResponse ObserveAll(string repository, ReleasePullRequest? pullRequest, ChecksState pipeline, PublishedRelease? published, IReadOnlyList<KeyValuePair<string, ProductionView?>> production, string? nothingShipped = null)
    {
        ArgumentNullException.ThrowIfNull(production);
        if (production.Count <= 1)
        {
            return Observe(repository, pullRequest, pipeline, published, production.Count == 0 ? null : production[0].Value, nothingShipped);
        }
        var each = production.Select(application => (Name: application.Key, Seen: Observe(repository, pullRequest, pipeline, published, application.Value, nothingShipped))).ToList();
        if (each.FirstOrDefault(one => one.Seen.State != MissionReleaseState.Verified) is { Seen: not null } behind)
        {
            return behind.Seen with { Detail = $"{behind.Name}: {behind.Seen.Detail}" };
        }
        // The smoke test waits for a check later than the oldest that was seen; an application that has no check leaves nothing to wait for
        DateTimeOffset? oldestCheck = each.Exists(one => one.Seen.CheckedAt is null) ? null : each.Min(one => one.Seen.CheckedAt);
        // The version is the published one, the same for all of them
        return each[0].Seen with { Detail = string.Join(" ", each.Select(one => $"{one.Name}: {one.Seen.Detail}")), CheckedAt = oldestCheck };
    }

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
    /// Where a release made by the merge itself stands (ADR 0119): the pull request is merged into the branch that a GitOps controller deploys from, and every version that the change wrote is seen running by an application
    /// of the problem, each of them healthy as Portarr says. <paramref name="written"/>: the versions that the change wrote, read from its lines, or null when they could not be read.
    /// <paramref name="production"/>: what Portarr shows for each application of the problem (null: not readable now).
    /// </summary>
    public static MissionReleaseResponse ObserveMerge(string repository, int number, bool merged, bool closed, IReadOnlyList<Infrastructure.ImageLineChange>? written, IReadOnlyList<KeyValuePair<string, ProductionView?>> production)
    {
        ArgumentNullException.ThrowIfNull(production);
        if (!merged)
        {
            return closed
                ? new MissionReleaseResponse(MissionReleaseState.Failed, $"The pull request #{number} of {repository} was closed without being merged.", null)
                : new MissionReleaseResponse(MissionReleaseState.Waiting, $"The pull request #{number} of {repository} is not merged yet.", null);
        }
        if (written is not { Count: > 0 })
        {
            return new MissionReleaseResponse(MissionReleaseState.Waiting, $"The pull request #{number} of {repository} is merged; the versions it changed cannot be read now, so what production must run is not known.", null);
        }
        var seen = new List<string>();
        var checks = new List<DateTimeOffset?>();
        var running = new List<Infrastructure.ImageLineChange>();
        foreach (var (application, view) in production)
        {
            if (NotThereYet(application, view, written, running) is { } waiting)
            {
                return new MissionReleaseResponse(MissionReleaseState.Waiting, $"The pull request #{number} of {repository} is merged; {waiting}.", null);
            }
            seen.Add($"{application} runs {Names(view!.Images)} and Portarr says {view.Status}{Checked(view)}");
            checks.Add(view.Check?.At);
        }
        // Each version that the change wrote must be seen running by an application of the problem: one that none of them runs is not verified by reading the others
        if (written.FirstOrDefault(change => !running.Contains(change)) is { } unseen)
        {
            return new MissionReleaseResponse(MissionReleaseState.Waiting, $"The pull request #{number} of {repository} is merged; it writes {unseen.To.Written} and no application of the problem is seen running it.", null);
        }
        // The smoke test waits for a check later than the oldest that was seen; an application that has no check leaves nothing to wait for
        DateTimeOffset? oldestCheck = checks.Contains(null) ? null : checks.Min();
        return new MissionReleaseResponse(MissionReleaseState.Verified, $"The pull request #{number} of {repository} is merged, which is its release: {string.Join("; ", seen)}.", string.Join(", ", written.Select(change => change.To.Tag).Distinct(StringComparer.Ordinal)), oldestCheck);
    }

    // What the deployer wrote beside its status is what tells the next work where to look (ADR 0123): its words, quoted as data
    private static string WrittenBy(Forge.CommitStatusRead? status) => status?.Said is { } words ? $" The deployer wrote: \"{words}\"." : string.Empty;

    /// <summary>
    /// Where a release stands when the release branch is applied by a deployer that says so with a commit status (ADR 0122): the pull request of the release is merged, the status <paramref name="context"/> on the commit of
    /// the merge says that it was applied, and every application of the problem is healthy as Portarr says. No release is published and none is waited for. <paramref name="status"/>: the status as the forge words it with what its author wrote beside it, or
    /// null when the commit has none yet. <paramref name="production"/>: what Portarr shows for each application of the problem (null: not readable now); empty when the problem is about none that runs.
    /// </summary>
    public static MissionReleaseResponse ObserveDeployed(string repository, ReleasePullRequest? pullRequest, ChecksState pipeline, string context, Forge.CommitStatusRead? status, IReadOnlyList<KeyValuePair<string, ProductionView?>> production)
    {
        ArgumentNullException.ThrowIfNull(production);
        if (pullRequest is not { State: ReleasePullRequest.Merged })
        {
            return pullRequest is { State: ReleasePullRequest.Closed }
                ? new MissionReleaseResponse(MissionReleaseState.Failed, $"The pull request #{pullRequest.Number} of the release of {repository} was closed without being merged.", null)
                : new MissionReleaseResponse(MissionReleaseState.Waiting, $"The pull request of the release of {repository} is not merged yet.", null);
        }
        var number = pullRequest.Number;
        if (pipeline == ChecksState.Failing)
        {
            return new MissionReleaseResponse(MissionReleaseState.Failed, $"The pipeline of the release branch of {repository} failed on the merge of #{number}.", null);
        }
        var deployed = status?.State;
        if (deployed is Forge.CommitStatus.Failure or Forge.CommitStatus.Error)
        {
            return new MissionReleaseResponse(MissionReleaseState.Failed, $"The merge of #{number} into the release branch of {repository} was not applied: its status {context} says {deployed}.{WrittenBy(status)}", null);
        }
        if (deployed != Forge.CommitStatus.Success)
        {
            return new MissionReleaseResponse(MissionReleaseState.Waiting, $"The merge of #{number} into the release branch of {repository} is not applied yet: its status {context} {(deployed is null ? "is not there" : $"says {deployed}")}.", null);
        }
        var applied = pullRequest.MergeCommit is { Length: >= 8 } merge ? merge[..8] : $"#{number}";
        // A change that is about no application that runs (the pipeline of the repository, a tool of its own) has nothing to read in production: that the deployer applied its commit is what there is to see, said as it is
        if (production.Count == 0)
        {
            return new MissionReleaseResponse(MissionReleaseState.Verified, $"The merge of #{number} into the release branch of {repository} is applied ({context} says success); the problem names no application that runs, so nothing else is read in production.", applied);
        }
        var seen = new List<string>();
        var checks = new List<DateTimeOffset?>();
        foreach (var (application, view) in production)
        {
            if (view is null)
            {
                return new MissionReleaseResponse(MissionReleaseState.Waiting, $"The merge of #{number} into the release branch of {repository} is applied ({context}); what {application} runs in production cannot be read now.", null);
            }
            if (!IsHealthy(view))
            {
                return new MissionReleaseResponse(MissionReleaseState.Waiting, $"The merge of #{number} into the release branch of {repository} is applied ({context}); {application} runs {Names(view.Images)}, but Portarr says {view.Status}{Checked(view)}.", null);
            }
            seen.Add($"{application} runs {Names(view.Images)} and Portarr says {view.Status}{Checked(view)}");
            checks.Add(view.Check?.At);
        }
        DateTimeOffset? oldestCheck = checks.Contains(null) ? null : checks.Min();
        return new MissionReleaseResponse(MissionReleaseState.Verified, $"The merge of #{number} into the release branch of {repository} is applied ({context} says success): {string.Join("; ", seen)}.", applied, oldestCheck);
    }

    // Why an application does not run what the change writes yet, or null when it does and is healthy (or runs none of the images that changed: another application of the problem does). An image of the application
    // whose version changed must run at the version that is written: the tag, and the digest too when only the digest changed (the tag alone would say "verified" at once)
    private static string? NotThereYet(string application, ProductionView? view, IReadOnlyList<Infrastructure.ImageLineChange> written, List<Infrastructure.ImageLineChange> running)
    {
        if (view is null)
        {
            return $"what {application} runs in production cannot be read now";
        }
        var own = view.Images.Select(Infrastructure.ImageReference.Parse).OfType<Infrastructure.ImageReference>().ToList();
        var late = false;
        foreach (var change in written)
        {
            var mine = own.Where(image => image.Name == change.To.Name).ToList();
            late |= mine.Exists(image => !Runs(image, change));
            if (mine.Count > 0 && mine.TrueForAll(image => Runs(image, change)))
            {
                running.Add(change);
            }
        }
        if (late)
        {
            return $"it writes {string.Join(", ", written.Select(change => change.To.Written).Distinct(StringComparer.Ordinal))} and {application} still runs {Names(view.Images)}";
        }
        return IsHealthy(view) ? null : $"{application} runs {Names(view.Images)}, but Portarr says {view.Status}{Checked(view)}";
    }

    private static bool Runs(Infrastructure.ImageReference image, Infrastructure.ImageLineChange change) =>
        string.Equals(image.Tag, change.To.Tag, StringComparison.Ordinal)
        && (!string.Equals(change.From.Tag, change.To.Tag, StringComparison.Ordinal) || change.To.Digest is null || string.Equals(image.Digest, change.To.Digest, StringComparison.Ordinal));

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
