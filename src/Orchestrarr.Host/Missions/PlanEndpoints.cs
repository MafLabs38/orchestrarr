using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Accounts;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.Tasks;
using Orchestrarr.Core.WorkItems;
using Orchestrarr.Host.Agents;
using Orchestrarr.Host.Approvals;
using Orchestrarr.Host.Decisions;
using Orchestrarr.Host.Live;
using Orchestrarr.Host.Tasks;

namespace Orchestrarr.Host.Missions;

/// <summary>The rows the maintainer ticked, with the commit each one was seen at: what was seen is what is validated (the table is computed again here).</summary>
public sealed record ValidatePlanRequest(List<ValidatedRow>? Rows);

public sealed record ValidatedRow(string? Id, string? HeadSha, bool StopBeforeProduction = false);

/// <summary>What became of one ticked row: the problem it started and its first mission, or why nothing started. <c>Queued</c>: it waits for its turn on its repository, where another problem is being done.</summary>
/// <param name="RowId">The row of the table.</param>
/// <param name="ProblemId">The problem it is, when it got that far.</param>
/// <param name="MissionId">Its first mission, when it started.</param>
/// <param name="World">The world of that mission.</param>
/// <param name="Refusal">Why it was not started: a code the screens translate, or the conductor's own words.</param>
/// <param name="Queued">It waits for its turn on its repository.</param>
/// <param name="Detail">What decided a refusal, when the code of the refusal does not say it all (the frame of a repository that is not admitted: which workflow, which setting, what its description lacks).</param>
/// <param name="Planning">The lead plans it behind the answer: it takes its place in the line when its plan is ready, or is put aside with why.</param>
public sealed record ValidatedProblem(string RowId, string? ProblemId, string? MissionId, string? World, string? Refusal, bool Queued = false, string? Detail = null, bool Planning = false);

public sealed record PlanStatus(bool Available);

public sealed record ValidatePlanResponse(IReadOnlyList<ValidatedProblem> Problems);

/// <summary>
/// The validation of the plan (FUNCTIONAL 5.2): the maintainer ticks problems of the table, and each one becomes a problem of the conductor, with its approval and the mandate of its first world. The table is built here again from what
/// was read last, so that nothing the client says can widen what a row may do. **Sandbox only for now**: without <c>Missions:Sandbox</c> there is no approval source that can give a certificate, and the route says so.
/// </summary>
internal static class PlanEndpoints
{
    // What a ticked row asks for: the plan goes as far as the last world, and the standing grant of the application decides how far it really goes (the intersection, read at each crossing)
    private static readonly World PlanCeiling = World.Release;
    // The budget of a mission when the description of its repository sets none: generous (the maintainer, 2026-11-03: a budget cut a legitimate job is worse than none), within the lifetime of a mandate. Four
    // attempts are the hand-over and three send-backs of the loop
    private static readonly MissionBudget SandboxBudget = new(120, 4, 50);

    // A selection is a screenful, not a flood: more rows than the table can hold at once is refused

    // The places of an image that the lead is told about: a few are enough to know what the change touches
    private const int MaxPlaces = 10;

    // What the lead is told of the members of a lot that have no pull request, beyond their list: a few lines for each, bounded on the whole
    private const int MaxLotFacts = 60;

