using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Metrics;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.Accounts;
using Orchestrarr.Host.Approvals;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// The measures of the steps (ADR 0100): where the time goes, for each world, each kind of problem and each step. The steps of the control plane are read from the audit trail, which holds the time of everything it did,
/// and the steps of the runners from the store that they report to; a step of a runner that was left open by a mission that is over is no step in progress.
/// </summary>
internal sealed class StepMetricsSource(IProblemStore problems, IMissionStore missions, IAuditLog audit, IStepSpanStore runnerSteps, TimeProvider time)
{
    private const int MaxFinished = 500;
    private const int MaxRowsOfAProblem = 2000;
    private static readonly TimeSpan LongestStep = TimeSpan.FromHours(12);

    public MetricsReport Report(TimeSpan period)
    {
        var to = time.GetUtcNow();
        var from = to - period;
        var runs = problems.InProgress().Concat(problems.Escalated()).Concat(problems.Finished(MaxFinished))
            .DistinctBy(run => run.ProblemId)
            .Where(run => run.EndedAt is not { } ended || ended >= from)
            .ToList();
        var spans = new List<StepSpan>();
        var inProgress = new HashSet<string>(StringComparer.Ordinal);
        foreach (var run in runs)
        {
            var ofProblem = missions.ForProblem(run.ProblemId);
            foreach (var mission in ofProblem.Where(mission => !mission.IsOver))
            {
                _ = inProgress.Add(mission.Id);
            }
            var subjects = new HashSet<string>([run.ProblemId, .. ofProblem.Select(mission => mission.Id), .. ofProblem.Where(mission => mission.MandateId is not null).Select(mission => mission.MandateId!)], StringComparer.Ordinal);
            spans.AddRange(ProblemTimeline.Derive(run, ofProblem, audit.About(subjects, MaxRowsOfAProblem)));
        }
        // What a runner reported: an open step counts as running only while its mission is, and not for longer than a step can last
        spans.AddRange(runnerSteps.Since(from).Where(span => !span.IsRunning || (span.MissionId is { } mission && inProgress.Contains(mission) && to - span.StartedAt < LongestStep)));
        return StepMetrics.Report(spans, from, to);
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
