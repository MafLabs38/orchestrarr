using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Live;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// **The act gateway** (ADR 0043, ARCHITECTURE section 5): the only place where a pull request is merged and where a deployment is allowed. A runner asks; the control plane reads the facts itself from the forge, has the conductor
/// authorise the act **on this exact commit, with the power read now**, and only then performs the merge with its own credential (a runner never holds one) or tells the runner that it may deploy what the controller accepted.
/// Each route is the runner's own: the mission must be its own, started, and its mandate must list the act.
/// </summary>
internal static class MissionActEndpoints
{
    public static void MapMissionActRoutes(this RouteGroupBuilder group, Func<HttpContext, string> runnerName)
    {
        group.MapPost("/missions/{id}/acts/merge", async (string id, HttpContext context, IMissionStore missions, IMandateLedger mandates, IProblemStore problems, IPullRequestFacts pulls, IForgeActs forge,
            ProblemConductor conductor, MissionProgress progress, RepairRegistry? repairs, IDossierStore dossiers, ILiveNotifier live, MissionsOptions settings, TimeProvider time, CancellationToken ct) =>
        {
            if (!Gate(id, runnerName(context), missions, mandates, problems, out var entry) || Effective(repairs, missions.Get(id)!.ProblemId, entry) is not var (number, head))
            {
                return Results.NotFound();
            }
            // A repair that was made and is not in a pull request (it has not been opened, or what held it was lost) is not merged around: the pull request that the problem started from is the one that did not pass
            if (RepairIsOutstanding(repairs, missions, dossiers, missions.Get(id)!.ProblemId))
            {
                return Results.Ok(new MissionActResponse(false, "the repair of this problem is not in a pull request: it is opened first, and a repair that was lost goes back to staging", [], Retry: false, null));
            }
            var repository = entry.Repositories[0];
            if (await pulls.ReadAsync(repository, number, ct) is not { } read)
            {
                return Results.Ok(new MissionActResponse(false, "the pull request cannot be read now", [], Retry: true, null));
            }
            // A pull request that is found merged is reported, not merged twice, and what the control plane found is written down: it may have been this gateway's merge, whose answer did not reach the runner, or someone else's
            if (read.Merged)
            {
                if (!string.Equals(read.HeadSha, head, StringComparison.Ordinal))
                {
                    return Results.Ok(new MissionActResponse(false, "the pull request was merged at another head than the one that was approved", [], Retry: false, null));
                }
                _ = await conductor.RecordActPerformedAsync(id, GatedAct.MergePullRequest, $"{repository}#{number} found already merged as {read.MergeCommit}, at the approved head (by this gateway earlier, or not)", ct);
                return Results.Ok(new MissionActResponse(true, null, [], Retry: false, read.MergeCommit));
            }
            // A pull request that conflicts with its base is a matter of the Git world, which does not resolve it: it goes back to staging (ADR 0083). Read on the forge by the control plane, which tells the runner
            if (read.Merge == MergeState.Conflicting)
            {
                progress.Add(id, "the pull request conflicts with its base branch: it goes back to staging to be resolved");
                live.Publish(LiveTopics.Missions, id);
                return Results.Ok(new MissionActResponse(false, "the pull request conflicts with its base branch", [], Retry: false, null, Conflict: true));
            }
            var authorisation = await conductor.AuthoriseActAsync(id, GatedAct.MergePullRequest, head, ct, repository, read.BaseSha);
            if (!authorisation.Allowed)
            {
                progress.Add(id, $"the merge is not allowed now: {Describe(authorisation)}");
                live.Publish(LiveTopics.Missions, id);
                return Results.Ok(new MissionActResponse(false, authorisation.Refusal, [.. authorisation.Failures.Select(failure => failure.ToString())], WaitingForPipeline(authorisation, read.Checks), null));
            }
            var merged = await forge.MergePullRequestAsync(repository, number, head, ct);
            progress.Add(id, merged.Merged ? $"merged pull request #{number} into the integration branch ({Short(merged.Commit)})" : $"the forge refused the merge: {merged.Error}");
            // The act is written down as the authorisation was: the trail says that the control plane merged, on what, and what came of it
            if (!await conductor.RecordActPerformedAsync(id, GatedAct.MergePullRequest, merged.Merged ? $"{repository}#{number} merged as {merged.Commit}" : $"{repository}#{number} refused by the forge: {merged.Error}", ct))
            {
                progress.Add(id, "the audit trail could not be written after the merge");
            }
            // A pull request that carried a repair replaced the one the problem started from: that one is closed, saying where it went
            if (merged.Merged && repairs?.FixOf(missions.Get(id)!.ProblemId) is { } fix && entry.PullRequest is { } original)
            {
                var closed = await forge.ClosePullRequestAsync(repository, original, $"Replaced by #{fix.Number}, which carries the same change with the repair that it needed, and is merged.", ct);
                progress.Add(id, closed ? $"closed pull request #{original}, replaced by #{fix.Number}" : $"pull request #{original} could not be closed");
                if (!await conductor.RecordActPerformedAsync(id, GatedAct.MergePullRequest, closed ? $"{repository}#{original} closed, replaced by #{fix.Number}" : $"{repository}#{original} could not be closed (replaced by #{fix.Number})", ct))
                {
                    progress.Add(id, "the audit trail could not be written after the close");
                }
            }
            // A repository that requires a person's review of every merge is not bypassed: the problem waits for that person (CASE-15)
            if (!merged.Merged && merged.ReviewRequired)
            {
                var waiting = await conductor.PauseForReviewAsync(id, ct);
                progress.Add(id, waiting.Ok ? "the merge waits for a person's review, which the repository requires: the work pauses and goes on by itself once the pull request may be merged" : $"the merge waits for a review; the conductor said: {waiting.Refusal}");
            }
            // The forge said the pull request is not mergeable and nothing else explains it (no review, no check, no passing hiccup): it is a conflict only if the pull request shows it. The forge works out the merge state lazily, so
            // it is read again a few times; a refusal that the pull request does not confirm (a rule of the branch, for example) stays a refusal and is never sent back to staging
            if (!merged.Merged && merged.NotMergeable && !merged.ReviewRequired && !merged.ChecksPending && !merged.Transient && await ConflictsAfterRefusalAsync(pulls, repository, number, TimeSpan.FromSeconds(Math.Max(0, settings.BotRebaseUnknownWaitSeconds)), time, ct))
            {
                progress.Add(id, "the forge refused the merge and the pull request conflicts with its base branch: it goes back to staging to be resolved");
                live.Publish(LiveTopics.Missions, id);
                return Results.Ok(new MissionActResponse(false, merged.Error, [], Retry: false, null, Conflict: true));
            }
            live.Publish(LiveTopics.Missions, id);
            // A forge that refuses because a check it requires has not reported yet (the pipeline of the pull request was only just queued) is a wait, not a refusal: the runner asks again
            return Results.Ok(new MissionActResponse(merged.Merged, merged.Merged ? null : merged.Error, [], Retry: !merged.Merged && (merged.ChecksPending || merged.Transient) && !merged.ReviewRequired, merged.Commit));
        });

        // What the policy says of a branch that the agent pushed, asked before the runner proves it (ADR 0081): the runner gives the answer back to the agent, which mends its branch like a developer whose pull request was refused.
        // Nothing is kept and nothing is decided here: the hand-over reads the branch again, and it is the control plane's own reading that counts
        group.MapPost("/missions/{id}/branch-check", async (string id, BranchCheckRequest request, HttpContext context, IMissionStore missions, IMandateLedger mandates, IProblemStore problems, IBranchSource branches, IDefaultBranchSource defaults, CancellationToken ct) =>
        {
            if (!Gate(id, runnerName(context), missions, mandates, problems, out var entry) || missions.Get(id) is not { World: World.Staging } mission || !AgentBranch.Belongs(request.Branch, mission.ProblemId))
            {
                return Results.NotFound();
            }
            var repository = entry.Repositories[0];
            // A branch that is not at that commit, or that cannot be read, is not judged here: the hand-over says what it says of it
            if (await RepairBase.ReadBranchAsync(branches, defaults, repository, request.Branch, request.Commit, ct) is not (true, { } change))
            {
                return Results.Ok(new BranchCheckResponse(null));
            }
            var (before, after) = await RepairBase.WorkflowsAsync(branches, repository, change, request.Commit, ct);
            return Results.Ok(new BranchCheckResponse(MissionRunnerEndpoints.PolicyRefusalOf(entry, mission.Frame.ForbiddenPaths, change, before, after, MissionRunnerEndpoints.RegistriesOf(context, entry))));
        });

        // The credential with which a free agent pushes its own branch (ADR 0048, ADR 0057): made by the control plane for this mission only, for its one repository and for an hour at most, after the conductor authorised the act
        // with the power read now; it may change the pipeline files only when the operation is about them and the approved frame leaves them open. The runner asks again before it expires: the stop, a withdrawn approval or
        // an expired mandate then refuse, and the agent can no longer push. The token goes to the runner and nowhere else: not to the audit trail, the progress or the logs
        group.MapPost("/missions/{id}/acts/push-credential", async (string id, HttpContext context, IMissionStore missions, IMandateLedger mandates, IProblemStore problems, ProblemConductor conductor, IPushCredentials? credentials,
            PushCredentialLedger? ledger, MissionProgress progress, ILiveNotifier live, CancellationToken ct) =>
        {
            if (!Gate(id, runnerName(context), missions, mandates, problems, out var entry) || missions.Get(id) is not { World: World.Staging } mission)
            {
                return Results.NotFound();
            }
            var repository = entry.Repositories[0];
            var authorisation = await conductor.AuthoriseActAsync(id, GatedAct.PushBranch, null, ct, repository);
            if (!authorisation.Allowed)
            {
                // What was given before is taken back on the forge, not only on the machine
                if (ledger is not null)
                {
                    _ = await ledger.RevokeAsync(id, $"the control plane refused to renew it ({Describe(authorisation)})", ct);
                }
                progress.Add(id, $"no push credential: {Describe(authorisation)}");
                live.Publish(LiveTopics.Missions, id);
                return Results.Ok(new PushCredentialResponse(false, authorisation.Refusal ?? Describe(authorisation), null, null, []));
            }
            var grant = PushGrants.For(entry, mission.Frame);
            if (credentials is null || await credentials.IssueAsync(repository, grant.Pipelines, ct) is not { } issued)
            {
                return Results.Ok(new PushCredentialResponse(false, "the forge made no push credential now (Missions:SandboxAgentApp, or the forge did not answer)", null, null, [], Retry: credentials is not null));
            }
            var said = $"push credential for {repository} ({string.Join(", ", issued.Permissions)}) until {issued.ExpiresAt:u}: {grant.Justification}";
            // Kept before anything else can fail, so that whatever happens next it is revoked on the forge (and tried again if the forge does not confirm)
            ledger?.Issued(id, issued.Token, issued.ExpiresAt);
            if (!await conductor.RecordActPerformedAsync(id, GatedAct.PushBranch, said, ct))
            {
                // A credential whose making cannot be written down is not handed out, and is revoked at once
                _ = ledger is null ? await credentials.RevokeAsync(issued.Token, ct) : await ledger.RevokeAsync(id, "the audit trail cannot be written", ct) > 0;
                return Results.Ok(new PushCredentialResponse(false, "the audit trail cannot be written: no power is granted", null, null, []));
            }
            progress.Add(id, said);
            live.Publish(LiveTopics.Missions, id);
            return Results.Ok(new PushCredentialResponse(true, null, issued.Token, issued.ExpiresAt, issued.Permissions));
        });

        // The runner placed a renewed credential (`keepLatest`): the earlier ones are revoked; or the agent is done: every one made for it is revoked on the forge at once (the driver's pass revokes them too once the mission no
        // longer runs)
        group.MapPost("/missions/{id}/acts/push-credential/release", async (string id, bool? keepLatest, HttpContext context, IMissionStore missions, IMandateLedger mandates, PushCredentialLedger? ledger, CancellationToken ct) =>
        {
            if (!MissionRunnerEndpoints.Owns(id, runnerName(context), missions, mandates))
            {
                return Results.NotFound();
            }
            if (ledger is null)
            {
                return Results.Ok(new { revoked = 0 });
            }
            var revoked = keepLatest == true ? await ledger.RevokeEarlierAsync(id, ct) : await ledger.RevokeAsync(id, "the agent is done", ct);
            return Results.Ok(new { revoked });
        });

        // The pull request that carries the repair of a staging runner: the gateway opens it from the branch that the agent pushed, at the commit that the control plane read and audited, and never opens or merges anything with the credential of the agent
        group.MapPost("/missions/{id}/acts/open-pull-request", async (string id, HttpContext context, IMissionStore missions, IMandateLedger mandates, IProblemStore problems, IPullRequestFacts pulls, IDefaultBranchSource defaults, IBranchSource branches, IForgeActs forge,
            ProblemConductor conductor, MissionProgress progress, RepairRegistry? repairs, IDossierStore dossiers, ILiveNotifier live, CancellationToken ct) =>
        {
            if (!Gate(id, runnerName(context), missions, mandates, problems, out var entry) || repairs is null)
            {
                return Results.NotFound();
            }
            var problemId = missions.Get(id)!.ProblemId;
            var repository = entry.Repositories[0];
            if (repairs.FixOf(problemId) is { } already)
            {
                return Results.Ok(new MissionPullRequestResponse(true, already.Number, already.Head, null, already.OriginalHead));
            }
            if (repairs.PendingOf(problemId) is not { } repair)
            {
                // A repair that the staging dossier says was made and that is not kept any more (a restart) is lost, and is not replaced by the pull request that did not pass; else nothing was repaired
                return Results.Ok(new MissionPullRequestResponse(false, 0, null, RepairWasMade(missions, dossiers, problemId) ? "the repair was made but is no longer held (the control plane restarted): the problem goes back to staging" : null));
            }
            string baseBranch;
            if (entry.PullRequest is { } original)
            {
                if (await pulls.ReadAsync(repository, original, ct) is not { TargetsDefaultBranch: true, DefaultBranch: { } readBranch } read || !string.Equals(read.HeadSha, repair.OriginalHead, StringComparison.Ordinal))
                {
                    return Results.Ok(new MissionPullRequestResponse(false, 0, null, "the pull request cannot be read, does not target the default branch, or moved since the repair was made"));
                }
                baseBranch = readBranch;
            }
            else
            {
                // A change that has no pull request is made against the head of the default branch: if that moved since the runner worked, the change was not proved on the code that it would land on
                if (await defaults.ReadAsync(repository, ct) is not { } current || !string.Equals(current.HeadSha, repair.OriginalHead, StringComparison.Ordinal))
                {
                    return Results.Ok(new MissionPullRequestResponse(false, 0, null, "the default branch cannot be read, or moved since the change was made: the problem goes back to staging"));
                }
                baseBranch = current.Branch;
            }
            // The branch of an agent: it was audited at one commit, and the pull request is opened from that commit only (the agent may have pushed again after it said it had finished)
            var finished = repair.Branch;
            if (await branches.HeadOfAsync(repository, finished.Name, ct) is not { } atNow || !string.Equals(atNow, finished.Sha, StringComparison.Ordinal))
            {
                return Results.Ok(new MissionPullRequestResponse(false, 0, null, "the branch is no longer at the commit that was audited: the problem goes back to staging"));
            }
            var authorisation = await conductor.AuthoriseActAsync(id, GatedAct.OpenPullRequest, null, ct, repository);
            if (!authorisation.Allowed)
            {
                progress.Add(id, $"the pull request is not allowed now: {Describe(authorisation)}");
                return Results.Ok(new MissionPullRequestResponse(false, 0, null, authorisation.Refusal));
            }
            var (title, body) = entry.PullRequest is { } replaced
                ? ($"fix: repair #{replaced} so that it passes", $"Opened by Orchestrarr for pull request #{replaced}, which did not pass in staging. The change of #{replaced} is carried here with a repair made in staging by an agent ({finished.Paths.Count} file(s) changed in all), proved there.")
                : ($"fix: {Titled(entry.ProblemClass)} of {repository}", $"Opened by Orchestrarr for a problem that has no pull request ({entry.ProblemClass}). A free agent made the change ({finished.Paths.Count} file(s)) in an isolated staging machine and pushed it to a branch; the control plane read that commit on the forge and audited it before this pull request was opened.");
            var opened = await forge.OpenPullRequestFromBranchAsync(repository, baseBranch, finished.Name, finished.Sha, title, body, ct);
            progress.Add(id, opened.Opened ? $"opened pull request #{opened.Number} for the repair ({Short(opened.HeadSha)})" : $"the forge refused the pull request: {opened.Error}");
            if (opened.Opened && opened.HeadSha is { } head)
            {
                repairs.Opened(problemId, opened.Number, head, repair.OriginalHead);
            }
            var forWhat = entry.PullRequest is { } replacedNumber ? $"the repair of #{replacedNumber}" : "the change that solves the problem";
            var performed = opened.Opened ? $"{repository}#{opened.Number} opened for {forWhat}, head {opened.HeadSha}" : $"{repository}: refused by the forge for {forWhat}: {opened.Error}";
            if (!await conductor.RecordActPerformedAsync(id, GatedAct.OpenPullRequest, performed, ct))
            {
                progress.Add(id, "the audit trail could not be written after the pull request");
            }
            live.Publish(LiveTopics.Missions, id);
            return Results.Ok(new MissionPullRequestResponse(opened.Opened, opened.Number, opened.HeadSha, opened.Opened ? null : opened.Error, repair.OriginalHead));
        });

        group.MapPost("/missions/{id}/acts/deploy", async (string id, HttpContext context, IMissionStore missions, IMandateLedger mandates, IProblemStore problems, IPullRequestFacts pulls, ProblemConductor conductor,
            MissionProgress progress, RepairRegistry? repairs, IDossierStore dossiers, ILiveNotifier live, CancellationToken ct) =>
        {
            if (!Gate(id, runnerName(context), missions, mandates, problems, out var entry) || Effective(repairs, missions.Get(id)!.ProblemId, entry) is not var (number, _))
            {
                return Results.NotFound();
            }
            if (RepairIsOutstanding(repairs, missions, dossiers, missions.Get(id)!.ProblemId))
            {
                return Results.Ok(new MissionActResponse(false, "the repair of this problem is not in a pull request", [], Retry: false, null));
            }
            var repository = entry.Repositories[0];
            if (conductor.AcceptedCommit(id) is not { } commit || await pulls.ReadAsync(repository, number, ct) is not { } read)
            {
                return Results.Ok(new MissionActResponse(false, "no commit was accepted for this release, or the pull request cannot be read now", [], Retry: false, null));
            }
            var authorisation = await conductor.AuthoriseActAsync(id, GatedAct.Deploy, commit, ct, repository, read.BaseSha);
            progress.Add(id, authorisation.Allowed ? $"the deployment of {Short(commit)} is allowed" : $"the deployment is not allowed: {Describe(authorisation)}");
            live.Publish(LiveTopics.Missions, id);
            return Results.Ok(new MissionActResponse(authorisation.Allowed, authorisation.Refusal, [.. authorisation.Failures.Select(failure => failure.ToString())], Retry: false, authorisation.Allowed ? commit : null));
        });

        group.MapGet("/missions/{id}/pipeline", async (string id, HttpContext context, IMissionStore missions, IMandateLedger mandates, IProblemStore problems, IPullRequestFacts pulls, RepairRegistry? repairs, CancellationToken ct) =>
        {
            if (!MissionRunnerEndpoints.Owns(id, runnerName(context), missions, mandates) || problems.Get(missions.Get(id)?.ProblemId ?? string.Empty)?.Entry is not { Repositories.Count: 1 } entry
                || Effective(repairs, missions.Get(id)!.ProblemId, entry) is not var (number, _))
            {
                return Results.NotFound();
            }
            if (await pulls.ReadAsync(entry.Repositories[0], number, ct) is not { } read)
            {
                return Results.Ok(new MissionPipelineResponse(MissionPipelineState.Unknown, null));
            }
            return Results.Ok(read.Merged ? new MissionPipelineResponse(MissionPipelineState.Of(read.MergeChecks), read.MergeCommit) : new MissionPipelineResponse(MissionPipelineState.Of(read.Checks), read.HeadSha));
        });
    }

