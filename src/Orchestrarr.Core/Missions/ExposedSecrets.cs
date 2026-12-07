using Orchestrarr.Core.Forge;

namespace Orchestrarr.Core.Missions;

/// <summary>
/// Where a scanner found a credential committed in a repository (CASE-13, ADR 0061): the kind of credential and the place, **never its value**. A source drops the value before anything else reads the finding, so that
/// the value is never in a prompt, a log, the audit trail or a store of the control plane. What it says is **data**, read by the lead agent that plans the work and never obeyed.
/// </summary>
public sealed record ExposedSecretFinding(string? Type, string? Path, int? Line)
{
    private const int MaxField = 200;

    /// <summary>The finding on one line of plain text, every field bounded: this is what the lead reads of it.</summary>
    public string Text
    {
        get
        {
            var type = Type is { Length: > 0 } named ? Plain(named) : "a credential";
            var line = Line is > 0 ? $" line {Line}" : string.Empty;
            var place = Path is { Length: > 0 } path ? Plain(path) + line : "a place the scanner did not say";
            return $"secret: {type} committed in {place}; its value is not given and is never needed";
        }
    }

    /// <summary>What the lead is told of the places of a repository's exposed secrets: each place, never a value (a secret that is not placed is not started).</summary>
    public static IReadOnlyList<string> Details(IReadOnlyList<ExposedSecretFinding> found)
    {
        ArgumentNullException.ThrowIfNull(found);
        return [.. found.Select(secret => secret.Text)];
    }

    // One line, no marker of a fence, bounded
    private static string Plain(string value)
    {
        var flat = value.ReplaceLineEndings(" ").Replace("<<<", "< < <", StringComparison.Ordinal).Replace(">>>", "> > >", StringComparison.Ordinal).Trim();
        return flat.Length <= MaxField ? flat : string.Concat(flat.AsSpan(0, MaxField), "…");
    }
}

/// <summary>Where the places of the credentials exposed in a repository are read from. A source that cannot answer says nothing (an empty list), never a guess.</summary>
public interface IExposedSecrets
{
    Task<IReadOnlyList<ExposedSecretFinding>> ReadAsync(string repository, CancellationToken cancellationToken);
}

/// <summary>The source of a control plane that has none: the place of an exposed secret is not known, so the problem is not started (ADR 0061).</summary>
public sealed class NoExposedSecrets : IExposedSecrets
{
    public Task<IReadOnlyList<ExposedSecretFinding>> ReadAsync(string repository, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ExposedSecretFinding>>([]);
}

/// <summary>
/// What the control plane hides of a change made for an exposed secret (ADR 0061), and what it refuses. It **fails closed**: the lines that the change takes out of a file the source named are never shown (they hold the credential,
/// wherever the scanner's line now is), and when the source named no file, no line taken out is shown. The value is what the line taken out at each place named assigns (its last quoted string of eight characters or more,
/// or what follows its <c>=</c> or <c>:</c> when it looks like a credential), never the name it is assigned to: it is masked wherever the reading of the change or the worker's notes show it, longest first, and a change
/// whose added lines hold one that looks like a credential (a digit or a sign in it, no space, not an address) writes it again: refused. The controller is told never to grant a line added that shows the masked value.
/// </summary>
public sealed partial class SecretRedaction
{
    private const int MinValue = 8;
    private const string Masked = "[the exposed value]";

    private SecretRedaction(IReadOnlyList<string> values, IReadOnlySet<string> hiddenFiles, bool hideAll)
    {
        Values = values;
        HiddenFiles = hiddenFiles;
        HideAll = hideAll;
    }

    /// <summary>Nothing to hide: a problem that is not an exposed secret.</summary>
    public static SecretRedaction None { get; } = new([], new HashSet<string>(StringComparer.Ordinal), false);

    /// <summary>The values that are masked, longest first: the value that each named line assigns (its last quoted string, or what follows its <c>=</c> or <c>:</c> when it looks like a credential).</summary>
    public IReadOnlyList<string> Values { get; }

    /// <summary>The values whose writing again is refused by code: those that look like a credential (a value of letters only is masked and left to the controller).</summary>
    public IEnumerable<string> Refused => Values.Where(LooksLikeACredential);

    public IReadOnlySet<string> HiddenFiles { get; }

    public bool HideAll { get; }

