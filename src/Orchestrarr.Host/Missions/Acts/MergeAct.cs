using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions.Acts;

/// <summary>
/// The merge of the pull request that a mission proved (ADR 0043): the control plane reads the facts itself, has the conductor authorise the merge on this exact head with the power read now, and merges with its own credential.
/// </summary>
internal sealed class MergeAct(ActSupport support, IPullRequestFacts pulls, IForgeActs forge, MissionsOptions settings, TimeProvider time, Orchestrarr.Core.Applications.IApplicationCatalog applications)
{
    public async Task<IResult> RunAsync(string id, string runner, CancellationToken ct)
    {
        if (support.Open(id, runner) is not { } target || support.Effective(target) is not var (number, head))
        {
            return Results.NotFound();
        }
        // A repair that was made and is not in a pull request (it has not been opened, or what held it was lost) is not merged around: the pull request that the problem started from is the one that did not pass
        if (support.RepairIsOutstanding(target.ProblemId))
        {
            return ActSupport.Declined("the repair of this problem is not in a pull request: it is opened first, and a repair that was lost goes back to staging");
        }
        var repository = target.Repository;
        if (applications.RefusalOf(repository) is { } refused)
        {
            return ActSupport.Declined($"the description of this repository is refused, so nothing is done for it until it is corrected: {refused}");
        }
        if (await pulls.ReadAsync(repository, number, ct) is not { } read)
        {
            return ActSupport.Declined("the pull request cannot be read now", retry: true);
        }
        // In a repository whose merge is its release, the Git world merges nothing (ADR 0119): the pull request is held, ready, for the release world
        if (applications.Find($"repository:{repository}")?.MergeIsTheRelease == true)
        {
            return Held(id, head, read);
        }
        // A pull request that is found merged is reported, not merged twice, and what the control plane found is written down: it may have been this gateway's merge, whose answer did not reach the runner, or someone else's
        if (read.Merged)
        {
            return await FoundMergedAsync(id, repository, number, head, read, ct);
        }
        // A pull request that conflicts with its base is a matter of the Git world, which does not resolve it: it goes back to staging (ADR 0083). Read on the forge by the control plane, which tells the runner
        if (read.Merge == MergeState.Conflicting)
        {
            support.Say(id, "the pull request conflicts with its base branch: it goes back to staging to be resolved");
            support.Changed(id);
            return Results.Ok(new MissionActResponse(false, "the pull request conflicts with its base branch", [], Retry: false, null, Conflict: true));
        }
        var authorisation = await support.Conductor.AuthoriseActAsync(id, GatedAct.MergePullRequest, head, ct, repository, read.BaseSha);
        if (!authorisation.Allowed)
        {
            support.Say(id, $"the merge is not allowed now: {ActSupport.Describe(authorisation)}");
            support.Changed(id);
            return ActSupport.Refused(authorisation, ActSupport.WaitingForPipeline(authorisation, read.Checks), read.NoChecks);
        }
        var merged = await forge.MergePullRequestAsync(repository, number, head, ct);
        support.Say(id, merged.Merged ? $"merged pull request #{number} into the integration branch ({ActSupport.Short(merged.Commit)})" : $"the forge refused the merge: {merged.Error}");
        // The act is written down as the authorisation was: the trail says that the control plane merged, on what, and what came of it
        await support.RecordOrSayAsync(id, GatedAct.MergePullRequest, merged.Merged ? $"{repository}#{number} merged as {merged.Commit}" : $"{repository}#{number} refused by the forge: {merged.Error}", "the audit trail could not be written after the merge", ct);
        if (merged.Merged)
        {
            await support.AllowForPipelineAsync(id, ct);
            await CloseReplacedAsync(id, target, ct);
            await AskTheBotsOfTheLotAsync(id, target, ct);
        }
        return await AnswerAsync(id, repository, number, merged, ct);
    }

    // What the Git world is told where the merge is the release: the pull request is ready (at the head that was proved, its pipeline green), or why it is not. Nothing is merged or authorised here: the release world
    // asks for the merge
    private IResult Held(string id, string head, PullRequestFacts read)
    {
        if (!string.Equals(read.HeadSha, head, StringComparison.Ordinal))
        {
            return ActSupport.Declined("the pull request is not at the head that was proved");
        }
        if (read.Merged)
        {
            return Results.Ok(new MissionActResponse(false, null, [], Retry: false, head, Held: true));
        }
        if (read.Closed)
        {
            return ActSupport.Declined("the pull request was closed without being merged");
        }
        // A base that moved is not a reason to go back: the change is one of versions of images, which the release world checks line by line, and its merge adds those lines to what the base already runs (ADR 0119)
        if (read.Merge is MergeState.Conflicting)
        {
            support.Say(id, "the pull request conflicts with its base: it goes back to staging");
            support.Changed(id);
            return Results.Ok(new MissionActResponse(false, "the pull request conflicts with its base", [], Retry: false, null, Conflict: true));
        }
        return read.Checks switch
        {
            ChecksState.Passing => Results.Ok(new MissionActResponse(false, null, [], Retry: false, head, Held: true)),
            ChecksState.Failing => ActSupport.Declined("the pipeline of the pull request failed"),
            _ => ActSupport.Declined("the pipeline of the pull request is not over", retry: true, noChecks: read.NoChecks),
        };
    }

