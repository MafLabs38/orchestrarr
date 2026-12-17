using Orchestrarr.Core.Metrics;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.MissionRunner;

/// <summary>
/// The work of the release world when the release is made by the forge (ADR 0098): the runner asks the act gateway to release the commit that the controller accepted, and then waits, asking the control plane where the release stands,
/// until it is verified in production or cannot come to pass. **The runner holds no credential and reads nothing itself**: the control plane merges the release pull request with its own credential, and says what the forge and Portarr
/// show. A release that does not verify is a failed push: nothing is rolled back here, and the loop goes on with the same problem (ADR 0040).
/// </summary>
public sealed class ForgeReleaseWorld(IMissionControlPlane controlPlane, MissionRunnerOptions options) : IWorldWork
{
    public string World => "Release";

    public async Task<MissionHandOver> RunAsync(ClaimedMission mission, Func<string, Task> report, CancellationToken cancellationToken)
    {
        if (!options.Repositories.Any(pattern => Orchestrarr.Core.Tasks.RepositoryPattern.Matches(pattern, mission.Repository)))
        {
            return Refused(mission, $"This runner does not accept {mission.Repository} (MissionRunner:Repositories).");
        }
        var released = await AskForTheReleaseAsync(mission, report, cancellationToken);
        if (!released.Allowed || released.Commit is not { Length: > 0 } merge)
        {
            var why = released.Failures.Count > 0 ? string.Join(", ", released.Failures) : released.Refusal ?? "refused";
            return new MissionHandOver($"The release of {mission.Repository} was not made: {why}.", $"The act gateway did not release it: {why}.", ["release:refused"], [why], Complex: false, ComplexReason: null, Commit: null);
        }

        await report($"Released: the pull request into the release branch is merged as {Short(merge)}. Waiting for the new version to run in production");
        var state = await WaitForProductionAsync(mission, report, cancellationToken);
        await report(state.State == MissionReleaseState.Waiting ? $"Time is up: {state.Detail}" : state.Detail);

        // The same two steps as any release (what a grant of the release world reads): the release was merged, and it was verified. The digest is of what was said, as for any step
        var verified = state.State == MissionReleaseState.Verified;
        List<string> evidence = [MissionEvidence.StepExit(MissionEvidence.DeployStep, 0, timedOut: false, Digest($"merged as {merge}")), MissionEvidence.StepExit(MissionEvidence.VerifyStep, verified ? 0 : 1, timedOut: false, Digest(state.Detail))];
        if (verified && state.Version is null)
        {
            // No release was due (the change is made of pipeline files only): what is verified is that production is up, and the words say so
            return new MissionHandOver($"The change of {mission.Repository} ({Short(mission.Commit)}) is merged into the release branch as {Short(merge)}; it ships nothing and production is healthy: {state.Detail}",
                $"Merged {mission.Commit}, the commit that the controller accepted for {mission.Repository}, into the release branch as {merge}. No release was due. The control plane read production on Portarr: {state.Detail} Nothing was rolled back.",
                evidence, [], Complex: false, ComplexReason: null, Commit: mission.Commit);
        }
        if (verified)
        {
            return new MissionHandOver($"The change of {mission.Repository} is released ({Short(mission.Commit)} merged into the release branch as {Short(merge)}) and verified in production: {state.Detail}",
                $"Released {mission.Commit}, the commit that the controller accepted for {mission.Repository}, by the pull request that the control plane merged into the release branch as {merge}. The control plane then read the release that the pipeline published and what Portarr shows in production: {state.Detail} Nothing was rolled back.",
                evidence, [], Complex: false, ComplexReason: null, Commit: mission.Commit);
        }
        var claim = state.State == MissionReleaseState.Failed
            ? $"The release of {mission.Repository} merged as {Short(merge)} did not come to pass: {state.Detail}"
            : $"The release of {mission.Repository} merged as {Short(merge)} was not verified in production within {options.ReleaseWaitMinutes} minutes: {state.Detail}";
        return new MissionHandOver(claim, $"{claim} Nothing was rolled back: a release that does not verify is a failed push, and the loop goes on with the same problem (ADR 0040).", evidence, [claim], Complex: false, ComplexReason: null, Commit: mission.Commit);
    }

    // The release is asked for until the control plane says it is merged, refuses it, or the pipeline of the release pull request is the only thing in the way for too long
    private async Task<MissionActResponse> AskForTheReleaseAsync(ClaimedMission mission, Func<string, Task> report, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(options.PipelineWaitMinutes);
        while (true)
        {
            var released = await controlPlane.ReleaseAsync(mission.MissionId, cancellationToken);
            if (released.Allowed || !released.Retry || DateTimeOffset.UtcNow >= deadline)
            {
                return released;
            }
            await report("Waiting for what stands in the way of the release (its pipeline)");
            await Task.Delay(TimeSpan.FromSeconds(options.PipelineAskSeconds), cancellationToken);
        }
    }

    // The pipeline of the release branch makes the release, and then a cluster rolls it out: the wait is its own, longer than the one before the merge
    private async Task<MissionReleaseResponse> WaitForProductionAsync(ClaimedMission mission, Func<string, Task> report, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(options.ReleaseWaitMinutes);
        string? lastSaid = null;
        await using var waiting = await StepReport.BeginAsync(StepNames.ReleaseWait);
        while (true)
        {
            var state = await controlPlane.ReleaseStateAsync(mission.MissionId, cancellationToken);
            if (state.State != MissionReleaseState.Waiting || DateTimeOffset.UtcNow >= deadline)
            {
                if (state.State == MissionReleaseState.Verified)
                {
                    waiting.Done();
                }
                return state;
            }
            // A line only when it changes: the screen shows what is happening, not a clock
            if (!string.Equals(lastSaid, state.Detail, StringComparison.Ordinal))
            {
                await report(state.Detail);
                lastSaid = state.Detail;
            }
            await Task.Delay(TimeSpan.FromSeconds(options.PipelineAskSeconds), cancellationToken);
        }
    }

    private static MissionHandOver Refused(ClaimedMission mission, string reason) =>
        new($"Nothing was released for {mission.Repository}: {reason}", reason, [], [reason], Complex: true, reason, Commit: null);

    private static string Digest(string text) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    private static string Short(string? sha) => sha is { Length: > 8 } ? sha[..8] : sha ?? "unknown";
}
