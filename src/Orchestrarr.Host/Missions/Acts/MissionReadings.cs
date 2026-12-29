using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions.Acts;

/// <summary>
/// What a runner asks the control plane to read for it: the policy's word on a branch before it is proved, and where the pipeline of its pull request stands. One reading starts an act of the gateway: a pipeline read as red on
/// the commit of the merge has its failed jobs run again once (ADR 0116), with the conditions and the audit trail of that act (<see cref="PipelineReruns"/>).
/// </summary>
internal sealed class MissionReadings(ActSupport support, IPullRequestFacts pulls, IBranchSource branches, IDefaultBranchSource defaults, PipelineReruns reruns)
{
    // What the policy says of a branch that the agent pushed, asked before the runner proves it (ADR 0081): the runner gives the answer back to the agent, which mends its branch like a developer whose pull request was refused.
    // Nothing is kept and nothing is decided here: the hand-over reads the branch again, and it is the control plane's own reading that counts
    public async Task<IResult> BranchCheckAsync(string id, string runner, BranchCheckRequest request, Func<PlanEntry, IReadOnlyList<string>?> registriesOf, CancellationToken ct)
    {
        if (support.Open(id, runner) is not { } target || target.Mission is not { World: World.Staging } mission || !AgentBranch.Belongs(request.Branch, mission.ProblemId))
        {
            return Results.NotFound();
        }
        // A branch that is not at that commit, or that cannot be read, is not judged here: the hand-over says what it says of it
        if (await RepairBase.ReadBranchAsync(branches, defaults, target.Repository, request.Branch, request.Commit, ct) is not (true, { } change))
        {
            return Results.Ok(new BranchCheckResponse(null));
        }
        var (before, after) = await RepairBase.WorkflowsAsync(branches, target.Repository, change, request.Commit, ct);
        return Results.Ok(new BranchCheckResponse(MissionRunnerEndpoints.PolicyRefusalOf(target.Entry, mission.Frame.ForbiddenPaths, change, before, after, registriesOf(target.Entry))));
    }

    public async Task<IResult> PipelineAsync(string id, string runner, CancellationToken ct)
    {
        if (support.Followed(id, runner) is not { } target || support.Effective(target) is not var (number, _))
        {
            return Results.NotFound();
        }
        if (await pulls.ReadAsync(target.Repository, number, ct) is not { } read)
        {
            return Results.Ok(new MissionPipelineResponse(MissionPipelineState.Unknown, null));
        }
        // The pipeline of the integration branch, red on the merge: run again once before it is called a failure (ADR 0116)
        if (read is { Merged: true, MergeChecks: ChecksState.Failing, MergeCommit: { Length: > 0 } mergeCommit } && await reruns.RunsAgainAfterMergeAsync(target.Mission, target.Repository, mergeCommit, ct))
        {
            return Results.Ok(new MissionPipelineResponse(MissionPipelineState.Of(ChecksState.Pending), mergeCommit, RunsAgain: true));
        }
        return Results.Ok(read.Merged ? new MissionPipelineResponse(MissionPipelineState.Of(read.MergeChecks), read.MergeCommit) : new MissionPipelineResponse(MissionPipelineState.Of(read.Checks), read.HeadSha));
    }
}