    public static void MapPlanEndpoints(this RouteGroupBuilder api)
    {
        // Whether the validation goes through the missions here: the screen sends the selection to the plan when it does, and says so
        api.MapGet("/plan", (IServiceProvider services) => Results.Ok(new PlanStatus(services.GetService<ProblemStarter>() is not null))).RequireAuthorization(Permissions.FleetRead);
        api.MapPost("/plan/validate", async (ValidatePlanRequest request, HttpContext context, IApproverAccessor accessor, WorkItemCatalog catalog, IApplicationCatalog applications,
            IProblemHistory history, TimeProvider time, RelevancePolicy policy, InfrastructureCatalog infrastructure, ProblemConductor conductor, IServiceProvider services,
            LeadPlanner lead, IDependencyFindings findings, IPipelineFailures pipelines, IExposedSecrets secrets, AgentsOptions agents, IMissionAudit audit, IStopSignal stop, ILiveNotifier live, CancellationToken ct) =>
        {
            var (approver, refusal) = ApprovalEndpoints.Authorize(accessor, context);
            if (approver is null)
            {
                return refusal!;
            }
            if (services.GetService<ProblemStarter>() is not { } starter)
            {
                return Results.Json(new ErrorResponse("planNotAvailable"), statusCode: StatusCodes.Status501NotImplemented);
            }
            // The same gate as approving: a person, and an operator
            if (!approver.IsPerson || !approver.IsOperator)
            {
                return Results.Json(new ErrorResponse(ApiErrors.NotAnOperator), statusCode: StatusCodes.Status403Forbidden);
            }
            var report = await catalog.GetAsync(refresh: false, ct);
            await ProblemsEndpoints.LearnBuildsAsync(ProblemsEndpoints.FullTable(TableInputs.Last(report, infrastructure), applications, time, policy), services, ct);
            var table = ProblemsEndpoints.VisibleTable(TableInputs.Last(report, infrastructure), applications, history, time, policy, services).ToDictionary(row => row.Id, StringComparer.Ordinal);
            // The lead thinks about each problem first (two at a time), then the problems are started one after the other: nothing is started that the lead did not plan, and no approval is used for a problem that has no plan.
            // A row is asked once, and the global stop is read again before each question: every question is a run of the subscription. Every row that was ticked is asked (the maintainer, 2026-12-01: what is validated goes),
            // Agents:LeadMaxConcurrent at a time: a large selection takes longer to plan, it is never cut
            // The rows are taken **in the order of the route** (ADR 0055: the runtime, then the alerts, then the updates), not in the order of the ticks, and a problem **starts as soon as its own plan is ready**: the machines
            // do not wait for the lead to have thought about every row of the selection (a plan is a minute of the subscription, and a hundred rows would keep them idle for an hour). The planning goes on behind it
            var rows = InRouteOrder(request.Rows ?? [], table);
            // Each row is a decision taken from now on: the table does not offer it again and the Flow shows it at the entry of the line while the lead plans it (ADR 0056)
            var planned = services.GetService<ProblemPlanning>();
            // A row the table does not know (it moved since it was shown), or that has no action now, is refused at once: it was never a decision that could be taken
            var unknown = rows.Where(chosen => chosen.Id is not { } rowId || !table.TryGetValue(rowId, out var known) || known.GoesUpTo == Ceiling.NoAction).ToList();
            // A row that is already being planned, waits in the line, starts or is in progress is not planned again: every plan is a run of the subscription, and a double click or a second tab would pay each of them twice
            var store = services.GetService<IProblemStore>();
            var line = services.GetService<ProblemQueue>();
            var starting = starter.Starting();
            // A pull request that a lot in progress or in the line carries has no problem of its own: it is taken with its lot (ADR 0109)
            var inLots = (store?.InProgress().Select(run => run.Entry) ?? []).Concat(line?.Waiting().Select(waiting => waiting.Entry) ?? []).Where(entry => entry.IsLot).SelectMany(entry => entry.Members!.Select(member => member.RowId)).ToHashSet(StringComparer.Ordinal);
            var alreadyTaken = rows.Except(unknown).Where(chosen =>
            {
                var problemId = PlanEntryFactory.ProblemIdOf(chosen.Id!);
                return inLots.Contains(chosen.Id!) || line?.Contains(problemId) == true || starting.Contains(problemId) || store?.Get(problemId) is { State: ProblemState.InProgress };
            }).ToList();
            rows = [.. rows.Except(unknown).Except(alreadyTaken)];
            var plannedRows = rows.Select(chosen => table[chosen.Id!]).Select(known => new PlannedRow(PlanEntryFactory.ProblemIdOf(known.Id), PlannedTitle(known), known.Kind.ToString(), known.Source ?? known.Application, time.GetUtcNow(), RouteRank.Of(known.Kind, known.Nature))).ToList();
            // The rows are taken one by one: a validation of the same row at the same time (a second tab) cannot take it twice
            IDisposable? tracked = null;
            if (planned is not null)
            {
                var (scope, claimed) = planned.TryTrack(plannedRows);
                tracked = scope;
                var claimedIds = claimed.Select(row => row.ProblemId).ToHashSet(StringComparer.Ordinal);
                var lost = rows.Where(chosen => !claimedIds.Contains(PlanEntryFactory.ProblemIdOf(chosen.Id!))).ToList();
                alreadyTaken = [.. alreadyTaken, .. lost];
                rows = [.. rows.Except(lost)];
                plannedRows = [.. plannedRows.Where(row => claimedIds.Contains(row.ProblemId))];
            }
            live.Publish(LiveTopics.Missions);
            var sources = new ProblemSources(findings, pipelines, secrets);
            // The validation answers at once and the planning goes on behind it, bound to the life of the host and never to the request: a page that is closed or reloaded meanwhile stops nothing (the maintainer, 2026-12-01:
            // a hundred rows validated are planned however long it takes, and none of them comes back to the decisions to take)
            var stopping = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Orchestrarr.Plan");
            var subject = approver.Subject;
            // The pull requests of a bot on one repository are one change, planned once under the first of them (ADR 0109); every other row is planned on its own
            var (units, lotGroups) = LotGrouping.Group(rows, table);
            var lotOfPrimary = lotGroups.ToDictionary(group => group.Primary.Id!, StringComparer.Ordinal);
            var lotIdOf = lotGroups.SelectMany(group => group.All.Select(member => (member.Id, Lot: PlanEntryFactory.LotIdOf(group.Primary.Id!)))).ToDictionary(pair => pair.Id!, pair => pair.Lot, StringComparer.Ordinal);
            // What an earlier run of the same problem was allowed to reach: validating again never widens it
            World? earlierOf(ValidatedRow chosen) => EarlierCeiling(chosen, lotIdOf, store);
            // The global stop abandons what this validation has not placed yet: it does not go on once the stop is released
            var abandoned = planned?.Abandoned ?? CancellationToken.None;
            _ = Task.Run(async () =>
            {
                using var bound = CancellationTokenSource.CreateLinkedTokenSource(stopping, abandoned);
                try
                {
                    var planning = PlannedInTurn(units, table, Math.Max(1, agents.LeadMaxConcurrent), chosen => chosen.Id is { } unitId && lotOfPrimary.TryGetValue(unitId, out var group)
                        ? PrepareLotAsync(group, earlierOf, table, subject, lead, sources, conductor, audit, stop, time, applications, bound.Token)
                        : PrepareAsync(chosen, earlierOf(chosen), table, subject, lead, sources, conductor, audit, stop, time, applications, bound.Token));
                    // One work site at a time on a repository: the first problem of a free repository starts, the others wait for their turn (ProblemQueue). The plans of a lot are placed in the order of its route, and the
                    // lots go side by side: a plan that is slow to come holds its own lot only, never the machines of the others
                    var lots = planning.Select((plan, index) => (Plan: plan, Index: index, Lot: LotOf(units[index], table)))
                        .GroupBy(item => item.Lot, StringComparer.Ordinal)
                        .Select(async lot =>
                        {
                            foreach (var (plan, index, _) in lot)
                            {
                                var mine = plannedRows.First(row => row.ProblemId == PlanEntryFactory.ProblemIdOf(units[index].Id!));
                                // The rows that a lot carries are shown as being planned with it, and are put aside with it
                                var carried = lotOfPrimary.TryGetValue(units[index].Id!, out var carriedLot)
                                    ? plannedRows.Where(row => carriedLot.Others.Any(other => PlanEntryFactory.ProblemIdOf(other.Id!) == row.ProblemId)).ToList()
                                    : [];
                                try
                                {
                                    var prepared = await plan;
                                    // A plan that was ready when the stop was engaged is not placed either (a start is never cut halfway: the stop is read before it)
                                    abandoned.ThrowIfCancellationRequested();
                                    var placed = await starter.StartOrQueueAsync(prepared, stopping);
                                    // A row refused when it was planned or started is a decision taken, put aside with why
                                    // Only a real refusal is kept: a row already waiting, or done by another operation, is a decision taken that the line or the store already shows
                                    if (placed.Refusal is { } refused && refused is not ("alreadyQueued" or "doneByAnotherOperation"))
                                    {
                                        planned?.Refuse(mine, refused, placed.Detail, time.GetUtcNow());
                                        carried.ForEach(member => planned?.Refuse(member, refused, placed.Detail, time.GetUtcNow()));
                                    }
                                }
                                catch (OperationCanceledException) when (abandoned.IsCancellationRequested && !stopping.IsCancellationRequested)
                                {
                                    planned?.Refuse(mine, "stopEngaged", null, time.GetUtcNow());
                                    carried.ForEach(member => planned?.Refuse(member, "stopEngaged", null, time.GetUtcNow()));
                                }
                                catch (Exception failure) when (failure is not OperationCanceledException)
                                {
                                    logger.LogWarning(failure, "The planning of {Problem} failed", mine.ProblemId);
                                    planned?.Refuse(mine, "planningFailed", failure.GetType().Name, time.GetUtcNow());
                                    carried.ForEach(member => planned?.Refuse(member, "planningFailed", failure.GetType().Name, time.GetUtcNow()));
                                }
                                finally
                                {
                                    planned?.Remove(mine);
                                    carried.ForEach(member => planned?.Remove(member));
                                    live.Publish(LiveTopics.Missions);
                                }
                            }
                        });
                    await Task.WhenAll(lots);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    // The host is stopping: what was not placed is not started
                }
                catch (Exception failure)
                {
                    // Nothing observes this task: what stops it is told, and what was not placed goes back to the decisions to take when the tracking ends
                    logger.LogError(failure, "The planning of a validation stopped");
                }
                finally
                {
                    tracked?.Dispose();
                    live.Publish(LiveTopics.Missions);
                }
            }, CancellationToken.None);
            var answer = rows.Select(chosen => new ValidatedProblem(chosen.Id!, lotIdOf.GetValueOrDefault(chosen.Id!) ?? PlanEntryFactory.ProblemIdOf(chosen.Id!), null, null, null, Planning: true))
                .Concat(alreadyTaken.Select(chosen => new ValidatedProblem(chosen.Id!, PlanEntryFactory.ProblemIdOf(chosen.Id!), null, null, "alreadyQueued")))
                .Concat(unknown.Select(chosen => new ValidatedProblem(chosen.Id ?? string.Empty, null, null, null, "theTableChanged"))).ToList();
            return Results.Json(new ValidatePlanResponse(answer), statusCode: StatusCodes.Status202Accepted);
        }).RequireAuthorization(Permissions.ApprovalsCreate).RequireRateLimiting(ApprovalsServiceCollectionExtensions.ApprovingPolicy);
    }

