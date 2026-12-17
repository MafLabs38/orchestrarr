using Orchestrarr.Core.Metrics;

namespace Orchestrarr.Storage.Test;

public sealed class SqliteStepSpanStoreTests : IDisposable
{
    private readonly TempDatabase _file = new();
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    public void Dispose() => _file.Dispose();

    private static StepSpan Begun(string mission, string step, double minutes) =>
        new("p-1", mission, "Staging", "CiRed", "o/shop", step, T0.AddMinutes(minutes), null, StepOutcomes.Running);

    [Fact]
    public void A_step_that_begins_is_running_and_one_that_ends_has_its_end_and_outcome_and_they_survive_a_restart()
    {
        var store = new SqliteStepSpanStore(_file.Open());
        store.Begin(Begun("m-1", "agent", 0));
        store.Begin(Begun("m-1", "fetch", 0));
        store.End("m-1", "fetch", T0.AddMinutes(2), "done").Should().BeTrue();

        var spans = new SqliteStepSpanStore(_file.Reopen()).Since(T0.AddHours(-1));

        spans.Single(span => span.Step == "fetch").Should().Match<StepSpan>(span => span.EndedAt == T0.AddMinutes(2) && span.Outcome == "done" && span.Kind == "CiRed" && span.Repository == "o/shop" && span.World == "Staging");
        spans.Single(span => span.Step == "agent").Should().Match<StepSpan>(span => span.IsRunning && span.Outcome == "running");
    }

    [Fact]
    public void A_step_that_began_more_than_thirty_one_days_before_a_new_one_is_forgotten()
    {
        var store = new SqliteStepSpanStore(_file.Open());
        store.Begin(Begun("m-old", "agent", 0));
        store.Begin(Begun("m-new", "agent", 32 * 24 * 60));

        store.Since(T0.AddDays(-60)).Select(span => span.MissionId).Should().Equal("m-new");
    }

    [Fact]
    public void A_step_that_begins_again_closes_the_one_that_was_left_open_as_abandoned_and_ending_closes_the_newest()
    {
        var store = new SqliteStepSpanStore(_file.Open());
        store.Begin(Begun("m-1", "agent", 0));
        store.Begin(Begun("m-1", "agent", 30));

        store.End("m-1", "agent", T0.AddMinutes(50), "done").Should().BeTrue();

        store.Since(T0.AddHours(-1)).Select(span => (span.StartedAt, span.EndedAt, span.Outcome)).Should().Equal((T0, T0.AddMinutes(30), "abandoned"), (T0.AddMinutes(30), T0.AddMinutes(50), "done"));
        store.End("m-1", "agent", T0.AddMinutes(60), "done").Should().BeFalse("nothing is open any more");
    }

    [Fact]
    public void A_step_never_ends_before_it_began_and_the_period_keeps_what_ended_in_it_and_what_is_open()
    {
        var store = new SqliteStepSpanStore(_file.Open());
        store.Begin(Begun("m-1", "proof", 10));
        store.End("m-1", "proof", T0, "failed");
        store.Begin(Begun("m-2", "fetch", -600));
        store.End("m-2", "fetch", T0.AddMinutes(-590), "done");
        store.Begin(Begun("m-3", "agent", -700));

        var spans = store.Since(T0.AddHours(-1));

        spans.Select(span => span.Step).Should().BeEquivalentTo("proof", "agent");
        spans.Single(span => span.Step == "proof").EndedAt.Should().Be(T0.AddMinutes(10), "the end is not earlier than the start");
    }
}
