using Orchestrarr.Core.Metrics;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.MissionRunner;

/// <summary>
/// The work of the Git world for a pull request: it asks the act gateway to merge it, and waits while only its pipeline is standing in the way; once it is merged, it waits for the pipeline of the integration branch on the commit that the merge
/// made, and hands over what happened. **The runner never merges and never reads the forge**: the control plane checks the facts, merges with its own credential and says what the pipeline shows (ADR 0043).
/// </summary>
public sealed class GitWorld(IMissionControlPlane controlPlane, MissionRunnerOptions options) : IWorldWork
{
    public string World => "Git";

    public async Task<MissionHandOver> RunAsync(ClaimedMission mission, Func<string, Task> report, CancellationToken cancellationToken)
    {
        // A change that was repaired in staging is carried by a pull request that the gateway opens first; one that was not has its own
        int? repairNumber = null;
        var opened = await controlPlane.OpenPullRequestAsync(mission.MissionId, cancellationToken);
        if (opened.Refusal is { } notOpened)
        {
            return new MissionHandOver($"The pull request that carries the repair of {mission.Repository} was not opened: {notOpened}.", $"The act gateway did not open the pull request: {notOpened}.", ["open-pull-request:refused"], [notOpened], Complex: false, ComplexReason: null, Commit: null);
        }
        if (opened.Opened)
        {
            await report(mission.PullRequest is { } replaced ? $"Opened pull request #{opened.Number} for the repair of #{replaced}" : $"Opened pull request #{opened.Number} for the change that solves the problem");
            repairNumber = opened.Number;
        }
        var (merge, neverStarted) = await MergeWhenThePipelineAllowsAsync(mission, report, cancellationToken);
        if (merge.Conflict)
        {
            // The control plane read the conflict on the forge: a conflict is for staging to resolve, and the marker only asks for that (ADR 0083)
            await report("The pull request conflicts with its base branch: it goes back to staging");
            return new MissionHandOver($"The pull request of {mission.Repository} conflicts with its base branch and was not merged.", "The act gateway read a conflict with the base branch on the forge: nothing was merged.", [MissionEvidence.RefusedConflict, "merge:refused"], [merge.Refusal ?? "conflict"], Complex: false, ComplexReason: null, Commit: null);
        }
        if (neverStarted)
        {
            var said = $"No pipeline started on the pull request of {mission.Repository} in {options.PipelineStartMinutes} minutes: the forge shows no check on its head.";
            await report("No pipeline started on the pull request: waiting longer changes nothing");
            return new MissionHandOver($"{said} Nothing was merged.", $"{said} The repository runs no pipeline for this change (a workflow that only starts for some paths, for example), or nothing took its jobs. The act gateway merged nothing.",
                [MissionEvidence.PipelineNeverStarted, "merge:refused"], [said], Complex: false, ComplexReason: null, Commit: null);
        }
        // In a repository whose merge is its release (ADR 0119), nothing is merged here: the pull request is ready, and the release world asks for its merge. What goes on is the head, with its pipeline green
        if (merge is { Held: true, Commit: { Length: > 0 } ready })
        {
            await report($"The pull request is ready at {Short(ready)}, its pipeline green; in this repository the merge is the release, which the release world makes");
            return new MissionHandOver($"{Subject(mission, repairNumber)} is open at {Short(ready)} and its pipeline is green. In this repository the merge is the release: nothing was merged in the Git world.",
                $"The control plane read the pull request on the forge: its head is {ready} and its pipeline is green. The description of the repository says that its merge is its release, so the act gateway merged nothing; the release world asks for the merge of this commit.",
                [$"{MissionEvidence.Pipeline}{MissionPipelineState.Passing}"], [], Complex: false, ComplexReason: null, Commit: ready);
        }
        if (!merge.Allowed || merge.Commit is not { Length: > 0 } commit)
        {
            var why = merge.Failures.Count > 0 ? string.Join(", ", merge.Failures) : merge.Refusal ?? "refused";
            return new MissionHandOver($"The pull request of {mission.Repository} was not merged: {why}.", $"The act gateway did not allow the merge: {why}.", ["merge:refused"], [why], Complex: false, ComplexReason: null, Commit: null);
        }

        await report($"Merged. Waiting for the pipeline of the integration branch on {Short(commit)}");
        // The pipeline of the integration branch has its own time: the wait before the merge does not eat it
        var deadline = DateTimeOffset.UtcNow.AddMinutes(options.PipelineWaitMinutes);
        string state;
        var startedOver = false;
        await using (var waiting = await StepReport.BeginAsync(StepNames.PipelineWait))
        {
            while (true)
            {
                var pipeline = await controlPlane.PipelineAsync(mission.MissionId, cancellationToken);
                state = pipeline.State;
                // Failed jobs that run again are a pipeline that starts over: it gets its time once more
                if (pipeline.RunsAgain && !startedOver)
                {
                    startedOver = true;
                    deadline = DateTimeOffset.UtcNow.AddMinutes(options.PipelineWaitMinutes);
                }
                if (state is MissionPipelineState.Passing or MissionPipelineState.Failing || DateTimeOffset.UtcNow >= deadline)
                {
                    break;
                }
                await Task.Delay(TimeSpan.FromSeconds(options.PipelineAskSeconds), cancellationToken);
            }
            if (state == MissionPipelineState.Passing)
            {
                waiting.Done();
            }
        }
        await report($"The pipeline of the integration branch is {state}");
        var claim = state == MissionPipelineState.Passing
            ? $"{Subject(mission, repairNumber)} is merged into the integration branch as {Short(commit)}, and the pipeline of that commit is green."
            : $"{Subject(mission, repairNumber)} is merged into the integration branch as {Short(commit)}, but the pipeline of that commit is {state}.";
        return new MissionHandOver(claim, $"The pull request is merged as {commit} (by the act gateway of the control plane, or already merged on the forge); pipeline of the integration branch: {state}.", [$"{MissionEvidence.MergeCommit}{commit}", $"{MissionEvidence.Pipeline}{state}"],
            state == MissionPipelineState.Passing ? [] : [$"The pipeline of the integration branch on {commit} is {state}"], Complex: false, ComplexReason: null, Commit: commit);
    }

