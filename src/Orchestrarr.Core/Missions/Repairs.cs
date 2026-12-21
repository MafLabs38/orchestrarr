using System.Collections.Concurrent;

namespace Orchestrarr.Core.Missions;

/// <summary>A repair that a staging runner made and handed over, waiting for the gateway to put it in a pull request.</summary>
public sealed record PendingRepair(string OriginalHead, PendingBranch Branch);

/// <summary>
/// The branch of a worker agent that says it has finished (ADR 0048), as the control plane read it on the forge: its name, the commit it was audited at, the paths it changes and what the controller reads of it. The pull request
/// is opened from this branch at this commit and from nothing else.
/// </summary>
public sealed record PendingBranch(string Name, string Sha, IReadOnlyList<string> Paths, string Reading, string? PullRequestReading = null);

/// <summary>The pull request that carries a repair: once it exists, it is the one that the Git and release worlds are about, and the pull request it replaces is only where the problem started.</summary>
public sealed record FixPullRequest(int Number, string Head, string OriginalHead);

/// <summary>What the control plane holds of the repair of one problem: the audited branch, and the pull request that the gateway opened from it.</summary>
public sealed record HeldRepair(PendingRepair? Pending, FixPullRequest? Fix);

/// <summary>
/// Where the repairs are kept (ADR 0044). Only the control plane writes it, with what it read on the forge or did itself. A read that fails throws: it is never answered as "nothing is held".
/// </summary>
public interface IRepairStore
{
    HeldRepair? Get(string problemId);

    void Write(string problemId, HeldRepair repair);

    void Remove(string problemId);

    IReadOnlyList<(string ProblemId, HeldRepair Repair)> All();
}

/// <summary>The repairs of a control plane that has no storage: lost at a restart.</summary>
public sealed class InMemoryRepairStore : IRepairStore
{
    private readonly ConcurrentDictionary<string, HeldRepair> _held = new(StringComparer.Ordinal);

    public HeldRepair? Get(string problemId) => _held.GetValueOrDefault(problemId);

    public void Write(string problemId, HeldRepair repair) => _held[problemId] = repair;

    public void Remove(string problemId) => _held.TryRemove(problemId, out _);

    public IReadOnlyList<(string ProblemId, HeldRepair Repair)> All() => [.. _held.Select(held => (held.Key, held.Value))];
}