    // What the agents are told of an image (ADR 0091): the places that write it in the repository of the problem, plain lines, a few of them, each with what was read of it (its environment, a pin by digest, an automation that
    // rewrites it), and the environments when the image runs in several. Facts, never a refusal: what to do with them is the agents' to find
    internal static IReadOnlyList<string> ImageFacts(ProblemRow row, string repository)
    {
        var facts = (row.Locations ?? []).Where(place => string.Equals(place.Repository, repository, StringComparison.OrdinalIgnoreCase)).Take(MaxPlaces).Select(Written).ToList();
        if (row.Environments is { Count: > 1 } environments)
        {
            facts.Add($"the image runs in several environments: {string.Join(", ", environments)}");
        }
        return facts;
    }

    private static string Written(Orchestrarr.Core.Infrastructure.CodeLocation place)
    {
        var tag = place.Image.Tag is { } written ? $":{written}" : string.Empty;
        var pin = place.Image.Digest is null ? string.Empty : ", pinned by a digest";
        var environment = place.Environment is { } named ? $", environment {named}" : string.Empty;
        var automation = place.Managed is { } rewriter ? $", a line that {rewriter} rewrites" : string.Empty;
        return $"image written in {place.Path} line {place.Line} as {place.Image.Name}{tag}{pin}{environment}{automation}";
    }