    private async Task<IResult> FoundMergedAsync(string id, string repository, int number, string head, PullRequestFacts read, CancellationToken ct)
    {
        if (!string.Equals(read.HeadSha, head, StringComparison.Ordinal))
        {
            return ActSupport.Declined("the pull request was merged at another head than the one that was approved");
        }
        _ = await support.RecordAsync(id, GatedAct.MergePullRequest, $"{repository}#{number} found already merged as {read.MergeCommit}, at the approved head (by this gateway earlier, or not)", ct);
        return Results.Ok(new MissionActResponse(true, null, [], Retry: false, read.MergeCommit));
    }

    // A pull request that carried a repair replaced the one the problem started from: that one is closed, saying where it went
    private async Task CloseReplacedAsync(string id, ActTarget target, CancellationToken ct)
    {
        if (support.Repairs?.FixOf(target.ProblemId) is not { } fix || target.Entry.PullRequest is not { } original)
        {
            return;
        }
        var repository = target.Repository;
        var closed = await forge.ClosePullRequestAsync(repository, original, $"Replaced by #{fix.Number}, which carries the same change with the repair that it needed, and is merged.", ct);
        support.Say(id, closed ? $"closed pull request #{original}, replaced by #{fix.Number}" : $"pull request #{original} could not be closed");
        await support.RecordOrSayAsync(id, GatedAct.MergePullRequest, closed ? $"{repository}#{original} closed, replaced by #{fix.Number}" : $"{repository}#{original} could not be closed (replaced by #{fix.Number})", "the audit trail could not be written after the close", ct);
    }

    // The pull requests of the bot that a merged lot carried hold a change that is now in the base branch. The gateway does not close them (ADR 0109: a bot may ignore a version whose pull request was closed by hand); it asks
    // the bot to rebase each with the bot's own command (Missions:BotRebaseCommands), and the bot, finding the version already there, closes its pull request itself. Left alone, a bot that runs once a week keeps them open, in
    // conflict, and they come back to the table as decisions to take (seen on the first whole lot, 2026-12-22). One that its bot moved since the lot took it is another change and is left as it is
    private async Task AskTheBotsOfTheLotAsync(string id, ActTarget target, CancellationToken ct)
    {
        foreach (var member in target.Entry.Members?.Where(member => member.PullRequest is not null) ?? [])
        {
            var number = member.PullRequest!.Value;
            if (CommandFor(member, await pulls.ReadAsync(target.Repository, number, ct), settings.BotRebaseCommands) is not { } command)
            {
                continue;
            }
            var asked = await forge.RequestBotRebaseAsync(target.Repository, number, command, ct);
            support.Say(id, asked ? $"asked the bot to rebase pull request #{number}, whose change is merged with the lot: it closes it itself" : $"the forge did not take the request to rebase pull request #{number}");
            // A comment on the forge is an act: it is written down like the merge
            await support.RecordOrSayAsync(id, GatedAct.MergePullRequest, asked ? $"{target.Repository}#{number}: the bot was asked to rebase it, its change being merged with the lot" : $"{target.Repository}#{number}: the forge did not take the request to rebase it", "the audit trail could not be written after the request to the bot", ct);
        }
    }

    /// <summary>
    /// The pull requests of a bot that a merged lot carried and that are still open are closed by the gateway (ADR 0123). The bot was asked to rebase them when the lot was merged and closes them itself when it answers;
    /// one that does not answer (seen for hours on a private repository) left them open, and the source went on reporting a problem that production no longer had. A developer closes them: their change is on the branch
    /// they target, so a bot that then ignores that version loses nothing. Asked by the runner of the release world once it saw the release; that the release is made is its word, and what is closed is decided here, on
    /// what the forge says: the pull request of the lot is merged, and the member is still open, its bot's, at the head the lot took (the rule of the request to rebase). The mandate of the mission must be in force (the
    /// global stop, the power of the problem), and each close is written down before it is tried.
    /// </summary>
    public async Task<IResult> CloseCarriedAsync(string id, string runner, CancellationToken ct)
    {
        if (support.Open(id, runner) is not { Mission.World: World.Release, Entry.IsLot: true } target)
        {
            return Results.NotFound();
        }
        if (support.Effective(target) is not var (lot, _) || await pulls.ReadAsync(target.Repository, lot, ct) is not { Merged: true })
        {
            return ActSupport.Declined("the pull request of the lot is not merged");
        }
        var closed = 0;
        string? refused = null;
        foreach (var member in target.Entry.Members.Where(member => member.PullRequest is not null))
        {
            // Read again before each close: a stop that is engaged meanwhile, or a power taken back, ends it there
            if (support.Conductor.WhyNotInForce(id, GatedAct.Deploy) is { } why)
            {
                refused = why;
                break;
            }
            closed += await CloseCarriedAsync(id, target.Repository, member, lot, ct) ? 1 : 0;
        }
        if (closed > 0)
        {
            support.Changed(id);
        }
        return Results.Ok(new MissionActResponse(closed > 0, refused, [], Retry: false, null));
    }

