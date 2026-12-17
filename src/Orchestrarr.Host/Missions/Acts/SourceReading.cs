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
        return Results.Ok(Judge(target.ProblemId, report, table));
    }

    // What the table says of one problem: still there (with its present words), gone, or not known because the table is not whole
    internal static MissionSourceResponse Judge(string problemId, WorkItemReport report, IReadOnlyList<ProblemRow> table)
    {
        var unknown = new MissionSourceResponse(MissionSourceState.Unknown, "The source cannot be read whole now: nothing can be said of the problem.");
        if (!TableWholeness.IsRead(report) || TableWholeness.PullRequestsAreUnread(table))
        {
            return unknown;
        }
        if (table.FirstOrDefault(row => row.ProblemId == problemId) is { } still)
        {
            return new MissionSourceResponse(MissionSourceState.Reported, $"The source still reports the problem: {still.Description}");
        }
        // The problem may be a pull request, and a list of pull requests cut short or still being read does not say it is gone
        return TableWholeness.PullRequestsAreWhole(report.Items) ? new MissionSourceResponse(MissionSourceState.Cleared, "The source no longer reports the problem.") : unknown;
    }
}
