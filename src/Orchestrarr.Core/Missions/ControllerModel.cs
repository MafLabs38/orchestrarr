namespace Orchestrarr.Core.Missions;

/// <summary>What a mission hands over (FR-MIS-1): the claim, what changed and why, the evidence by digest, and the complexity mark with its reason. The controller reads it as **untrusted data**. **The commit is the one that the world before produced and that the next world acts on**, and the source reads the same one from the forge: for a merge that deploys, the head of the pull request's branch that the controller read (a deployment of what is already merged would name the commit that the merge produced on the base branch, and that case is not built); a dossier names one commit, so a deployment on a second repository of the same problem is refused today; whether a mission has one repository or several is R-58-163, for the maintainer.</summary>
public sealed record Dossier(
    string MissionId,
    string Claim,
    string WhatChangedAndWhy,
    IReadOnlyList<string> EvidenceDigests,
    IReadOnlyList<string> OpenPoints,
    bool Complex,
    string? ComplexReason,
    string? Commit = null,
    string? PipelineJustification = null,
    IReadOnlyList<string>? Findings = null);

public enum ControllerDecisionKind
{
    Grant,
    SendBack,
    End,
    Escalate,
}

/// <summary>The controller's verdict (FR-CTL-4): grant the next mandate, send the mission back with remarks, end it, or escalate to the maintainer, always with reasons.</summary>
public sealed record ControllerDecision(ControllerDecisionKind Kind, IReadOnlyList<string> Reasons, string? Remarks)
{
    /// <summary>One sentence the controller wants the maintainer to read, whatever it decides (ADR 0089): told in the bell, acted on by nobody. None, most of the time.</summary>
    public string? Flag { get; init; }

    /// <summary>A decision without reasons is not accepted; a send-back without remarks is of no use to the worker.</summary>
    public bool IsWellFormed => Reasons.Count > 0 && (Kind != ControllerDecisionKind.SendBack || !string.IsNullOrWhiteSpace(Remarks));
}

/// <summary>
/// What the controller is allowed to do with the world a plan allows (FR-CTL-5): it cannot grant a world the plan does not reach, and it never waives a check of the code.
/// </summary>
public static class ControllerLimits
{
    public static bool MayGrant(ControllerDecision decision, World nextWorld, World? highestAllowed, IReadOnlyList<PreconditionFailure> failures)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(failures);
        return decision.IsWellFormed
            && decision.Kind == ControllerDecisionKind.Grant
            && failures.Count == 0
            && highestAllowed is { } highest
            && nextWorld <= highest;
    }
}
