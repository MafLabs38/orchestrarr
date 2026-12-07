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

    [Fact]
    public void A_row_is_taken_by_one_validation_only_while_it_is_being_planned()
    {
        var planning = new ProblemPlanning();
        static PlannedRow Row(string id) => new(id, "title", "DependencyUpdate", "o/shop", DateTimeOffset.UnixEpoch);

        var (firstScope, first) = planning.TryTrack([Row("p-a"), Row("p-b")]);
        var (secondScope, second) = planning.TryTrack([Row("p-b"), Row("p-c")]);

        // two validations of the same row at once (a second tab): the lead is asked once
        first.Select(row => row.ProblemId).Should().Equal("p-a", "p-b");
        second.Select(row => row.ProblemId).Should().Equal("p-c");
        planning.All().Select(row => row.ProblemId).Should().BeEquivalentTo("p-a", "p-b", "p-c");
        firstScope.Dispose();
        secondScope.Dispose();
        planning.All().Should().BeEmpty("a scope lets go of what it took");
    }
}
