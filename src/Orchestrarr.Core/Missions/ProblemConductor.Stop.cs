namespace Orchestrarr.Core.Missions;

/// <summary>The stop, the budget and the sweep of the conductor: what ends a problem that no runner will end for itself.</summary>
public sealed partial class ProblemConductor
{
    /// <summary>The refusal of an act of a person that the audit trail could not record.</summary>
    public const string Unrecorded = "the audit trail could not record it";

    /// <summary>The global stop, the maintainer or the budget: every mandate of the problem is revoked and the running mission ends cleanly.</summary>
    public async Task<ConductResult> StopAsync(string problemId, string reason, CancellationToken cancellationToken) => await LockedAsync(problemId, () => StopLockedAsync(problemId, reason), cancellationToken);

    /// <summary>
    /// A person sets the priority of a problem in progress (0 to 100, ADR 0056): it orders the next mission a runner is given, never interrupts one that runs and grants no power. Under the lock of the problem, so that a move between worlds
    /// never writes an older priority back. Fails for a problem that is not in progress, and when the audit trail cannot record it (<see cref="Unrecorded"/>): an act of a person that is not written is not done.
    /// </summary>
    public async Task<ConductResult> SetPriorityAsync(string problemId, int priority, string by, CancellationToken cancellationToken) =>
        await LockedAsync(problemId, async () =>
        {
            if (problems.Get(problemId) is not { State: ProblemState.InProgress } run)
            {
                return ConductResult.Fail("the problem is not being worked on");
            }
            var set = Math.Clamp(priority, FlowPriority.Lowest, FlowPriority.Highest);
            // Written first, under the lock of the problem: nothing else changes the problem meanwhile, and a priority the trail did not take is never set
            if (!await audit.RecordAsync(MissionAuditEvents.PrioritySet, problemId, Text($"priority {run.Priority} to {set}, by {by}"), CancellationToken.None))
            {
                return ConductResult.Fail(Unrecorded);
            }
            problems.Save(run with { Priority = set });
            return new ConductResult(true, null, [], null, null);
        }, cancellationToken);

    /// <summary>The mission used up its budget: it ends, and the problem waits for the maintainer with what was tried (CASE-14); a loop never goes on past a budget.</summary>
    public async Task<ConductResult> BudgetExhaustedAsync(string missionId, CancellationToken cancellationToken) =>
        await OnMissionAsync(missionId, async mission => problems.Get(mission.ProblemId) is { } run ? await EscalateAsync(run, mission, BudgetUsedUp, MissionEvent.BudgetExhausted) : ConductResult.Fail("the problem of this mission is unknown"), cancellationToken);

