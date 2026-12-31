using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions.Acts;

/// <summary>
/// The release of a repository whose merge into the default branch does not deploy and whose description names a release branch (ADR 0098): the gateway opens the pull request from the default branch into the release branch,
/// **at the commit that the controller accepted**, and merges it with a merge commit once the conductor authorised the deployment of that commit with the power read now. The pipeline of the release branch then makes the
/// release, and the runner waits for it, asking where it stands (<see cref="ReleaseState"/>). The same act is asked again after a lost answer: a release that is already merged is reported, not made twice.
/// A repository whose merge is its release has no release branch: its release is the merge of the pull request of the problem (<see cref="MergeRelease"/>, ADR 0119).
/// </summary>
internal sealed class ReleaseAct(ActSupport support, IPullRequestFacts pulls, IApplicationCatalog applications, IReleaseSource releases, IDefaultBranchSource defaults, IForgeActs forge, MergeRelease byMerge)
{
    public async Task<IResult> RunAsync(string id, string runner, CancellationToken ct)
    {
        if (support.Open(id, runner) is not { } target || support.Effective(target) is not var (number, _))
        {
            return Results.NotFound();
        }
        var repository = target.Repository;
        if (applications.RefusalOf(repository) is { } refused)
        {
            return ActSupport.Declined($"the description of this repository is refused, so nothing is done for it until it is corrected: {refused}");
        }
        var description = applications.Find($"repository:{repository}");
        if (description?.MergeIsTheRelease == true)
        {
            return await byMerge.ActAsync(id, target, number, ct);
        }
        if (description?.ReleaseBranch is not { } releaseBranch)
        {
            return ActSupport.Declined("the description of this repository names no release branch (promote.release) and does not say that its merge is its release (promote.mergeIsRelease)");
        }
        if (support.RepairIsOutstanding(target.ProblemId))
        {
            return ActSupport.Declined("the repair of this problem is not in a pull request");
        }
        if (support.Conductor.AcceptedCommit(id) is not { } commit)
        {
            return ActSupport.Declined("no commit was accepted for this release");
        }
        // A forge that does not answer now is a wait, not the end of the release
        if (await pulls.ReadAsync(repository, number, ct) is not { } read)
        {
            return ActSupport.Declined("the pull request cannot be read now", retry: true);
        }
        var authorisation = await support.Conductor.AuthoriseActAsync(id, GatedAct.Deploy, commit, ct, repository, read.BaseSha);
        if (!authorisation.Allowed)
        {
            support.Say(id, $"the release is not allowed now: {ActSupport.Describe(authorisation)}");
            support.Changed(id);
            return ActSupport.Refused(authorisation, ActSupport.WaitingForPipeline(authorisation, read.MergeChecks));
        }
        if (await defaults.ReadAsync(repository, ct) is not { } integration)
        {
            return ActSupport.Declined("the default branch cannot be read now", retry: true);
        }
        var existing = await releases.LatestPullRequestAsync(repository, releaseBranch, integration.Branch, commit, ct);
        // A release that was merged at this commit is reported, not made twice (the answer of an earlier ask may have been lost)
        if (existing is { State: ReleasePullRequest.Merged } done && string.Equals(done.HeadSha, commit, StringComparison.Ordinal) && done.MergeCommit is { } already)
        {
            _ = await support.RecordAsync(id, GatedAct.Deploy, $"{repository}: the release of {commit} was found already merged into {releaseBranch} as {already}", ct);
            return Results.Ok(new MissionActResponse(true, null, [], Retry: false, already));
        }
        var (releaseNumber, refusal) = await PullRequestAsync(id, repository, releaseBranch, integration.Branch, commit, existing, ct);
        return refusal ?? await MergeAsync(id, repository, releaseBranch, releaseNumber, commit, ct);
    }

    // The pull request that carries the default branch into the release branch: the one that is open at this commit, or a new one
    private async Task<(int Number, IResult? Refusal)> PullRequestAsync(string id, string repository, string releaseBranch, string integrationBranch, string commit, ReleasePullRequest? existing, CancellationToken ct)
    {
        if (existing is { State: ReleasePullRequest.Open } open && string.Equals(open.HeadSha, commit, StringComparison.Ordinal))
        {
            return (open.Number, null);
        }
        var opened = await forge.OpenReleasePullRequestAsync(repository, releaseBranch, integrationBranch, commit, $"chore(release): release {integrationBranch} into {releaseBranch}",
            $"Opened by Orchestrarr for a problem of {repository} that its mission solved: the change is merged into {integrationBranch} at {commit}, proved in staging, and the controller accepted that commit. This pull request carries {integrationBranch} whole into {releaseBranch}, and is merged with a merge commit; the pipeline of {releaseBranch} then makes the release.", ct);
        support.Say(id, opened.Opened ? $"opened pull request #{opened.Number} to release {ActSupport.Short(commit)} into {releaseBranch}" : $"the release pull request was not opened: {opened.Error}");
        return opened.Opened ? (opened.Number, null) : (0, Results.Ok(new MissionActResponse(false, opened.Error, [], Retry: false, null)));
    }

    private async Task<IResult> MergeAsync(string id, string repository, string releaseBranch, int releaseNumber, string commit, CancellationToken ct)
    {
        var merged = await forge.MergeReleasePullRequestAsync(repository, releaseNumber, commit, ct);
        support.Say(id, merged.Merged ? $"merged the release pull request #{releaseNumber} into {releaseBranch} ({ActSupport.Short(merged.Commit)})" : $"the forge refused the merge of the release: {merged.Error}");
        await support.RecordOrSayAsync(id, GatedAct.Deploy, merged.Merged ? $"{repository}#{releaseNumber}: {commit} released into {releaseBranch} as {merged.Commit}" : $"{repository}#{releaseNumber}: the release of {commit} refused by the forge: {merged.Error}", "the audit trail could not be written after the release", ct);
        if (merged.Merged)
        {
            await support.AllowForPipelineAsync(id, ct);
        }
        support.Changed(id);
        // A required check of the release pull request that has not reported yet is a wait, not a refusal: the runner asks again
        return Results.Ok(new MissionActResponse(merged.Merged, merged.Merged ? null : merged.Error, [], Retry: !merged.Merged && (merged.ChecksPending || merged.Transient) && !merged.ReviewRequired, merged.Commit));
    }
}
