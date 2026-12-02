using Orchestrarr.Core.Accounts;
using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.WorkItems;
using Orchestrarr.Core.Tasks;
using Orchestrarr.Host.Approvals;
using Orchestrarr.Host.Tasks;
using Orchestrarr.Storage;

namespace Orchestrarr.Host.Decisions;

/// <summary>The table as the screen reads it: one row per problem, how far each can go, and the version of the descriptions it was computed from.</summary>
public sealed record ProblemsReport(
    DateTimeOffset? ReadAt, string SourceKind, bool Stale, SourceError? Error, string DescriptionsVersion, IReadOnlyList<ProblemRow> Rows, int Skipped = 0, CodeScopeStatus? Code = null);

/// <summary>
/// Everything the table is built from besides the Runners and the clock: the work items, the code of the scope and the scope. Built in one place. The screen and the change read the code with a wait, the skip, the approval and the pass that
/// ends the skips take what was read last, so a reading that ends between two requests can change a row: the approval checks the row it was given against the table and refuses a row that moved.
/// </summary>
internal sealed record TableInputs(WorkItemReport Report, InfrastructureIndex Code, DescriptionScope Scope)
{
    /// <summary>What was read last, without reading anything.</summary>
    public static TableInputs Last(WorkItemReport report, InfrastructureCatalog infrastructure) => new(report, infrastructure.Peek().Index, infrastructure.Scope);
}

/// <summary>A problem that the table leaves out because nothing can act on it: the application, the problem and why (a reason of the table, as the screen names it).</summary>
public sealed record NotActionable(string Application, string Description, CeilingReason Why);

/// <summary>The state of the code of the scope as the table found it: how many places it reads, what could not be read, and whether it is the last good reading (ADR 0028).</summary>
public sealed record CodeScopeStatus(bool InScope, int Repositories, int Files, DateTimeOffset? ReadAt, bool Stale, IReadOnlyList<RepositoryProblem> Problems, string? Error = null);

/// <summary><c>GoesUpTo</c> is how far the row went when the operator saw it: the approval is for that, and for no more.</summary>
public sealed record SelectedRow(string? Id, string? HeadSha, Ceiling? GoesUpTo, bool StopBeforeProduction);

public sealed record ApproveProblemsRequest(List<SelectedRow>? Rows, string? SecondFactorCode, string? DescriptionsVersion);

