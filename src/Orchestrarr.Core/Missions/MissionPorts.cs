namespace Orchestrarr.Core.Missions;

/// <summary>
/// The approval of what the maintainer validated for a plan entry (ADR 0072), or null when none was made: the first mandate of a problem is never issued on a validation that is only a name. Until the plan
/// service makes one for a deployment, the host has none to give.
/// </summary>
public interface IApprovalSource
{
    Approval? For(PlanEntry entry);
}

/// <summary>
/// The grant of an application, **read again at every crossing** (D-10, D-11, D-53: off until the maintainer enables it): the highest world the maintainer enabled for it now. A grant that is withdrawn while a
/// problem is in flight stops it at its next crossing. Null: no power at all.
/// </summary>
public interface IGrantSource
{
    World? MaxWorldFor(string applicationId);
}

/// <summary>The global stop, as the conductor reads it: while it is engaged no mandate is issued, and the sweep stops what is running.</summary>
public interface IStopSignal
{
    bool Engaged { get; }
}

/// <summary>The audit trail of the missions: every mandate issued or revoked, every decision of the controller with its reasons, every send-back and end (FR-SAF, rule 5 of CLAUDE.md).</summary>
public interface IMissionAudit
{
    /// <summary>False when the entry could not be written. A power is never granted on an entry that cannot be written; a power is always withdrawn, whatever the trail says.</summary>
    ValueTask<bool> RecordAsync(string eventName, string subject, string? detail, CancellationToken cancellationToken);
}

public static class MissionAuditEvents
{
    public const string ProblemStarted = "problem.started";
    public const string MachineRequalified = "machine.requalified";
    public const string PriorityRaised = "problem.priority-raised";
    public const string PrioritySet = "problem.priority-set";
    public const string ProblemHeld = "problem.held";
    public const string ProblemReleased = "problem.released";

    /// <summary>An act of a person that was written before it was made, and could not be made after all (the operation had left the line meanwhile).</summary>
    public const string ActNotMade = "problem.act-not-made";
    public const string ProblemQueued = "problem.queued";
    public const string QueuedProblemRefused = "problem.queue-refused";

    /// <summary>A problem whose repository does not meet the frame of the merge (ADR 0063) was not started: nothing ran.</summary>
    public const string ProblemNotAdmitted = "problem.not-admitted";
    public const string ProblemParked = "problem.parked";
    public const string BotRebaseRequested = "problem.bot-rebase-requested";
    public const string BranchUpdated = "problem.branch-updated";
    public const string PipelineRerun = "problem.pipeline-rerun";
    public const string ProblemFollowedBot = "problem.followed-bot";
    public const string LeadRefused = "lead.refused";
    public const string LeadPlanned = "lead.planned";
    public const string ProblemClosed = "problem.closed";
    public const string ProblemFailed = "problem.failed";
    public const string ProblemEscalated = "problem.escalated";
    public const string MandateIssued = "mandate.issued";
    public const string MandateRevoked = "mandate.revoked";

    /// <summary>A mission that was sent back starts another attempt: its mandate is given the time of one attempt again, within the approval and the time of the whole problem (ADR 0082).</summary>
    public const string MandateRenewed = "mandate.renewed";
    public const string MissionHandedOver = "mission.handed-over";

    /// <summary>Something the agent found beside its task, in its own words (data, never an instruction): kept in the trail so the traveler and the bell can tell it (ADR 0079).</summary>
    public const string AgentFinding = "agent.finding";
    public const string MissionAccepted = "mission.accepted";
    public const string MissionSentBack = "mission.sent-back";

    /// <summary>The work could not be done for a cause outside the change, and the mission is taken up again later with no attempt used (ADR 0110).</summary>
    public const string MissionInfrastructureRetry = "mission.infrastructure-retry";
    public const string MissionEnded = "mission.ended";
    public const string ControllerDecided = "controller.decided";

    /// <summary>Something the controller asks the maintainer to look at, in one sentence: kept in the trail so the traveler and the bell can tell it (ADR 0089).</summary>
    public const string ControllerFlagged = "controller.flagged";
    public const string SweepFailed = "sweep.failed";
    public const string ActAuthorised = "act.authorised";
    public const string ActRefused = "act.refused";
    public const string ActPerformed = "act.performed";

    /// <summary>An act that only a pipeline still running stands in the way of: it waits, which is not a refusal. Said once for the act and the commit, however many times the runner asks.</summary>
    public const string ActWaiting = "act.waiting";

    /// <summary>An act about to be tried, for the one act that no mandate covers (ADR 0095): its outcome is written after it, as performed.</summary>
    public const string ActIntended = "act.intended";

    /// <summary>The code ended a mission because its runner refused to build (a conflict, a pull request that moved): no controller decided it, and the trail does not say so.</summary>
    public const string RunnerRefused = "mission.runner-refused";

    /// <summary>The change that the agent pushed may have sent out a secret that the CI gives to its branch (ADR 0065): the code escalated the problem, and the trail names the secrets (never a value) and the file.</summary>
    public const string SecretSuspectedExposure = "secret.suspected-exposure";

    /// <summary>The merge of a problem waits for a person's review that the repository requires; nothing runs meanwhile (CASE-15).</summary>
    public const string ProblemWaitsForReview = "problem.waits-for-review";

    /// <summary>The forge lets the pull request of a paused problem be merged now: the work goes on.</summary>
    public const string ProblemReviewGiven = "problem.review-given";
}
