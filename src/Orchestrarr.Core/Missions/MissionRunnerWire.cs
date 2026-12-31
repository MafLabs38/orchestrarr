namespace Orchestrarr.Core.Missions;

/// <summary>
/// The wire format between the control plane and a runner of missions, written once and read by both sides (CLAUDE.md rule 14): a mission that a runner may take (what to do, where, until when), the dossier it hands over,
/// a line of what it does. The mandate itself stays with the control plane in this first version (ADR 0042 point 6).
/// </summary>
public sealed record ClaimedMission(string MissionId, string ProblemId, string ApplicationId, string World, string Objective, string Repository, int? PullRequest, string? HeadSha, DateTimeOffset MandateExpiresAt,
    IReadOnlyList<string> Acts, string? Commit = null, bool Rework = false, string? Remarks = null, int? Replaces = null, string? Instruction = null, string? Machine = null, bool WholeStack = false, Applications.DeclaredCommands? Declared = null,
    bool Resumed = false, IReadOnlyList<string>? EarlierTries = null, IReadOnlyList<LotMember>? Members = null, bool AfterFault = false,
    IReadOnlyList<string>? OpenFindings = null);

public sealed record MissionClaimResponse(ClaimedMission? Mission);

public sealed record MissionProgressRequest(string? Line);

/// <summary>A step of the work of a runner begins or ends (ADR 0100): <c>State</c> is <c>begin</c> or <c>end</c>, and an end says how it ended (<c>done</c> or <c>failed</c>). The name is one of <c>StepNames.Runner</c>.</summary>
public sealed record MissionStepRequest(string? Step, string? State, string? Outcome = null);

/// <summary>
/// What the act gateway answers to a runner that asks for a merge or a deployment (ADR 0043): whether the act may be done, and for a merge that was done the commit that it made. A refusal says why, in the words of the checks;
/// <c>Retry</c> says that only a pipeline that is not over yet stands in the way, so that asking again later may change the answer. <c>Held</c>: the merge of this repository is its release (ADR 0119), so nothing was merged; the pull request
/// is ready at <c>Commit</c>, its head, with its pipeline green, and the release world merges it. <c>NoPipeline</c>: with <c>Retry</c>, the forge shows no check at all on the head (none started yet, or none ever will: ADR 0123).
/// </summary>
public sealed record MissionActResponse(bool Allowed, string? Refusal, IReadOnlyList<string> Failures, bool Retry, string? Commit, bool Conflict = false, bool Held = false, bool NoPipeline = false);

/// <summary>The state of the pipeline on the commit that a mission works on, read by the control plane from the forge: <c>passing</c>, <c>failing</c>, <c>pending</c> or <c>unknown</c>.</summary>
public sealed record MissionPipelineResponse(string State, string? Commit, bool RunsAgain = false);

/// <summary>The values of the state of a pipeline on the wire, and the one mapping from what the forge says: one place for the control plane that says them and the runner that waits for them.</summary>
public static class MissionPipelineState
{
    public const string Passing = "passing";
    public const string Failing = "failing";
    public const string Pending = "pending";
    public const string Unknown = "unknown";

    public static string Of(Orchestrarr.Core.Forge.ChecksState state) => state switch
    {
        Orchestrarr.Core.Forge.ChecksState.Passing => Passing,
        Orchestrarr.Core.Forge.ChecksState.Failing => Failing,
        Orchestrarr.Core.Forge.ChecksState.Pending or Orchestrarr.Core.Forge.ChecksState.NotRun => Pending,
        _ => Unknown,
    };
}

/// <summary>The prefixes of the evidence that the runners put in a dossier and that the control plane reads back (one place, read by both sides): the tree that was built and tested in staging, the commit that a merge made, the state of a pipeline.</summary>
public static class MissionEvidence
{
    public const string ArtifactTree = "artifact:tree=";
    public const string MergeCommit = "merge:commit=";
    public const string Pipeline = "pipeline:";

    /// <summary>Written by a proof in staging of a repository that has nothing to build or run (only pipelines, for example): what was proved is said by its pipeline alone (ADR 0055).</summary>
    public const string NoBuild = "build:none";