    // The rows of a selection, each once, in the order of the route (ADR 0055); a row that the table does not know goes last. The order is stable: rows of the same rank keep the order of the ticks
    internal static List<ValidatedRow> InRouteOrder(IEnumerable<ValidatedRow> chosen, IReadOnlyDictionary<string, ProblemRow> table) =>
        [.. chosen.DistinctBy(row => row.Id, StringComparer.Ordinal).OrderBy(row => row.Id is { } rowId && table.TryGetValue(rowId, out var known) ? RouteRank.Of(known.Kind, known.Nature) : int.MaxValue)];

    /// <summary>
    /// How far the entry of a problem may go: what the person chose (the release, or the merge when stopped before production), **within what the table promised for the row** (the row says it: the missions' grants and the cap of its kind are read once, in `MissionCeilings`; a row shown as "merge" never has a certificate that
    /// reaches the release, whatever the grant becomes while it waits) and within the ceiling of an earlier run of the same problem when that run was narrowed by a person (validating again from the decisions taken never widens what the maintainer had narrowed; an earlier stop at the staging world was the table's, which is read again).
    /// </summary>
    internal static World CeilingOf(ValidatedRow chosen, Ceiling? shown = null, World? earlier = null)
    {
        var world = chosen.StopBeforeProduction ? World.Git : PlanCeiling;
        world = shown switch
        {
            Ceiling.MergeIntoDevelop when world > World.Git => World.Git,
            Ceiling.Qualification => World.Staging,
            _ => world,
        };
        // An earlier run stopped at the staging world was stopped by the table, never by a person (a person narrows to the Git world, and no further): the table is read again now, and what the grant allowed then is not what it
        // allows today. Without this, an application whose grant is raised later could never reach it for a problem that was validated once before
        return earlier == World.Git && world > World.Git ? World.Git : world;
    }

