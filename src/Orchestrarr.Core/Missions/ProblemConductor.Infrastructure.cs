namespace Orchestrarr.Core.Missions;

/// <summary>
/// A fault of the infrastructure is not a result of the work (ADR 0110). A runner that could not work for a cause outside the change (the forge made no credential now, the repository could not be fetched, the image of the
/// agent could not be made) says so with a marker, and the mission is taken up again later: **the code does it, not the controller**, no attempt of the worker is used, and the mandate gets the time of one attempt again.
/// It is bounded, and each wait is longer than the last; at the bound a person is told that the infrastructure is what failed, never that the work was sent back.
/// </summary>
public sealed partial class ProblemConductor
{
    // said: what the runner said failed (its dossier, which the next pass replaces), kept in the trail, cut short
    public async Task<ConductResult> RetryAfterInfrastructureAsync(string missionId, string what, CancellationToken cancellationToken, string? said = null)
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
                return await ToAPersonAsync(run, mission, Text($"infrastructure: {what} (still failing after {mission.InfrastructureRetries} more tries)"));
            }
            var wait = LoopPolicy.InfrastructureDelay(retried.InfrastructureRetries);
            var later = retried with { NotBefore = time.GetUtcNow() + wait };
            await RenewTheTimeAsync(later, run, wait);
            // A mandate that ends before the mission may be taken up again (the approval is near its end, or the trail could not take the longer power) would only expire: a person is told now, with the real reason
            if (later.MandateId is not { } id || mandates.Get(id) is not { } mandate || mandates.IsRevoked(id) || mandate.ExpiresAt <= later.NotBefore)
            {
                return await ToAPersonAsync(run, mission, Text($"infrastructure: {what} (its mandate ends before it can be tried again)"));
            }
            missions.Save(later);
            var heard = said is { Length: > 0 } ? $"; the runner said: {Cut(Traces.FileTraceLog.Scrub(said))}" : string.Empty;
            await BestEffortAsync(MissionAuditEvents.MissionInfrastructureRetry, mission.Id, Text($"{what}: try {retried.InfrastructureRetries} of {options.Loop.MaxInfrastructureRetriesPerMission}, not before {later.NotBefore:u}{heard}"));
            return ConductResult.Success(later);
        }, cancellationToken);
    }

    // Scrubbed whole, then cut: a secret cut in two would no longer be recognised
    private static string Cut(string text) => text[..Math.Min(text.Length, 300)];

    private async Task<ConductResult> ToAPersonAsync(ProblemRun run, Mission mission, string why) => Moved(await EscalateAsync(run, mission, why), $"{why}: a person decides", []);
}
