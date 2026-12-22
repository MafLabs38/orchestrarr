namespace Orchestrarr.Core.Missions;

/// <summary>
/// The paths that no mission may touch whatever the settings say: the files that decide who must review (<c>CODEOWNERS</c>), the submodule list that CI checks out, where the dependency bot fetches from (its registries are what
/// <c>.npmrc</c> is to a package manager), the encrypted files and the environment files. **The pipelines are not in the floor** (the maintainer, 2026-11-26, ADR 0055): every operation may change them when its change needs it (the maintainer,
/// 2026-12-19), under the guard of <see cref="PipelineChanges"/>. One list, for the conductor's options and for the authority's floor.
/// </summary>
public static class ForbiddenPathsDefaults
{
    public static IReadOnlyList<string> Floor { get; } =
    [
        "CODEOWNERS", "docs/CODEOWNERS", ".github/CODEOWNERS", ".github/dependabot.yml", ".github/dependabot.yaml", ".gitmodules", "**/*.enc.*", "**/.env*",
        // What instructs an agent of the forge, and the repository's settings as code: beside the pipelines in .github, never maintenance
        ".github/copilot-instructions.md", ".github/instructions/**", ".github/prompts/**", ".github/agents/**", ".github/chatmodes/**", ".github/settings.yml",
    ];
}

/// <summary>The rule that a problem is on exactly one repository (D-95, ADR 0041), under one name: the authority, the verifier and the conductor all make this same check.</summary>
public static class OneRepository
{
    public static bool Is(IReadOnlyList<string> repositories)
    {
        ArgumentNullException.ThrowIfNull(repositories);
        return repositories.Count == 1;
    }
}

/// <summary>What bounds a mission: the repository it may touch (**exactly one**, ADR 0041; a list so that the wire format does not change), the paths it may never touch (pipelines, secrets) and the place it works in (a staging slot, an environment, a branch prefix).</summary>
public sealed record MissionFrame(IReadOnlyList<string> Repositories, IReadOnlyList<string> ForbiddenPaths, string Place);

/// <summary>Time, attempts and turns, never money: the model is the maintainer's subscription (ADR 0036).</summary>
public sealed record MissionBudget(int MaxMinutes, int MaxAttempts, int MaxTurns)
{
    public bool IsValid => MaxMinutes > 0 && MaxAttempts > 0 && MaxTurns > 0;
}

/// <summary>Where a mission is (FUNCTIONAL 5.3). A mission that ended never starts again: a new mandate makes a new mission.</summary>
public enum MissionState
{
    Proposed,
    Mandated,
    Running,
    HandingOver,
    Accepted,
    Ended,
}

/// <summary>How a mission ended. A mission that ends always leaves a dossier and the system in a known state.</summary>
public enum MissionEnd
{
    Done,

    /// <summary>Done, and the worker agent marked it complex: the maintainer is asked to try the application.</summary>
    DoneComplex,

    /// <summary>The mission could not be finished in its budget: nothing half-merged, nothing half-deployed.</summary>
    Failed,

    /// <summary>The kill switch, a revoked mandate or the budget stopped it.</summary>
    Stopped,

    /// <summary>The controller ended it.</summary>
    Refused,
}

/// <summary>Work in one world. The objective says what must be true at the end, never how to get there (FR-MIS-2). The instruction is what the lead agent wrote for the worker of this world (ADR 0046): text of an agent that read untrusted data, kept apart from the objective, which the control plane states itself.</summary>
public sealed record Mission(
    string Id,
    string ProblemId,
    string ApplicationId,
    World World,
    string Objective,
    MissionFrame Frame,
    MissionBudget Budget,
    MissionState State,
    string? MandateId = null,
    int SendBacks = 0,
    MissionEnd? End = null,
    string? EndReason = null,
    string? Instruction = null,
    int InfrastructureRetries = 0,
    DateTimeOffset? NotBefore = null)
{
    /// <summary>How many times the mission went back to its worker, whatever sent it there: the pass that a runner is offered is counted with it.</summary>
    public int Passes => SendBacks + InfrastructureRetries;

    public bool IsOver => State is MissionState.Accepted or MissionState.Ended;
}

/// <summary>What happens to a mission.</summary>
public enum MissionEvent
{
    MandateIssued,
    Started,
    HandedOver,
    Granted,
    SentBack,
    EndedByController,
    BudgetExhausted,
    Stopped,
    MandateExpired,

    /// <summary>The work could not be done for a cause outside the change (ADR 0110): the mission is taken up again later, and no attempt is used.</summary>
    RetriedAfterInfrastructure,
}

/// <summary>The result of an event: the new mission, or the reason why the event is not allowed in this state.</summary>
public sealed record MissionTransition(Mission? Mission, string? Refusal)
{
    public bool Allowed => Mission is not null;
}