    // What a person reads of a row being planned: the same name as the flow gives it once it is placed
    private static string PlannedTitle(ProblemRow row) => FlowView.TitleOf(row.Kind.ToString(), row.Description, row.ParsedChange ?? row.Description ?? string.Empty);

    /// <summary>
    /// What an earlier run of the problem of a row was allowed to reach, or null when there was none: the run of the row itself, and for a row that a lot carries the run of that lot too (a lot has a problem of its own, ADR 0109), the lower of the two.
    /// Validating again never widens what an earlier run was narrowed to.
    /// </summary>
    internal static World? EarlierCeiling(ValidatedRow chosen, IReadOnlyDictionary<string, string> lotIdOf, IProblemStore? store)
    {
        if (chosen.Id is not { } rowId)
        {
            return null;
        }
        World? own = store?.Get(PlanEntryFactory.ProblemIdOf(rowId)) is { } before ? before.Entry.MaxWorld : null;
        World? lot = lotIdOf.TryGetValue(rowId, out var lotId) && store?.Get(lotId) is { } lotBefore ? lotBefore.Entry.MaxWorld : null;
        if (own is null || lot is null)
        {
            return own ?? lot;
        }
        return own < lot ? own : lot;
    }

    // The lot of a row is its repository (ADR 0055); a row that the table does not know is a lot of its own
    /// <summary>
    /// The rows are planned in a set order, never in the order their reads before the lead happen to end: the first operation of every lot, then the second of every lot, and so on, each lot in the order of its route. A lot is placed
    /// in the order of its route, so a lot waits for its first operation's plan: planned first, every lot gets work early and the machines do not wait behind the plans of operations that cannot be placed yet (a hundred updates
    /// asked before the alerts that go first in their lots). <paramref name="slots"/> workers take the rows one after the other.
    /// </summary>
    internal static IReadOnlyList<Task<T>> PlannedInTurn<T>(IReadOnlyList<ValidatedRow> rows, Dictionary<string, ProblemRow> table, int slots, Func<ValidatedRow, Task<T>> plan)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var place = rows.Select(chosen =>
        {
            var lot = LotOf(chosen, table);
            var nth = seen.GetValueOrDefault(lot);
            seen[lot] = nth + 1;
            return nth;
        }).ToList();
        var order = Enumerable.Range(0, rows.Count).OrderBy(index => place[index]).ThenBy(index => index).ToList();
        var outcomes = rows.Select(_ => new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var next = -1;
        for (var worker = 0; worker < Math.Max(1, slots); worker++)
        {
            _ = Task.Run(async () =>
            {
                int taken;
                while ((taken = Interlocked.Increment(ref next)) < order.Count)
                {
                    var index = order[taken];
                    try
                    {
                        outcomes[index].SetResult(await plan(rows[index]));
                    }
                    catch (OperationCanceledException cancelled)
                    {
                        _ = outcomes[index].TrySetCanceled(cancelled.CancellationToken);
                    }
                    catch (Exception failure)
                    {
                        _ = outcomes[index].TrySetException(failure);
                    }
                }
            });
        }
        return [.. outcomes.Select(outcome => outcome.Task)];
    }

    private static string LotOf(ValidatedRow chosen, Dictionary<string, ProblemRow> table) =>
        chosen.Id is { } rowId && table.TryGetValue(rowId, out var known) ? known.Source ?? known.Application : $"row:{chosen.Id}";

    // The budget that is approved with a row (CASE-14): what the description of its repository sets, the default otherwise
    internal static MissionBudget BudgetOf(ProblemRow row, IApplicationCatalog applications)
    {
        // The row's repository: its source, or the work item that names it
        var described = applications.Find(row.Source is { } repository ? $"repository:{repository}" : row.WorkItemId);
        return SandboxBudget with { MaxMinutes = described?.BudgetMinutes ?? SandboxBudget.MaxMinutes, MaxAttempts = described?.BudgetAttempts ?? SandboxBudget.MaxAttempts };
    }




