using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// What the control plane keeps of the repairs (ADR 0044, ADR 0076): the branch of an agent that finished (read on the forge and checked against the policy before it is kept) and the pull request that the gateway opened for it. Kept in the
/// store of the control plane, so that a restart does not send a finished repair back to staging. A problem has one repair at a time.
/// </summary>
internal sealed class RepairRegistry(IRepairStore? repairs = null) : IProblemRestarts
{
    private readonly IRepairStore _store = repairs ?? new InMemoryRepairStore();
    // A write reads what is held first: two writes of one problem must not cross
    private readonly Lock _writing = new();

    /// <summary>Keeps the branch of an agent that finished, read from the forge: a new one replaces the old one and forgets the pull request of the old one.</summary>
    public void KeepBranch(string problemId, string originalHead, PendingBranch branch)
    {
        lock (_writing)
        {
            _store.Write(problemId, new HeldRepair(new PendingRepair(originalHead, branch), null));
        }
    }

    /// <summary>Forgets what is held of a problem's repair: a new run of it, or a staging pass that repaired nothing.</summary>
    public void Forget(string problemId)
    {
        lock (_writing)
        {
            _store.Remove(problemId);
        }
    }

    /// <summary>A problem that starts again from a new base (the integration branch turned red after its merge): the repair and the pull request held are about a change that is merged.</summary>
    public void Restarted(string problemId) => Forget(problemId);

    public PendingRepair? PendingOf(string problemId) => _store.Get(problemId)?.Pending;

    /// <summary>The pull request that the gateway opened for the repair. **Only what the control plane itself did is believed**: a runner's dossier is not a source of it. While none is held, a repair that was made is outstanding (the merge and the deployment are refused, the problem goes back).</summary>
    public FixPullRequest? FixOf(string problemId) => _store.Get(problemId)?.Fix;

    public void Opened(string problemId, int number, string head, string originalHead)
    {
        lock (_writing)
        {
            _store.Write(problemId, new HeldRepair(_store.Get(problemId)?.Pending, new FixPullRequest(number, head, originalHead)));
        }
    }

    /// <summary>The pull requests that the gateway opened, by problem: what the table must not offer as a decision of its own (a pull request that Orchestrarr opened is carried by its problem).</summary>
    public IReadOnlyList<(string ProblemId, FixPullRequest Fix)> AllFixes() => [.. _store.All().Where(held => held.Repair.Fix is not null).Select(held => (held.ProblemId, held.Repair.Fix!))];

    /// <summary>The pull request that the problem is about now: the one that carries its repair, else the one it started from.</summary>
    public (int Number, string Head)? Effective(string problemId, PlanEntry entry)
    {
        if (FixOf(problemId) is { } fix)
        {
            return (fix.Number, fix.Head);
        }
        return entry is { PullRequest: { } number, HeadSha: { } head } ? (number, head) : null;
    }
}
