using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions.Acts;

/// <summary>
/// Where the release stands, read by the control plane itself from the forge and from Portarr, never from the worker's word: the pull request, the pipeline of the release branch on the merge, the release it published and what
/// runs in production (ADR 0098).
/// </summary>
internal sealed class ReleaseState(ActSupport support, IPullRequestFacts pulls, IApplicationCatalog applications, IReleaseSource releases, IDefaultBranchSource defaults, IProductionView production, TimeProvider time)
{
    public async Task<IResult> ReadAsync(string id, string runner, CancellationToken ct)
    {
        if (support.Followed(id, runner) is not { } target)
        {
            return Results.NotFound();
        }
        var repository = target.Repository;
        if (applications.Find($"repository:{repository}")?.ReleaseBranch is not { } releaseBranch || support.Conductor.AcceptedCommit(id) is not { } commit || await defaults.ReadAsync(repository, ct) is not { } integration)
        {
            return Results.Ok(new MissionReleaseResponse(MissionReleaseState.Waiting, "the release cannot be followed now: its release branch, the accepted commit or the default branch is not known", null));
        }
        var pullRequest = await releases.LatestPullRequestAsync(repository, releaseBranch, integration.Branch, ct);
        // Only the release of the commit that was accepted is this mission's: another pull request of the same pair of branches is somebody else's
        if (pullRequest is not null && !string.Equals(pullRequest.HeadSha, commit, StringComparison.Ordinal))
        {
            pullRequest = null;
        }
        var merged = pullRequest is { State: ReleasePullRequest.Merged };
        var pipeline = merged ? (await pulls.ReadAsync(repository, pullRequest!.Number, ct))?.MergeChecks ?? ChecksState.Unknown : ChecksState.Unknown;
        var published = merged ? await releases.LatestReleaseAsync(repository, ct) : null;
        // A change made only of pipeline files ships nothing: a repository that releases by its commit types publishes no release for it, and what is left to see is that production is up
        var nothingPublished = merged && (published is null || published.PublishedAt < pullRequest!.MergedAt);
        var shipsNothing = nothingPublished && await ShipsNothingAsync(repository, support.Effective(target), ct);
        var running = published is not null || shipsNothing ? await production.ReadAsync(repository, ct) : null;
        var observed = ReleaseObserver.Observe(repository, pullRequest, pipeline, published, running, shipsNothing);
        return Results.Ok(observed with { ReadAt = time.GetUtcNow() });
    }

    // The files of the change that the problem carried, as the forge says them: the pull request that counts after a repair, else the one the problem started from
    private async Task<bool> ShipsNothingAsync(string repository, (int Number, string Head)? change, CancellationToken ct) =>
        change is { } effective && await pulls.ReadAsync(repository, effective.Number, ct) is { } facts && PipelineChanges.ShipsNothing(facts.ChangedPaths, facts.PathsComplete);
}
