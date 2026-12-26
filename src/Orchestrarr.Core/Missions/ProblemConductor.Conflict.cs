namespace Orchestrarr.Core.Missions;

/// <summary>
/// A pull request that conflicts with its base at the merge (ADR 0083). A conflict is a matter of the Git world: the base moved, and the world that integrates is the one that sees it. It does not resolve it, since it holds
/// no tool to change code; the problem goes back to the staging world, where the free agent resolves it in a clone and the runner proves the resolved tree again, because the merged tree must be the proved tree (FR-WLD-14). The
/// way back is not an attempt of the worker (the base moved, nobody failed): it is bounded by the loop (mandates, time), like any other return to staging.
/// </summary>
public sealed partial class ProblemConductor
{
    /// <summary>
    /// Takes a mission of the Git world that handed over a conflict (the gateway read it on the forge and told the runner, which hands it over as a marker: a claim, and a wrong one costs a round in staging that the bound of the loop limits) back to the staging world with the same problem, the same approval and the same budgets.
    /// **The code does it, not the controller**, and it can only move the work to a world with less power. An application with no staging world, or whose powers no longer reach Git, ends there with the reason.
    /// </summary>
    public async Task<ConductResult> BackToStagingOnConflictAsync(string missionId, string reason, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return await OnMissionAsync(missionId, async mission =>
        {
            if (mission.State != MissionState.HandingOver || mission.World != World.Git)
            {
                return ConductResult.Fail("only a mission of the Git world that handed over can go back to staging on a conflict");
            }
            if (problems.Get(mission.ProblemId) is not { } run)
            {
                return ConductResult.Fail("the problem of this mission is unknown");
            }
            if (!run.UsesStaging)
            {
                return Moved(await EndAsync(run, mission, MissionEvent.EndedByController, "the pull request conflicts with its base and the application has no staging world to resolve it in"), "the pull request conflicts: the work stops", []);
            }
            // The power is read again here, as at every crossing
            if (HighestNow(run.Entry, run.Approval) is not { } highest || highest < World.Git)
            {
                return await EndAsync(run, mission, MissionEvent.EndedByController, "the powers of the problem no longer reach the Git world, or the grant was withdrawn");
            }
            var (ended, refusal) = await EndToReturnToStagingAsync(mission, run, "the pull request conflicts with its base: the problem goes back to staging to resolve it", MissionAuditEvents.RunnerRefused, Text($"{reason}: back to staging to resolve it"));
            if (ended is null)
            {
                return ConductResult.Fail(refusal ?? "refused");
            }
            var opened = await OpenAsync(run with { CurrentWorld = World.Staging }, World.Staging, MandateSource.Controller);
            return opened.Ok ? Moved(opened, "the pull request conflicts with its base: the problem goes back to staging to resolve it", []) : new ConductResult(false, opened.Refusal, opened.Failures, ended, null);
        }, cancellationToken);
    }

    /// <summary>
    /// Takes a mission of the Git world that handed over a pull request whose pipeline ended red **before the merge** back to the staging world, with the same problem, the same approval and the same budgets (ADR 0124). The Git
    /// world holds no tool to change code: sent back where it is, it can only ask for the same merge again, and its attempts are used up in a moment with nothing mended. **The code does it, not the controller**, on the
    /// facts that the conductor reads itself (the pipeline of the exact head is red, its result is known, nothing is merged), and it can only move the work to a world with less power. <paramref name="said"/> is what the
    /// control plane read of the pipeline (the jobs that failed, the first lines of their logs, scrubbed and fenced by the one that read them): it goes to the trail, from which the next try of the free agent is told what to mend. Bounded by the loop, like any return to staging.
    /// </summary>
    public async Task<ConductResult> BackToStagingOnRedPipelineAsync(string missionId, string? said, CancellationToken cancellationToken)
    {
        return await OnMissionAsync(missionId, async mission =>
        {
            if (mission.State != MissionState.HandingOver || mission.World != World.Git)
            {
                return ConductResult.Fail("only a mission of the Git world that handed over can go back to staging on a red pipeline");
            }
            return problems.Get(mission.ProblemId) is { } run
                ? await MendInStagingAsync(mission, run, said, cancellationToken)
                : ConductResult.Fail("the problem of this mission is unknown");
        }, cancellationToken);
    }

