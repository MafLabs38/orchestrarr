using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

public sealed class ProblemPlanningTests
{
    [Fact]
    public void The_global_stop_abandons_what_is_planned_and_a_validation_made_after_it_plans_as_usual()
    {
        var planning = new ProblemPlanning();
        var before = planning.Abandoned;
        before.IsCancellationRequested.Should().BeFalse();

        planning.Abandon();

        // a validation that began before the stop is abandoned, and stays so once the stop is released: it does not start again by itself
        before.IsCancellationRequested.Should().BeTrue();
        planning.Abandoned.IsCancellationRequested.Should().BeFalse("what is validated after the stop is not abandoned");
    }
}
