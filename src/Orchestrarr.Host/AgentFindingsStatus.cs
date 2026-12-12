using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host;

/// <summary>Something that an agent says to the maintainer, as the bell says it: what a worker found beside its task (ADR 0079) or what the controller flags (ADR 0089): the repository of the mission, the agent's own words, and when.</summary>
public sealed record AgentFindingNotice(string Repository, string Text, DateTimeOffset At);

/// <summary>
/// What the bell says of the findings of the agents: those of the last day, read from the latest entries of the audit trail, at most ten (so they survive a restart and need no store of their own). They go away as the day passes: they are told to the maintainer, who
/// decides whether any is a problem to work on; nothing starts from one by itself.
/// </summary>
internal static class AgentFindings
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private const int MaxShown = 10;
    private const int Scanned = 500;

    public static IReadOnlyList<AgentFindingNotice> Of(IAuditLog? audit, IMissionStore? missions, TimeProvider time, string told = MissionAuditEvents.AgentFinding)
    {
        if (audit is null || missions is null)
        {
            return [];
        }
        try
        {
            var since = time.GetUtcNow() - Lifetime;
            return [.. audit.Page(Scanned)
                .Select(row => row.Entry)
                .Where(entry => entry.Event == told && entry.At >= since && entry.Detail is { Length: > 0 })
                // A controller that judges a mission again says it again: the bell keeps its latest word, the traveler keeps them all (ADR 0089)
                .DistinctBy(entry => told == MissionAuditEvents.ControllerFlagged ? (entry.Subject, "") : (entry.Subject, entry.Detail!))
                .Take(MaxShown)
                .Select(entry => new AgentFindingNotice(missions.Get(entry.Subject) is { } mission ? mission.Frame.Repositories.FirstOrDefault() ?? mission.ApplicationId : entry.Subject, entry.Detail!, entry.At))];
        }
        catch (StorageUnavailableException)
        {
            // The status still answers when the storage cannot be read: the findings are told again once it can
            return [];
        }
    }
}