    private async Task<ConductResult> MendInStagingAsync(Mission mission, ProblemRun run, string? said, CancellationToken cancellationToken)
    {
        if (await RedBeforeMergeAsync(mission, run, cancellationToken) is not { } failures)
        {
            return ConductResult.Fail("the pipeline of the pull request is not red before the merge, as the conductor reads it: nothing goes back to staging on it");
        }
        // An application with no staging world has no agent to mend the change: a person decides, with the reason (the pull request stays open, nothing is lost)
        if (!run.UsesStaging)
        {
            return Moved(await EscalateAsync(run, mission, "the pipeline of the pull request is red before the merge and the application has no staging world to mend it in: a person decides"), "the pipeline is red: a person decides", failures);
        }
        // The power is read again here, as at every crossing
        if (HighestNow(run.Entry, run.Approval) is not { } highest || highest < World.Git)
        {
            return await EndAsync(run, mission, MissionEvent.EndedByController, "the powers of the problem no longer reach the Git world, or the grant was withdrawn");
        }
        const string Why = "the pipeline of the pull request is red before the merge: the problem goes back to staging to mend it";
        // The quote comes last: what a detail of the trail cannot keep is cut from it, never from the sentence
        var told = string.IsNullOrWhiteSpace(said) ? string.Empty : $". The pipeline, {said}";
        var (ended, refusal) = await EndToReturnToStagingAsync(mission, run, Why, MissionAuditEvents.MissionEnded, Text($"the pipeline of the pull request is red before the merge: back to staging to mend it{told}"));
        if (ended is null)
        {
            return ConductResult.Fail(refusal ?? "refused");
        }
        var opened = await OpenAsync(run with { CurrentWorld = World.Staging }, World.Staging, MandateSource.Controller);
        return opened.Ok ? Moved(opened, Why, failures) : new ConductResult(false, opened.Refusal, opened.Failures, ended, null);
    }

    // The facts of a red pipeline before the merge, read by the conductor itself from the control plane's own source: the pipeline of the exact head is red, its result is known, and nothing is merged. Null otherwise
    private async Task<List<PreconditionFailure>?> RedBeforeMergeAsync(Mission mission, ProblemRun run, CancellationToken cancellationToken)
    {
        var dossier = dossiers.Get(mission.Id);
        var (failures, observed) = await CheckObservedAsync(run, new FactsCheck(mission.World, mission.Frame, mission.Id, dossier, HasPreviousDossier: dossier is not null, Commit: dossier?.Commit, Issuing: false,
            new FactsScope(CompareAccepted: false, AcceptedCommit: null)), cancellationToken);
        var red = failures.Contains(PreconditionFailure.CiNotGreenOnExactCommit) && !failures.Contains(PreconditionFailure.CiResultNotKnown);
        return red && observed.Merged != true ? failures : null;
    }

    /// <summary>
    /// What a return to the staging world has in common, whatever sends the problem back (a conflict, a red pipeline before the merge, a fix forward): the mission ends, its credentials are revoked and told, the audit trail says why, and what the host kept of the
    /// earlier change is dropped, since the next mandate starts from the pull request or the branch as they are now.
    /// </summary>
    private async Task<(Mission? Ended, string? Refusal)> EndToReturnToStagingAsync(Mission mission, ProblemRun run, string reason, string auditEvent, string auditText)
    {
        var transition = MissionMachine.Apply(mission, MissionEvent.EndedByController, options.Loop, reason: reason);
        if (transition.Mission is not { } ended)
        {
            return (null, transition.Refusal);
        }
        string? revoked = null;
        unit.Atomically(() =>
        {
            missions.Save(ended);
            revoked = RevokeStore(mission);
        });
        await TellRevokedAsync(mission, revoked);
        await BestEffortAsync(auditEvent, mission.Id, auditText);
        restarts?.Restarted(run.ProblemId);
        return (ended, null);
    }
}