    /// <summary>An image that the change writes, which the runner pulled and started on the staging machine and saw still running after a moment (ADR 0119): the reference follows, as <see cref="Infrastructure.ImageReference.Written"/> gives it.</summary>
    public const string ImageStarted = "image:started=";

    /// <summary>Written by a staging proof that was repaired, with the number of files: what tells the control plane that a repair was made, whatever it still holds of it.</summary>
    public const string Repair = "repair:files=";

    /// <summary>Written by a free agent that pushed its branch: the name and the commit it said it finished at. A claim, never a fact: the control plane reads the branch on the forge.</summary>
    public const string ChangeBranch = "change:branch=";

    /// <summary>The start of what the agent's side says of its own work (<c>agent:exit=0</c>, <c>agent:changed-nothing;machine-kept</c>).</summary>
    public const string AgentPrefix = "agent:";

    /// <summary>The agent pushed no branch.</summary>
    public const string ChangeNone = "change:none";

    /// <summary>
    /// Written by a staging proof that stopped before building because of something that no work of an agent mends in this world: the pull request conflicts with the base branch, or it moved since the maintainer approved it. The
    /// control plane ends the problem at once, without the controller and without a send-back (the next problem on the repository goes on); what a conflict needs is a new pull request from the bot or the maintainer.
    /// </summary>
    public const string Refused = "refused:";

    public const string RefusedConflict = Refused + "conflict";

    public const string RefusedMoved = Refused + "moved";

    /// <summary>
    /// Written by the Git world when it stopped waiting before the merge because the forge showed no check at all on the head of the pull request for the time a pipeline is given to start (ADR 0123): nothing was merged, and
    /// waiting longer mends nothing. A claim of the runner: what the control plane does with it is to ask a person, with the reason said.
    /// </summary>
    public const string PipelineNeverStarted = Pipeline + "never-started";

    /// <summary>The step of a release that deploys, and the one that verifies it: what the runner of the release writes, and the control plane reads, as <c>step:exit=N:sha256=…</c>.</summary>
    public const string DeployStep = "deploy";

    public const string VerifyStep = "verify";

    /// <summary>The pipeline of the release branch, for a release that it makes (ADR 0098): it failed, or published no release, and nothing new was deployed (ADR 0116).</summary>
    public const string ReleasePipelineStep = "release-pipeline";

    /// <summary>The step of a release that runs the command the repository declares to prove its deployment by its effect (<c>promote.verify</c>, CASE-18, ADR 0073): the evidence is <c>datacheck:exit=0:sha256=…</c>.</summary>
    public const string DataCheckStep = "datacheck";

    /// <summary>The steps of a release that carries data (<c>promote.backup</c> and <c>promote.restore</c>, CASE-12, ADR 0074): the backup before the deployment, the restore after it; <c>restore:none</c> says that there was nothing to load (a first deployment).</summary>
    public const string BackupStep = "backup";

    public const string RestoreStep = "restore";

    public const string RestoreNone = "restore:none";

    /// <summary>
    /// The step of a proof in staging that runs the application's checks on its unchanged base before the change (CASE-20, FR-MAN-6): what the runner writes, and the control plane reads, as <c>baseline:exit=N:sha256=…</c>. A
    /// failure of the change is the change's only when this one passed; a failure here is a recorded fact for the controller, never a reason to repair the change.
    /// </summary>
    public const string BaselineStep = "baseline";

    /// <summary>Written with the run on the unchanged base: the commit it ran on.</summary>
    public const string BaselineCommit = "baseline:commit=";

    /// <summary>
    /// The step of a free agent's work that runs the application's checks on the default branch as it is, before the agent works (FR-WLD-13): a fact of the dossier, never a reason to stop or to escalate, since on a repair a
    /// failure before is what is expected, and a pass after is consistent with a repair, never a proof on its own (FR-MAN-6, ADR 0059).
    /// </summary>
    public const string BeforeStep = "before";

    /// <summary>Written with the run before the free agent works: the commit of the default branch it ran on.</summary>
    public const string BeforeCommit = "before:commit=";

