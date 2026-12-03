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