    /// <summary>
    /// What no runner will ever say for itself: with the global stop engaged every problem in progress is stopped; a mandate that expired while its mission had not handed over ends it (a runner
    /// that disappeared would otherwise leave the problem in progress for ever); a problem that has run for longer than its bound is stopped. Returns how many problems were ended.
    /// </summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        var ended = 0;
        foreach (var problemId in problems.InProgress().Select(run => run.ProblemId))
        {
            // One run that cannot be read or stopped never keeps the others from being stopped: the failure is written down and the pass goes on
            try
            {
                // The reason is found **under the lock of the problem**, on the problem as it is then: an operation that is moving the problem between two worlds has the lock, so a problem is never stopped on
                // a state that is only half way through a move, and the reason written in the trail is the true one
                var stopped = await LockedAsync(problemId, async () => problems.Get(problemId) is { State: ProblemState.InProgress } current && SweepReason(current) is ({ } reason, var budget)
                    ? await StopLockedAsync(problemId, reason, budget)
                    : ConductResult.Fail("nothing to stop"), cancellationToken);
                if (stopped.Ok)
                {
                    ended++;
                }
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                await BestEffortAsync(MissionAuditEvents.SweepFailed, problemId, Text($"{failure.GetType().Name}: the next pass tries again"));
            }
        }
        return ended;
    }

    // Why the sweep stops a problem, and whether that is a budget (the time of the problem, a mandate that expired: the problem waits for the maintainer with what was tried, CASE-14) or a stop of a person or of the
    // system (it fails)
    private (string? Reason, bool Budget) SweepReason(ProblemRun run)
    {
        var now = time.GetUtcNow();
        if (stop.Engaged)
        {
            return ("the global stop is engaged", false);
        }
        // A problem that waits for a person's review runs nothing and holds nothing: its time does not run, and nothing of it is half done
        if (run.WaitsForReview)
        {
            // Its time does not run, but the approval it falls inside does: once expired nothing can resume it, and it holds the line of its repository for nothing (the maintainer validates it again)
            return now >= run.Approval.Certificate.ExpiresAt ? (ReviewApprovalExpired, false) : (null, false);
        }
        if (now - run.StartedAt >= options.Loop.MaxTimePerProblem)
        {
            return ("the problem reached its time limit", true);
        }
        if (HighestNow(run.Entry, run.Approval) is not { } highest)
        {
            return ("the grant of the application was withdrawn", false);
        }
        if (run.CurrentWorld is { } current && current > highest)
        {
            return ("the grant of the application was lowered below the world that is running", false);
        }
        var expired = missions.ForProblem(run.ProblemId).Where(mission => mission.State is MissionState.Mandated or MissionState.Running)
            .Select(mission => mission.MandateId is { } id ? mandates.Get(id) : null).FirstOrDefault(signed => signed is not null && now >= signed.Mandate.ExpiresAt);
        if (expired is not null)
        {
            // The mission's own time is a budget; an approval that expired first is not, and is said as it is
            return expired.Mandate.ExpiresAt >= run.Approval.Certificate.ExpiresAt ? ("the mandate expired with the approval it falls inside", false) : ("the mandate expired: the mission ran out of its time", true);
        }
        // A crash between two writes (the mission ended, the problem not yet moved) leaves a problem in progress with nothing running: no other mission follows, so the work stopped half done
        var all = missions.ForProblem(run.ProblemId);
        return (all.Count > 0 && all.All(mission => mission.IsOver) ? "the work stopped half done: no mission is running and none follows" : null, false);
    }

    /// <summary>The note of a paused merge whose approval expired before anyone reviewed it: it waits for the maintainer, who validates the problem again (the same outcome as a review given too late).</summary>
    public const string ReviewApprovalExpired = "the approval expired while the merge waited for a review: validate the problem again";

    private async Task<ConductResult> StopLockedAsync(string problemId, string reason, bool budget = false)
    {
        if (problems.Get(problemId) is not { State: ProblemState.InProgress } run)
        {
            return ConductResult.Fail("the problem is not being worked on");
        }
        // Every revoke, every mission that ends and the problem that fails go in together or not at all, and the trail is written after: a stop never leaves a mandate revoked under a mission that still runs,
        // nor missions over under a problem that is still in progress
        Mission? last = null;
        var revoked = new List<(Mission Mission, string Id)>();
        var stopped = new List<Mission>();
        unit.Atomically(() =>
        {
            foreach (var mission in missions.ForProblem(problemId))
            {
                if (RevokeStore(mission) is { } id)
                {
                    revoked.Add((mission, id));
                }
                if (!mission.IsOver && MissionMachine.Apply(mission, MissionEvent.Stopped, options.Loop, reason: reason) is { Mission: { } ended })
                {
                    missions.Save(ended);
                    stopped.Add(ended);
                    last = ended;
                }
            }
            // A budget used up is not a failure of the work: the problem waits for the maintainer, with what was tried. So does a paused merge whose approval expired
            var endedAt = time.GetUtcNow();
            var finished = run with { WaitingForReviewSince = null, EndedAt = endedAt };
            if (reason == ReviewApprovalExpired)
            {
                finished = finished with { State = ProblemState.Escalated, Note = Reported(reason, problemId, last) };
            }
            else if (budget)
            {
                finished = finished with { State = ProblemState.Escalated, Note = Reported($"{BudgetUsedUp}: {reason}", problemId, last) };
            }
            else
            {
                finished = finished with { State = ProblemState.Failed, Note = reason };
            }
            problems.Save(finished);
        });
        foreach (var (mission, id) in revoked)
        {
            await TellRevokedAsync(mission, id);
        }
        foreach (var ended in stopped)
        {
            await BestEffortAsync(MissionAuditEvents.MissionEnded, ended.Id, Text($"stopped: {reason}"));
        }
        await BestEffortAsync(budget ? MissionAuditEvents.ProblemEscalated : MissionAuditEvents.ProblemFailed, problemId, budget ? $"{BudgetUsedUp}: {reason}" : reason);
        // The problem moved on even when no mission was running: that is a stop that worked
        return new ConductResult(true, null, [], last, null);
    }
}