/// <summary>
/// The table of decisions (ADR 0019). The client sends which rows it selected and at which commit; <b>the plan is computed here again</b>, from the
/// current table, so that nothing the client says can widen what a row may do.
/// </summary>
internal static class ProblemsEndpoints
{
    public static void MapProblemsEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/problems", async (WorkItemCatalog catalog, IApplicationCatalog applications, RunnerRegistry runners, IBatchQueue queue, IProblemHistory history, IApprovalStore approvals, TimeProvider time, RelevancePolicy policy, InfrastructureCatalog infrastructure, IServiceProvider services, bool? refresh, CancellationToken ct) =>
        {
            var report = await catalog.GetAsync(refresh ?? false, ct);
            var code = await infrastructure.GetAsync(refresh ?? false, ct);
            var all = Missions.MissionCeilings.Apply(FullTable(new TableInputs(report, code.Index, infrastructure.Scope), applications, runners, queue, time, policy), services, applications);
            // A decision done is judged against when the source observed the fleet, not when it was read: Portarr reads on its own beat (ADR 0056)
            var rows = MarkWorkedOn(Visible(all, history, approvals), services, report.ObservedAt ?? report.ReadAt);
            return Results.Ok(new ProblemsReport(report.ReadAt, report.SourceKind, report.Stale, report.Error, applications.Version, rows, all.Count - rows.Count,
                new CodeScopeStatus(code.Index.InScope, infrastructure.Scope.Repositories.Count, code.Index.FileCount, code.ReadAt, code.Stale, code.Index.Problems, code.Error)));
        }).RequireAuthorization(Permissions.FleetRead);

        api.MapPost("/problems/approve", async (ApproveProblemsRequest request, HttpContext context, IApproverAccessor accessor, IProblemHistory history, IApprovalStore approvalStore, ILoggerFactory loggers, TimeProvider time, RelevancePolicy policy, WorkItemCatalog catalog, IApplicationCatalog applications, RunnerRegistry runners, IBatchQueue queue, InfrastructureCatalog infrastructure, ApprovalService service, CancellationToken ct) =>
        {
            var (approver, refusal) = ApprovalEndpoints.Authorize(accessor, context);
            if (approver is null)
            {
                return refusal!;
            }

            var report = await catalog.GetAsync(refresh: false, ct);
            var table = VisibleTable(TableInputs.Last(report, infrastructure), applications, runners, queue, history, approvalStore, time, policy).ToDictionary(row => row.Id, StringComparer.Ordinal);
            // What the operator saw is what is approved: the rule lives once, in Core
            var resolution = DecisionSelection.Resolve(table, [.. (request.Rows ?? []).Select(row => new ChosenRow(row.Id, row.HeadSha, row.GoesUpTo, row.StopBeforeProduction))], request.DescriptionsVersion, applications.Version);
            if (resolution.Refused)
            {
                await service.TraceRefusalAsync(approver, resolution.Mismatch?.WorkItemId ?? string.Empty, ApprovalRefusal.PlanChanged);
                return ApprovalEndpoints.RefusalResult(ApprovalRefusal.PlanChanged);
            }

            var result = await service.ApproveSelectionAsync(approver, resolution.Selection, request.SecondFactorCode, ct);
            if (result.Refusal is { } code)
            {
                return ApprovalEndpoints.RefusalResult(code);
            }
            RecordApproved(history, loggers.CreateLogger("Orchestrarr.Decisions"), table.Values, result.Approvals, time.GetUtcNow(), context.User.Identity?.Name ?? approver.Subject);
            return Results.Json(new ApproveResponse([.. result.Approvals.Select(ApprovalEndpoints.ToDto)]), statusCode: StatusCodes.Status201Created);
        }).RequireAuthorization(Permissions.ApprovalsCreate).RequireRateLimiting(ApprovalsServiceCollectionExtensions.ApprovingPolicy);

        api.MapProblemHistoryEndpoints();
    }

    // The rows a person decides on: the ones set aside for their present target are left out, and the ones an approval is working on are marked. A store that cannot be
    // read hides nothing: the table still shows the problems.
    internal static IReadOnlyList<ProblemRow> Visible(IReadOnlyList<ProblemRow> table, IProblemHistory history, IApprovalStore approvals)
    {
        HashSet<(string, string)> skips;
        HashSet<string> working;
        try
        {
            skips = [.. history.ActiveSkips().Select(skip => (skip.RowId, skip.Target))];
            working = new HashSet<string>(approvals.List(ApprovalsLookedAt).Where(approval => approval.State is ApprovalState.Waiting or ApprovalState.Taken)
                .Select(approval => $"{approval.Repository}#{approval.PullRequest}"), StringComparer.OrdinalIgnoreCase);
        }
        catch (StorageUnavailableException)
        {
            return table;
        }
        // A skip made when the row was less serious lapses as soon as it is a danger: a danger is never hidden
        return [.. table.Where(row => row.Severity == Core.WorkItems.Severity.Danger || !skips.Contains((row.Id, row.Description)))
            .Select(row => row.PullRequest is { } number && working.Contains($"{row.Source ?? row.Application}#{number}") ? row with { InProgress = true } : row)];
    }

    /// <summary>
    /// The rows that nothing can act on (they go to no world), for the bell: the application, the problem and why. The screen of the decisions shows none of them (the maintainer, 2026-11-26: a line that cannot be ticked has
    /// nothing to do in a table of decisions); the API keeps them, with their reason. A row whose problem was taken or done is not one that Orchestrarr leaves aside: once its fix is merged, the image is no longer written in
    /// the code, so the row of an image that the fleet still reports has no action, and the bell must not say that what was just done is left aside.
    /// </summary>
    internal static IReadOnlyList<NotActionable> LeftOut(IReadOnlyList<ProblemRow> rows) =>
        [.. rows.Where(row => row.GoesUpTo == Ceiling.NoAction && !row.InProgress && !row.RecentlyDone).Select(row => new NotActionable(row.Application, row.Description, row.Why))];

    // How long a problem that failed or was put aside stays a decision taken before, still reported, it is a decision to take again
    private static readonly TimeSpan TakenAfterFailure = TimeSpan.FromDays(1);

    // A row that the conductor works on, or that waits in its line, is marked in progress whatever it is (a pull request or not): the table says that it is being done, and what is ticked again is refused as already being worked on
    internal static IReadOnlyList<ProblemRow> MarkWorkedOn(IReadOnlyList<ProblemRow> rows, IServiceProvider services, DateTimeOffset? fleetReadAt = null)
    {
        var problems = services.GetService<Orchestrarr.Core.Missions.IProblemStore>();
        if (problems is null)
        {
            return rows;
        }
        var working = new HashSet<string>(problems.InProgress().Select(run => run.ProblemId), StringComparer.Ordinal);
        foreach (var waiting in services.GetService<Orchestrarr.Core.Missions.ProblemQueue>()?.Waiting() ?? [])
        {
            working.Add(waiting.Entry.ProblemId);
        }
        // A problem that has left the line and whose start runs is neither in the line nor in progress yet
        foreach (var starting in services.GetService<Orchestrarr.Host.Missions.ProblemStarter>()?.Starting() ?? [])
        {
            working.Add(starting);
        }
        // A row validated and being planned is a decision taken (ADR 0056)
        foreach (var planned in services.GetService<Orchestrarr.Host.Missions.ProblemPlanning>()?.All() ?? [])
        {
            working.Add(planned.ProblemId);
        }
        // A row validated and refused when it was planned or started is a decision taken, put aside with why: it is not offered again (the maintainer, 2026-12-01), for a day, as one put aside in the store is
        var refusedNow = services.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        foreach (var refused in services.GetService<Orchestrarr.Host.Missions.ProblemPlanning>()?.Refused() ?? [])
        {
            if (refusedNow - refused.At < TakenAfterFailure)
            {
                working.Add(refused.Row.ProblemId);
            }
        }
        // A decision that was taken and done is not one to take again while the fleet has not been read since it was done (the fleet is read on its own beat, and a read from before the fix still reports what it fixed): it is in the
        // decisions taken (ADR 0056). A read made after it was done that still reports it says the problem is there again: it is a decision to take. What was put aside is shown again, to be ticked again (ADR 0055 point 4)
        var runs = problems.GetMany([.. rows.Select(row => Orchestrarr.Core.Missions.PlanEntryFactory.ProblemIdOf(row.Id))]).Values.ToList();
        var done = runs.Where(run => run.State == Orchestrarr.Core.Missions.ProblemState.Closed && run.EndedAt is { } ended && (fleetReadAt is not { } readAt || readAt <= ended)).Select(run => run.ProblemId).ToHashSet(StringComparer.Ordinal);
        // A decision taken whose problem waits for the maintainer, failed or was put aside stays a decision taken: it is not offered again as one to take, and it is validated again from the decisions taken (the maintainer,
        // 2026-12-01: a validated row never comes back to the decisions to take)
        // One that failed or was put aside more than a day ago and is still reported is a decision to take again: the decisions taken show what is recent
        var now = services.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        foreach (var run in runs.Where(run => run.State == Orchestrarr.Core.Missions.ProblemState.Escalated
            || (run.State is Orchestrarr.Core.Missions.ProblemState.Failed or Orchestrarr.Core.Missions.ProblemState.SetAside && (run.EndedAt is not { } ended || now - ended < TakenAfterFailure))))
        {
            working.Add(run.ProblemId);
        }
        // The pull request that Orchestrarr opened for a problem (a free agent's change, a repair) is carried by that problem, in progress or waiting for a review: it is no decision of its own to take
        var carried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (problemId, fix) in services.GetService<Orchestrarr.Host.Missions.RepairRegistry>()?.AllFixes() ?? [])
        {
            if (problems.Get(problemId) is { Entry.Repositories.Count: 1 } carrier)
            {
                _ = carried.Add($"{carrier.Entry.Repositories[0]}#{fix.Number}");
            }
        }
        return working.Count == 0 && done.Count == 0 && carried.Count == 0 ? rows : [.. rows.Select(row =>
        {
            var id = Orchestrarr.Core.Missions.PlanEntryFactory.ProblemIdOf(row.Id);
            var isCarried = row.PullRequest is { } number && carried.Contains($"{row.Source ?? row.Application}#{number}");
            var marked = !row.InProgress && (working.Contains(id) || isCarried) ? row with { InProgress = true } : row;
            return done.Contains(id) ? marked with { RecentlyDone = true } : marked;
        })];
    }

    // Every row there is, before the skips are applied
    internal static IReadOnlyList<ProblemRow> FullTable(TableInputs inputs, IApplicationCatalog applications, RunnerRegistry runners, IBatchQueue queue, TimeProvider time, RelevancePolicy policy) =>
        DecisionTable.Build(inputs.Report.Items, applications, Acceptance(runners), WorkshopResults(queue), inputs.Report.Applications, time.GetUtcNow(), policy, inputs.Code);

    // The table as the operator last saw it, from what was read last: every route that checks a row against the table (skip, approve) builds it from the same inputs as the screen
    // With the services, the rows read how far the missions take them when the missions validate (MissionCeilings): the screen, the bell and the validation read the same table
    internal static IReadOnlyList<ProblemRow> VisibleTable(TableInputs inputs, IApplicationCatalog applications, RunnerRegistry runners, IBatchQueue queue, IProblemHistory history, IApprovalStore approvals, TimeProvider time,
        RelevancePolicy policy, IServiceProvider? services = null)
    {
        var all = FullTable(inputs, applications, runners, queue, time, policy);
        return Visible(services is null ? all : Missions.MissionCeilings.Apply(all, services, applications), history, approvals);
    }

    // What the operator approved, photographed: the live row is gone once the pull request is merged. A history that cannot be written does not undo the approval.
    private static void RecordApproved(IProblemHistory history, ILogger logger, IEnumerable<ProblemRow> table, IReadOnlyList<Approval> approvals, DateTimeOffset at, string by)
    {
        var rows = table.Where(row => row.PullRequest is not null).ToList();
        foreach (var approval in approvals)
        {
            var row = rows.FirstOrDefault(candidate => candidate.WorkItemId == approval.WorkItemId && candidate.PullRequest == approval.PullRequest);
            if (row is null)
            {
                continue;
            }
            try
            {
                history.Record(new HistoryEntry(0, row.Id, row.Description, HistoryState.Approved, row.Application, row.Kind, row.Description, approval.Repository, approval.PullRequest,
                    approval.HeadSha, approval.Id, approval.BatchId, at, by, null));
            }
            catch (StorageUnavailableException failure)
            {
                // The approval stands; only its photograph is missing, and the trail of the approval says what was decided
                logger.LogWarning(failure, "The history could not record the approval {Approval}; the decision stands without its line", approval.Id);
            }
        }
    }

    // The newest results of the tasks that ended: a commit whose verdict is older than this window shows as never run. Bounded on purpose (the query runs on every
    // read of the table); a per-commit store comes with a fleet large enough to need it.
    private const int WorkshopWindow = 500;

    // How far back an approval is still looked at, to mark a row in progress and to read the outcome of a line of the history
    internal const int ApprovalsLookedAt = 2000;

    // What the workshop said lately about each commit. A store that cannot be read gives none: the table still shows the problems, from the forge alone.
    internal static IReadOnlyList<TaskResultRow> WorkshopResults(IBatchQueue queue)
    {
        try
        {
            return queue.TaskResults(WorkshopWindow);
        }
        catch (StorageUnavailableException)
        {
            return [];
        }
    }

    // Only the runners that asked for work lately: one that is gone promises nothing
    internal static List<RunnerAcceptance> Acceptance(RunnerRegistry runners) =>
        [.. runners.Snapshot().Where(runner => runner.Connected).Select(runner => new RunnerAcceptance(runner.Kinds, runner.Repositories, runner.FreeAgent))];
}
