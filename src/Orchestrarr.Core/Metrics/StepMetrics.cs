namespace Orchestrarr.Core.Metrics;

/// <summary>How long a step took over a period: the count, the mean, the median, the 90th percentile and the longest, in seconds. Per world, per kind of problem and per step.</summary>
public sealed record StepStat(string World, string? Kind, string Step, int Count, double MeanSeconds, double P50Seconds, double P90Seconds, double MaxSeconds, double TotalSeconds);

/// <summary>The cycle time of a kind of problem: from its start to its end, and how the ends were.</summary>
public sealed record CycleStat(string? Kind, int Count, int Closed, int Failed, int Escalated, double P50Seconds, double P90Seconds, double MaxSeconds);

/// <summary>One bucket of the time series: the problems that ended in it and the median of their cycle time.</summary>
public sealed record SeriesPoint(DateTimeOffset At, int Closed, int NotClosed, double P50Seconds);

/// <summary>A step that is running now, and for how long.</summary>
public sealed record RunningStep(string ProblemId, string World, string? Kind, string? Repository, string Step, double ElapsedSeconds);

/// <summary>One part of the bar of a problem: a step, where it began from the start of the problem and how long it took.</summary>
public sealed record BarPart(string World, string Step, double OffsetSeconds, double Seconds, string Outcome);

/// <summary>A problem that ended, as a bar of its steps one after the other.</summary>
public sealed record ProblemBar(string ProblemId, string? Kind, string? Repository, string Outcome, DateTimeOffset StartedAt, double TotalSeconds, IReadOnlyList<BarPart> Parts);

/// <summary>What the dashboard shows of a period (ADR 0100).</summary>
public sealed record MetricsReport(DateTimeOffset From, DateTimeOffset To, double BucketSeconds, IReadOnlyList<StepStat> Steps, IReadOnlyList<CycleStat> Cycles, IReadOnlyList<SeriesPoint> Series, IReadOnlyList<RunningStep> Running, IReadOnlyList<ProblemBar> Recent);

/// <summary>The measures of the steps, computed from the spans and nothing else (ADR 0100): a pure function, so that what the dashboard says can be checked on a list written by hand.</summary>
public static class StepMetrics
{
    public const int Buckets = 24;
    public const int RecentProblems = 12;

    public static MetricsReport Report(IReadOnlyList<StepSpan> spans, DateTimeOffset from, DateTimeOffset to)
    {
        var ended = spans.Where(span => span.EndedAt is { } end && end >= from && end <= to).ToList();
        var steps = ended.Where(span => span.Step != StepNames.Cycle)
            .GroupBy(span => (span.World, span.Kind, span.Step))
            .Select(group => Stat(group.Key.World, group.Key.Kind, group.Key.Step, group.Select(span => (span.EndedAt!.Value - span.StartedAt).TotalSeconds).ToList()))
            .OrderBy(stat => stat.World, StringComparer.Ordinal).ThenBy(stat => stat.Kind, StringComparer.Ordinal).ThenByDescending(stat => stat.TotalSeconds)
            .ToList();
        var cycles = ended.Where(span => span.Step == StepNames.Cycle).ToList();
        var byKind = cycles.GroupBy(span => span.Kind)
            .Select(group =>
            {
                var seconds = group.Select(span => (span.EndedAt!.Value - span.StartedAt).TotalSeconds).ToList();
                return new CycleStat(group.Key, seconds.Count, group.Count(span => span.Outcome == "closed"), group.Count(span => span.Outcome == "failed"), group.Count(span => span.Outcome == "escalated"), Percentile(seconds, 0.5), Percentile(seconds, 0.9), seconds.Max());
            })
            .OrderByDescending(stat => stat.Count).ThenBy(stat => stat.Kind, StringComparer.Ordinal)
            .ToList();
        var bucket = Math.Max((to - from).TotalSeconds / Buckets, 1);
        var series = Enumerable.Range(0, Buckets).Select(index =>
        {
            var start = from.AddSeconds(index * bucket);
            var inside = cycles.Where(span => span.EndedAt!.Value >= start && span.EndedAt.Value < start.AddSeconds(bucket)).ToList();
            return new SeriesPoint(start, inside.Count(span => span.Outcome == "closed"), inside.Count(span => span.Outcome != "closed"), inside.Count == 0 ? 0 : Percentile(inside.Select(span => (span.EndedAt!.Value - span.StartedAt).TotalSeconds).ToList(), 0.5));
        }).ToList();
        var running = spans.Where(span => span.IsRunning && span.Step != StepNames.Cycle)
            .Select(span => new RunningStep(span.ProblemId, span.World, span.Kind, span.Repository, span.Step, Math.Max(span.DurationAt(to).TotalSeconds, 0)))
            .OrderByDescending(step => step.ElapsedSeconds).ToList();
        var recent = cycles.OrderByDescending(span => span.EndedAt).Take(RecentProblems)
            .Select(cycle => Bar(cycle, spans.Where(span => span.ProblemId == cycle.ProblemId && span.Step != StepNames.Cycle && span.EndedAt is not null).ToList()))
            .ToList();
        return new MetricsReport(from, to, bucket, steps, byKind, series, running, recent);
    }

    private static ProblemBar Bar(StepSpan cycle, List<StepSpan> parts) => new(
        cycle.ProblemId, cycle.Kind, cycle.Repository, cycle.Outcome, cycle.StartedAt, (cycle.EndedAt!.Value - cycle.StartedAt).TotalSeconds,
        [.. parts.OrderBy(span => span.StartedAt).Select(span => new BarPart(span.World, span.Step, Math.Max((span.StartedAt - cycle.StartedAt).TotalSeconds, 0), (span.EndedAt!.Value - span.StartedAt).TotalSeconds, span.Outcome))]);

    private static StepStat Stat(string world, string? kind, string step, List<double> seconds) =>
        new(world, kind, step, seconds.Count, seconds.Average(), Percentile(seconds, 0.5), Percentile(seconds, 0.9), seconds.Max(), seconds.Sum());

    /// <summary>The nearest-rank percentile: the smallest value that at least that share of the values does not exceed. No value, no answer: 0.</summary>
    public static double Percentile(IReadOnlyList<double> values, double share)
    {
        if (values.Count == 0)
        {
            return 0;
        }
        var sorted = values.Order().ToList();
        return sorted[Math.Clamp((int)Math.Ceiling(share * sorted.Count) - 1, 0, sorted.Count - 1)];
    }
}
