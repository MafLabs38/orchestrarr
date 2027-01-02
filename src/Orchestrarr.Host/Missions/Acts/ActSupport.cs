using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Live;

namespace Orchestrarr.Host.Missions.Acts;

/// <summary>The mission of a runner that asks for an act, and the one repository of its problem.</summary>
internal sealed record ActTarget(Mission Mission, PlanEntry Entry)
{
    public string ProblemId => Mission.ProblemId;

    public string Repository => Entry.Repositories[0];
}

/// <summary>
/// What every act of the gateway does the same way (ADR 0043): who may ask (the mission is the runner's, it has started, its problem is a pull request on one repository), the pull request that counts after a repair, what a
/// repair that was made and is in no pull request means, and how an act is told to the person (the progress of the mission, the live screens) and written down (the audit trail through the conductor).
/// </summary>
internal sealed class ActSupport(RepairWork work, IMandateLedger mandates, MissionProgress progress, ILiveNotifier live, MissionsOptions settings, RepairRegistry? repairs = null)
{
    private readonly IMissionStore missions = work.Missions;
    private readonly IProblemStore problems = work.Problems;
    private readonly IDossierStore dossiers = work.Dossiers;
    private readonly ProblemConductor conductor = work.Conductor;

    public ProblemConductor Conductor => conductor;

    public RepairRegistry? Repairs => repairs;

    /// <summary>After a merge that the gateway made: the pipeline that it set going is not time of the agent (ADR 0082).</summary>
    public Task AllowForPipelineAsync(string id, CancellationToken ct) =>
        missions.Get(id) is { } mission ? conductor.AllowForPipelineAsync(id, settings.WaitAfterPipelineStart(mission.World), ct) : Task.CompletedTask;

    /// <summary>The mission is the runner's, it has started, and its problem is a pull request on one repository; null otherwise.</summary>
    public ActTarget? Open(string id, string runner) =>
        Owns(id, runner) && missions.Get(id) is { State: MissionState.Running } mission && problems.Get(mission.ProblemId)?.Entry is { Repositories.Count: 1 } entry ? new ActTarget(mission, entry) : null;

    /// <summary>The same, for a runner that only reads where its mission stands: the mission need not be running.</summary>
    public ActTarget? Followed(string id, string runner) =>
        Owns(id, runner) && missions.Get(id) is { } mission && problems.Get(mission.ProblemId)?.Entry is { Repositories.Count: 1 } entry ? new ActTarget(mission, entry) : null;

    public bool Owns(string id, string runner) => MissionRunnerEndpoints.Owns(id, runner, missions, mandates);

    /// <summary>The pull request that counts: the one that carries the repair if there is one, else the one the problem started from.</summary>
    public (int Number, string Head)? Effective(ActTarget target) =>
        repairs?.Effective(target.ProblemId, target.Entry) ?? (target.Entry is { PullRequest: { } number, HeadSha: { } head } ? (number, head) : null);

    /// <summary>Whether the staging dossier of the problem says that the agent left something open (a point that starts with "Left open:").</summary>
    public bool StagingLeftOpen(string problemId) => RepairPublisher.LeftOpenOf(missions, dossiers, problemId).Count > 0;

    /// <summary>A repair was made and no pull request carries it: it is opened first, and a repair that was lost goes back to staging.</summary>
    public bool RepairIsOutstanding(string problemId) => repairs?.FixOf(problemId) is null && RepairWasMade(problemId);

    /// <summary>The staging dossier of the problem says that a repair was made (the evidence says it, whatever the control plane still holds).</summary>
    public bool RepairWasMade(string problemId) =>
        missions.ForProblem(problemId).Where(mission => mission.World == World.Staging).Select(mission => dossiers.Get(mission.Id)).LastOrDefault(dossier => dossier is not null)
            ?.EvidenceDigests.Any(digest => digest.StartsWith(MissionEvidence.Repair, StringComparison.Ordinal)) == true;

    /// <summary>The images that the runner of the staging world started by itself for the commit that it proved (ADR 0119), as it wrote them; empty when the last dossier of staging is not of that commit.</summary>
    public IReadOnlyList<string> ImagesStartedInStaging(string problemId, string commit) =>
        missions.ForProblem(problemId).Where(mission => mission.World == World.Staging).Select(mission => dossiers.Get(mission.Id)).LastOrDefault(dossier => dossier is not null) is { } staged
        && string.Equals(staged.Commit, commit, StringComparison.Ordinal)
            ? [.. staged.EvidenceDigests.Where(digest => digest.StartsWith(MissionEvidence.ImageStarted, StringComparison.Ordinal)).Select(digest => digest[MissionEvidence.ImageStarted.Length..])]
            : [];

    public void Say(string id, string line) => progress.Add(id, line);

    /// <summary>The screens that show the mission are told that something changed.</summary>
    public void Changed(string id) => live.Publish(LiveTopics.Missions, id);

    /// <summary>The act is written down; true when the audit trail took it.</summary>
    public Task<bool> RecordAsync(string id, GatedAct act, string performed, CancellationToken cancellationToken) => conductor.RecordActPerformedAsync(id, act, performed, cancellationToken);

    /// <summary>The act is written down, and the progress says so when the audit trail could not take it.</summary>
    public async Task RecordOrSayAsync(string id, GatedAct act, string performed, string whenLost, CancellationToken cancellationToken)
    {
        if (!await RecordAsync(id, act, performed, cancellationToken))
        {
            Say(id, whenLost);
        }
    }

    public static IResult Declined(string why, bool retry = false, bool noChecks = false) => Results.Ok(new MissionActResponse(false, why, [], Retry: retry, null, NoPipeline: retry && noChecks));

    /// <summary>The refusal of an act on a repository whose description was set aside (ADR 0129), or null: what it declared is unknown, so nothing that counts is done for it.</summary>
    public static IResult? SetAside(IApplicationCatalog applications, string repository) => applications.RefusalOf(repository) is { } refused
        ? Declined($"the description of this repository is refused, so nothing is merged, released or deployed for it: {refused}")
        : null;

    /// <summary>What the conductor refused, as the runner is told it.</summary>
    public static IResult Refused(ActAuthorisation authorisation, bool retry, bool noChecks = false) =>
        Results.Ok(new MissionActResponse(false, authorisation.Refusal, [.. authorisation.Failures.Select(failure => failure.ToString())], retry, null, NoPipeline: retry && noChecks));

    /// <summary>Only a pipeline that is not over yet is worth asking again about: a red one, or any other check that failed, is final. A pull request that was just opened has the checks of its push and none yet of the pull
    /// request: the forge reads green while the result that counts is not known. Only a red pipeline is a reason not to wait (ADR 0055).</summary>
    public static bool WaitingForPipeline(ActAuthorisation authorisation, ChecksState checks) =>
        MandatePreconditions.OnlyTheForgeNotRead(authorisation.Failures) || (checks is not ChecksState.Failing && MandatePreconditions.OnlyThePipeline(authorisation.Failures));

    public static string Describe(ActAuthorisation authorisation) =>
        authorisation.Failures.Count > 0 ? string.Join(", ", authorisation.Failures) : authorisation.Refusal ?? "refused";

    public static string Short(string? sha) => sha is { Length: > 8 } ? sha[..8] : sha ?? "unknown";
}
