using System.Text.Json;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// **Test bed only**: where the lab planted a credential in a repository (CASE-13, ADR 0061), read from the file of the fake findings at each call. An entry of kind <c>secret</c> gives the kind of credential and its place;
/// a value written in the file is never read. A file that is missing or unreadable says nothing (an empty list), never a guess.
/// </summary>
internal sealed class FileExposedSecrets(string path) : IExposedSecrets
{
    private const int MaxFindings = 50;

    public async Task<IReadOnlyList<ExposedSecretFinding>> ReadAsync(string repository, CancellationToken cancellationToken)
    {
        var all = await PlantedFindings.ReadAsync(path, cancellationToken);
        return all.TryGetValue(repository, out var found)
            ? [.. found.Where(PlantedFindings.IsSecret).Select(entry => new ExposedSecretFinding(entry.Type, entry.Path, entry.Line)).Take(MaxFindings)]
            : [];
    }
}

/// <summary>One entry of the file of the fake findings, as the lab writes it: a finding about a dependency (an advisory, an abandoned library), or a credential committed in the code (kind <c>secret</c>).</summary>
internal sealed record PlantedFinding(string? Kind, string? Package, string? Type, string? Path, int? Line);

/// <summary>The file of the fake findings of the test bed (ADR 0048, ADR 0055), read whole at each call.</summary>
internal static class PlantedFindings
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>A credential committed in the code, not a finding about a dependency.</summary>
    public static bool IsSecret(PlantedFinding entry) => IsSecretKind(entry.Kind);

    /// <summary>A backup that does not work (CASE-18): not a finding about a dependency, and not a credential.</summary>
    public static bool IsBackup(PlantedFinding entry) => IsBackupKind(entry.Kind);

    /// <summary>The kind of an entry that says that the backup of the application does not work (<c>backup</c>), whatever reads the entry.</summary>
    public static bool IsBackupKind(string? kind) => string.Equals(kind, "backup", StringComparison.OrdinalIgnoreCase);

    /// <summary>The kind of an entry that is a credential committed in the code (<c>secret</c>), whatever reads the entry.</summary>
    public static bool IsSecretKind(string? kind) => string.Equals(kind, "secret", StringComparison.OrdinalIgnoreCase);

    /// <summary>The entries of each repository. A file that is missing or unreadable plants nothing.</summary>
    public static async Task<Dictionary<string, List<PlantedFinding>>> ReadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            var all = await JsonSerializer.DeserializeAsync<Dictionary<string, List<PlantedFinding>>>(stream, Json, cancellationToken);
            return all is null ? [] : new Dictionary<string, List<PlantedFinding>>(all, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception failure) when (failure is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
