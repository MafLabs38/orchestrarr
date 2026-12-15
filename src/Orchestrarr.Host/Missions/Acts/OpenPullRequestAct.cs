using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions.Acts;

/// <summary>The pull request that carries the repair of a staging runner: the gateway opens it from the branch that the agent pushed, at the commit that the control plane read and audited, and never opens or merges anything with the credential of the agent.</summary>
internal sealed class OpenPullRequestAct(ActSupport support, RepairPublisher? publisher = null)
{
    public async Task<IResult> RunAsync(string id, string runner, CancellationToken ct)
    {
        if (support.Open(id, runner) is not { } target || support.Repairs is not { } repairs)
        {
            return Results.NotFound();
        }
        var problemId = target.ProblemId;
        var entry = target.Entry;
        if (repairs.FixOf(problemId) is { } already)
        {
            return Results.Ok(new MissionPullRequestResponse(true, already.Number, already.Head, null, already.OriginalHead));
        }
        if (repairs.PendingOf(problemId) is not { } repair)
        {
            // A repair that the staging dossier says was made and that is not kept any more (a restart) is lost, and is not replaced by the pull request that did not pass; else nothing was repaired
            return Results.Ok(new MissionPullRequestResponse(false, 0, null, support.RepairWasMade(problemId) ? "the repair was made but is no longer held (the control plane restarted): the problem goes back to staging" : null));
        }
        if (publisher is null)
        {
            return Results.NotFound();
        }
        var (baseBranch, why) = await publisher.BaseOfAsync(entry, repair, ct);
        if (baseBranch is null)
        {
            return Results.Ok(new MissionPullRequestResponse(false, 0, null, why));
        }
        var authorisation = await support.Conductor.AuthoriseActAsync(id, GatedAct.OpenPullRequest, null, ct, target.Repository);
        if (!authorisation.Allowed)
        {
            support.Say(id, $"the pull request is not allowed now: {ActSupport.Describe(authorisation)}");
            return Results.Ok(new MissionPullRequestResponse(false, 0, null, authorisation.Refusal));
        }
        var opened = await publisher.OpenAsync(problemId, entry, repair, baseBranch, ct);
        support.Say(id, opened.Opened ? $"opened pull request #{opened.Number} for the repair ({ActSupport.Short(opened.HeadSha)})" : $"the forge refused the pull request: {opened.Error}");
        var forWhat = entry.PullRequest is { } replacedNumber ? $"the repair of #{replacedNumber}" : "the change that solves the problem";
        await support.RecordOrSayAsync(id, GatedAct.OpenPullRequest, opened.Opened ? $"{target.Repository}#{opened.Number} opened for {forWhat}, head {opened.HeadSha}" : $"{target.Repository}: refused by the forge for {forWhat}: {opened.Error}",
            "the audit trail could not be written after the pull request", ct);
        support.Changed(id);
        return Results.Ok(new MissionPullRequestResponse(opened.Opened, opened.Number, opened.HeadSha, opened.Opened ? null : opened.Error, repair.OriginalHead));
    }
}