    private static async Task<PreparedProblem> PrepareAsync(ValidatedRow chosen, World? earlier, Dictionary<string, ProblemRow> table, string approver, LeadPlanner lead, ProblemSources sources, ProblemConductor conductor, IMissionAudit audit, IStopSignal stop, TimeProvider time, IApplicationCatalog applications, CancellationToken cancellationToken)
    {
        var id = chosen.Id ?? string.Empty;
        PreparedProblem Refused(string reason, string? problemId = null) => new(id, null, new ValidatedProblem(id, problemId, null, null, reason));
        if (!table.TryGetValue(id, out var row))
        {
            return Refused("theTableChanged");
        }
        if (row.HeadSha is not null && !string.Equals(row.HeadSha, chosen.HeadSha, StringComparison.Ordinal))
        {
            return Refused("thePullRequestMoved");
        }
        // A row that nothing can act on is not started, and a stop before production that the operator ticked is carried into the plan: it narrows what the row asks for, never widens it
        if (row.GoesUpTo == Ceiling.NoAction)
        {
            return Refused("notActionable");
        }
        var ceiling = CeilingOf(chosen, row.GoesUpTo, earlier);
        var entry = PlanEntryFactory.From(row, approver, time.GetUtcNow(), ceiling, BudgetOf(row, applications));
        if (entry is null)
        {
            return Refused("noRepository");
        }
        // The staging of the test bed is declared: the first world is the staging. The lead proposes; the conductor checks the proposal against the powers as they are when the problem starts
        var brief = ProblemBrief.Of(row);
        // A dependency alert is about dependencies: what the source knows of them goes to the lead, as data, with the problem
        var outOfSupport = false;
        if (row.Kind == ProblemKind.DependencyAlert && entry.Repositories.Count == 1)
        {
            var known = await sources.Findings.ReadAsync(entry.Repositories[0], cancellationToken);
            brief = brief with { Details = [.. known.Select(finding => finding.Line)] };
            outOfSupport = known.Any(finding => finding.Kind.Equals("unsupported", StringComparison.OrdinalIgnoreCase));
        }
        // An image problem is about the places where the image is written: what the control plane read of them goes to the lead, as data, with the problem (the file, the line, the reference as written)
        if ((row.Kind is ProblemKind.ImageUpdate or ProblemKind.FloatingImage) && row.Locations is { Count: > 0 })
        {
            brief = brief with { Details = ImageFacts(row, entry.Repositories[0]) };
        }
        // A red pipeline is about the pipelines that are red: which ones, read on the forge, go to the lead as data, so that the worker repairs those and not the one it guesses (ADR 0055)
        if (row.Kind == ProblemKind.FailingCi && entry.Repositories.Count == 1)
        {
            var red = await sources.Pipelines.ReadAsync(entry.Repositories[0], cancellationToken);
            brief = brief with { Details = red.Count > 0 ? red : ["the forge says the pipeline of the default branch fails, and which workflow could not be read: run them all and repair the ones that fail"] };
        }
        // A repository with no pipeline: what the control plane knows goes to the lead as data (nothing else is known of it before the agent looks)
        if (row.Kind == ProblemKind.NoPipeline)
        {
            brief = brief with { Details = ["the repository has no pipeline: no workflow is committed on its default branch, so nothing verifies a change to it"] };
        }
        // A backup that does not work: what the control plane knows goes to the lead as data (the cause is in the repository, nothing else is known of it before the agent looks)
        if (row.Kind == ProblemKind.BackupFailing)
        {
            brief = brief with { Details = ["the source says the backup of the application does not work: the last one failed or is too old"] };
        }
        // An exposed secret is about the places where a credential is written: the kind and the place go to the lead, as data, never the value (CASE-13, ADR 0061)
        if (row.Kind == ProblemKind.ExposedSecret && entry.Repositories.Count == 1)
        {
            var exposed = await sources.Secrets.ReadAsync(entry.Repositories[0], cancellationToken);
            // A secret that the source does not place cannot be checked when the change comes back (what is masked and refused is read at its place): it is not started
            if (!exposed.Any(place => place.Path is { Length: > 0 }))
            {
                return Refused("secretNotPlaced", entry.ProblemId);
            }
            brief = brief with { Details = ExposedSecretFinding.Details(exposed) };
        }
        return await AskLeadAsync(id, entry, brief, plan => MarkedComplex(plan, row, outOfSupport), conductor, lead, audit, stop, cancellationToken);
    }

