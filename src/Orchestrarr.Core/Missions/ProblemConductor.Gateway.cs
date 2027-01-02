namespace Orchestrarr.Core.Missions;

/// <summary>The act gateway's side in the control plane: the authorisation of a merge or a deployment at the moment it is done (ARCHITECTURE section 6).</summary>
public sealed partial class ProblemConductor
{
    /// <summary>
    /// The **act gateway** (ARCHITECTURE section 5): before a merge or a deployment is performed, the checks of the code are made again **now, on the exact commit that is about to be merged or deployed**, with the
    /// power read at this moment. A mandate says which acts may be asked for; this says whether the act may be done now. No act is performed here: the control plane's gateway does the act when this allows it. **One thing is done here, on purpose**: a change to files that the pipeline executes, where the merge may deploy, ends the mission and escalates the problem to the maintainer, so that it cannot be asked again.
    /// </summary>
    public async Task<ActAuthorisation> AuthoriseActAsync(string missionId, GatedAct act, string? commit, CancellationToken cancellationToken, string? repository = null, string? baseCommit = null)
    {
        if (missions.Get(missionId) is not { } first)
        {
            return ActAuthorisation.Refused("unknown mission");
        }
        return await LockedAsync(first.ProblemId, async () =>
        {
            var request = new ActRequest(act, commit, repository, baseCommit);
            var (mission, run, refusal) = InForce(missionId, act);
            if (mission is null || run is null)
            {
                return ActAuthorisation.Refused(refusal ?? "the mission has no mandate in force");
            }
            if (NamedWrongly(mission, request) is { } named)
            {
                return ActAuthorisation.Refused(named);
            }
            // A deployment is on the commit that the dossier of the world before named and that the controller accepted at the crossing: a commit pushed after it was read by nobody (a new crossing is needed). A dossier with no commit counts as failing
            // A merge in the Git world is not bound this way: the pull request's commits are made in that world, and what ties a release to what was proved is the staging proof (FR-WLD-14), checked at the release
            // The dossier of the world before is read once for the whole authorisation: the lock of the problem is held while it is read
            var accepted = LatestDossier(run, mission);
            if (act == GatedAct.Deploy && !string.Equals(accepted?.Commit, commit, StringComparison.Ordinal))
            {
                await BestEffortAsync(MissionAuditEvents.ActRefused, mission.Id, Text($"{act} on {commit}: not the commit that the controller accepted"));
                return ActAuthorisation.Refused("the commit is not the one that the controller accepted at the crossing");
            }
            var failures = request.Changes
                ? await CheckFactsAsync(run, new FactsCheck(mission.World, mission.Frame, mission.Id, accepted, HasPreviousDossier: PreviousDossierExists(run, mission, accepted), Commit: commit, Issuing: false, new FactsScope(Repository: repository, BaseCommit: baseCommit)), cancellationToken)
                : [];
            if (failures.Count > 0)
            {
                await SayNotAllowedAsync(mission, act, commit, failures);
                return ActAuthorisation.Refused("a check of the code failed", failures);
            }
            _waitingActs.TryRemove(mission.Id, out _);
            return await RequiredAsync(MissionAuditEvents.ActAuthorised, mission.Id, Text($"{act} on {commit ?? "no commit"}"), cancellationToken)
                ? new ActAuthorisation(true, null, [], commit, repository, baseCommit)
                : ActAuthorisation.Refused("the audit trail cannot be written: no power is granted");
        }, cancellationToken);
    }

    // The last act of each mission that was said to wait for its pipeline: a runner asks again every few seconds while the pipeline runs, and the trail says it once. Lost at a restart, which says it once more
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _waitingActs = new(StringComparer.Ordinal);

    // An act that only a pipeline still running stands in the way of is not refused: it waits, and the trail says so once for the act and the commit, not at each asking. Everything else is a refusal, said each time
    private async Task SayNotAllowedAsync(Mission mission, GatedAct act, string? commit, IReadOnlyList<PreconditionFailure> failures)
    {
        var what = Text($"{act} on {commit ?? "an unknown commit"}");
        if (!IsWaiting(failures))
        {
            _waitingActs.TryRemove(mission.Id, out _);
            await BestEffortAsync(MissionAuditEvents.ActRefused, mission.Id, Text($"{what}: {string.Join(", ", failures)}"));
            return;
        }
        if (_waitingActs.TryGetValue(mission.Id, out var said) && string.Equals(said, what, StringComparison.Ordinal))
        {
            return;
        }
        _waitingActs[mission.Id] = what;
        await BestEffortAsync(MissionAuditEvents.ActWaiting, mission.Id, Text($"{what}: its pipeline is not over, or the forge cannot be read for now"));
    }

