using Microsoft.Extensions.Time.Testing;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

public sealed class ApprovalTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero));

    private static PlanEntry Entry(string problem = "problem-1") => new(problem, "shop", "deprecated-dependency", "Replace the removed method", ["example/shop"], World.Git, new MissionBudget(20, 3, 50), new Validation("alice"), new DateTimeOffset(2026, 12, 4, 8, 0, 0, TimeSpan.Zero));

    [Fact]
    public void An_approval_says_what_the_entry_asks_no_more_who_approved_and_until_when()
    {
        var entry = Entry();

        var approval = Approval.For(entry, "alice", "approval-1", _time.GetUtcNow(), TimeSpan.FromHours(2));

        approval.Should().BeEquivalentTo(new Approval("approval-1", "problem-1", "shop", ["example/shop"], World.Git, new MissionBudget(20, 3, 50), _time.GetUtcNow(), _time.GetUtcNow().AddHours(2), "alice", Approval.DefaultMaxMandates));
    }

    [Fact]
    public void The_prepared_approvals_give_nothing_for_an_entry_nobody_validated_and_the_latest_for_one_that_was()
    {
        var ids = 0;
        var approvals = new PreparedApprovals(_time, () => $"approval-{++ids}", TimeSpan.FromHours(2));

        approvals.For(Entry()).Should().BeNull("a validation that was not made is no approval");
        approvals.Prepare(Entry(), "alice");
        approvals.Prepare(Entry(), "bob");

        approvals.For(Entry())!.Approver.Should().Be("bob", "the latest validation is the one that counts");
        approvals.For(Entry())!.Id.Should().Be("approval-2");
        approvals.For(Entry("problem-2")).Should().BeNull("an approval is for one problem");
    }
}