    /// <summary>
    /// The entry of a lot as it is planned (ADR 0109): the problem of its first row, its members, **the lowest ceiling of its members** (a lot goes no further than its most limited pull request) and the brief the lead reads, which lists the members
    /// as data: what the control plane read of each, never the text of the forge. Null when the rows cannot make a lot.
    /// </summary>
    internal static PlanEntry? LotEntryOf(LotGroup group, IReadOnlyDictionary<string, ProblemRow> table, Func<ValidatedRow, World?> earlierOf, string approver, DateTimeOffset at, MissionBudget budget)
    {
        var chosen = group.All.ToList();
        var rows = chosen.Select(member => member.Id is { } memberId && table.TryGetValue(memberId, out var known) ? known : null).ToList();
        if (rows.Contains(null))
        {
            return null;
        }
        var ceiling = chosen.Select((member, index) => CeilingOf(member, rows[index]!.GoesUpTo, earlierOf(member))).Min();
        if (PlanEntryFactory.FromLot([.. rows.Select(row => row!)], approver, at, ceiling, budget) is not { } entry)
        {
            return null;
        }
        var members = entry.Members!;
        // The lot is said to be of the kind worked out from all its rows, and of the nature of the first row of that kind: the order of the ticks decides nothing
        var typical = rows.First(row => row!.Kind.ToString() == entry.ProblemClass)!;
        return entry with { Brief = new ProblemBrief(entry.ProblemClass, entry.Repositories[0], $"{members.Count} changes of one repository (dependency updates, and problems that have no pull request), validated together", DescriptionIsParsed: true, Details: [.. members.Select(member => member.PullRequest is null ? $"{member.Label} ({member.Kind}): {member.Description}" : $"pull request {member.Label}: {member.Description}")], Nature: typical.Nature.ToString()) };
    }