    /// <summary>What a person reads when the merge waits for a review that the repository requires (CASE-15).</summary>
    public const string ReviewRequiredReason = "the merge waits for a person's review, which the repository requires: review the pull request on the forge, and the work goes on by itself; nothing was bypassed";

    /// <summary>
    /// The forge refused the merge because the rules of the repository require a person's review (CASE-15, the maintainer's answer to Q-14 on 2026-12-01): nothing bypasses it and no agent can give it, so the work **pauses**. The
    /// mission stops and its mandate is revoked (no machine and no lane is held meanwhile); the problem stays in progress for the line of its repository, marked as waiting for the review, and the sweep does not stop it for its
    /// time. <see cref="ResumeAfterReviewAsync"/> goes on once the forge lets the pull request be merged.
    /// </summary>
    public async Task<ConductResult> PauseForReviewAsync(string missionId, CancellationToken cancellationToken) =>
        await OnMissionAsync(missionId, async mission =>
        {
            if (problems.Get(mission.ProblemId) is not { State: ProblemState.InProgress } run || mission.IsOver)
            {
                return ConductResult.Fail("the mission is over or its problem is not in progress");
            }
            var transition = MissionMachine.Apply(mission, MissionEvent.Stopped, options.Loop, reason: ReviewRequiredReason);
            if (transition.Mission is not { } stopped)
            {
                return ConductResult.Fail(transition.Refusal ?? "refused");
            }
            await SettleAsync(mission, stopped, run with { WaitingForReviewSince = time.GetUtcNow(), Note = ReviewRequiredReason },
                new AuditLine(MissionAuditEvents.MissionEnded, mission.Id, Text($"paused: {ReviewRequiredReason}")), new AuditLine(MissionAuditEvents.ProblemWaitsForReview, run.ProblemId, ReviewRequiredReason));
            return ConductResult.Success(stopped);
        }, cancellationToken);

    /// <summary>
    /// The forge lets the pull request of a paused problem be merged now (a person reviewed it): the work goes on where it paused, with a new mandate of the Git world under the same approval. The time of the pause is not counted in
    /// the time of the problem. The checks of the crossing run again on the mandate, as on any other.
    /// </summary>
    public async Task<ConductResult> ResumeAfterReviewAsync(string problemId, CancellationToken cancellationToken) =>
        await LockedAsync(problemId, async () =>
        {
            if (problems.Get(problemId) is not { State: ProblemState.InProgress, WaitingForReviewSince: { } since } run)
            {
                return ConductResult.Fail("the problem does not wait for a review");
            }
            // An approval that expired while the merge waited backs no new mandate: the maintainer validates the problem again, told so
            if (time.GetUtcNow() >= run.Approval.ExpiresAt)
            {
                var why = "the review was given after the approval of the problem expired: validate the problem again, and the merge goes on";
                problems.Save(run with { State = ProblemState.Escalated, WaitingForReviewSince = null, Note = Reported(why, problemId), EndedAt = time.GetUtcNow() });
                await BestEffortAsync(MissionAuditEvents.ProblemEscalated, problemId, why);
                return ConductResult.Fail(why);
            }
            // The sweep leaves a paused problem alone, so the grant is read here, before any power is issued again: a grant that was withdrawn or lowered while the merge waited ends the problem, as the sweep would have
            if (stop.Engaged || HighestNow(run.Entry, run.Approval) is not { } highest || highest < World.Git)
            {
                return await FailedAsync(run with { WaitingForReviewSince = null }, stop.Engaged ? "the global stop is engaged" : "the grant of the application was withdrawn or lowered below the Git world while the merge waited for a review");
            }
            var resumed = run with { WaitingForReviewSince = null, Note = null, PausedFor = run.PausedFor + (time.GetUtcNow() - since) };
            problems.Save(resumed);
            await BestEffortAsync(MissionAuditEvents.ProblemReviewGiven, problemId, "the forge lets the pull request be merged: the work goes on");
            return await OpenAsync(resumed, World.Git, MandateSource.Controller);
        }, cancellationToken);

    /// <summary>
    /// Writes down what the control plane did once an act was authorised (the merge that was made and the commit it made, or the refusal of the forge): the authorisation is in the trail, and so is the act. False when the trail cannot be written,
    /// which the caller says and does not hide: the act is done, its record is not.
    /// </summary>
    /// <summary>Written before an act that no mandate covers is tried (ADR 0095). False when it cannot be written: the act is then not tried.</summary>
    public async Task<bool> RecordActIntendedAsync(string missionId, GatedAct act, string detail, CancellationToken cancellationToken) =>
        missions.Get(missionId) is { } mission && await RequiredAsync(MissionAuditEvents.ActIntended, mission.Id, Text($"{act}: {detail}"), cancellationToken);

