using Orchestrarr.Core.Machines;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>Where one world of a problem stands: <c>notStarted</c>, <c>waiting</c> (a mandate that no runner has taken), <c>running</c>, <c>reading</c> (the controller reads the dossier), <c>done</c> or <c>ended</c> (not done). <c>Attempts</c> counts the missions of that world, a world that is done again after a release that failed.</summary>
public sealed record FlowStep(string World, string State, string? MissionId, int Attempts);

/// <summary>Why a problem does not move: <c>turn</c> (another problem is being done on its repository), <c>machine</c> (no machine of its world is free), <c>busy</c> (every lane of its world is at work; the subject is <c>World running/lanes</c>), <c>bot</c> (the bot that made its pull request is asked to rebase it, and the lot goes on meanwhile, ADR 0055; the subject is why), <c>runner</c> (no runner has asked for work lately) or <c>pickup</c> (nothing is in the way, the runner takes it at its next call).</summary>
public sealed record FlowWaiting(string Code, string? Subject);

/// <summary>What a problem does now: the last thing its runner reported (<c>running</c>), the controller reading the dossier (<c>controller</c>), or what it waits for (<c>waiting</c>). <c>At</c> is when it last moved.</summary>
public sealed record FlowActivity(string Kind, string? Text, DateTimeOffset? At, FlowWaiting? Waiting);

/// <summary>One problem as a person follows it: what it is, where it stands in each world, what it does now, how urgent it is.</summary>
public sealed record FlowProblem(string ProblemId, string Title, string? Kind, string Repository, string State, int Priority, DateTimeOffset StartedAt, IReadOnlyList<FlowStep> Steps, FlowActivity? Activity, string? Note)
{
    /// <summary>What the operation does now, in the words of every screen (ADR 0056): one rule, <see cref="OperationStates"/>.</summary>
    public string Operation => OperationStates.Of(this);
}

/// <summary>
/// The read model of the Missions screen (the maintainer, 2026-11-25: follow the flow, understand what happens and where, whether it is blocked or active). It is computed from what the conductor keeps and says nothing the stores do not: the problems that wait in the
/// line (ADR 0049), the missions of each world, the last thing each runner reported, and the state of the machines.
/// </summary>
internal static class FlowView
{
    private const string WaitingState = "waiting";
    // A window of what is over, the latest first: a long selection is followed whole in the decisions taken, so it is wide; what waits for a person and what was refused come first and are never cut by it
    private const int MaxFinished = 300;

