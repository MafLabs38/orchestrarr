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

        await report($"Released: the pull request that makes the release is merged as {Short(merge)}. Waiting for the new version to run in production");
        var state = await WaitForProductionAsync(mission, report, cancellationToken);
        state = await ConfirmSmokeAsync(mission, state, report, cancellationToken);
        await report(state.State == MissionReleaseState.Waiting ? $"Time is up: {state.Detail}" : state.Detail);

        // The same two steps as any release (what a grant of the release world reads): the release was merged, and it was verified. The digest is of what was said, as for any step
        var verified = state.State == MissionReleaseState.Verified;
        List<string> evidence = [MissionEvidence.StepExit(MissionEvidence.DeployStep, 0, timedOut: false, Digest($"merged as {merge}"))];
        if (state.State == MissionReleaseState.Failed)
        {
            // The release did not come to pass (its pipeline failed or published nothing): said before the verification, so that what goes back to staging is told that, not an application that does not answer (ADR 0116)
            evidence.Add(MissionEvidence.StepExit(MissionEvidence.ReleasePipelineStep, 1, timedOut: false, Digest(state.Detail)));
        }
        evidence.Add(MissionEvidence.StepExit(MissionEvidence.VerifyStep, verified ? 0 : 1, timedOut: false, Digest(state.Detail)));
        // The problem is read again at its source once production runs the change: it says whether the element that was corrected is gone (ADR 0101). The controller judges what it says; nothing is decided here.
        MissionSourceResponse? source = verified ? await WaitForSourceAsync(mission, report, cancellationToken) : null;
        if (source is not null)
        {
            evidence.Add($"source:{source.State}");
        }
        var sourceSaid = SourceSentence(source);
        string[] open = source is { State: MissionSourceState.Reported } ? [source.Detail] : [];
        if (verified && state.Version is null)
        {
            // No release was due (the change is made of pipeline files only): what is verified is that production is up, and the words say so
            return new MissionHandOver($"The change of {mission.Repository} ({Short(mission.Commit)}) is merged for its release as {Short(merge)}; it ships nothing and production is healthy: {state.Detail}{sourceSaid}",
                $"Merged {mission.Commit}, the commit that the controller accepted for {mission.Repository}, for its release as {merge}. No release was due. The control plane read production on Portarr: {state.Detail} Nothing was rolled back.{sourceSaid}",
                evidence, open, Complex: false, ComplexReason: null, Commit: mission.Commit);
        }
        if (verified)
        {
            return new MissionHandOver($"The change of {mission.Repository} is released ({Short(mission.Commit)} merged for its release as {Short(merge)}) and verified in production: {state.Detail}{sourceSaid}",
                $"Released {mission.Commit}, the commit that the controller accepted for {mission.Repository}, by the pull request that the control plane merged for its release as {merge}. The control plane then read what the forge shows of the release and what Portarr shows in production: {state.Detail} Nothing was rolled back.{sourceSaid}",
                evidence, open, Complex: false, ComplexReason: null, Commit: mission.Commit);
        }
        var claim = state.State == MissionReleaseState.Failed
            ? $"The release of {mission.Repository} merged as {Short(merge)} did not come to pass: {state.Detail}"
            : $"The release of {mission.Repository} merged as {Short(merge)} was not verified in production within {options.ReleaseWaitMinutes} minutes: {state.Detail}";
        return new MissionHandOver(claim, $"{claim} Nothing was rolled back: a release that does not verify is a failed push, and the loop goes on with the same problem (ADR 0040).", evidence, [claim], Complex: false, ComplexReason: null, Commit: mission.Commit);
    }

    private const int UnknownReadingsBeforeGivingUp = 3;

    // What the dossier says of the re-reading of the source: nothing when it is cleared (the evidence says it), what was read when the problem is still reported or cannot be read
    private string SourceSentence(MissionSourceResponse? source) => source?.State switch
    {
        MissionSourceState.Reported when source.Settled => $" {source.Detail} It counts fewer findings than before the change, and staging said what it left open.",
        MissionSourceState.Reported => $" {source.Detail} It was read again for {options.SourceWaitMinutes} minutes.",
        MissionSourceState.Unknown => $" {source.Detail}",
        _ => string.Empty,
    };

    // The smoke test (ADR 0101): "healthy" said before the new version was seen is not a verdict on it. When Portarr runs an HTTP check on the address of the application, it must have run again since the control plane saw the new version running
    private async Task<MissionReleaseResponse> ConfirmSmokeAsync(ClaimedMission mission, MissionReleaseResponse state, Func<string, Task> report, CancellationToken cancellationToken)
    {
        if (state.State != MissionReleaseState.Verified || state.CheckedAt is null)
        {
            return state;
        }
        // Portarr's clock against Portarr's clock: the check seen when the version first showed is not a verdict on it, the next one is (a check later than the one the control plane read began after it read it)
        var firstCheck = state.CheckedAt.Value;
        var deadline = DateTimeOffset.UtcNow.AddMinutes(options.SmokeWaitMinutes);
        await using var smoke = await StepReport.BeginAsync(StepNames.SmokeWait);
        var said = false;
        while (state.State == MissionReleaseState.Verified && state.CheckedAt is { } checkedAt && checkedAt <= firstCheck)
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                return state with { State = MissionReleaseState.Waiting, Detail = $"{state.Detail} Portarr's HTTP check on the address of the application has not run again on the new version within {options.SmokeWaitMinutes} minutes." };
            }
            if (!said)
            {
                await report("Production runs the new version: waiting for Portarr's HTTP check on its address to run again on it");
                said = true;
            }
            await Task.Delay(TimeSpan.FromSeconds(options.PipelineAskSeconds), cancellationToken);
            state = await controlPlane.ReleaseStateAsync(mission.MissionId, cancellationToken);
        }
        if (state.State == MissionReleaseState.Verified)
        {
            smoke.Done();
        }
        return state;
    }

    // The source of the problem, read again until it no longer reports it or the time is up; a source that cannot be read says nothing, and that is said as such
    private async Task<MissionSourceResponse> WaitForSourceAsync(ClaimedMission mission, Func<string, Task> report, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(options.SourceWaitMinutes);
        await using var waiting = await StepReport.BeginAsync(StepNames.SourceWait);
        var said = false;
        var unknown = 0;
        var asked = false;
        while (true)
        {
            var source = await controlPlane.SourceAsync(mission.MissionId, cancellationToken);
            // What is still reported may be the pull requests of a bot that the lot carried and that their bot left open: the gateway is asked once to close them, and the source is read again (ADR 0123)
            if (!asked && source is { State: MissionSourceState.Reported, Settled: false })
            {
                asked = true;
                await controlPlane.CloseCarriedAsync(mission.MissionId, cancellationToken);
            }
            // A source that cannot be read whole says nothing: that may pass (pull requests still being read, one failed read) or last (no source), so it is asked a few times, then the controller is told so
            unknown = source.State == MissionSourceState.Unknown ? unknown + 1 : 0;
            // Settled: what is still reported is what staging left open, and waiting would not change the answer (ADR 0115)
            if (source.State == MissionSourceState.Cleared || source.Settled || unknown >= UnknownReadingsBeforeGivingUp)
            {
                waiting.Done();
                await report(source.Detail);
                return source;
            }
            if (DateTimeOffset.UtcNow >= deadline)
            {
                await report($"Time is up: {source.Detail}");
                return source;
            }
            if (!said)
            {
                await report("Production runs the change: waiting for the source of the problem to stop reporting it");
                said = true;
            }
            await Task.Delay(TimeSpan.FromSeconds(options.PipelineAskSeconds), cancellationToken);
        }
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
        var startedOver = false;
        await using var waiting = await StepReport.BeginAsync(StepNames.ReleaseWait);
        while (true)
        {
            var state = await controlPlane.ReleaseStateAsync(mission.MissionId, cancellationToken);
            // Failed jobs that run again are a pipeline that starts over: it gets its time once more
            if (state.RunsAgain && !startedOver)
            {
                startedOver = true;
                deadline = DateTimeOffset.UtcNow.AddMinutes(options.ReleaseWaitMinutes);
            }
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
