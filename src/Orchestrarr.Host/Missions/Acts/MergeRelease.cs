using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions.Acts;

/// <summary>
/// The release of a repository whose merge is its release (<c>promote.mergeIsRelease</c>, ADR 0119): a repository that a GitOps controller deploys from. The Git world left the pull request open, at the head that staging proved
/// and that the controller accepted; here the gateway merges it, as the deployment it is, once the conductor authorised the deployment of that commit with the power read now. It merges only a change that it reads, line by line,
/// as the change of the version of images that the applications of the problem run in production, each of which the runner of staging started by itself, and only when the grant of every application of the problem reaches
/// the release world. Where the release stands is then read from the forge (the versions that the change wrote) and from Portarr (what each application runs), never from the worker's word.
/// </summary>
internal sealed class MergeRelease(ActSupport support, ReleaseForge forge, IForgeActs acts, IProductionView production, IGrantSource grants, MergeReleaseReading reading, MissionsOptions settings)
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
        if (await OutOfScopeAsync(target, read, commit, ct) is var (why, retry))
        {
            support.Say(id, $"the release is not made: {why}");
            if (!retry)
            {
                _ = await support.RecordAsync(id, GatedAct.Deploy, $"{repository}#{number}: the merge of {commit}, which is its release, was not made: {why}", ct);
            }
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
        if (merged.Merged)
        {
            await support.AllowForPipelineAsync(id, settings, ct);
        }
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
        if (!read.Merged)
        {
            return ReleaseObserver.ObserveMerge(repository, number, merged: false, read.Closed, null, []);
        }
        var written = await reading.ChangeAsync(repository, read, ct) is { Refusal: null } change ? change.Changes : null;
        // The applications of a pull request of a bot are those that run the images it changed: not known while its lines or the fleet cannot be read
        if (await reading.ApplicationsAsync(target.Entry, written ?? [], ct) is not { Ids: var applications })
        {
            return new MissionReleaseResponse(MissionReleaseState.Waiting, $"The pull request #{number} of {repository} is merged; who runs what it changed cannot be read now.", null);
        }
        if (applications.Count == 0)
        {
            // With its lines read, no application of the fleet runs what it changes (the gateway refuses such a merge, so it was made another way): there is nothing to read in production, said as it is
            return new MissionReleaseResponse(MissionReleaseState.Waiting, written is null
                ? $"The pull request #{number} of {repository} is merged; what it changed cannot be read now."
                : $"The pull request #{number} of {repository} is merged; no application of the fleet runs the images it changes, so nothing can be read in production.", null);
        }
        var running = new List<KeyValuePair<string, ProductionView?>>();
        foreach (var application in applications)
        {
            running.Add(new(application, await production.ReadAsync(application, ct)));
        }
        return ReleaseObserver.ObserveMerge(repository, number, merged: true, closed: false, written, running);
    }

    // Why the gateway does not merge this pull request as a release, and whether asking again may change it; null when it may. The merge deploys whatever the pull request holds, so the gateway reads it by itself:
    // lines that change the version of an image and nothing else, in files where the product read images, of images that the applications of the problem run, each started by the runner of staging for this commit,
    // with the power of each application read now
    private async Task<(string Why, bool Retry)?> OutOfScopeAsync(ActTarget target, PullRequestFacts read, string commit, CancellationToken ct)
    {
        const string person = "its merge would deploy more than what was proved, and a person merges it";
        if (reading.ImageFilesOf(target.Repository) is not { } files)
        {
            return ("the code of the repository has not been read yet, so the files where its images are written are not known", true);
        }
        if (await reading.ChangeAsync(target.Repository, read, ct) is not { } change)
        {
            return ("the lines of the change cannot be read on the forge now", true);
        }
        if (change.Refusal is { } refusal)
        {
            return ($"the pull request is not a change of versions of images only ({refusal}): {person}", false);
        }
        if (change.Changes.FirstOrDefault(line => !files.Contains(line.Path)) is { } elsewhere)
        {
            return ($"{elsewhere.Path} is not a file where the product read the version of an image: {person}", false);
        }
        if (await reading.ApplicationsAsync(target.Entry, change.Changes, ct) is not { } released)
        {
            return ("the source of the fleet cannot be read now, so the applications that run these images are not known", true);
        }
        var applications = released.Ids;
        if (applications.Count == 0)
        {
            return ($"no application of the fleet runs {string.Join(", ", change.Changes.Select(line => line.From.Written).Distinct(StringComparer.Ordinal))}: {person}", false);
        }
        if (released.WhyAPersonMerges is { } left)
        {
            return (left, false);
        }
        var running = new HashSet<string>(StringComparer.Ordinal);
        foreach (var application in applications)
        {
            if (await production.ReadAsync(application, ct) is not { } view)
            {
                return ($"what {application} runs in production cannot be read now, so the images of the problem are not known", true);
            }
            running.UnionWith(view.Images.Select(ImageReference.Parse).OfType<ImageReference>().Select(image => image.Name));
        }
        if (change.Changes.FirstOrDefault(line => !running.Contains(line.To.Name)) is { } foreign)
        {
            return ($"{foreign.To.Name} is not an image that {string.Join(", ", applications)} runs in production: {person}", false);
        }
        var started = support.ImagesStartedInStaging(target.ProblemId, commit);
        if (change.Changes.FirstOrDefault(line => !started.Contains(line.To.Written, StringComparer.Ordinal)) is { } unproved)
        {
            return ($"the runner of staging did not see {unproved.To.Written} start for this commit: a person merges it", false);
        }
        var lacking = applications.Where(application => grants.MaxWorldFor(application) is not { } granted || granted < World.Release).ToList();
        return lacking.Count > 0 ? ($"the grant of {string.Join(", ", lacking)} does not reach the release world", false) : null;
    }
}