    /// <summary>The recipe of the checks that the run before the free agent ran, and the one that ran on its pushed commit: a change of recipe changes what the checks run.</summary>
    public const string BeforeKind = "before:kind=";

    public const string AfterKind = "after:kind=";

    /// <summary>Whether the checks before the free agent worked and the ones on its commit ran different recipes (a manifest added or replaced): then a pass after says nothing of the failure before.</summary>
    public static bool RecipeChanged(IEnumerable<string>? evidence)
    {
        var said = (evidence ?? []).ToList();
        var before = said.FirstOrDefault(entry => entry.StartsWith(BeforeKind, StringComparison.Ordinal))?[BeforeKind.Length..];
        var after = said.FirstOrDefault(entry => entry.StartsWith(AfterKind, StringComparison.Ordinal))?[AfterKind.Length..];
        return before is not null && after is not null && !string.Equals(before, after, StringComparison.Ordinal);
    }

    /// <summary>Whether the run before the free agent worked ran out of time: it says nothing of the repair, neither way.</summary>
    public static bool BeforeTimedOut(IEnumerable<string>? evidence) => (evidence ?? []).Any(entry => entry.StartsWith($"{BeforeStep}:exit=timeout", StringComparison.Ordinal));

    /// <summary>Whether the runner says that the application's checks passed on the unchanged base of a pull request (true), failed there (false), or did not run them (null).</summary>
    public static bool? BaselineHeld(IEnumerable<string>? evidence) => StepHeld(evidence, BaselineStep);

    /// <summary>Whether the runner says that the application's checks passed on the default branch before a free agent's change (true), failed there (false), or did not run them (null).</summary>
    public static bool? BeforeHeld(IEnumerable<string>? evidence) => StepHeld(evidence, BeforeStep);

    private static bool? StepHeld(IEnumerable<string>? evidence, string step) =>
        (evidence ?? []).Select(entry => entry.Split(":sha256=")[0]).FirstOrDefault(entry => entry.StartsWith($"{step}:exit=", StringComparison.Ordinal)) is { } found
            ? found.EndsWith(":exit=0", StringComparison.Ordinal)
            : null;

    /// <summary>The evidence of one step that a runner ran (a build, the base, a deployment, a verification), read by <see cref="ReleaseVerified"/>, <see cref="ReleaseFailureOf"/> and <see cref="BaselineHeld"/>: one format, here. A step that ran out of time failed, written <c>exit=timeout</c>, whatever its exit code says.</summary>
    public static string StepExit(string step, int exitCode, bool timedOut, string outputDigest) =>
        $"{step}:exit={(timedOut ? "timeout" : exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture))}:sha256={outputDigest}";

    /// <summary>
    /// The step of a release that the runner itself says failed (the deployment or the verification ended with an exit code that is not 0: <c>deploy:exit=1</c>), or null. A claim of failure can only stop work: a release whose
    /// runner says its deployment did not complete is never granted, whatever answers on the health route (the version before it may still be running there, CASE-06).
    /// </summary>
    public static string? ReleaseFailureOf(IEnumerable<string>? evidence) =>
        (evidence ?? []).Select(entry => entry.Split(":sha256=")[0]).FirstOrDefault(step => IsReleaseStep(step) && !step.EndsWith(":exit=0", StringComparison.Ordinal));

    private static bool IsReleaseStep(string step) => step.StartsWith($"{DeployStep}:exit=", StringComparison.Ordinal) || step.StartsWith($"{ReleasePipelineStep}:exit=", StringComparison.Ordinal) || step.StartsWith($"{VerifyStep}:exit=", StringComparison.Ordinal) || step.StartsWith($"{DataCheckStep}:exit=", StringComparison.Ordinal) || step.StartsWith($"{BackupStep}:exit=", StringComparison.Ordinal) || step.StartsWith($"{RestoreStep}:exit=", StringComparison.Ordinal);

