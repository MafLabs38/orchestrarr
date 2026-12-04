using System.Collections.Concurrent;

namespace Orchestrarr.Core.Missions;

/// <summary>
/// What the maintainer approved for one problem (ADR 0072): the problem, the application, the one repository, the highest world, the budget, the expiry, how many mandates it may back and **who approved** (the
/// account that was signed in when the problem was validated). It is a stored record, written by the control plane when the maintainer validates the row, and every mandate of the problem falls inside it.
/// </summary>
public sealed record Approval(
    string Id,
    string ProblemId,
    string ApplicationId,
    IReadOnlyList<string> Repositories,
    World MaxWorld,
    MissionBudget Budget,
    DateTimeOffset IssuedAt, // written by the control plane (now): never read from outside, so it is not checked, only the expiry is
    DateTimeOffset ExpiresAt,
    string Approver,
    int MaxMandates = Approval.DefaultMaxMandates)
{
    /// <summary>How many mandates one approval may back, whatever the loop allows.</summary>
    public const int DefaultMaxMandates = 8;

    /// <summary>The approval of a plan entry as the maintainer validated it: no more than the entry asks.</summary>
    public static Approval For(PlanEntry entry, string approver, string id, DateTimeOffset now, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new Approval(id, entry.ProblemId, entry.ApplicationId, entry.Repositories, entry.MaxWorld, entry.Budget, now, now + lifetime, approver);
    }
}

/// <summary>
/// The approvals that were made for the plan entries that are about to start, kept for the conductor, which reads them under its lock. The sandbox, the demo and the tests make theirs here; a deployment has no
/// source yet, so none is given and no real mandate is issued.
/// </summary>
public sealed class PreparedApprovals(TimeProvider time, Func<string> newId, TimeSpan lifetime) : IApprovalSource
{
    private readonly ConcurrentDictionary<string, Approval> _prepared = new(StringComparer.Ordinal);

    /// <summary>The approval of this entry, by this account, which starts now and lasts as long as this source was told.</summary>
    public Approval Prepare(PlanEntry entry, string approver)
    {
        var approval = Approval.For(entry, approver, newId(), time.GetUtcNow(), lifetime);
        _prepared[entry.ProblemId] = approval;
        return approval;
    }

    public Approval? For(PlanEntry entry) => _prepared.GetValueOrDefault(entry.ProblemId);
}
