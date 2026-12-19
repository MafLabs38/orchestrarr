using System.Globalization;
using Orchestrarr.Core.Launch;
using Orchestrarr.Core.Traces;

namespace Orchestrarr.Core.Missions;

/// <summary>
/// What the earlier tries of a problem came to, read from the audit trail (ADR 0106): each decision of the controller with its remarks, each mission that ended and why, each end of the problem. The free agent and the controller
/// are both given it, so that a new try does not make again the change that was sent back, and the controller judges it knowing what it already asked for. Written by the control plane from its own trail; the texts in it
/// are what the controller and the conductor said, and the controller's words came from reading a worker's dossier, so they are data where they are shown.
/// </summary>
public static class EarlierTries
{
    /// <summary>The newest lines kept: enough for several tries of several worlds, few enough not to drown the task.</summary>
    public const int MaxLines = 12;

    /// <summary>Each line is cut: a decision that lists many reasons stays readable.</summary>
    public const int MaxLineCharacters = 1200;

    /// <summary>How many entries of the trail are read for a problem: the traveler reads as many.</summary>
    public const int MaxEntriesRead = 500;

    private static readonly HashSet<string> Told = new(StringComparer.Ordinal)
    {
        MissionAuditEvents.ControllerDecided,
        MissionAuditEvents.MissionEnded,
        MissionAuditEvents.RunnerRefused,
        MissionAuditEvents.ProblemFailed,
        MissionAuditEvents.ProblemEscalated,
    };

    /// <summary>The lines, oldest first, of what the trail says about a problem and its missions: <paramref name="worldOf"/> names the world of each mission, so that a line says where it happened.</summary>
    public static IReadOnlyList<string> Of(IEnumerable<AuditEntry> entries, IReadOnlyDictionary<string, string> worldOf)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(worldOf);
        // A problem that was solved and comes back months later starts again: only what follows its last close is told
        var all = entries.ToList();
        var start = all.FindLastIndex(entry => entry.Event == MissionAuditEvents.ProblemClosed) + 1;
        var lines = all.Skip(start)
            .Where(entry => Told.Contains(entry.Event) && !string.IsNullOrWhiteSpace(entry.Detail))
            .Select(entry => Line(entry, worldOf.GetValueOrDefault(entry.Subject)))
            .ToList();
        return lines.Count > MaxLines ? lines[^MaxLines..] : lines;
    }

    private static string Line(AuditEntry entry, string? world)
    {
        var who = entry.Event switch
        {
            MissionAuditEvents.ControllerDecided => "the controller decided",
            MissionAuditEvents.MissionEnded => "the mission ended",
            MissionAuditEvents.RunnerRefused => "the runner refused",
            MissionAuditEvents.ProblemFailed => "the problem failed",
            _ => "the problem went to the maintainer",
        };
        // A second layer: what reaches a prompt carries no value shaped like a credential, even one that was written in the trail before it was scrubbed there
        var detail = FileTraceLog.Scrub(entry.Detail!).ReplaceLineEndings(" ").Trim();
        var where = world is null ? string.Empty : $" ({world})";
        var line = string.Create(CultureInfo.InvariantCulture, $"{entry.At:yyyy-MM-dd HH:mm}{where} {who}: {detail}");
        return line.Length > MaxLineCharacters ? string.Concat(line.AsSpan(0, MaxLineCharacters - 1), "…") : line;
    }
}
