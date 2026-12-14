using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

/// <summary>A plan that aims further than the powers reach is cut before the approval is made for it, and the audit trail says so (ADR 0091).</summary>
public sealed class PlanCutTests
{
    [Fact]
    public async Task A_plan_that_aims_too_far_is_cut_and_the_trail_says_it_while_one_that_fits_is_left_as_it_is()
    {
        var audit = new Trail();
        var plan = Plan(World.Staging, World.Git, World.Release);

        var cut = await PlanEndpoints.FittedAsync(plan, World.Staging, "p-1", audit);
        var whole = await PlanEndpoints.FittedAsync(plan, World.Release, "p-2", audit);

        cut!.Steps.Select(step => step.World).Should().Equal(World.Staging);
        whole.Should().BeSameAs(plan);
        audit.Events.Should().ContainSingle().Which.Should().StartWith($"{MissionAuditEvents.LeadPlanned} p-1 ").And.Contain("cut at the Staging world");
    }

    [Fact]
    public async Task A_plan_that_does_not_start_where_the_work_starts_is_refused_and_the_trail_says_why()
    {
        var audit = new Trail();

        var refused = await PlanEndpoints.FittedAsync(Plan(World.Git, World.Release), World.Release, "p-1", audit);

        refused.Should().BeNull();
        audit.Events.Should().ContainSingle().Which.Should().StartWith($"{MissionAuditEvents.LeadRefused} p-1 ").And.Contain("starts in the Git world");
    }

    private static LeadPlan Plan(params World[] worlds) => new([.. worlds.Select(world => new PlannedStep(world, $"Do only the {world} part."))], false, null, ["because"]);

    private sealed class Trail : IMissionAudit
    {
        public List<string> Events { get; } = [];

        public ValueTask<bool> RecordAsync(string eventName, string subject, string? detail, CancellationToken cancellationToken)
        {
            Events.Add($"{eventName} {subject} {detail}");
            return ValueTask.FromResult(true);
        }
    }
}