    internal static IReadOnlyList<FlowProblem> Build(IReadOnlyList<Mission> recent, IProblemStore problems, IReadOnlyList<QueuedProblem> waiting, IReadOnlyList<Machine> machines, bool runnerConnected, Func<string, (string? Line, DateTimeOffset? At)> lastNews, Func<Mission, DateTimeOffset?> issuedAt, Func<Mission, bool>? reworkPending = null, Func<string, int>? lanesOf = null, Func<string, string?>? parkedReason = null, Func<string, HeldProblem?>? heldOf = null, IReadOnlyList<PlannedRow>? planning = null, IReadOnlyList<RefusedRow>? refused = null)
    {
        heldOf ??= _ => null;
        reworkPending ??= _ => false;
        lanesOf ??= _ => 0;
        parkedReason ??= _ => null;
        // The newest missions first: the order of the problems follows the last thing that happened to each
        var byProblem = recent.GroupBy(mission => mission.ProblemId, StringComparer.Ordinal).ToList();
        var runs = problems.GetMany([.. byProblem.Select(group => group.Key)]);
        var inProgress = problems.InProgress();
        var working = new List<(ProblemRun Run, FlowProblem Flow)>();
        var over = new List<(DateTimeOffset At, FlowProblem Flow)>();
        foreach (var group in byProblem)
        {
            if (!runs.TryGetValue(group.Key, out var run))
            {
                continue;
            }
            // The same row ticked again later is the same problem (its identifier is the row's): only the missions of this run are the problem's now
            var flow = Of(run, [.. group.Where(mission => issuedAt(mission) is not { } at || at >= run.StartedAt)], inProgress, machines, runnerConnected, lastNews, reworkPending, recent, lanesOf);
            if (run.State == ProblemState.InProgress)
            {
                working.Add((run, flow));
            }
            else
            {
                over.Add((run.EndedAt ?? run.StartedAt, flow));
            }
        }
        // A problem that is over and has no mission among those read (done by another operation because its bot closed its pull request, put aside before it started) is a decision taken: what became of it is shown like the others
        var known = byProblem.Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var run in problems.Finished(MaxFinished).Where(run => !known.Contains(run.ProblemId)))
        {
            over.Add((run.EndedAt ?? run.StartedAt, Of(run, [], inProgress, machines, runnerConnected, lastNews, reworkPending, recent, lanesOf)));
        }
        // What is over comes last, the one that ended latest first
        var finished = over.OrderByDescending(item => item.At).Select(item => item.Flow).ToList();
        // What is going on keeps its place from one read to the next (the order it was started in), so that a card does not jump while it is read; what is over comes last, the newest first
        var going = working.OrderBy(pair => pair.Run.StartedAt).ThenBy(pair => pair.Run.ProblemId, StringComparer.Ordinal).Select(pair => pair.Flow).ToList();
        var started = going.Select(flow => flow.ProblemId).ToHashSet(StringComparer.Ordinal);
        // A problem that has just left the line and is not yet saved as started is in both lists for an instant: it is shown once
        var queued = ProblemQueue.InOrder(waiting.Where(problem => !started.Contains(problem.Entry.ProblemId))).Select(problem => Queued(problem, inProgress, parkedReason(problem.Entry.ProblemId), heldOf(problem.Entry.ProblemId))).ToList();
        // What the lead is planning comes at the entry of the line: validated, not placed yet
        var shownNow = going.Concat(queued).Select(flow => flow.ProblemId).ToHashSet(StringComparer.Ordinal);
        var planned = (planning ?? []).Where(row => !shownNow.Contains(row.ProblemId))
            .Select(row => new FlowProblem(row.ProblemId, row.Title, row.Kind, row.Repository, "queued", FlowPriority.Normal, row.Since, [], new FlowActivity(WaitingState, null, row.Since, new FlowWaiting("planning", null)), null)).ToList();
        // A validated row that could not be started is a decision taken that was put aside, with why: never one to take again (the maintainer, 2026-12-01)
        var shownAll = shownNow.Concat(planned.Select(flow => flow.ProblemId)).Concat(finished.Select(flow => flow.ProblemId)).ToHashSet(StringComparer.Ordinal);
        var put = (refused ?? []).Where(row => !shownAll.Contains(row.Row.ProblemId))
            .Select(row => new FlowProblem(row.Row.ProblemId, row.Row.Title, row.Row.Kind, row.Row.Repository, "refused", FlowPriority.Normal, row.At, [], null, row.Detail is { Length: > 0 } detail ? $"{row.Reason}: {detail}" : row.Reason));
        // What waits for the maintainer is never cut by the bound of what is over
        var waitingForPerson = finished.Where(flow => flow.State == "escalated").ToList();
        return [.. going, .. queued, .. planned, .. waitingForPerson, .. put, .. finished.Except(waitingForPerson).Take(MaxFinished)];
    }

    private static FlowProblem Of(ProblemRun run, IReadOnlyList<Mission> missions, IReadOnlyList<ProblemRun> inProgress, IReadOnlyList<Machine> machines, bool runnerConnected, Func<string, (string? Line, DateTimeOffset? At)> lastNews,
        Func<Mission, bool> reworkPending, IReadOnlyList<Mission> all, Func<string, int> lanesOf)
    {
        var active = missions.FirstOrDefault(mission => !mission.IsOver);
        return new FlowProblem(run.ProblemId, TitleOf(run.Entry), run.Entry.Brief?.Kind ?? run.Entry.ProblemClass, run.Entry.Repositories.FirstOrDefault() ?? string.Empty, StateOf(run.State), run.Priority, run.StartedAt,
            StepsOf(run, missions, reworkPending), ProblemActivityOf(run, active, inProgress, machines, runnerConnected, lastNews, reworkPending, all, lanesOf), run.Note);
    }

    // What an operation in progress does: its mission's activity, or, paused for a review that the repository requires, the wait for the maintainer (CASE-15)
    private static FlowActivity? ProblemActivityOf(ProblemRun run, Mission? active, IReadOnlyList<ProblemRun> inProgress, IReadOnlyList<Machine> machines, bool runnerConnected, Func<string, (string? Line, DateTimeOffset? At)> lastNews,
        Func<Mission, bool> reworkPending, IReadOnlyList<Mission> all, Func<string, int> lanesOf)
    {
        if (run.State != ProblemState.InProgress)
        {
            return null;
        }
        if (run.WaitingForReviewSince is { } since)
        {
            return new FlowActivity(WaitingState, null, since, new FlowWaiting("review", run.Entry.PullRequest is { } number ? $"#{number}" : null));
        }
        return active is null ? null : ActivityOf(active, run, inProgress, machines, runnerConnected, lastNews, reworkPending(active), LoadOf(active.World, all, reworkPending, lanesOf));
    }

    private static FlowProblem Queued(QueuedProblem problem, IReadOnlyList<ProblemRun> inProgress, string? parked, HeldProblem? held)
    {
        var entry = problem.Entry;
        var ahead = AheadOf(entry.Repositories.FirstOrDefault(), entry.ProblemId, inProgress);
        var behind = ahead is null ? null : TitleOf(ahead.Entry);
        // A hold comes first: it is a person's, and it is why the operation does not start whatever else it waits for (ADR 0056)
        var waiting = new FlowWaiting("turn", behind);
        if (held is not null)
        {
            waiting = new FlowWaiting("held", $"{held.Reason} ({held.By})");
        }
        // A parked pull request is read again when its lot is free: while another operation of its lot is in process, the bot may have rebased it already and the merge ahead will move the base again, so the reason says
        // when it is read again, not only what was read last (the clock of its bot does not run meanwhile, ADR 0055)
        else if (parked is not null)
        {
            waiting = new FlowWaiting("bot", behind is null ? parked : $"{parked}; read again once {behind} is through");
        }
        return new FlowProblem(entry.ProblemId, TitleOf(entry), entry.Brief?.Kind ?? entry.ProblemClass, entry.Repositories.FirstOrDefault() ?? string.Empty, "queued", problem.Priority, problem.QueuedAt,
            [.. Worlds(entry.MaxWorld, true).Select(world => new FlowStep(world.ToString(), "notStarted", null, 0))], new FlowActivity(WaitingState, null, problem.QueuedAt, waiting), null);
    }

    internal static string StateOf(ProblemState state) => state switch
    {
        ProblemState.InProgress => "inProgress",
        ProblemState.Escalated => "escalated",
        ProblemState.Closed => "closed",
        ProblemState.Failed => "failed",
        ProblemState.SetAside => "setAside",
        _ => "inPlan",
    };

    // What a person reads as the name of the problem: what the control plane read of the row (an image, a version, a count of alerts), then where
    // A row of alerts or of a red pipeline is read as a number (how many): it is said as what it is
    internal static string TitleOf(PlanEntry entry) => TitleOf(entry.Brief?.Kind, entry.Brief?.Description, entry.Objective);

    /// <summary>The one rule that names an operation for every screen: a row of alerts or of a red pipeline is read as a number (how many), and is said as what it is.</summary>
    internal static string TitleOf(string? kind, string? description, string otherwise) => (kind, description) switch
    {
        (nameof(Core.Decisions.ProblemKind.DependencyAlert), { } count) when int.TryParse(count, out _) => $"{count} dependency alerts",
        (nameof(Core.Decisions.ProblemKind.FailingCi), { } count) when int.TryParse(count, out _) => "the pipeline is red",
        (nameof(Core.Decisions.ProblemKind.NoPipeline), _) => "no pipeline",
        (nameof(Core.Decisions.ProblemKind.BackupFailing), _) => "the backup does not work",
        (nameof(Core.Decisions.ProblemKind.ExposedSecret), "1") => "an exposed secret",
        (nameof(Core.Decisions.ProblemKind.ExposedSecret), { } count) when int.TryParse(count, out _) => $"{count} exposed secrets",
        (_, { Length: > 0 }) => description,
        _ => otherwise,
    };

    private static IEnumerable<World> Worlds(World highest, bool uses) =>
        Enum.GetValues<World>().Where(world => world <= highest && (uses || world != World.Staging));

    private static List<FlowStep> StepsOf(ProblemRun run, IReadOnlyList<Mission> missions, Func<Mission, bool> reworkPending)
    {
        var steps = new List<FlowStep>();
        // The worlds the lead planned (a compose stack is planned up to the Git world): a world that the problem will never reach is not shown as waiting for it
        foreach (var world in Worlds(run.Entry.Plan?.Last ?? run.Entry.MaxWorld, run.UsesStaging))
        {
            var ofWorld = missions.Where(mission => mission.World == world).ToList();
            steps.Add(ofWorld.Count == 0 ? new FlowStep(world.ToString(), "notStarted", null, 0) : new FlowStep(world.ToString(), StepState(ofWorld[0], reworkPending(ofWorld[0])), ofWorld[0].Id, ofWorld.Count));
        }
        return steps;
    }

    // A mission that the controller sent back is "running" in the store as soon as it is sent back, but nobody works on it until a runner is offered it again: it waits
    private static string StepState(Mission mission, bool reworkPending) => mission.State switch
    {
        MissionState.Running => reworkPending ? WaitingState : "running",
        MissionState.HandingOver => "reading",
        MissionState.Accepted => "done",
        MissionState.Ended => mission.End == MissionEnd.Done ? "done" : "ended",
        _ => WaitingState,
    };

    private static FlowActivity ActivityOf(Mission mission, ProblemRun run, IReadOnlyList<ProblemRun> inProgress, IReadOnlyList<Machine> machines, bool runnerConnected, Func<string, (string? Line, DateTimeOffset? At)> lastNews, bool reworkPending,
        (int Running, int Lanes) load)
    {
        var (line, at) = lastNews(mission.Id);
        if (reworkPending)
        {
            return new FlowActivity(WaitingState, null, at, WaitingOf(mission, run, inProgress, machines, runnerConnected, load));
        }
        return mission.State switch
        {
            MissionState.Running => new FlowActivity("running", line, at, null),
            MissionState.HandingOver => new FlowActivity("controller", null, at, null),
            _ => new FlowActivity(WaitingState, null, at, WaitingOf(mission, run, inProgress, machines, runnerConnected, load)),
        };
    }

    // How many missions of the world are worked on now, and how many the runner works on at once there (0: it did not say). A sent-back mission that nobody has taken again is not worked on
    private static (int Running, int Lanes) LoadOf(World world, IReadOnlyList<Mission> all, Func<Mission, bool> reworkPending, Func<string, int> lanesOf) =>
        (all.Count(mission => mission.World == world && mission.State == MissionState.Running && !reworkPending(mission)), lanesOf(world.ToString()));

    // The first thing in the way, in the order a person can do something about it: another problem on the repository, the machine, the runner
    private static FlowWaiting WaitingOf(Mission mission, ProblemRun run, IReadOnlyList<ProblemRun> inProgress, IReadOnlyList<Machine> machines, bool runnerConnected, (int Running, int Lanes) load)
    {
        var ahead = AheadOf(run.Entry.Repositories.FirstOrDefault(), run.ProblemId, inProgress);
        if (ahead is not null)
        {
            return new FlowWaiting("turn", TitleOf(ahead.Entry));
        }
        var role = mission.World switch { World.Staging => MachineRole.Staging, World.Release => MachineRole.Release, _ => (MachineRole?)null };
        // A world with machines waits for one that is free: it says which are not, and why (several machines: none of them is free)
        if (role is { } wanted && machines.Where(machine => machine.Role == wanted).ToList() is { Count: > 0 } ofRole && ofRole.TrueForAll(machine => machine.State != MachineState.Idle))
        {
            return new FlowWaiting("machine", string.Join(", ", ofRole.Select(machine => $"{machine.Id} ({machine.State})")));
        }
        // Every lane of the world is at work: while they are, nothing is asked for, which is not the same as being away
        if (load.Lanes > 0 && load.Running >= load.Lanes)
        {
            return new FlowWaiting("busy", $"{mission.World} {load.Running}/{load.Lanes}");
        }
        return runnerConnected ? new FlowWaiting("pickup", null) : new FlowWaiting("runner", null);
    }

    // The problem that holds the repository before this one: the oldest in progress on it (the rule of the turn, FR-MIS-6)
    private static ProblemRun? AheadOf(string? repository, string problemId, IReadOnlyList<ProblemRun> inProgress) =>
        repository is null ? null : inProgress.Where(other => other.ProblemId != problemId && other.Entry.Repositories.Count == 1 && string.Equals(other.Entry.Repositories[0], repository, StringComparison.Ordinal))
            .OrderBy(other => other.StartedAt).ThenBy(other => other.ProblemId, StringComparer.Ordinal).FirstOrDefault();
}