    // The staging dossier of the problem says that a repair was made (the evidence says it, whatever the control plane still holds)
    private static bool RepairWasMade(IMissionStore missions, IDossierStore dossiers, string problemId) =>
        missions.ForProblem(problemId).Where(mission => mission.World == World.Staging).Select(mission => dossiers.Get(mission.Id)).LastOrDefault(dossier => dossier is not null)
            ?.EvidenceDigests.Any(digest => digest.StartsWith(MissionEvidence.Repair, StringComparison.Ordinal)) == true;

    // A repair was made and no pull request carries it
    private static bool RepairIsOutstanding(RepairRegistry? repairs, IMissionStore missions, IDossierStore dossiers, string problemId) =>
        repairs?.FixOf(problemId) is null && RepairWasMade(missions, dossiers, problemId);

    private static (int Number, string Head)? Effective(RepairRegistry? repairs, string problemId, PlanEntry entry) =>
        repairs?.Effective(problemId, entry) ?? (entry is { PullRequest: { } number, HeadSha: { } head } ? (number, head) : null);

    // The mission is the runner's, it has started, and its problem is a pull request on one repository
    private static bool Gate(string id, string runner, IMissionStore missions, IMandateLedger mandates, IProblemStore problems, out PlanEntry entry)
    {
        entry = null!;
        if (!MissionRunnerEndpoints.Owns(id, runner, missions, mandates) || missions.Get(id) is not { State: MissionState.Running } mission || problems.Get(mission.ProblemId)?.Entry is not { Repositories.Count: 1 } found)
        {
            return false;
        }
        entry = found;
        return true;
    }

