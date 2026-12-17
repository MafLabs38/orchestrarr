namespace Orchestrarr.Core.Metrics;

/// <summary>The steps that a runner reports as it works (ADR 0100): kept as they begin and as they end, so that a step in progress is known and a runner that dies leaves an open step that the reader can tell from a finished one.</summary>
public interface IStepSpanStore
{
    /// <summary>A step begins. Any step of the same mission and name that is still open (a runner that restarted) is closed as abandoned at that moment.</summary>
    void Begin(StepSpan span);

    /// <summary>The open step of that mission and name ends. False when there is none.</summary>
    bool End(string missionId, string step, DateTimeOffset at, string outcome);

    /// <summary>The steps that ended since that moment, and every step that is still open.</summary>
    IReadOnlyList<StepSpan> Since(DateTimeOffset since);
}

/// <summary>The steps in memory: for tests, and for a control plane without the SQLite file.</summary>
public sealed class InMemoryStepSpanStore : IStepSpanStore
{
    public const string Abandoned = "abandoned";

    private readonly Lock gate = new();
    private readonly List<StepSpan> spans = [];

    public void Begin(StepSpan span)
    {
        ArgumentNullException.ThrowIfNull(span);
        lock (gate)
        {
            for (var index = 0; index < spans.Count; index++)
            {
                if (spans[index] is { IsRunning: true } open && open.MissionId == span.MissionId && open.Step == span.Step)
                {
                    spans[index] = open with { EndedAt = span.StartedAt, Outcome = Abandoned };
                }
            }
            spans.Add(span with { EndedAt = null, Outcome = StepOutcomes.Running });
        }
    }

    public bool End(string missionId, string step, DateTimeOffset at, string outcome)
    {
        lock (gate)
        {
            var index = spans.FindLastIndex(span => span.IsRunning && span.MissionId == missionId && span.Step == step);
            if (index < 0)
            {
                return false;
            }
            spans[index] = spans[index] with { EndedAt = at < spans[index].StartedAt ? spans[index].StartedAt : at, Outcome = outcome };
            return true;
        }
    }

    public IReadOnlyList<StepSpan> Since(DateTimeOffset since)
    {
        lock (gate)
        {
            return [.. spans.Where(span => span.IsRunning || span.EndedAt >= since)];
        }
    }
}
