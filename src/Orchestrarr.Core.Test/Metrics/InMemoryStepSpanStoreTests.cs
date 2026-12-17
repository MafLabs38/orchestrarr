using Orchestrarr.Core.Metrics;

namespace Orchestrarr.Core.Test.Metrics;

public sealed class InMemoryStepSpanStoreTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    private static StepSpan Begun(string step, double minutes) => new("p-1", "m-1", "Staging", "CiRed", "o/shop", step, T0.AddMinutes(minutes), null, StepOutcomes.Running);

    [Fact]
    public void A_step_begins_ends_and_is_abandoned_when_it_begins_again_like_the_file_does()
    {
        var store = new InMemoryStepSpanStore();
        store.Begin(Begun("agent", 0));
        store.Begin(Begun("agent", 30));
        store.End("m-1", "agent", T0.AddMinutes(50), "done").Should().BeTrue();
        store.End("m-1", "agent", T0.AddMinutes(60), "done").Should().BeFalse();

        store.Since(T0.AddHours(-1)).Select(span => (span.EndedAt, span.Outcome)).Should().Equal((T0.AddMinutes(30), "abandoned"), (T0.AddMinutes(50), "done"));
    }

    [Fact]
    public void The_period_keeps_what_ended_in_it_and_what_is_open_and_an_end_is_never_before_the_start()
    {
        var store = new InMemoryStepSpanStore();
        store.Begin(Begun("fetch", -600));
        store.End("m-1", "fetch", T0.AddMinutes(-590), "done");
        store.Begin(Begun("proof", 10));
        store.End("m-1", "proof", T0, "failed");
        store.Begin(Begun("agent", 0));

        var spans = store.Since(T0.AddHours(-1));

        spans.Select(span => span.Step).Should().BeEquivalentTo("proof", "agent");
        spans.Single(span => span.Step == "proof").EndedAt.Should().Be(T0.AddMinutes(10));
    }
}
