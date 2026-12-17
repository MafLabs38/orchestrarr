using Orchestrarr.Core.Metrics;

namespace Orchestrarr.Core.Test.Metrics;

public sealed class StepMetricsTests
{
    private static readonly DateTimeOffset To = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset From = To.AddHours(-24);

    private static StepSpan Span(string problem, string step, string world, double endedMinutesAgo, double seconds, string outcome = "done", string kind = "CiRed", string? repository = "o/shop") =>
        new(problem, null, world, kind, repository, step, To.AddMinutes(-endedMinutesAgo).AddSeconds(-seconds), To.AddMinutes(-endedMinutesAgo), outcome);

    [Theory]
    [InlineData(0.5, 3)]
    [InlineData(0.9, 5)]
    [InlineData(1.0, 5)]
    [InlineData(0.0, 1)]
    public void The_percentile_is_the_nearest_rank_of_the_sorted_values(double share, double expected) =>
        StepMetrics.Percentile([5, 1, 3, 2, 4], share).Should().Be(expected);

    [Fact]
    public void No_value_has_no_percentile()
    {
        StepMetrics.Percentile([], 0.5).Should().Be(0);
    }

    [Fact]
    public void The_steps_are_counted_and_timed_for_each_world_kind_and_step_with_the_slowest_total_first()
    {
        var spans = new[]
        {
            Span("p1", "work", "Staging", 100, 60), Span("p2", "work", "Staging", 90, 120), Span("p3", "work", "Staging", 80, 600),
            Span("p1", "judgement", "Staging", 99, 10), Span("p1", "work", "Git", 50, 30),
        };

        var report = StepMetrics.Report(spans, From, To);

        report.Steps.Select(stat => (stat.World, stat.Step)).Should().Equal(("Git", "work"), ("Staging", "work"), ("Staging", "judgement"));
        var work = report.Steps.Single(stat => stat is { World: "Staging", Step: "work" });
        (work.Count, work.P50Seconds, work.P90Seconds, work.MaxSeconds, work.TotalSeconds, Math.Round(work.MeanSeconds)).Should().Be((3, 120d, 600d, 600d, 780d, 260d));
    }

    [Fact]
    public void What_ended_before_the_period_or_after_it_is_not_counted()
    {
        var spans = new[] { Span("p1", "work", "Staging", 60 * 30, 60), Span("p2", "work", "Staging", 10, 60) };

        StepMetrics.Report(spans, From, To).Steps.Should().ContainSingle().Which.Count.Should().Be(1);
    }

    [Fact]
    public void The_cycle_time_of_a_kind_says_how_the_problems_ended()
    {
        var spans = new[]
        {
            Span("p1", "cycle", "Control", 100, 600, "closed"), Span("p2", "cycle", "Control", 90, 1200, "closed"), Span("p3", "cycle", "Control", 80, 7200, "failed"),
            Span("p4", "cycle", "Control", 70, 300, "escalated", kind: "DependencyAlert"),
        };

        var report = StepMetrics.Report(spans, From, To);

        report.Cycles.Select(stat => (stat.Kind, stat.Count, stat.Closed, stat.Failed, stat.Escalated, stat.P50Seconds, stat.MaxSeconds)).Should().Equal(("CiRed", 3, 2, 1, 0, 1200d, 7200d), ("DependencyAlert", 1, 0, 0, 1, 300d, 300d));
        report.Steps.Should().BeEmpty("the whole cycle is not a step of the cycle");
    }

    [Fact]
    public void The_series_has_one_point_for_each_bucket_and_puts_each_problem_in_the_bucket_of_its_end()
    {
        var spans = new[] { Span("p1", "cycle", "Control", 1, 600, "closed"), Span("p2", "cycle", "Control", 2, 1800, "failed"), Span("p3", "cycle", "Control", 24 * 60 - 1, 60, "closed") };

        var report = StepMetrics.Report(spans, From, To);

        report.Series.Should().HaveCount(StepMetrics.Buckets);
        report.BucketSeconds.Should().Be(3600);
        report.Series[^1].Should().Match<SeriesPoint>(point => point.Closed == 1 && point.NotClosed == 1 && Math.Abs(point.P50Seconds - 600) < 0.5);
        report.Series[0].Closed.Should().Be(1);
        report.Series[1].Closed.Should().Be(0);
    }

    [Fact]
    public void What_is_running_is_listed_with_how_long_longest_first_and_the_whole_cycle_is_not_a_step()
    {
        var spans = new[]
        {
            new StepSpan("p1", "m1", "Staging", "CiRed", "o/shop", "agent", To.AddMinutes(-40), null, "running"),
            new StepSpan("p2", "m2", "Git", "CiRed", "o/shop", "pipeline-wait", To.AddMinutes(-5), null, "running"),
            new StepSpan("p1", null, "Control", "CiRed", "o/shop", "cycle", To.AddMinutes(-90), null, "running"),
        };

        var running = StepMetrics.Report(spans, From, To).Running;

        running.Select(step => (step.ProblemId, step.Step, step.ElapsedSeconds)).Should().Equal(("p1", "agent", 2400d), ("p2", "pipeline-wait", 300d));
    }

    [Fact]
    public void The_recent_problems_are_bars_of_their_steps_in_order_with_where_each_began_from_the_start()
    {
        var cycle = new StepSpan("p1", null, "Control", "CiRed", "o/shop", "cycle", To.AddMinutes(-60), To.AddMinutes(-10), "closed");
        var spans = new[]
        {
            cycle,
            new StepSpan("p1", "m1", "Git", "CiRed", "o/shop", "work", To.AddMinutes(-30), To.AddMinutes(-12), "done"),
            new StepSpan("p1", "m1", "Staging", "CiRed", "o/shop", "work", To.AddMinutes(-58), To.AddMinutes(-31), "done"),
        };

        var bar = StepMetrics.Report(spans, From, To).Recent.Should().ContainSingle().Subject;

        bar.TotalSeconds.Should().Be(3000);
        bar.Parts.Select(part => (part.World, part.OffsetSeconds, part.Seconds)).Should().Equal(("Staging", 120d, 1620d), ("Git", 1800d, 1080d));
    }
}