    /// <summary>
    /// Whether the runner of a release says that the deployment and its verification passed, and that no step failed: what a grant of the release world needs, besides the facts. What the repository declares needs the runner's word too
    /// (ADR 0073, 0074): the check of the effect passed, and a deployment that carries data was backed up first and loaded again after (or had nothing to load). A runner that skipped what is declared cannot get a grant.
    /// </summary>
    public static bool ReleaseVerified(IEnumerable<string>? evidence, Applications.DeclaredCommands? declared = null)
    {
        var said = (evidence ?? []).ToList();
        bool Said(string step) => said.Exists(entry => entry.StartsWith($"{step}:exit=0:", StringComparison.Ordinal));
        return Said(DeployStep) && Said(VerifyStep)
            && (declared?.Verify is null || Said(DataCheckStep))
            && (declared?.Migrates != true || (Said(BackupStep) && (Said(RestoreStep) || said.Contains(RestoreNone))))
            && ReleaseFailureOf(said) is null;
    }

    /// <summary>
    /// The work could not be done for a cause outside the change (ADR 0110): what a developer would simply try again without touching the code. A claim of the runner, like every marker: what it can do with it is to
    /// delay its own work a bounded number of times, never to widen a power. A fixed word follows, never free text.
    /// </summary>
    public const string Infrastructure = "infrastructure:";

    /// <summary>The forge made no credential to push the agent's branch now.</summary>
    public const string InfrastructureCredential = Infrastructure + "push-credential";

    /// <summary>The repository could not be fetched on the staging machine.</summary>
    public const string InfrastructureFetch = Infrastructure + "fetch";

    /// <summary>The image of the agent could not be made on the staging machine.</summary>
    public const string InfrastructureAgentImage = Infrastructure + "agent-image";

    /// <summary>The staging machine did not take what the runner placed on it.</summary>
    public const string InfrastructureMachine = Infrastructure + "machine";

    /// <summary>What a marker of an infrastructure fault says failed, or null when the dossier holds none. Only the fixed words are read.</summary>
    public static string? InfrastructureOf(IEnumerable<string>? evidence) =>
        (evidence ?? []).FirstOrDefault(entry => entry is InfrastructureCredential or InfrastructureFetch or InfrastructureAgentImage or InfrastructureMachine)?[Infrastructure.Length..];

    /// <summary>The reason written by a refusal marker of a dossier, or null when the dossier holds none.</summary>
    public static string? RefusalOf(IEnumerable<string> evidence) => evidence.FirstOrDefault(entry => entry is RefusedConflict or RefusedMoved);
}

/// <summary>What the gateway answers when it opened the pull request that carries a repair: the head of the new branch, or why it did not.</summary>
public sealed record MissionPullRequestResponse(bool Opened, int Number, string? Commit, string? Refusal, string? From = null);

/// <summary>What a runner hands over. A value that is missing is a refusal on the control plane's side, whatever the runner sends.</summary>
public sealed record MissionHandOver(string? Claim, string? WhatChangedAndWhy, IReadOnlyList<string>? EvidenceDigests, IReadOnlyList<string>? OpenPoints, bool Complex, string? ComplexReason, string? Commit, string? Branch = null,
    string? PipelineJustification = null, IReadOnlyList<string>? Findings = null);

/// <summary>The runner asks, before it proves a branch, whether the control plane would accept it (ADR 0081): the branch and the commit it finished at.</summary>
public sealed record BranchCheckRequest(string Branch, string Commit);

/// <summary>What the control plane says of a branch: null when it can be read as it is, else the reason in words for the agent.</summary>
public sealed record BranchCheckResponse(string? Refusal);

/// <summary>
/// What the act gateway answers to a staging runner that asks for the credential of its free agent (ADR 0057): the token, until when it is valid and what it may do, or why none is given. The runner asks again before it expires; a
/// refusal then (the stop, a withdrawn approval, an expired mandate) takes the credential away from the agent.
/// </summary>
/// <c>Retry</c> says that the act was authorised and only the forge did not make the credential now: the one in place is kept and the runner asks again later.
public sealed record PushCredentialResponse(bool Allowed, string? Refusal, string? Token, DateTimeOffset? ExpiresAt, IReadOnlyList<string> Permissions, bool Retry = false);
