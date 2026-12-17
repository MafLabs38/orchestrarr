using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Metrics;

/// <summary>
/// The steps of the control plane for one problem, read from the audit trail (ADR 0100, as the traveler is, ADR 0056): the trail holds the time of everything the control plane did, so the history is measured from the first
/// day and no hook can be missed. A step whose end is not in the trail yet is returned running.
/// </summary>
public static class ProblemTimeline
{
    /// <param name="problem">The problem: its identifier, its kind and repository, and when it started.</param>
    /// <param name="missions">Its missions (the world of each, and the mandate each was given).</param>
    /// <param name="rows">The rows of the trail that are about the problem, its missions and their mandates, oldest first.</param>
    public static IReadOnlyList<StepSpan> Derive(ProblemRun problem, IReadOnlyList<Mission> missions, IReadOnlyList<AuditRow> rows)
    {
        // The same row ticked again is the same problem run again (ADR 0056): each run has its own cycle, cut at the ends
        var spans = new List<StepSpan>();
        var run = new List<AuditRow>();
        foreach (var row in rows)
        {
            run.Add(row);
            if (row.Entry.Event is MissionAuditEvents.ProblemClosed or MissionAuditEvents.ProblemFailed or MissionAuditEvents.ProblemEscalated)
            {
                spans.AddRange(Run(problem, missions, run));
                run = [];
            }
        }
        if (run.Count > 0)
        {
            spans.AddRange(Run(problem, missions, run));
        }
        return spans;
    }

    private static List<StepSpan> Run(ProblemRun problem, IReadOnlyList<Mission> missions, List<AuditRow> rows)
    {
        var kind = StepSpan.KindOf(problem);
        var repository = StepSpan.RepositoryOf(problem);
        var byId = missions.ToDictionary(mission => mission.Id, StringComparer.Ordinal);
        var byMandate = missions.Where(mission => mission.MandateId is not null).ToDictionary(mission => mission.MandateId!, StringComparer.Ordinal);
        var spans = new List<StepSpan>();
        StepSpan Span(string step, string? world, string? missionId, DateTimeOffset from, DateTimeOffset? to, string outcome) => new(problem.ProblemId, missionId, world ?? "Control", kind, repository, step, from, to, outcome);

        DateTimeOffset? queued = null, planned = null, lastEnd = null;
        // The run began when the trail says it started; a trail that has lost the row tells the start that the problem keeps
        var started = rows.Select(row => row.Entry).FirstOrDefault(entry => entry.Event == MissionAuditEvents.ProblemStarted)?.At ?? problem.StartedAt;
        var opened = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var judging = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var authorised = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        DateTimeOffset? ended = null;
        var endedWith = string.Empty;
        foreach (var entry in rows.Select(row => row.Entry))
        {
            var at = entry.At;
            switch (entry.Event)
            {
                case MissionAuditEvents.ProblemQueued:
                    queued ??= at;
                    break;
                case MissionAuditEvents.ProblemStarted:
                    if (queued is { } waited && planned is null)
                    {
                        spans.Add(Span(StepNames.Waiting, null, null, waited, at, StepOutcomes.Done));
                        queued = null;
                    }
                    started = at;
                    break;
                case MissionAuditEvents.LeadPlanned when planned is null:
                    planned = at;
                    spans.Add(Span(StepNames.Planning, null, null, started, at, StepOutcomes.Done));
                    lastEnd = at;
                    break;
                case MissionAuditEvents.MandateIssued when byMandate.GetValueOrDefault(entry.Subject) is { } mission:
                    if (lastEnd is { } previous)
                    {
                        spans.Add(Span(StepNames.Handoff, null, null, previous, at, StepOutcomes.Done));
                    }
                    opened[mission.Id] = at;
                    break;
                case MissionAuditEvents.MissionSentBack when byId.ContainsKey(entry.Subject):
                    opened[entry.Subject] = at;
                    break;
                case MissionAuditEvents.MissionHandedOver when opened.Remove(entry.Subject, out var since):
                    spans.Add(Span(StepNames.Work, byId.GetValueOrDefault(entry.Subject)?.World.ToString(), entry.Subject, since, at, StepOutcomes.Done));
                    judging[entry.Subject] = at;
                    break;
                case MissionAuditEvents.ControllerDecided when judging.Remove(entry.Subject, out var read):
                    spans.Add(Span(StepNames.Judgement, byId.GetValueOrDefault(entry.Subject)?.World.ToString(), entry.Subject, read, at, DecisionOf(entry.Detail)));
                    lastEnd = at;
                    break;
                case MissionAuditEvents.ActAuthorised:
                    authorised[entry.Subject] = at;
                    break;
                case MissionAuditEvents.ActPerformed when authorised.Remove(entry.Subject, out var allowed):
                    spans.Add(Span(StepNames.Act, byId.GetValueOrDefault(entry.Subject)?.World.ToString(), entry.Subject, allowed, at, StepOutcomes.Done));
                    break;
                case MissionAuditEvents.MissionEnded or MissionAuditEvents.RunnerRefused:
                    // A mission that ended with no hand-over (stopped, refused, lost) stops working at that instant: it is no step in progress
                    if (opened.Remove(entry.Subject, out var interrupted))
                    {
                        spans.Add(Span(StepNames.Work, byId.GetValueOrDefault(entry.Subject)?.World.ToString(), entry.Subject, interrupted, at, StepOutcomes.Ended));
                    }
                    _ = judging.Remove(entry.Subject);
                    break;
                case MissionAuditEvents.ProblemClosed:
                case MissionAuditEvents.ProblemFailed:
                case MissionAuditEvents.ProblemEscalated:
                    (ended, endedWith) = (at, entry.Event["problem.".Length..]);
                    break;
                default:
                    break;
            }
        }
        // What is still open is running: the mission that works, the controller that reads, the problem that has not ended
        foreach (var (missionId, since) in opened.Where(open => byId.GetValueOrDefault(open.Key) is not { IsOver: true }))
        {
            spans.Add(Span(StepNames.Work, byId.GetValueOrDefault(missionId)?.World.ToString(), missionId, since, null, StepOutcomes.Running));
        }
        foreach (var (missionId, since) in judging.Where(open => byId.GetValueOrDefault(open.Key) is not { IsOver: true }))
        {
            spans.Add(Span(StepNames.Judgement, byId.GetValueOrDefault(missionId)?.World.ToString(), missionId, since, null, StepOutcomes.Running));
        }
        spans.Add(ended is { } end ? Span(StepNames.Cycle, null, null, started, end, endedWith) : Span(StepNames.Cycle, null, null, started, null, StepOutcomes.Running));
        return spans;
    }

    // "grant: the objective is met" → grant; "send_back, overridden by the code: ..." → send_back
    private static string DecisionOf(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return StepOutcomes.Done;
        }
        var end = detail.IndexOfAny([':', ',', ' ']);
        return end < 0 ? detail : detail[..end];
    }
}