    // The merge, asked again while only a pipeline that is not over stands in the way. A pipeline that has not started is not a pipeline that runs: it is given its own, short time to show a first check (ADR 0123)
    private async Task<(MissionActResponse Merge, bool NeverStarted)> MergeWhenThePipelineAllowsAsync(ClaimedMission mission, Func<string, Task> report, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(options.PipelineWaitMinutes);
        DateTimeOffset? nothingSince = null;
        await using var waiting = await StepReport.BeginAsync(StepNames.PipelineWait);
        while (true)
        {
            var merge = await controlPlane.MergeAsync(mission.MissionId, cancellationToken);
            if (merge.Allowed)
            {
                waiting.Done();
            }
            if (merge.Allowed || !merge.Retry || DateTimeOffset.UtcNow >= deadline)
            {
                return (merge, false);
            }
            nothingSince = merge.NoPipeline ? nothingSince ?? DateTimeOffset.UtcNow : null;
            if (nothingSince is { } since && DateTimeOffset.UtcNow - since >= TimeSpan.FromMinutes(options.PipelineStartMinutes))
            {
                return (merge, true);
            }
            await report("Waiting for the pipeline of the pull request before the merge");
            await Task.Delay(TimeSpan.FromSeconds(options.PipelineAskSeconds), cancellationToken);
        }
    }

    // The pull request of the mission: the one that the problem started from, or the one that carries its repair and replaces it
    private static string Subject(ClaimedMission mission, int? repairNumber) =>
        (repairNumber, mission.PullRequest) switch
        {
            ({ } number, { } replaced) => $"Pull request #{number} of {mission.Repository}, which carries the repair of #{replaced} and replaces it,",
            ({ } number, null) => $"Pull request #{number} of {mission.Repository}, which carries the change that solves the problem,",
            _ => $"Pull request of {mission.Repository}",
        };

    private static string Short(string sha) => sha.Length > 8 ? sha[..8] : sha;
}