    private async Task<bool> CloseCarriedAsync(string id, string repository, LotMember member, int lot, CancellationToken ct)
    {
        var number = member.PullRequest!.Value;
        // Written down before it is tried, like every act that no authorisation of its own precedes (ADR 0095): no trail, no close
        if (CommandFor(member, await pulls.ReadAsync(repository, number, ct), settings.BotRebaseCommands) is null
            || !await support.Conductor.RecordActIntendedAsync(id, GatedAct.Deploy, $"close {repository}#{number}, whose change is merged with #{lot}", ct))
        {
            return false;
        }
        var done = await forge.ClosePullRequestAsync(repository, number, $"The change of this pull request was merged with #{lot}. Its bot did not close it, so it is closed here.", ct);
        support.Say(id, done ? $"closed pull request #{number} of the bot, whose change is merged with #{lot}" : $"pull request #{number} of the bot could not be closed");
        await support.RecordOrSayAsync(id, GatedAct.Deploy, done ? $"{repository}#{number} closed, its change being merged with #{lot}" : $"{repository}#{number} could not be closed (its change is merged with #{lot})", "the audit trail could not be written after the close", ct);
        return done;
    }

    /// <summary>
    /// The command that asks the bot of a member of a merged lot to rebase its pull request, or null when it is not asked: the pull request cannot be read, is merged or is closed, its author has no command, or its bot has moved it
    /// since the lot took it (it is another change now, and it is the bot's to keep it up to date).
    /// </summary>
    internal static string? CommandFor(LotMember member, PullRequestFacts? read, IReadOnlyDictionary<string, string> commands) =>
        read is { Merged: false, Closed: false, Author: { } author } && string.Equals(read.HeadSha, member.HeadSha, StringComparison.Ordinal) && commands.TryGetValue(author, out var command) && !string.IsNullOrWhiteSpace(command) ? command : null;

    // What the runner is told of a merge that was tried: a review that a person must give is waited for, a refusal that is really a conflict goes back to staging, a check that has not reported yet is asked again
    private async Task<IResult> AnswerAsync(string id, string repository, int number, MergeResult merged, CancellationToken ct)
    {
        // A repository that requires a person's review of every merge is not bypassed: the problem waits for that person (CASE-15)
        if (!merged.Merged && merged.ReviewRequired)
        {
            var waiting = await support.Conductor.PauseForReviewAsync(id, ct);
            support.Say(id, waiting.Ok ? "the merge waits for a person's review, which the repository requires: the work pauses and goes on by itself once the pull request may be merged" : $"the merge waits for a review; the conductor said: {waiting.Refusal}");
        }
        // The forge said the pull request is not mergeable and nothing else explains it (no review, no check, no passing hiccup): it is a conflict only if the pull request shows it. The forge works out the merge state lazily, so
        // it is read again a few times; a refusal that the pull request does not confirm (a rule of the branch, for example) stays a refusal and is never sent back to staging
        if (!merged.Merged && merged.NotMergeable && !merged.ReviewRequired && !merged.ChecksPending && !merged.Transient && await ConflictsAfterRefusalAsync(repository, number, ct))
        {
            support.Say(id, "the forge refused the merge and the pull request conflicts with its base branch: it goes back to staging to be resolved");
            support.Changed(id);
            return Results.Ok(new MissionActResponse(false, merged.Error, [], Retry: false, null, Conflict: true));
        }
        support.Changed(id);
        // A forge that refuses because a check it requires has not reported yet (the pipeline of the pull request was only just queued) is a wait, not a refusal: the runner asks again
        return Results.Ok(new MissionActResponse(merged.Merged, merged.Merged ? null : merged.Error, [], Retry: !merged.Merged && (merged.ChecksPending || merged.Transient) && !merged.ReviewRequired, merged.Commit));
    }

    // The forge works out the merge state of a pull request when it is asked: an unknown state is read again, up to three times, after the same wait as for the pull requests of the bots (ADR 0083)
    private async Task<bool> ConflictsAfterRefusalAsync(string repository, int number, CancellationToken ct)
    {
        var wait = TimeSpan.FromSeconds(Math.Max(0, settings.BotRebaseUnknownWaitSeconds));
        for (var look = 0; look < 3; look++)
        {
            if (await pulls.ReadAsync(repository, number, ct) is not { } again)
            {
                return false;
            }
            if (again.Merge != MergeState.Unknown)
            {
                return again.Merge == MergeState.Conflicting;
            }
            if (look < 2)
            {
                await Task.Delay(wait, time, ct);
            }
        }
        return false;
    }
}
