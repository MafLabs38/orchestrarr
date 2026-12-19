namespace Orchestrarr.Core.Metrics;

/// <summary>A step, or a whole problem, that runs for longer than its target (ADR 0105): what, since when and against which target.</summary>
public sealed record Overrun(string ProblemId, string? Repository, string Step, DateTimeOffset StartedAt, double ElapsedSeconds, double TargetSeconds);

/// <summary>
/// The time that the work should take (ADR 0105). A whole problem has the target that the lead gave it when it planned, or <see cref="ProblemMinutes"/>; each step has its own. The targets are **aggressive on purpose**: a target
/// that is passed is not a failure and stops nothing, it says that something should be looked at while it runs, not hours later.
/// </summary>
public sealed class TimeTargetOptions
{
    /// <summary>The target of a whole problem that the lead gave none: a dependency update done by a developer with the tools ready.</summary>
    public int ProblemMinutes { get; set; } = 45;

    /// <summary>The target of each step, in minutes, by its name (<see cref="StepNames"/>). A step that is named here replaces its default; a step with no target is never an overrun.</summary>
    public Dictionary<string, int> StepMinutes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The targets of the steps when the settings name none: what each step takes when nothing is wrong, with a little room.</summary>
    public static readonly IReadOnlyDictionary<string, int> DefaultStepMinutes = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [StepNames.Planning] = 3,
        [StepNames.Judgement] = 3,
        [StepNames.Act] = 3,
        [StepNames.Handoff] = 5,
        [StepNames.Fetch] = 2,
        [StepNames.BaseRun] = 8,
        [StepNames.PrepareAgent] = 3,
        [StepNames.Agent] = 25,
        [StepNames.Proof] = 10,
        [StepNames.PipelineWait] = 20,
        [StepNames.ReleaseWait] = 20,
        [StepNames.SmokeWait] = 10,
        [StepNames.SourceWait] = 10,
    };

    /// <summary>The target of a step, in minutes, or null when it has none.</summary>
    public int? StepTarget(string step)
    {
        // The configuration keeps a key as the operator wrote it (`Agent`, `agent`): a step is found whatever its case
        var set = StepMinutes.FirstOrDefault(entry => string.Equals(entry.Key, step, StringComparison.OrdinalIgnoreCase));
        if (set.Key is not null)
        {
            return set.Value;
        }
        return DefaultStepMinutes.TryGetValue(step, out var known) ? known : null;
    }
}

/// <summary>The overruns of the work in progress, from the measured steps and nothing else (ADR 0105): a pure function, like the measures it reads.</summary>
public static class TimeTargets
{
    /// <summary>
    /// The steps and the problems that run beyond their target at <paramref name="now"/>, the longest first. A problem is measured by its cycle (from its start); <paramref name="problemTarget"/> gives the lead's target of a
    /// problem, if it gave one. Only what is still running counts: an overrun is something to look at now.
    /// </summary>
    public static IReadOnlyList<Overrun> Of(IEnumerable<StepSpan> spans, Func<string, int?> problemTarget, TimeTargetOptions options, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(spans);
        ArgumentNullException.ThrowIfNull(problemTarget);
        ArgumentNullException.ThrowIfNull(options);
        var overruns = new List<Overrun>();
        foreach (var span in spans.Where(span => span.IsRunning))
        {
            var minutes = span.Step == StepNames.Cycle ? problemTarget(span.ProblemId) ?? options.ProblemMinutes : options.StepTarget(span.Step);
            var elapsed = span.DurationAt(now).TotalSeconds;
            if (minutes is { } target && target > 0 && elapsed > target * 60d)
            {
                overruns.Add(new Overrun(span.ProblemId, span.Repository, span.Step, span.StartedAt, elapsed, target * 60d));
            }
        }
        return [.. overruns.OrderByDescending(overrun => overrun.ElapsedSeconds / overrun.TargetSeconds)];
    }
}
