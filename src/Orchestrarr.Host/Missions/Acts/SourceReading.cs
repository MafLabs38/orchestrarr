using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Fleet;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.Launch;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.WorkItems;
using Orchestrarr.Host.Decisions;

namespace Orchestrarr.Host.Missions.Acts;

/// <summary>
/// Whether the source of a problem still reports it, read by the control plane itself after the release (ADR 0101): the fleet is read again and the table is built as the screen builds it. The worker's word is never what says it. A
/// table that is not whole (a source that cannot be read, a stale reading, pull requests not read) says nothing: every problem would look gone.
/// </summary>
internal sealed class SourceReading(ActSupport support, WorkItemCatalog catalog, IApplicationCatalog applications, RelevancePolicy policy, InfrastructureCatalog infrastructure, TimeProvider time)
{
    public async Task<IResult> ReadAsync(string id, string runner, CancellationToken ct)
    {
        if (support.Followed(id, runner) is not { } target)
        {
            return Results.NotFound();
        }
        // Not forced: the catalog keeps a reading for a few seconds, and this is asked again and again for as long as the release waits (ADR 0060: the forge is read sparingly)
        var report = await catalog.GetAsync(refresh: false, ct);
        var code = await infrastructure.GetAsync(refresh: false, ct);
        var table = ProblemsEndpoints.FullTable(new TableInputs(report, code.Index, infrastructure.Scope), applications, time, policy);
        return Results.Ok(Judge(target.Entry, report, table, support.StagingLeftOpen(target.ProblemId)));
    }

    // What the table says of one problem: still there (with its present words), gone, or not known because the table is not whole. **Whole is judged on the repository of the problem**, not on the fleet: on a real
    // fleet some repository always has a list of pull requests cut short or unread, and no release could ever be said to have solved its problem. A lot is still there while one of its members is
    //
    // **Settled** (ADR 0115): staging said it left something open, and every row still listed is a member with no pull request that counts fewer findings than when the lot was made. The source has caught up with
    // what was fixed and will go on reporting what was left: the answer is "reported" now as it would be when the time is up
    internal static MissionSourceResponse Judge(PlanEntry entry, WorkItemReport report, IReadOnlyList<ProblemRow> table, bool leftOpen = false)
    {
        var unknown = new MissionSourceResponse(MissionSourceState.Unknown, "The source cannot be read whole now: nothing can be said of the problem.");
        var repository = entry.Repositories[0];
        bool IsOfTheRepository(string? name) => string.Equals(name, repository, StringComparison.OrdinalIgnoreCase);
        var rows = table.Where(row => IsOfTheRepository(row.Source ?? row.Application)).ToList();
        // The items of the problem: those of its repository, and the images that somebody else makes and that this repository writes (ADR 0117), which are items of their own, known by the application they are
        var applications = entry.Applications();
        var items = report.Items.Where(item => IsOfTheRepository(item.RepositoryFullName) || (item.RepositoryFullName is null && item.AppIds.Intersect(applications, StringComparer.Ordinal).Any())).ToList();
        // A repository that the source does not show says nothing of the problem: an alert that is not listed is not an alert that is gone. A problem of images only is the exception: an image that is no longer
        // behind is no longer an item, and the repository that writes it may be none either, so "nothing listed" in a source that was read is the answer that is waited for
        if (!TableWholeness.IsRead(report) || (items.Count == 0 && !IsOfImagesOnly(entry)) || TableWholeness.PullRequestsAreUnread(rows) || AlertsAreUnread(entry, rows))
        {
            return unknown;
        }
        var still = StillListed(entry, rows);
        if (still.Count > 0)
        {
            var settled = leftOpen && entry.IsLot && still.TrueForAll(row => row.PullRequest is null && row.Count is { } now
                && entry.Members.Any(member => PlanEntryFactory.IsStillTheRowOf(member, row) && PlanEntryFactory.CountOf(member) > now));
            return new MissionSourceResponse(MissionSourceState.Reported, $"The source still reports the problem: {string.Join(" | ", still.Take(5).Select(row => row.Description))}", settled);
        }
        // The problem may be a pull request, and a list of pull requests cut short or still being read does not say it is gone. An image has no such list: only the repositories are asked
        return TableWholeness.PullRequestsAreWhole([.. items.Where(item => item.RepositoryFullName is not null)]) ? new MissionSourceResponse(MissionSourceState.Cleared, "The source no longer reports the problem.") : unknown;
    }

    // The alerts of the repository could not be read while the problem is about them
    private static bool AlertsAreUnread(PlanEntry entry, List<ProblemRow> rows) =>
        KindsOf(entry).Contains(nameof(ProblemKind.DependencyAlert)) && rows.Exists(row => row.Kind == ProblemKind.DependencyScanUnavailable);

    // Every part of the problem is an image that somebody else makes, changed by an agent: none is a pull request that the source lists
    private static bool IsOfImagesOnly(PlanEntry entry) =>
        entry.PullRequest is null && (entry.Members ?? []).All(member => member.PullRequest is null) && KindsOf(entry).All(kind => kind is nameof(ProblemKind.ImageUpdate) or nameof(ProblemKind.FloatingImage));

    internal static List<string?> KindsOf(PlanEntry entry) => entry.IsLot ? [.. entry.Members.Select(member => member.Kind)] : [entry.ProblemClass];

    // The rows of the table that are still the problem: for a lot, those of its members
    private static List<ProblemRow> StillListed(PlanEntry entry, List<ProblemRow> rows) =>
        entry.IsLot
            ? [.. rows.Where(row => entry.Members.Any(member => member.PullRequest is null ? PlanEntryFactory.IsStillTheRowOf(member, row) : member.RowId == row.Id && PlanEntryFactory.IsTheChangeOf(member, row)))]
            : [.. rows.Where(row => row.ProblemId == entry.ProblemId)];
}
