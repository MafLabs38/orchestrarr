using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orchestrarr.Core.Forge;

namespace Orchestrarr.Core.Applications;

/// <summary>
/// What may be done to an application, as its description says (ADR 0020): only <c>Id</c>, <c>Kind</c> and <c>Source</c> are required, a missing
/// field is unknown. The description grants no power: the runner's rights list does (ADR 0017).
/// </summary>
/// <param name="Id">The work item it describes, for example <c>repository:example/shop</c>.</param>
/// <param name="Kind"><c>own</c> or <c>thirdParty</c>.</param>
/// <param name="Source">Where the new version comes from: a repository, or an image.</param>
/// <param name="MergeDoesNotDeploy">The description declares that a merge into the repository's default branch does not deploy (<c>promote.mergeDeploys: false</c>, ADR 0063): the only way a merge is known not to deploy.</param>
/// <param name="BudgetMinutes">The minutes a mission of this repository may run (<c>budget.minutes</c>, CASE-14); none: the default of the control plane.</param>
/// <param name="BudgetAttempts">The attempts a mission of this repository may hand over (<c>budget.attempts</c>, CASE-14); none: the default of the control plane.</param>
/// <param name="VerifyCommand">A command the repository declares to prove a deployment of it by its effect (<c>promote.verify</c>, CASE-18, ADR 0073): the runner of a release runs it on the deployment machine, as the runner's user, after the health check, with <c>ORCH_CONTAINER</c> and <c>ORCH_PORT</c> set (a command reaches the container with <c>docker exec</c>); a release is verified only when it exits with 0. Written by the maintainer, never by an agent; none: the health check alone.</param>
/// <param name="WholeStackInStaging">The description of the repository declares that the application needs its whole stack in staging (<c>staging.requirement: full-stack</c>, FR-STG-1, ADR 0066): its compose file is brought up there for every proof.</param>
public sealed record ApplicationDescription(
    string Id,
    string Kind,
    string Source,
    bool MergeDoesNotDeploy = false,
    bool WholeStackInStaging = false,
    int? BudgetMinutes = null,
    int? BudgetAttempts = null,
    string? VerifyCommand = null);

/// <summary>The descriptions the product knows, and a version that changes whenever one of them does: an approval records it (ADR 0019).</summary>
public interface IApplicationCatalog
{
    /// <summary>A short identifier of the content of the descriptions; empty when there are none.</summary>
    string Version { get; }

    ApplicationDescription? Find(string workItemId);
}

public sealed class EmptyApplicationCatalog : IApplicationCatalog
{
    public string Version => string.Empty;

    public ApplicationDescription? Find(string workItemId) => null;
}

