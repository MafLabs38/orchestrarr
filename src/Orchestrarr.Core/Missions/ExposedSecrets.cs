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

    /// <summary>What the lead is told of the places of a repository's exposed secrets: each place, or, when the source knows none, that the worker finds it. Never a value.</summary>
    public static IReadOnlyList<string> Details(IReadOnlyList<ExposedSecretFinding> found)
    {
        ArgumentNullException.ThrowIfNull(found);
        return found.Count > 0 ? [.. found.Select(secret => secret.Text)] : [NotPlaced];
    }

    private const string NotPlaced = "the scanner says a credential is committed in the code and did not say where: the worker finds it";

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

/// <summary>The source of a control plane that has none: the place of an exposed secret is not known, and the worker looks for it with its own tools.</summary>
public sealed class NoExposedSecrets : IExposedSecrets
{
    public Task<IReadOnlyList<ExposedSecretFinding>> ReadAsync(string repository, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ExposedSecretFinding>>([]);
}

/// <summary>
/// What the control plane hides of a change made for an exposed secret (ADR 0061), and what it refuses. The values are read in the lines that the change takes out **at the places the source named** (the file and the line): the
/// literal of the line (a quoted string, or what follows its <c>=</c> or <c>:</c>). Each value is masked wherever the reading of the change shows it, and a change whose added lines hold one writes it again: refused. A place
/// whose value cannot be read (no line, a line the change does not take out, no literal) hides every line taken out of its file instead; when the source named no place, every line taken out of the change is hidden.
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

    public IReadOnlyList<string> Values { get; }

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
        var values = new List<string>();
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        foreach (var place in named)
        {
            var file = change.Files.FirstOrDefault(candidate => string.Equals(candidate.Path, place.Path, StringComparison.Ordinal));
            var removed = file is not null && place.Line is > 0 ? RemovedAt(file.Patch, place.Line.Value) : null;
            var value = removed is null ? null : ValueOf(removed);
            if (value is null)
            {
                hidden.Add(place.Path!);
            }
            else if (!values.Contains(value, StringComparer.Ordinal))
            {
                values.Add(value);
            }
        }
        return new(values, hidden, false);
    }

    /// <summary>Whether the lines taken out of this file are hidden whole.</summary>
    public bool HidesRemovedOf(string path) => HideAll || HiddenFiles.Contains(path);

    /// <summary>A line of the reading with every value masked.</summary>
    public string Mask(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return Values.Aggregate(line, (text, value) => text.Replace(value, Masked, StringComparison.Ordinal));
    }

    /// <summary>Why the change is refused when one of its added lines holds a value again (a default, another file, a test, an example); null otherwise.</summary>
    public string? WrittenAgain(BranchChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var again = change.Files.FirstOrDefault(file => Added(file.Patch).Any(line => Values.Any(value => line.Contains(value, StringComparison.Ordinal))));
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

    // The literal of a line: its longest quoted string, or what follows its first = or : when it is one word
    private static string? ValueOf(string line)
    {
        var quoted = Quoted().Matches(line).Select(match => match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value).Where(text => text.Length >= MinValue).OrderByDescending(text => text.Length).FirstOrDefault();
        if (quoted is not null)
        {
            return quoted;
        }
        var cut = line.IndexOfAny(['=', ':']);
        var rest = cut < 0 ? string.Empty : line[(cut + 1)..].Trim().TrimEnd(',', ';');
        return rest.Length >= MinValue && !rest.Any(char.IsWhiteSpace) ? rest : null;
    }

    private static IEnumerable<string> Added(string? patch) =>
        (patch ?? string.Empty).Split('\n').Where(line => line.StartsWith('+')).Select(line => line[1..]);

    [System.Text.RegularExpressions.GeneratedRegex(@"^@@ -(\d+)(?:,\d+)? \+\d+(?:,\d+)? @@")]
    private static partial System.Text.RegularExpressions.Regex Hunk();

    [System.Text.RegularExpressions.GeneratedRegex("\"([^\"]*)\"|'([^']*)'")]
    private static partial System.Text.RegularExpressions.Regex Quoted();
}
