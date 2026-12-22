namespace Orchestrarr.Core.Missions;

/// <summary>
/// A fault of the infrastructure is not a result of the work (ADR 0110). A runner that could not work for a cause outside the change (the forge made no credential now, the repository could not be fetched, the image of the
/// agent could not be made) says so with a marker, and the mission is taken up again later: **the code does it, not the controller**, no attempt of the worker is used, and the mandate gets the time of one attempt again.
/// It is bounded, and each wait is longer than the last; at the bound a person is told that the infrastructure is what failed, never that the work was sent back.
/// </summary>
public sealed partial class ProblemConductor
{
    public async Task<ConductResult> RetryAfterInfrastructureAsync(string missionId, string what, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(what);
        return await OnMissionAsync(missionId, async mission =>
        {
            if (mission.State != MissionState.HandingOver)
            {
                return ConductResult.Fail("only a mission that handed over is taken up again after a fault of the infrastructure");
            }
            if (problems.Get(mission.ProblemId) is not { } run)
            {
                return ConductResult.Fail("the problem of this mission is unknown");
            }
            if (MissionMachine.Apply(mission, MissionEvent.RetriedAfterInfrastructure, options.Loop).Mission is not { } retried)
            {
                var why = Text($"infrastructure: {what} (still failing after {mission.InfrastructureRetries} more tries)");
                return Moved(await EscalateAsync(run, mission, why), $"{why}: a person decides", []);
            }
            var wait = LoopPolicy.InfrastructureDelay(retried.InfrastructureRetries);
            var later = retried with { NotBefore = time.GetUtcNow() + wait };
            missions.Save(later);
            await BestEffortAsync(MissionAuditEvents.MissionInfrastructureRetry, mission.Id, Text($"{what}: try {retried.InfrastructureRetries} of {options.Loop.MaxInfrastructureRetriesPerMission}, not before {later.NotBefore:u}"));
            await RenewTheTimeAsync(later, run, wait);
            return ConductResult.Success(later);
        }, cancellationToken);
    }
}
