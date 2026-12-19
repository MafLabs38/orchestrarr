using Orchestrarr.Core.Accounts;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Metrics;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Approvals;
using Orchestrarr.Host.Live;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// The measures of the steps (ADR 0100): where the time goes, for each world, each kind of problem and each step. The steps of the control plane are read from the audit trail, which holds the time of everything it did,
/// and the steps of the runners from the store that they report to; a step of a runner that was left open by a mission that is no longer at work is no step in progress.
/// </summary>
internal sealed class StepMetricsSource(IProblemStore problems, IMissionStore missions, IAuditLog audit, IStepSpanStore runnerSteps, LiveBroadcaster live, TimeProvider time, TimeTargetOptions targets)
{
    private const int MaxFinished = 500;
    private const int MaxRowsOfAProblem = 2000;
    // Every open page reads again at each step that begins or ends: one read answers them all, as long as nothing was said to change since (and never for longer than a few seconds)
    private static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(5);
    private readonly Lock gate = new();
    private readonly Dictionary<TimeSpan, (DateTimeOffset At, long Changes, MetricsReport Report)> kept = [];

    public MetricsReport Report(TimeSpan period)
    {
        var to = time.GetUtcNow();
        lock (gate)
        {
            var changes = live.Changes;
            if (kept.TryGetValue(period, out var last) && last.Changes == changes && to >= last.At && to - last.At < KeepFor)
            {
                return last.Report;
            }
            var report = Read(period, to);
            kept[period] = (to, changes, report);
            return report;
        }
    }

    private MetricsReport Read(TimeSpan period, DateTimeOffset to)
    {
        var from = to - period;
        var runs = problems.InProgress().Concat(problems.Escalated()).Concat(problems.Finished(MaxFinished))
            .DistinctBy(run => run.ProblemId)
            .Where(run => run.EndedAt is not { } ended || ended >= from)
            .ToList();
        return StepMetrics.Report(Spans(runs, from), from, to);
    }

    /// <summary>
    /// The steps and the problems at work that run beyond their target now (ADR 0105): the bell tells them, and whoever watches the work reads them here. A problem has the target that the lead gave it, or the default of the
    /// settings. Read again at each call: a few problems at work, and the status is read when a screen opens or the live channel says that something changed.
    /// </summary>
    public IReadOnlyList<Overrun> Overruns()
    {
        try
        {
            return ReadOverruns();
        }
        catch (StorageUnavailableException)
        {
            // The status still answers when the store cannot be read: it says the stop is engaged, and nothing of the work that it cannot read
            return [];
        }
    }

    private List<Overrun> ReadOverruns()
    {
        var now = time.GetUtcNow();
        var runs = problems.InProgress().ToList();
        if (runs.Count == 0)
        {
            return [];
        }
        var from = runs.Min(run => run.StartedAt);
        var planned = runs.ToDictionary(run => run.ProblemId, run => run.Entry.Plan?.TargetMinutes, StringComparer.Ordinal);
        return [.. TimeTargets.Of(Spans(runs, from), problem => planned.GetValueOrDefault(problem), targets, now)];
    }

    private List<StepSpan> Spans(IReadOnlyList<ProblemRun> runs, DateTimeOffset from)
    {
        var spans = new List<StepSpan>();
        var inProgress = new HashSet<string>(StringComparer.Ordinal);
        foreach (var run in runs)
        {
            var ofProblem = missions.ForProblem(run.ProblemId);
            foreach (var mission in ofProblem.Where(mission => mission.State is MissionState.Mandated or MissionState.Running))
            {
                _ = inProgress.Add(mission.Id);
            }
            var subjects = new HashSet<string>([run.ProblemId, .. ofProblem.Select(mission => mission.Id), .. ofProblem.Where(mission => mission.MandateId is not null).Select(mission => mission.MandateId!)], StringComparer.Ordinal);
            spans.AddRange(ProblemTimeline.Derive(run, ofProblem, audit.About(subjects, MaxRowsOfAProblem)));
        }
        // What a runner reported: an open step counts as running only while its mission is at work (a runner says nothing after the hand-over)
        spans.AddRange(runnerSteps.Since(from).Where(span => !span.IsRunning || (span.MissionId is { } mission && inProgress.Contains(mission))));
        return spans;
    }
}

internal static class MetricsEndpoints
{
    private const int DefaultHours = 24;
    private const int MaxHours = 24 * 30;

    public static void MapMetricsEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/metrics/steps", (int? hours, StepMetricsSource source) => Results.Ok(source.Report(TimeSpan.FromHours(Math.Clamp(hours ?? DefaultHours, 1, MaxHours)))))
            .RequireAuthorization(Permissions.FleetRead);
    }
}