    // A member that has no pull request is told to the lead as it is when it is planned alone (ADR 0111): what the source knows of the dependencies for an alert, the places that write the image for an image, each
    // under the name of its member, as data. A framework out of support marks the lot complex, as it marks the alert alone
    internal static async Task<(IReadOnlyList<string> Facts, bool OutOfSupport)> LotFactsAsync(PlanEntry entry, IReadOnlyList<ProblemRow> rows, IDependencyFindings findings, CancellationToken cancellationToken)
    {
        var facts = new List<string>();
        var outOfSupport = false;
        foreach (var (member, row) in entry.Members!.Zip(rows).Where(pair => pair.First.PullRequest is null))
        {
            if (row.Kind == ProblemKind.DependencyAlert)
            {
                var known = await findings.ReadAsync(entry.Repositories[0], cancellationToken);
                facts.AddRange(known.Select(finding => $"{member.Label}: {finding.Line}"));
                outOfSupport |= known.Any(finding => finding.Kind.Equals("unsupported", StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                facts.AddRange(ImageFacts(row, entry.Repositories[0]).Select(fact => $"{member.Label}: {fact}"));
            }
        }
        return ([.. facts.Take(MaxLotFacts)], outOfSupport);
    }

    /// <summary>
    /// The plan of a lot (ADR 0109): the pull requests of a dependency bot on one repository, validated together, are one problem. The lead is told the members as data (what the control plane read of each, never the text of the forge), and plans the
    /// lot as it plans one row. The lot goes no further than its most limited member, and is complex when one of its members is.
    /// </summary>
    private static async Task<PreparedProblem> PrepareLotAsync(LotGroup group, Func<ValidatedRow, World?> earlierOf, Dictionary<string, ProblemRow> table, string approver, LeadPlanner lead, ProblemSources sources, ProblemConductor conductor, IMissionAudit audit, IStopSignal stop, TimeProvider time, IApplicationCatalog applications, CancellationToken cancellationToken)
    {
        var id = group.Primary.Id ?? string.Empty;
        PreparedProblem Refused(string reason, string? problemId = null) => new(id, null, new ValidatedProblem(id, problemId, null, null, reason));
        var rows = group.All.Select(member => member.Id is { } memberId && table.TryGetValue(memberId, out var known) ? known : null).ToList();
        if (rows.Contains(null))
        {
            return Refused("theTableChanged");
        }
        if (LotEntryOf(group, table, earlierOf, approver, time.GetUtcNow(), BudgetOf(rows[0]!, applications)) is not { } entry)
        {
            return Refused("noRepository");
        }
        var problemRows = rows.Select(row => row!).ToList();
        var (facts, outOfSupport) = await LotFactsAsync(entry, problemRows, sources.Findings, cancellationToken);
        var brief = entry.Brief! with { Details = [.. entry.Brief.Details ?? [], .. facts] };
        return await AskLeadAsync(id, entry, brief, plan => problemRows.Aggregate(plan, (current, row) => MarkedComplex(current, row, outOfSupport && row.Kind == ProblemKind.DependencyAlert)), conductor, lead, audit, stop, cancellationToken);
    }

    // The question to the lead, for a problem or for a lot (ADR 0109): the global stop is read again for each question (a row that waits for a free slot may be asked long after the request came), the lead is told how far the problem can
    // really go, and its plan is checked before an approval is made for it. The marking of a plan as complex is the caller's: it knows the rows
    private static async Task<PreparedProblem> AskLeadAsync(string id, PlanEntry entry, ProblemBrief brief, Func<LeadPlan, LeadPlan> marked, ProblemConductor conductor, LeadPlanner lead, IMissionAudit audit, IStopSignal stop, CancellationToken cancellationToken)
    {
        PreparedProblem Refused(string reason) => new(id, null, new ValidatedProblem(id, entry.ProblemId, null, null, reason));
        if (stop.Engaged)
        {
            return Refused("stopEngaged");
        }
        // The lead is told how far the problem can really go (what was asked and the grant of the application), so that it plans within what the conductor accepts
        if (conductor.PowersFor(entry) is not { } reachable || reachable < FirstWorld)
        {
            return Refused("noPower");
        }
        LeadOutcome outcome;
        try
        {
            outcome = await lead.PlanAsync(new LeadInput(brief, reachable, FirstWorld), cancellationToken, () => stop.Engaged);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            // One row whose lead cannot answer does not stop the others
            outcome = new LeadOutcome(null, failure.GetType().Name);
        }
        if (outcome.Plan is not { } plan)
        {
            _ = await audit.RecordAsync(MissionAuditEvents.LeadRefused, entry.ProblemId, $"no plan: {outcome.Failure}", CancellationToken.None);
            return Refused("leadUnavailable");
        }
        if (await FittedAsync(plan, reachable, entry.ProblemId, audit) is not { } fitted)
        {
            return Refused("leadPlanRefused");
        }
        return new PreparedProblem(id, entry with { Brief = brief, Plan = marked(fitted) }, null);
    }

    private static readonly World FirstWorld = World.Staging;

    /// <summary>
    /// The plan of the lead as it can start, checked here before an approval is made for it (the conductor checks it again, on the powers as they are, when the problem starts). One that only aims further than the powers
    /// reach is cut there; one that fails otherwise is refused (null). The audit trail says which of the two happened.
    /// </summary>
    internal static async Task<LeadPlan?> FittedAsync(LeadPlan plan, World reachable, string problemId, IMissionAudit audit)
    {
        var kept = LeadPlanChecks.CutAt(plan, reachable);
        if (LeadPlanChecks.Problems(kept, FirstWorld, reachable) is { Count: > 0 } refused)
        {
            _ = await audit.RecordAsync(MissionAuditEvents.LeadRefused, problemId, $"plan refused: {string.Join("; ", refused)}", CancellationToken.None);
            return null;
        }
        if (LeadPlanChecks.CutNote(plan, kept) is { } cut)
        {
            _ = await audit.RecordAsync(MissionAuditEvents.LeadPlanned, problemId, cut, CancellationToken.None);
        }
        return kept;
    }

    /// <summary>
    /// The plan of a row is complex whatever the lead said when the control plane knows it from the facts, so that a person tries the application afterwards: a dependency out of support, a major upgrade (<paramref name="outOfSupport"/>,
    /// ADR 0062), or the image of a database, which carries data (ADR 0074).
    /// </summary>
    internal static LeadPlan MarkedComplex(LeadPlan plan, ProblemRow row, bool outOfSupport) =>
        (outOfSupport || ProblemNatures.OfRow(row) == ProblemNature.DatabaseUpdate) && !plan.Complex
            ? plan with { Complex = true, ComplexReason = "the change is a major upgrade or carries data (a framework out of support, the image of a database): a person tries the application afterwards (marked by the control plane)" }
            : plan;
}

/// <summary>What the control plane reads about a problem before the lead plans it: the findings about its dependencies, and the pipelines that are red on its default branch.</summary>
internal sealed record ProblemSources(IDependencyFindings Findings, IPipelineFailures Pipelines, IExposedSecrets Secrets);