    // The forge works out the merge state of a pull request when it is asked: an unknown state is read again, up to three times, after the same wait as for the pull requests of the bots (ADR 0083)
    private static async Task<bool> ConflictsAfterRefusalAsync(IPullRequestFacts pulls, string repository, int number, TimeSpan wait, TimeProvider time, CancellationToken ct)
    {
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

    // Only a pipeline that is not over yet is worth asking again about: a red one, or any other check that failed, is final
    // A pull request that was just opened has the checks of its push and none yet of the pull request: the forge reads green while the result that counts is not known. Only a red pipeline is a reason not to wait (ADR 0055)
    private static bool WaitingForPipeline(ActAuthorisation authorisation, ChecksState checks) =>
        checks is not ChecksState.Failing && authorisation.Failures.Count > 0
        && authorisation.Failures.All(failure => failure is PreconditionFailure.CiNotGreenOnExactCommit or PreconditionFailure.CiResultNotKnown);

    private static string Describe(ActAuthorisation authorisation) =>
        authorisation.Failures.Count > 0 ? string.Join(", ", authorisation.Failures) : authorisation.Refusal ?? "refused";

    private static string Short(string? sha) => sha is { Length: > 8 } ? sha[..8] : sha ?? "unknown";

    // The class of a problem as a few words for a title ("DependencyAlert" is "dependency alert"): plain letters only, whatever the problem carries
    private static string Titled(string problemClass)
    {
        var words = new System.Text.StringBuilder();
        var previousIsLetter = false;
        foreach (var letter in problemClass)
        {
            if (!char.IsLetter(letter))
            {
                previousIsLetter = false;
                continue;
            }
            // A word starts after a character that is not a letter, or on a capital that follows a letter
            if (words.Length > 0 && (!previousIsLetter || char.IsUpper(letter)))
            {
                words.Append(' ');
            }
            words.Append(char.ToLowerInvariant(letter));
            previousIsLetter = true;
        }
        return words.Length == 0 ? "a problem" : words.ToString();
    }
}