    public async Task<bool> RecordActPerformedAsync(string missionId, GatedAct act, string detail, CancellationToken cancellationToken) =>
        missions.Get(missionId) is { } mission && await RequiredAsync(MissionAuditEvents.ActPerformed, mission.Id, Text($"{act}: {detail}"), cancellationToken);

    /// <summary>The commit that the controller accepted at the crossing into the world of this mission (the one the world before handed over): what a release deploys. Null when there is none.</summary>
    public string? AcceptedCommit(string missionId) =>
        missions.Get(missionId) is { } mission && problems.Get(mission.ProblemId) is { } run ? LatestDossier(run, mission)?.Commit : null;

    // What an act asks for: the act, and where and on what it is to be done
    private readonly record struct ActRequest(GatedAct Act, string? Commit, string? Repository, string? BaseCommit)
    {
        // The acts that change what runs (a merge, a deployment) need the facts of this moment **on a named commit**: the gateway performs the act on that commit and no other
        public bool Changes => Act is GatedAct.MergePullRequest or GatedAct.Deploy;

        // Every act on a repository is on a named repository of the frame, opening a pull request and pushing a branch included
        public bool OnARepository => Act is GatedAct.OpenPullRequest or GatedAct.PushBranch || Changes;
    }

    /// <summary>
    /// Why the mandate of a mission does not hold for an act now (no mandate, expired, the act not listed, the global stop engaged, the power of the problem no longer reaching its world), or null when it holds. For an act
    /// that follows one already authorised and needs no reading of the facts again (ADR 0123): what is read is the power, now.
    /// </summary>
    public string? WhyNotInForce(string missionId, GatedAct act) => InForce(missionId, act).Refusal;

    // The mission has a mandate in force, the mandate lists the act and has not expired, no stop is engaged and the powers of the problem still reach this world. Returns the mission and its problem, or why not.
    private (Mission? Mission, ProblemRun? Run, string? Refusal) InForce(string missionId, GatedAct act)
    {
        if (missions.Get(missionId) is not { State: MissionState.Mandated or MissionState.Running } mission || mission.MandateId is not { } mandateId
            || mandates.Get(mandateId) is not { } mandate || mandates.IsRevoked(mandateId))
        {
            return (null, null, "the mission has no mandate in force");
        }
        if (time.GetUtcNow() >= mandate.ExpiresAt || !mandate.Acts.Contains(act))
        {
            return (null, null, "the mandate has expired or does not list this act");
        }
        if (stop.Engaged)
        {
            return (null, null, "the global stop is engaged");
        }
        if (problems.Get(mission.ProblemId) is not { State: ProblemState.InProgress } run || HighestNow(run.Entry, run.Approval) is not { } highest || mission.World > highest)
        {
            return (null, null, "the powers of the problem no longer reach this world");
        }
        return (mission, run, null);
    }

    // The gateway acts where it is told, so what it is told is checked: a repository that is named and in the frame, and for a merge or a deployment a named commit and base
    private static string? NamedWrongly(Mission mission, ActRequest request)
    {
        if (request.Changes && (string.IsNullOrWhiteSpace(request.Commit) || string.IsNullOrWhiteSpace(request.Repository) || string.IsNullOrWhiteSpace(request.BaseCommit)))
        {
            return "a merge or a deployment is authorised on a named repository, commit and base";
        }
        if (!request.OnARepository)
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(request.Repository))
        {
            return "an act on a repository is authorised on a named repository";
        }
        return mission.Frame.Repositories.Contains(request.Repository, StringComparer.Ordinal) ? null : "the repository is not in the frame of the mission";
    }

    // Whether the world before this one left a dossier, which the mission of a world needs (a problem with no staging has none to show)
    private static bool PreviousDossierExists(ProblemRun run, Mission mission, Dossier? accepted) =>
        mission.World == World.Staging || (mission.World == World.Git && !run.UsesStaging) || accepted is not null;

    // The dossier of the world before, **of this run**: the missions of an earlier run of the same problem (under an earlier approval) are not looked at, and the newest of a world wins
    private Dossier? LatestDossier(ProblemRun run, Mission mission) =>
        missions.ForProblem(run.ProblemId)
            .Select((other, order) => (Mission: other, Order: order))
            .Where(entry => entry.Mission.World < mission.World && entry.Mission.MandateId is { } id && mandates.Get(id) is { } earlier && string.Equals(earlier.ApprovalId, run.Approval.Id, StringComparison.Ordinal))
            .OrderByDescending(entry => entry.Mission.World).ThenByDescending(entry => entry.Order)
            .Select(entry => dossiers.Get(entry.Mission.Id)).FirstOrDefault(found => found is not null);
}
