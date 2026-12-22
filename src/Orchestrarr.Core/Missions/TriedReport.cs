namespace Orchestrarr.Core.Missions;

/// <summary>
/// What was tried on a problem, told to the maintainer when the problem comes back to them (CASE-14): each mission in order, its world, how it ended, how many times it was sent back, and what its worker said, cut short.
/// It goes with the reason in the note of the problem, which the screens show. The worker's words are its own claim, said as such. Pure.
/// </summary>
public static class TriedReport
{
    private const int ClaimLength = 240;
    private const int ReasonLength = 160;
    private const int MaxLength = 1600;

    /// <summary>The report, or null when nothing was tried (no mission).</summary>
    public static string? Of(IReadOnlyList<Mission> missions, Func<string, Dossier?> dossierOf)
    {
        ArgumentNullException.ThrowIfNull(missions);
        ArgumentNullException.ThrowIfNull(dossierOf);
        if (missions.Count == 0)
        {
            return null;
        }
        var lines = missions.Select((mission, index) => Line(index + 1, mission, dossierOf(mission.Id))).ToList();
        // The latest missions say the most: when the report is too long, the earliest are left out, and it says so
        var left = 0;
        while (lines.Count > 1 && Length(lines) + Omitted.Length > MaxLength)
        {
            lines.RemoveAt(0);
            left++;
        }
        var text = "What was tried: " + (left > 0 ? Omitted : string.Empty) + string.Join(" ", lines);
        return text.Length <= MaxLength ? text : string.Concat(text.AsSpan(0, MaxLength - 1), "…");
    }

    private const string Omitted = "(the earliest missions are left out) ";

    private static int Length(List<string> lines) => "What was tried: ".Length + lines.Sum(line => line.Length + 1);

    private static string Line(int number, Mission mission, Dossier? dossier)
    {
        var why = mission.EndReason is { Length: > 0 } reason ? $" ({Cut(reason, ReasonLength)})" : string.Empty;
        var how = mission.End is { } end ? $"{end}{why}" : mission.State.ToString();
        var sentBack = (mission.SendBacks > 0 ? $", sent back {mission.SendBacks} time(s)" : string.Empty) + (mission.InfrastructureRetries > 0 ? $", taken up again {mission.InfrastructureRetries} time(s) after a fault of the infrastructure" : string.Empty);
        var said = dossier is null ? "nothing handed over" : $"its worker said: {Cut(dossier.Claim, ClaimLength)}";
        return $"({number}) {mission.World}: {how}{sentBack}; {said}.";
    }

    private static string Cut(string text, int length)
    {
        var line = text.ReplaceLineEndings(" ").Trim().TrimEnd('.');
        return line.Length <= length ? line : string.Concat(line.AsSpan(0, length - 1), "…");
    }
}
