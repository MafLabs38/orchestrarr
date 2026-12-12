using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>The text of the workflows that an agent's branch touches, which the policy reads as YAML (ADR 0055, ADR 0057): so that a change is judged on what it adds, not on what the repository already held.</summary>
internal static class RepairBase
{
    /// <summary>
    /// What the control plane reads of an agent's branch on the forge, the way the hand-over and the check before it both do: whether the branch is at the commit that was said, and the change against the default branch.
    /// The change is null when the branch is not at that commit or cannot be read.
    /// </summary>
    internal static async Task<(bool AtCommit, BranchChange? Change)> ReadBranchAsync(IBranchSource branches, IDefaultBranchSource defaults, string repository, string branch, string commit, CancellationToken cancellationToken)
    {
        var atCommit = string.Equals(await branches.HeadOfAsync(repository, branch, cancellationToken), commit, StringComparison.Ordinal);
        var current = atCommit ? await defaults.ReadAsync(repository, cancellationToken) : null;
        return (atCommit, current is null ? null : await branches.CompareAsync(repository, current.Branch, commit, cancellationToken));
    }

    /// <summary>
    /// What a pull request changes against the default branch, as its author made it (ADR 0088): the controller reads it beside the change of the agent, so that what the agent took out of it or put back, which the change
    /// against the default branch cannot show, is in front of it. Null when the forge cannot say.
    /// </summary>
    internal static async Task<BranchChange?> ReadPullRequestAsync(IBranchSource branches, IDefaultBranchSource defaults, string repository, string head, CancellationToken cancellationToken) =>
        await defaults.ReadAsync(repository, cancellationToken) is { } current ? await branches.CompareAsync(repository, current.Branch, head, cancellationToken) : null;

    /// <summary>
    /// The texts of the workflows that a free agent's branch touches, at the merge base and at the commit it finished at (ADR 0057), for <see cref="ChangePolicy.Refusal"/> to read them as YAML: a workflow that the base does not
    /// hold is new (no text before), and one that could not be read has no text (null), which the policy refuses.
    /// </summary>
    internal static async Task<(IReadOnlyDictionary<string, string?> Before, IReadOnlyDictionary<string, string?> After)> WorkflowsAsync(IBranchSource branches, string repository, BranchChange change, string commit, CancellationToken cancellationToken)
    {
        var before = new Dictionary<string, string?>(StringComparer.Ordinal);
        var after = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var path in change.Files.Select(file => file.Path).Where(path => ChangePolicy.IsPlainPath(path) && WorkflowStructure.IsWorkflow(path)).Distinct(StringComparer.Ordinal).Take(ChangePolicy.MaxFiles))
        {
            switch (await branches.FileAtAsync(repository, change.MergeBase, path, cancellationToken))
            {
                case { Exists: true, Text: { } text }:
                    before[path] = text;
                    break;
                case { Exists: false }:
                    break;
                default:
                    before[path] = null;
                    break;
            }
            after[path] = await branches.FileAtAsync(repository, commit, path, cancellationToken) is { Exists: true, Text: { } now } ? now : null;
        }
        return (before, after);
    }
}