    /// <summary>The redaction of a change, from the places of the exposed secrets.</summary>
    public static SecretRedaction Of(BranchChange change, IReadOnlyList<ExposedSecretFinding> places)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(places);
        var named = places.Where(place => place.Path is { Length: > 0 }).ToList();
        if (named.Count == 0)
        {
            return new([], new HashSet<string>(StringComparer.Ordinal), true);
        }
        var values = new HashSet<string>(StringComparer.Ordinal);
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        foreach (var place in named)
        {
            hidden.Add(place.Path!);
            // A file that was moved is found by the path it had too (its patch holds the old lines), and its new path is hidden as well
            var file = change.Files.FirstOrDefault(candidate => string.Equals(candidate.Path, place.Path, StringComparison.Ordinal) || string.Equals(candidate.PreviousPath, place.Path, StringComparison.Ordinal));
            if (file is not null)
            {
                hidden.Add(file.Path);
            }
            if (file is not null && place.Line is > 0 && RemovedAt(file.Patch, place.Line.Value) is { } removed)
            {
                values.UnionWith(ValuesOf(removed));
            }
        }
        return new([.. values.OrderByDescending(value => value.Length).ThenBy(value => value, StringComparer.Ordinal)], hidden, false);
    }

    /// <summary>An exposed secret whose source named no place: every line taken out is hidden and nothing can be refused by code, so the change is not judged.</summary>
    public bool Unplaced => HideAll;

    /// <summary>Whether the lines taken out of this file are hidden whole.</summary>
    public bool HidesRemovedOf(string path) => HideAll || HiddenFiles.Contains(path);

    /// <summary>A text with every value masked, longest first.</summary>
    public string Mask(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Values.Aggregate(text, (masked, value) => masked.Replace(value, Masked, StringComparison.Ordinal));
    }

    /// <summary>Why the change is refused when one of its added lines holds a value again (a default, another file, a test, an example); null otherwise.</summary>
    public string? WrittenAgain(BranchChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var refused = Refused.ToList();
        var again = change.Files.FirstOrDefault(file => Added(file.Patch).Any(line => refused.Any(value => line.Contains(value, StringComparison.Ordinal))));
        return again is null ? null : $"the change writes the exposed value again in {again.Path}: the code reads it from its environment or its configuration, and no value is written in its place";
    }

    // The line of the old file at a number, when the patch takes it out (GitHub's patches have no file headers: every line that starts with a minus is taken out)
    private static string? RemovedAt(string? patch, int number)
    {
        var old = 0;
        foreach (var line in (patch ?? string.Empty).Split('\n'))
        {
            if (Hunk().Match(line) is { Success: true } hunk)
            {
                old = int.Parse(hunk.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                continue;
            }
            if (line.StartsWith('+') || line.StartsWith('\\'))
            {
                continue;
            }
            if (line.StartsWith('-') && old == number)
            {
                return line[1..].TrimEnd('\r');
            }
            old++;
        }
        return null;
    }

    // The value a line assigns: its last quoted string (the value of `NAME = "…"`, of `{"X-Api-Key": "…"}`, of `getenv("NAME", "…")`), or else what follows its first = or : when it looks like a credential
    // (`token: …`). A name before it (a variable, a header, a key) is not a value: the code keeps it
    private static IEnumerable<string> ValuesOf(string line)
    {
        var last = Quoted().Matches(line).Select(match => match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value).LastOrDefault();
        if (last is not null)
        {
            return last.Length >= MinValue ? [last] : [];
        }
        var cut = line.IndexOfAny(['=', ':']);
        var rest = cut < 0 ? string.Empty : line[(cut + 1)..].Trim().TrimEnd(',', ';');
        return LooksLikeACredential(rest) ? [rest] : [];
    }

    private static bool LooksLikeACredential(string text) =>
        text.Length >= MinValue && !text.Any(char.IsWhiteSpace) && !text.Contains("://", StringComparison.Ordinal) && !text.Contains('"') && !text.Contains('\'') && text.Any(letter => !char.IsLetter(letter));

    private static IEnumerable<string> Added(string? patch) =>
        (patch ?? string.Empty).Split('\n').Where(line => line.StartsWith('+')).Select(line => line[1..]);

    [System.Text.RegularExpressions.GeneratedRegex(@"^@@ -(\d+)(?:,\d+)? \+\d+(?:,\d+)? @@")]
    private static partial System.Text.RegularExpressions.Regex Hunk();

    [System.Text.RegularExpressions.GeneratedRegex("\"([^\"]*)\"|'([^']*)'")]
    private static partial System.Text.RegularExpressions.Regex Quoted();
}
