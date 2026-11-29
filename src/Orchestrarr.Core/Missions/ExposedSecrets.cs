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
