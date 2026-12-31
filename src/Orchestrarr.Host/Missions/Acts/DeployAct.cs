using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions.Acts;

/// <summary>The permission to deploy what the controller accepted (ADR 0043): the conductor authorises it on that exact commit with the power read now, and the runner, which deploys, is told the commit.</summary>
internal sealed class DeployAct(ActSupport support, IPullRequestFacts pulls, Orchestrarr.Core.Applications.IApplicationCatalog applications)
{
    public async Task<IResult> RunAsync(string id, string runner, CancellationToken ct)
    {
        if (support.Open(id, runner) is not { } target || support.Effective(target) is not var (number, _))
        {
            return Results.NotFound();
        }
        if (support.RepairIsOutstanding(target.ProblemId))
        {
            return ActSupport.Declined("the repair of this problem is not in a pull request");
        }
        var repository = target.Repository;
        if (applications.RefusalOf(repository) is { } refused)
        {
            return ActSupport.Declined($"the description of this repository is refused, so nothing is done for it until it is corrected: {refused}");
        }
        // Where the merge is the release (ADR 0119), nothing is deployed by a runner: the permission is not given, so a release cannot be said made with its pull request never merged
        if (applications.Find($"repository:{repository}")?.MergeIsTheRelease == true)
        {
            return ActSupport.Declined("in this repository the merge is the release: the release world merges, no runner deploys");
        }
        if (support.Conductor.AcceptedCommit(id) is not { } commit || await pulls.ReadAsync(repository, number, ct) is not { } read)
        {
            return ActSupport.Declined("no commit was accepted for this release, or the pull request cannot be read now");
        }
        var authorisation = await support.Conductor.AuthoriseActAsync(id, GatedAct.Deploy, commit, ct, repository, read.BaseSha);
        support.Say(id, authorisation.Allowed ? $"the deployment of {ActSupport.Short(commit)} is allowed" : $"the deployment is not allowed: {ActSupport.Describe(authorisation)}");
        support.Changed(id);
        return Results.Ok(new MissionActResponse(authorisation.Allowed, authorisation.Refusal, [.. authorisation.Failures.Select(failure => failure.ToString())], Retry: false, authorisation.Allowed ? commit : null));
    }
}
