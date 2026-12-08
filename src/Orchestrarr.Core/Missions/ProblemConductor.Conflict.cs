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
    /// What a return to the staging world has in common, whatever sends the problem back (a conflict, a fix forward): the mission ends, its credentials are revoked and told, the audit trail says why, and what the host kept of the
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
