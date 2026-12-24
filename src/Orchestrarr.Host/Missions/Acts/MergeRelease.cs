using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions.Acts;

/// <summary>
/// The release of a repository whose merge is its release (<c>promote.mergeIsRelease</c>, ADR 0119): a repository that a GitOps controller deploys from. The Git world left the pull request open, at the head that staging proved
/// and that the controller accepted; here the gateway merges it, as the deployment it is, once the conductor authorised the deployment of that commit with the power read now. It merges only a change that stays within the files
/// where the product read the version of an image, and only when the grant of every application of the problem reaches the release world. Where the release stands is then read from the forge (the files as they are at the commit
/// of the merge) and from Portarr (what each application runs), never from the worker's word.
/// </summary>
internal sealed class MergeRelease(ActSupport support, ReleaseForge forge, IForgeActs acts, IProductionView production, IGrantSource grants, InfrastructureCatalog infrastructure)
{
    public async Task<IResult> ActAsync(string id, ActTarget target, int number, CancellationToken ct)
    {
        var repository = target.Repository;
        if (support.RepairIsOutstanding(target.ProblemId))
        {
            return ActSupport.Declined("the repair of this problem is not in a pull request");
        }
        if (support.Conductor.AcceptedCommit(id) is not { } commit)
        {
            return ActSupport.Declined("no commit was accepted for this release");
        }
        if (await forge.Pulls.ReadAsync(repository, number, ct) is not { } read)
        {
            return ActSupport.Declined("the pull request cannot be read now", retry: true);
        }
        if (!string.Equals(read.HeadSha, commit, StringComparison.Ordinal))
        {
            return ActSupport.Declined("the pull request is not at the commit that the controller accepted");
        }
        // A release that is already merged at this commit is reported, not made twice (the answer of an earlier ask may have been lost, or a person merged it)
        if (read.Merged)
        {
            _ = await support.RecordAsync(id, GatedAct.Deploy, $"{repository}#{number} found already merged as {read.MergeCommit}, at the accepted commit (by this gateway earlier, or not)", ct);
            return Results.Ok(new MissionActResponse(true, null, [], Retry: false, read.MergeCommit ?? commit));
        }
        if (OutOfScope(target, read) is var (why, retry))
        {
            support.Say(id, $"the release is not made: {why}");
            support.Changed(id);
            return ActSupport.Declined(why, retry);
        }
        var authorisation = await support.Conductor.AuthoriseActAsync(id, GatedAct.Deploy, commit, ct, repository, read.BaseSha);
        if (!authorisation.Allowed)
        {
            support.Say(id, $"the release is not allowed now: {ActSupport.Describe(authorisation)}");
            support.Changed(id);
            return ActSupport.Refused(authorisation, ActSupport.WaitingForPipeline(authorisation, read.Checks));
        }
        var merged = await acts.MergePullRequestAsync(repository, number, commit, ct);
        support.Say(id, merged.Merged ? $"merged pull request #{number} ({ActSupport.Short(merged.Commit)}): in this repository the merge is the release" : $"the forge refused the merge of the release: {merged.Error}");
        await support.RecordOrSayAsync(id, GatedAct.Deploy, merged.Merged ? $"{repository}#{number}: {commit} merged as {merged.Commit}, which is its release" : $"{repository}#{number}: the merge of {commit}, which is its release, refused by the forge: {merged.Error}", "the audit trail could not be written after the release", ct);
        support.Changed(id);
        return Results.Ok(new MissionActResponse(merged.Merged, merged.Merged ? null : merged.Error, [], Retry: !merged.Merged && (merged.ChecksPending || merged.Transient) && !merged.ReviewRequired, merged.Commit));
    }

    public async Task<MissionReleaseResponse> StateAsync(ActTarget target, int number, CancellationToken ct)
    {
        var repository = target.Repository;
        if (await forge.Pulls.ReadAsync(repository, number, ct) is not { } read)
        {
            return new MissionReleaseResponse(MissionReleaseState.Waiting, $"The pull request #{number} of {repository} cannot be read now.", null);
        }
        if (!read.Merged || read.MergeCommit is not { Length: > 0 } merge)
        {
            return ReleaseObserver.ObserveMerge(repository, number, merged: false, read.Closed, null, []);
        }
        var written = await WrittenAsync(repository, merge, read.ChangedPaths, ct);
        var running = new List<KeyValuePair<string, ProductionView?>>();
        foreach (var application in target.Entry.Applications())
        {
            running.Add(new(application, await production.ReadAsync(application, ct)));
        }
        return ReleaseObserver.ObserveMerge(repository, number, merged: true, closed: false, written, running);
    }

    // Why the gateway does not merge this pull request as a release, and whether asking again may change it; null when it may. The merge deploys whatever the pull request holds: only a change of the files where the product
    // read the version of an image is one that staging proved by starting that image, and the power of each application is read now, not only that of the first of a lot
    private (string Why, bool Retry)? OutOfScope(ActTarget target, PullRequestFacts read)
    {
        if (ImageFilesOf(target.Repository) is not { } files)
        {
            return ("the code of the repository has not been read yet, so the files where its images are written are not known", true);
        }
        var others = read.ChangedPaths.Where(path => !files.Contains(path)).ToList();
        if (!read.PathsComplete || others.Count > 0)
        {
            return ($"the pull request changes more than the files where the version of an image is written ({(others.Count > 0 ? string.Join(", ", others.Take(5)) : "its list of files is not whole")}): its merge would deploy more than a version, and a person merges it", false);
        }
        var lacking = target.Entry.Applications().Where(application => grants.MaxWorldFor(application) is not { } granted || granted < World.Release).ToList();
        return lacking.Count > 0 ? ($"the grant of {string.Join(", ", lacking)} does not reach the release world", false) : null;
    }

    // The files of the repository where the product read the version of an image (ADR 0028), or null when its code has not been read
    private HashSet<string>? ImageFilesOf(string repository)
    {
        var report = infrastructure.Peek();
        return report.ReadAt is null || report.Error is not null
            ? null
            : [.. report.Index.Locations.Where(location => string.Equals(location.Repository, repository, StringComparison.Ordinal)).Select(location => location.Path)];
    }

    // The images that the files of the change write at the commit of the merge, read on the forge with the readers of the scope; null when a file cannot be read
    private async Task<IReadOnlyList<ImageReference>?> WrittenAsync(string repository, string commit, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var kinds = infrastructure.Scope.Repositories.Where(scope => string.Equals(scope.Repository, repository, StringComparison.Ordinal)).Select(scope => scope.Kind).Distinct(StringComparer.Ordinal).ToList();
        var written = new List<ImageReference>();
        foreach (var path in paths)
        {
            if (await forge.Branches.FileAtAsync(repository, commit, path, ct) is not { } file)
            {
                return null;
            }
            if (file is { Exists: true, Text: { } text })
            {
                written.AddRange(kinds.SelectMany(kind => VersionParsers.Find(kind, repository, path, text)).Select(location => location.Image));
            }
        }
        return written;
    }
}
