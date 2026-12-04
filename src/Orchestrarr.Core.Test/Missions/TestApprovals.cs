using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

/// <summary>The approvals of the tests: one is made for each plan entry the conductor asks about, by a different account, and a test can narrow or change what it says to make it differ from the entry.</summary>
internal sealed class TestApprovals(TimeProvider time) : IApprovalSource
{
    private int _operators;

    /// <summary>False: no approval is given for any entry.</summary>
    public bool Issue { get; set; } = true;

    /// <summary>Changes the approval before it is given, to make it narrower or different from the plan entry.</summary>
    public Func<Approval, Approval>? Adjust { get; set; }

    public TimeSpan Lifetime { get; set; } = TimeSpan.FromHours(2);

    public Approval? For(PlanEntry entry)
    {
        if (!Issue)
        {
            return null;
        }
        var approval = Approval.For(entry, $"alice-{Interlocked.Increment(ref _operators)}", Guid.NewGuid().ToString("N"), time.GetUtcNow(), Lifetime);
        return Adjust?.Invoke(approval) ?? approval;
    }
}