/// <summary>The descriptions read from a file of the private configuration (JSON for now; a provider that reads the repository comes later).</summary>
public sealed class ApplicationCatalog : IApplicationCatalog
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) } };
    private readonly Dictionary<string, ApplicationDescription> _byId;

    private ApplicationCatalog(Dictionary<string, ApplicationDescription> byId, string version)
    {
        _byId = byId;
        Version = version;
    }

    public string Version { get; }

    public ApplicationDescription? Find(string workItemId) => _byId.GetValueOrDefault(workItemId);

    /// <summary>Reads the file. A description that is wrong stops the start: it is checked now, not when it is needed.</summary>
    public static ApplicationCatalog Parse(string content)
    {
        FileShape? file;
        try
        {
            file = JsonSerializer.Deserialize<FileShape>(content, Json);
        }
        catch (JsonException failure)
        {
            throw new InvalidOperationException($"The descriptions of the applications cannot be read: {failure.Message}", failure);
        }

        var byId = new Dictionary<string, ApplicationDescription>(StringComparer.Ordinal);
        foreach (var raw in file?.Applications ?? [])
        {
            var description = Describe(raw);
            if (!byId.TryAdd(description.Id, description))
            {
                throw new InvalidOperationException($"The application '{description.Id}' is described twice.");
            }
        }
        return new ApplicationCatalog(byId, byId.Count == 0 ? string.Empty : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)))[..12].ToLowerInvariant());
    }

    private static ApplicationDescription Describe(RawApplication raw)
    {
        var source = SourceOf(raw.Source);
        if (string.IsNullOrWhiteSpace(raw.Id) || string.IsNullOrWhiteSpace(raw.Kind) || string.IsNullOrWhiteSpace(source))
        {
            throw new InvalidOperationException($"The application '{raw.Id}' is described with at least an id, a kind and a source.");
        }
        var mergeDeploys = MergeDeploysOf(raw);
        // Only the description of a repository can say what a merge into it does: written elsewhere it would be read nowhere, and an operator would believe it holds
        if (mergeDeploys is not null && !raw.Id.StartsWith("repository:", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The mergeDeploys of '{raw.Id}' is said of a repository: write it on 'repository:<owner>/<name>'.");
        }
        // thirdParty, third-party: both are written
        var kind = raw.Kind == "third-party" ? "thirdParty" : raw.Kind;
        if (kind is not ("own" or "thirdParty"))
        {
            throw new InvalidOperationException($"The kind of '{raw.Id}' is own or thirdParty.");
        }
        return new ApplicationDescription(
            raw.Id,
            kind,
            source,
            mergeDeploys == false,
            WholeStackOf(raw),
            BudgetOf(raw, raw.Budget?.Minutes, "minutes"),
            BudgetOf(raw, raw.Budget?.Attempts, "attempts"),
            VerifyOf(raw));
    }

    // The command that proves a deployment by its effect (CASE-18): said of a repository (its deployment is the one that runs it), one line of text, never empty; anything else is a mistake said at the start
    private static string? VerifyOf(RawApplication raw)
    {
        if (raw.Promote?.Verify is null)
        {
            return null;
        }
        if (raw.Id?.StartsWith("repository:", StringComparison.Ordinal) != true)
        {
            throw new InvalidOperationException($"The promote.verify of '{raw.Id}' is said of the repository that is deployed: write it on 'repository:<owner>/<name>'.");
        }
        var command = raw.Promote.Verify.Trim();
        if (command.Length == 0 || command.Length > MaxVerifyLength || command.IndexOfAny(['\r', '\n', '\0']) >= 0)
        {
            throw new InvalidOperationException($"The promote.verify of '{raw.Id}' is one line of at most {MaxVerifyLength} characters.");
        }
        return command;
    }

    /// <summary>The longest declared verification: a line of a shell, not a script.</summary>
    public const int MaxVerifyLength = 500;

    // The budget of the missions of a repository (CASE-14): a positive number, written on the repository's entry; anything else is a mistake said at the start
    private static int? BudgetOf(RawApplication raw, int? value, string name)
    {
        if (value is null)
        {
            return null;
        }
        if (value < 1)
        {
            throw new InvalidOperationException($"The budget.{name} of '{raw.Id}' is a positive number.");
        }
        if (raw.Id?.StartsWith("repository:", StringComparison.Ordinal) != true)
        {
            throw new InvalidOperationException($"The budget of '{raw.Id}' is said of the repository its missions work on: write it on 'repository:<owner>/<name>'.");
        }
        return value;
    }

    // What an application needs in staging (FR-STG-1), said of a repository: only the whole stack changes what the runner does; a value it does not know is a mistake said at the start
    private static bool WholeStackOf(RawApplication raw)
    {
        var requirement = raw.Staging?.Requirement;
        if (requirement is null)
        {
            return false;
        }
        if (requirement is not ("blank-machine" or "dependencies" or "full-stack"))
        {
            throw new InvalidOperationException($"The staging requirement of '{raw.Id}' is blank-machine, dependencies or full-stack.");
        }
        if (raw.Id?.StartsWith("repository:", StringComparison.Ordinal) != true)
        {
            throw new InvalidOperationException($"The staging requirement of '{raw.Id}' is said of the repository whose compose file describes it: write it on 'repository:<owner>/<name>'.");
        }
        return requirement == "full-stack";
    }

    // true or false, written as a boolean or as the text of one (a YAML description is read as text); anything else is a mistake said at the start
    private static bool? MergeDeploysOf(RawApplication raw) => raw.Promote?.MergeDeploys switch
    {
        null or { ValueKind: JsonValueKind.Null } => null,
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        { ValueKind: JsonValueKind.String } text when bool.TryParse(text.GetString(), out var value) => value,
        _ => throw new InvalidOperationException($"The mergeDeploys of '{raw.Id}' is true or false."),
    };

    // The source is written as a name (a repository, an image) or as an object that says which: { repository: ... } or { image: ... }
    private static string? SourceOf(JsonElement? source) => source switch
    {
        { ValueKind: JsonValueKind.String } text => text.GetString(),
        { ValueKind: JsonValueKind.Object } fields when fields.TryGetProperty("repository", out var repository) && repository.ValueKind == JsonValueKind.String => repository.GetString(),
        { ValueKind: JsonValueKind.Object } fields when fields.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.String => image.GetString(),
        _ => null,
    };

    private sealed record FileShape(List<RawApplication>? Applications);

    private sealed record RawApplication(string? Id, string? Kind, JsonElement? Source, RawPromote? Promote, RawStaging? Staging = null, RawBudget? Budget = null);

    private sealed record RawBudget(int? Minutes, int? Attempts);

    private sealed record RawStaging(string? Requirement);

    private sealed record RawPromote(JsonElement? MergeDeploys, string? Verify = null);
}
