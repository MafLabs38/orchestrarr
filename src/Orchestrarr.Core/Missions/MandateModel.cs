namespace Orchestrarr.Core.Missions;

/// <summary>Who issued a mandate: the first one of a problem comes from the plan; the next ones only from the controller's decision (ADR 0031). A system rule issues the baseline mission of a staging.</summary>
public enum MandateSource
{
    PlanValidation,
    Controller,
    SystemRule,
}

/// <summary>
/// The permission to do one mission in one world (FUNCTIONAL 5.5, ADR 0031): where, which acts, which frame, which budget, until when. It is **bound to one runner and one
/// world** and used once (the mission it is for moves on). It cannot be widened by its holder: a change of scope is a new mandate. It is a stored record, not a signed document (ADR 0072).
/// </summary>
public sealed record Mandate(
    string Id,
    string MissionId,
    string ProblemId,
    World World,
    string RunnerId,
    IReadOnlyList<GatedAct> Acts,
    MissionFrame Frame,
    MissionBudget Budget,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    MandateSource Source,
    string ApprovalId,
    string ApplicationId);
