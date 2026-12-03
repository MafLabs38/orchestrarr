namespace Orchestrarr.Core.Tasks;

/// <summary>
/// The closed catalogue of what a task can be (ADR 0017). There is no free command and no free prompt: a kind is a name with parameters
/// that are checked by shape, and what the agent is told is built from the kind and from templates, never from outside text.
/// </summary>
public enum TaskKind
{
    ValidatePullRequest,
    MergePullRequest,

    /// <summary>Validate the pull request in the workshop and, if it fails, let an agent try to make it pass. The result is a patch in the trace: nothing is pushed.</summary>
    RepairPullRequest,
}

/// <summary>What happened to one task. <c>DryRun</c>: it was checked in every way and written down, nothing was started.</summary>
public enum TaskResult
{
    DryRun,
    Refused,
    Skipped,

    /// <summary>The task ran and every check passed (a validation: the build and the tests are green).</summary>
    Passed,

    /// <summary>A repair worked: an agent changed the code, the runner ran the steps again on a clean checkout with exactly that patch, and they pass. The patch is in the trace; nothing was pushed.</summary>
    Repaired,

    /// <summary>The task ran and a check did not pass. It is a result, not an error: what follows for the same approval does not run.</summary>
    Failed,
}
