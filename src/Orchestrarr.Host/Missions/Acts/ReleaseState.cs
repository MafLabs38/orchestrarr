using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions.Acts;

/// <summary>What the release is read from on the forge: its pull requests and their checks, the releases published, the default branch and the branches.</summary>
internal sealed record ReleaseForge(IPullRequestFacts Pulls, IReleaseSource Releases, IDefaultBranchSource Defaults, IBranchSource Branches);

/// <summary>
/// Where the release stands, read by the control plane itself from the forge and from Portarr, never from the worker's word: the pull request, the pipeline of the release branch on the merge, the release it published and what
/// runs in production (ADR 0098).
/// </summary>
internal sealed class ReleaseState(ActSupport support, ReleaseForge forge, IApplicationCatalog applications, IProductionView production, PipelineReruns reruns, MergeRelease byMerge)
{
    public async Task<IResult> ReadAsync(string id, string runner, CancellationToken ct)
    {
        if (support.Followed(id, runner) is not { } target)
        {
            return Results.NotFound();
        }
        var repository = target.Repository;
        var description = applications.Find($"repository:{repository}");
        // A repository whose merge is its release (ADR 0119): the pull request of the problem is the release, and production is read for the applications of the problem
        if (description?.MergeIsTheRelease == true)
        {
            return Results.Ok(support.Effective(target) is var (number, _)
                ? await byMerge.StateAsync(target, number, ct)
                : new MissionReleaseResponse(MissionReleaseState.Waiting, "the release cannot be followed now: the pull request of the problem is not known", null));
        }
        if (description?.ReleaseBranch is not { } releaseBranch || support.Conductor.AcceptedCommit(id) is not { } commit || await forge.Defaults.ReadAsync(repository, ct) is not { } integration)
        {
            return Results.Ok(new MissionReleaseResponse(MissionReleaseState.Waiting, "the release cannot be followed now: its release branch, the accepted commit or the default branch is not known", null));
        }
        return Results.Ok(await ByBranchAsync(target, releaseBranch, integration.Branch, commit, description, ct));
    }

    // Where a release through a release branch stands (ADR 0098): its pull request, the pipeline of the merge, what was published and what runs
    private async Task<MissionReleaseResponse> ByBranchAsync(ActTarget target, string releaseBranch, string integrationBranch, string commit, ApplicationDescription description, CancellationToken ct)
    {
        var repository = target.Repository;
        var pullRequest = await forge.Releases.LatestPullRequestAsync(repository, releaseBranch, integrationBranch, commit, ct);
        // Only the release of the commit that was accepted is this mission's: another pull request of the same pair of branches is somebody else's
        if (pullRequest is not null && !string.Equals(pullRequest.HeadSha, commit, StringComparison.Ordinal))
        {
            pullRequest = null;
        }
        var merged = pullRequest is { State: ReleasePullRequest.Merged };
        var pipeline = merged ? (await forge.Pulls.ReadAsync(repository, pullRequest!.Number, ct))?.MergeChecks ?? ChecksState.Unknown : ChecksState.Unknown;
        // A pipeline that is red on the merge is run again once before it is called a failure (ADR 0116): while its failed jobs run again, it is a pipeline that is not over
        if (pipeline == ChecksState.Failing && pullRequest is { MergeCommit: { Length: > 0 } mergeCommit } && await reruns.RunsAgainAfterMergeAsync(target.Mission, repository, mergeCommit, ct))
        {
            pipeline = ChecksState.Pending;
        }
        if (description.DeployStatus is { } deployStatus)
        {
            return await ByDeployStatusAsync(target, pullRequest, pipeline, deployStatus, ct);
        }
        var published = merged ? await forge.Releases.LatestReleaseAsync(repository, ct) : null;
        // A change of the pipeline or of the development dependencies only ships nothing: a release tool publishes no release for it, and what is left to see is that production is up
        var nothingPublished = merged && (published is null || published.PublishedAt < pullRequest!.MergedAt);
        var nothingShipped = nothingPublished ? await WhyNothingShipsAsync(repository, support.Effective(target), target.Entry.Brief, ct) : null;
        // The application named like the repository, or the ones that the description says it releases (ADR 0125)
        var running = new List<KeyValuePair<string, ProductionView?>>();
        if (published is not null || nothingShipped is not null)
        {
            foreach (var application in description.ReleasedApplications ?? [repository])
            {
                running.Add(new(application, await production.ReadAsync(application, ct)));
            }
        }
        return ReleaseObserver.ObserveAll(repository, pullRequest, pipeline, published, running, nothingShipped);
    }

    // A release branch that a deployer applies and says so with a commit status (ADR 0122): no release is published; the status of the commit of the merge and the applications of the problem are what is read
    private async Task<MissionReleaseResponse> ByDeployStatusAsync(ActTarget target, ReleasePullRequest? pullRequest, ChecksState pipeline, string context, CancellationToken ct)
    {
        var deployed = pullRequest is { State: ReleasePullRequest.Merged, MergeCommit: { Length: > 0 } applied } ? await forge.Releases.CommitStatusAsync(target.Repository, applied, context, ct) : null;
        var views = new List<KeyValuePair<string, ProductionView?>>();
        if (deployed?.State == CommitStatus.Success)
        {
            foreach (var application in target.Entry.Applications())
            {
                var view = await production.ReadAsync(application, ct);
                // A problem filed under the name of its repository, which Portarr does not show, is about no application that runs
                if (view is not null || !ProductionHealth.IsTheRepositoryItself(target.Repository, application))
                {
                    views.Add(new(application, view));
                }
            }
        }
        return ReleaseObserver.ObserveDeployed(target.Repository, pullRequest, pipeline, context, deployed, views);
    }

    // The files of the change that the problem carried, as the forge says them: the pull request that counts after a repair, else the one the problem started from
    private async Task<string?> WhyNothingShipsAsync(string repository, (int Number, string Head)? change, ProblemBrief? brief, CancellationToken ct) =>
        change is { } effective && await forge.Pulls.ReadAsync(repository, effective.Number, ct) is { } facts ? await ShippedChanges.WhyNothingAsync(forge.Branches, repository, facts, brief, ct) : null;
}
