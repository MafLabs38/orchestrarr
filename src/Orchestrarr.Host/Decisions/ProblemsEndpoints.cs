using Orchestrarr.Core.Accounts;
using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.WorkItems;
using Orchestrarr.Core.Tasks;
using Orchestrarr.Host.Approvals;
using Orchestrarr.Host.Missions;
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
public sealed record NotActionable(string Application, string Description, CeilingReason Why, Uri? Url);

/// <summary>The state of the code of the scope as the table found it: how many places it reads, what could not be read, and whether it is the last good reading (ADR 0028).</summary>
public sealed record CodeScopeStatus(bool InScope, int Repositories, int Files, DateTimeOffset? ReadAt, bool Stale, IReadOnlyList<RepositoryProblem> Problems, string? Error = null);

/// <summary>
/// The table of decisions (ADR 0019). The client sends which rows it selected and at which commit; <b>the plan is computed here again</b>, from the
/// current table, so that nothing the client says can widen what a row may do.
/// </summary>
internal static class ProblemsEndpoints
{
    public static void MapProblemsEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/problems", async (WorkItemCatalog catalog, IApplicationCatalog applications, IProblemHistory history, TimeProvider time, RelevancePolicy policy, InfrastructureCatalog infrastructure, IServiceProvider services, bool? refresh, CancellationToken ct) =>
        {
            var report = await catalog.GetAsync(refresh ?? false, ct);
            var code = await infrastructure.GetAsync(refresh ?? false, ct);
            var full = FullTable(new TableInputs(report, code.Index, infrastructure.Scope), applications, time, policy);
            await LearnBuildsAsync(full, services, ct);
            var all = Missions.MissionCeilings.Apply(full, services, applications);
            // A decision done is judged against when the source observed the fleet, not when it was read: Portarr reads on its own beat (ADR 0056)
            var rows = MarkWorkedOn(Visible(all, history), services, report.ObservedAt ?? report.ReadAt);
            return Results.Ok(new ProblemsReport(report.ReadAt, report.SourceKind, report.Stale, report.Error, applications.Version, rows, all.Count - rows.Count,
                new CodeScopeStatus(code.Index.InScope, infrastructure.Scope.Repositories.Count, code.Index.FileCount, code.ReadAt, code.Stale, code.Index.Problems, code.Error)));
        }).RequireAuthorization(Permissions.FleetRead);

        api.MapProblemHistoryEndpoints();
    }

    // With the option that keeps out of staging what it cannot compile on (ADR 0126), the repositories of the table are read for a Gradle build before the rows are shown or checked
    internal static async Task LearnBuildsAsync(IReadOnlyList<ProblemRow> table, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (services.GetService<Orchestrarr.Core.Missions.StagingBuildGuard>() is not { Enabled: true } guard)
        {
            return;
        }
        var repositories = table.Where(row => row.GoesUpTo != Ceiling.NoAction).Select(row => row.Source ?? row.Application).Where(repository => repository.Contains('/', StringComparison.Ordinal));
        await guard.LearnAsync(repositories, cancellationToken);
    }

    // The rows a person decides on: the ones set aside for their present target are left out. A store that cannot be read hides nothing: the table still shows the problems.
    internal static IReadOnlyList<ProblemRow> Visible(IReadOnlyList<ProblemRow> table, IProblemHistory history)
    {
        HashSet<(string, string)> skips;
        try
        {
            skips = [.. history.ActiveSkips().Select(skip => (skip.RowId, skip.Target))];
        }
        catch (StorageUnavailableException)
        {
            return table;
        }
        // A skip made when the row was less serious lapses as soon as it is a danger: a danger is never hidden
        return [.. table.Where(row => row.Severity == Core.WorkItems.Severity.Danger || !skips.Contains((row.Id, row.Description)))];
    }

    /// <summary>
    /// The rows that nothing can act on (they go to no world), for the bell: the application, the problem and why. The screen of the decisions shows none of them (the maintainer, 2026-11-26: a line that cannot be ticked has
    /// nothing to do in a table of decisions); the API keeps them, with their reason. A row whose problem was taken or done is not one that Orchestrarr leaves aside: once its fix is merged, the image is no longer written in
    /// the code, so the row of an image that the fleet still reports has no action, and the bell must not say that what was just done is left aside.
    /// </summary>
    internal static IReadOnlyList<NotActionable> LeftOut(IReadOnlyList<ProblemRow> rows) =>
        [.. rows.Where(row => row.GoesUpTo == Ceiling.NoAction && !row.InProgress && !row.RecentlyDone).Select(row => new NotActionable(row.Application, row.Description, row.Why, row.Url))];

    // How long a problem that failed or was put aside stays a decision taken before, still reported, it is a decision to take again
    internal static readonly TimeSpan TakenAfterFailure = TimeSpan.FromDays(1);

    // The problems that are lots, in progress or over, keyed by the identifier of each row they carry, a pull request or a problem that has none (ADR 0109, ADR 0111); none when no row of the table is carried by one
    private static Dictionary<string, Orchestrarr.Core.Missions.ProblemRun> LotRunsOf(Orchestrarr.Core.Missions.IProblemStore problems, IReadOnlyList<ProblemRow> rows)
    {
        var byRow = new Dictionary<string, Orchestrarr.Core.Missions.ProblemRun>(StringComparer.Ordinal);
        var wanted = rows.Where(Orchestrarr.Host.Missions.LotGrouping.CanBeMember).DistinctBy(row => row.Id, StringComparer.Ordinal).ToDictionary(row => row.Id, StringComparer.Ordinal);
        if (wanted.Count == 0)
        {
            return byRow;
        }
        // A row that was validated again on its own after a lot carried it is told by its own run, not by the older lot
        var own = problems.GetMany([.. wanted.Keys.Select(Orchestrarr.Core.Missions.PlanEntryFactory.ProblemIdOf)]);
        // A pull request that its bot has since moved to another version is another change: the lot that carried the first one does not carry it (the bot rewrites the same pull request, and its description says what it is now)
        foreach (var run in problems.InProgress().Concat(problems.Escalated()).Concat(problems.Finished(LotHistory)).Where(run => run.Entry.IsLot))
        {
            foreach (var member in run.Entry.Members!.Where(member => IsCarriedBy(member, wanted) && !(own.TryGetValue(Orchestrarr.Core.Missions.PlanEntryFactory.ProblemIdOf(member.RowId), out var alone) && alone.StartedAt > run.StartedAt)))
            {
                // The most recent run that carries a row is the one that tells of it: the runs are read in progress first, then escalated, then finished, newest first, and the first one to name a row keeps it
                byRow.TryAdd(member.RowId, run);
            }
        }
        return byRow;
    }

    // A member carries its row while the row still shows the change that the lot was made for
    private static bool IsCarriedBy(Orchestrarr.Core.Missions.LotMember member, Dictionary<string, ProblemRow> wanted) =>
        wanted.TryGetValue(member.RowId, out var row) && Orchestrarr.Core.Missions.PlanEntryFactory.IsTheChangeOf(member, row);

    // How many finished problems are read to tell which lot carried a row: what the screens show of what became of a decision is recent
    private const int LotHistory = 100;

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
        foreach (var refused in services.GetService<Orchestrarr.Host.Missions.ProblemPlanning>()?.Refused(refusedNow - TakenAfterFailure) ?? [])
        {
            working.Add(refused.Row.ProblemId);
        }
        // A decision that was taken and done is not one to take again while the fleet has not been read since it was done (the fleet is read on its own beat, and a read from before the fix still reports what it fixed): it is in the
        // decisions taken (ADR 0056). A read made after it was done that still reports it says the problem is there again: it is a decision to take. What was put aside is shown again, to be ticked again (ADR 0055 point 4)
        // The pull requests that a lot carries are worked on with it: the row of each is read through the lot (ADR 0109), a pull request that the agent dropped being no longer one of its members
        var lotOfRow = LotRunsOf(problems, rows);
        string runIdOf(ProblemRow row) => lotOfRow.TryGetValue(row.Id, out var lot) ? lot.ProblemId : Orchestrarr.Core.Missions.PlanEntryFactory.ProblemIdOf(row.Id);
        var runs = problems.GetMany([.. rows.Select(runIdOf).Distinct(StringComparer.Ordinal)]).Values.ToList();
        // The pull requests of a lot that is done are closed by their bot at its own pace (they carry what is now merged): they are a decision taken for a day, whatever the fleet read says (ADR 0109)
        var done = runs.Where(run => run.State == Orchestrarr.Core.Missions.ProblemState.Closed && run.EndedAt is { } ended && (fleetReadAt is not { } readAt || readAt <= ended)).Select(run => run.ProblemId).ToHashSet(StringComparer.Ordinal);
        // No bot closes a member that has no pull request (ADR 0111): a read made after the lot was done that still reports it is a decision to take, as for a problem done alone
        var doneForItsPullRequests = runs.Where(run => run.State == Orchestrarr.Core.Missions.ProblemState.Closed && run.Entry.IsLot && run.EndedAt is { } ended && refusedNow - ended < TakenAfterFailure).Select(run => run.ProblemId).ToHashSet(StringComparer.Ordinal);
        // A decision taken whose problem waits for the maintainer, failed or was put aside stays a decision taken: it is not offered again as one to take, and it is validated again from the decisions taken (the maintainer,
        // 2026-12-01: a validated row never comes back to the decisions to take)
        // One that failed or was put aside more than a day ago and is still reported is a decision to take again: the decisions taken show what is recent
        var now = services.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        // Failed or put aside for more than a day: nothing is worked on it any more, and it holds neither its row nor the pull request that was opened for it
        bool Dropped(Orchestrarr.Core.Missions.ProblemRun run) => run.State is Orchestrarr.Core.Missions.ProblemState.Failed or Orchestrarr.Core.Missions.ProblemState.SetAside && run.EndedAt is { } ended && now - ended >= TakenAfterFailure;
        foreach (var run in runs.Where(run => run.State == Orchestrarr.Core.Missions.ProblemState.Escalated
            || (run.State is Orchestrarr.Core.Missions.ProblemState.Failed or Orchestrarr.Core.Missions.ProblemState.SetAside && !Dropped(run))))
        {
            working.Add(run.ProblemId);
        }
        // The pull request that Orchestrarr opened for a problem (a free agent's change, a repair) is carried by that problem, in progress or waiting for a review: it is no decision of its own to take
        var carried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (problemId, fix) in services.GetService<Orchestrarr.Host.Missions.RepairRegistry>()?.AllFixes() ?? [])
        {
            if (problems.Get(problemId) is { Entry.Repositories.Count: 1 } carrier && !Dropped(carrier))
            {
                _ = carried.Add($"{carrier.Entry.Repositories[0]}#{fix.Number}");
            }
        }
        var proven = ProvenRows(rows, runs, services, runIdOf);
        // The lots that wait for the maintainer (escalated, or failed or put aside lately), by what makes a lot (its repository, and whether it is the lot of the images that somebody else makes, ADR 0117):
        // the newest one is the one validated again
        var imageLots = rows.Where(row => row.Why == CeilingReason.ImageMadeElsewhere && lotOfRow.ContainsKey(row.Id)).Select(row => lotOfRow[row.Id].ProblemId).ToHashSet(StringComparer.Ordinal);
        var waitingLots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var run in runs.Where(run => run.Entry.IsLot && working.Contains(run.ProblemId) && run.State is Orchestrarr.Core.Missions.ProblemState.Escalated or Orchestrarr.Core.Missions.ProblemState.Failed or Orchestrarr.Core.Missions.ProblemState.SetAside
            && run.Entry.Repositories is [_, ..]).OrderByDescending(run => run.StartedAt))
        {
            _ = waitingLots.TryAdd(WaitingKey(run.Entry.Repositories[0], imageLots.Contains(run.ProblemId)), run.ProblemId);
        }
        return working.Count == 0 && done.Count == 0 && doneForItsPullRequests.Count == 0 && carried.Count == 0 && proven.Count == 0 ? rows : [.. rows.Select(row =>
        {
            var id = runIdOf(row);
            var isCarried = row.PullRequest is { } number && carried.Contains($"{row.Source ?? row.Application}#{number}");
            var marked = !row.InProgress && (working.Contains(id) || isCarried) ? row with { InProgress = true } : row;
            marked = done.Contains(id) || (row.PullRequest is not null && doneForItsPullRequests.Contains(id)) ? marked with { RecentlyDone = true } : marked;
            marked = AgainWithOf(marked, lotOfRow, waitingLots) is { } lot ? marked with { AgainWith = lot } : marked;
            return proven.TryGetValue(row.Id, out var found) ? Announced(marked, found.Fix, found.Repository, services.GetService<WorkItemCatalog>()?.ForgeWebUrl) : marked;
        })];
    }

    // The lot that a row is sent with when the maintainer validates that lot again from the decisions taken (ADR 0111): the lot that carries it and waits for a person, or, for a row that is a decision to take
    // and of the kinds a lot carries, the lot of its repository that waits (a member that the agent dropped went back to the table, and the lot starts again whole). Decided here, with the rule of the grouping
    private static string? AgainWithOf(ProblemRow row, Dictionary<string, Orchestrarr.Core.Missions.ProblemRun> lotOfRow, Dictionary<string, string> waitingLots)
    {
        if (row.GoesUpTo == Ceiling.NoAction)
        {
            return null;
        }
        if (lotOfRow.TryGetValue(row.Id, out var carrier))
        {
            return waitingLots.ContainsValue(carrier.ProblemId) ? carrier.ProblemId : null;
        }
        return !row.InProgress && !row.RecentlyDone && Orchestrarr.Host.Missions.LotGrouping.CanBeMember(row) && waitingLots.TryGetValue(WaitingKey(row.Source ?? row.Application, row.Why == CeilingReason.ImageMadeElsewhere), out var waiting) ? waiting : null;
    }

    // The same cut as the grouping: the images that somebody else makes are a lot of their own in their repository (a space is in no repository name)
    private static string WaitingKey(string repository, bool imagesMadeElsewhere) => imagesMadeElsewhere ? repository + " images" : repository;

    // The rows that go to staging only (a merge may deploy, no grant beyond it, no pipeline to verify a merge) and were proved there, at the commit their pull request still has. The pull request of the run is compared too: the
    // identifier of a row of another source does not name one. The merge is the maintainer's, so the row is a decision taken, not one to take
    // again, until the pull request gets a new commit or is closed (ADR 0094). A change that an agent had to make was proved at the agent's commit: what is announced then is the pull request that the control plane
    // opened from it (ADR 0095), never the one that did not pass
    // Each row proved, with the pull request that Orchestrarr opened for it and its repository, or nothing when the row's own pull request is what was proved
    private static Dictionary<string, (FixPullRequest? Fix, string? Repository)> ProvenRows(IReadOnlyList<ProblemRow> rows, IReadOnlyList<Orchestrarr.Core.Missions.ProblemRun> runs, IServiceProvider services, Func<ProblemRow, string> runIdOf)
    {
        var proven = new Dictionary<string, (FixPullRequest? Fix, string? Repository)>(StringComparer.Ordinal);
        if (services.GetService<Orchestrarr.Core.Missions.IMissionStore>() is not { } missions || services.GetService<Orchestrarr.Core.Missions.IDossierStore>() is not { } dossiers)
        {
            return proven;
        }
        var closed = runs.Where(run => run.State == Orchestrarr.Core.Missions.ProblemState.Closed).ToDictionary(run => run.ProblemId, StringComparer.Ordinal);
        foreach (var row in rows.Where(row => row.GoesUpTo == Ceiling.Qualification))
        {
            if (!closed.TryGetValue(runIdOf(row), out var run)
                || missions.ForProblem(run.ProblemId) is not [.., { World: Orchestrarr.Core.Missions.World.Staging, State: Orchestrarr.Core.Missions.MissionState.Accepted } last])
            {
                continue;
            }
            if (services.GetService<RepairRegistry>()?.FixOf(run.ProblemId) is { } fix)
            {
                proven[row.Id] = (fix, run.Entry.Repositories[0]);
            }
            else if (row is { PullRequest: not null, HeadSha: not null } && run.Entry.PullRequest == row.PullRequest && dossiers.Get(last.Id)?.Commit == row.HeadSha)
            {
                proven[row.Id] = (null, null);
            }
        }
        return proven;
    }

    // The row as announced ready to merge: with the pull request that Orchestrarr opened for it, when there is one
    private static ProblemRow Announced(ProblemRow row, FixPullRequest? fix, string? repository, Uri? forge)
    {
        if (fix is null)
        {
            return row with { Proven = true };
        }
        var address = forge is null || repository is null ? null : new Uri(forge, $"{repository}/pull/{fix.Number}").AbsoluteUri;
        return row with { Proven = true, RepairPullRequest = fix.Number, RepairUrl = address };
    }

    // Every row there is, before the skips are applied
    internal static IReadOnlyList<ProblemRow> FullTable(TableInputs inputs, IApplicationCatalog applications, TimeProvider time, RelevancePolicy policy) =>
        DecisionTable.Build(inputs.Report.Items, applications, inputs.Report.Applications, time.GetUtcNow(), policy, inputs.Code);

    // The table as the operator last saw it, from what was read last: every route that checks a row against the table (skip, validate) builds it from the same inputs as the screen
    // With the services, the rows read how far the missions take them when the missions validate (MissionCeilings): the screen, the bell and the validation read the same table
    internal static IReadOnlyList<ProblemRow> VisibleTable(TableInputs inputs, IApplicationCatalog applications, IProblemHistory history, TimeProvider time,
        RelevancePolicy policy, IServiceProvider? services = null)
    {
        var all = FullTable(inputs, applications, time, policy);
        return Visible(services is null ? all : Missions.MissionCeilings.Apply(all, services, applications), history);
    }
}
