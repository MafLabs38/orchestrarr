using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.WorkItems;

namespace Orchestrarr.Host;

/// <summary>
/// The repositories whose last reading counted an exposed secret (ADR 0061, FR-NOT-3): names only, never where it is or what it is. The bell tells them at once and for as long as the scanner reports them; the status is told to the
/// screens when this list changes, not on every change of the table.
/// </summary>
internal sealed class ExposedSecretsStatus
{
    private readonly Lock _gate = new();
    private IReadOnlyList<string> _told = [];

    public static IReadOnlyList<string> Of(WorkItemReport? report) =>
        report is null
            ? []
            : [.. report.Items
                .Where(item => item.RepositoryFullName is not null && item.Findings.Any(finding => finding.Kind == FindingKind.SecretScanningAlerts && finding.Count > 0))
                .Select(item => item.RepositoryFullName!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.Ordinal)];

    /// <summary>Whether the list of the last reading differs from the one told before; it is then the one told.</summary>
    public bool Changed(WorkItemReport? report)
    {
        var now = Of(report);
        lock (_gate)
        {
            if (now.SequenceEqual(_told, StringComparer.Ordinal))
            {
                return false;
            }
            _told = now;
            return true;
        }
    }
}

/// <summary>A problem stopped because the change the agent pushed may have sent out a secret that the CI gives to its branch (ADR 0065): the repository, and the reason that names the secret to revoke.</summary>
public sealed record SuspectedExposure(string Repository, string Reason, string ProblemId);

/// <summary>
/// What the bell says of the suspected exposures (ADR 0065): every problem that waits, escalated, on one, however old. It holds as long as the problem waits for the maintainer; it is read from the problems kept, so it
/// survives a restart.
/// </summary>
internal static class SuspectedExposures
{
    public static IReadOnlyList<SuspectedExposure> Of(IProblemStore? problems)
    {
        if (problems is null)
        {
            return [];
        }
        try
        {
            return [.. problems.Escalated()
                .Where(run => run.Note is { } note && note.StartsWith(ExposureSign.NotePrefix, StringComparison.Ordinal))
                .OrderBy(run => run.ProblemId, StringComparer.Ordinal)
                .Select(run => new SuspectedExposure(run.Entry.Repositories.Count > 0 ? run.Entry.Repositories[0] : run.ApplicationId, run.Note!, run.ProblemId))];
        }
        catch (StorageUnavailableException)
        {
            // The status still answers when the storage cannot be read (the stop is then said engaged): the problems are told again once it can
            return [];
        }
    }
}

/// <summary>A merge that waits for the maintainer's review, which its repository requires (CASE-15): the repository and the pull request to review.</summary>
public sealed record WaitingReview(string Repository, int? PullRequest, string ProblemId);

/// <summary>What the bell says of the merges that wait for a review: every problem in progress that is paused for one. It holds until the forge lets the pull request be merged, and the work goes on.</summary>
internal static class ReviewsWaiting
{
    public static IReadOnlyList<WaitingReview> Of(IProblemStore? problems, Func<ProblemRun, int?> pullRequestOf)
    {
        if (problems is null)
        {
            return [];
        }
        try
        {
            return [.. problems.InProgress().Where(run => run.WaitsForReview && run.Entry.Repositories.Count == 1)
                .OrderBy(run => run.WaitingForReviewSince)
                .Select(run => new WaitingReview(run.Entry.Repositories[0], pullRequestOf(run), run.ProblemId))];
        }
        catch (StorageUnavailableException)
        {
            return [];
        }
    }
}
