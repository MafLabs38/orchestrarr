using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Fleet;
using Orchestrarr.Core.WorkItems;

namespace Orchestrarr.Host.Decisions;

/// <summary>
/// When the table of problems is whole, written once: a problem missing from a table that is not whole is not a problem that is gone (the history ends a skip on it, the release reads the problem again on it, ADR 0101).
/// </summary>
internal static class TableWholeness
{
    /// <summary>The source was read, and read now: not stale, not in error, and there is one.</summary>
    public static bool IsRead(WorkItemReport report) => !report.Stale && report.Error is null && report.SourceKind != FleetSourceKinds.None;

    /// <summary>The table says that the pull requests are still to be read.</summary>
    public static bool PullRequestsAreUnread(IReadOnlyList<ProblemRow> table) => table.Any(row => row.Kind == ProblemKind.PullRequestsNotRead);

    /// <summary>Every list of pull requests was read whole: none cut at the bound of the reader, none failed, none still being read.</summary>
    public static bool PullRequestsAreWhole(IReadOnlyList<WorkItem> items) =>
        items.All(item => item.PullRequests is { Status: PullRequestsStatus.Read or PullRequestsStatus.NotNeeded, Truncated: false });
}
