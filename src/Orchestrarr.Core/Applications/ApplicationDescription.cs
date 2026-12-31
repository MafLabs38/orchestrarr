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
/// <param name="BackupCommand">A command the repository declares to save its data before a deployment (<c>promote.backup</c>, CASE-12, ADR 0074): it writes the backup into the file named by <c>ORCH_BACKUP</c>, from the container that runs now (<c>ORCH_CONTAINER</c>). Declared together with <paramref name="RestoreCommand"/> or not at all.</param>
/// <param name="RestoreCommand">A command the repository declares to load a backup into the new deployment (<c>promote.restore</c>, CASE-12, ADR 0074): it reads <c>ORCH_BACKUP</c> and loads it into <c>ORCH_CONTAINER</c>, which is the new one, when it can take it.</param>
/// <param name="CheckByPort">The application has no web route to ask: it is alive when its port accepts a connection (<c>promote.check: tcp</c>, a database, CASE-12).</param>
/// <param name="ReleaseBranch">The branch whose merge deploys the application (<c>promote.release</c>, ADR 0098): a release is a pull request from the default branch into it, merged with a merge commit once the change is merged there. None: the description says nothing of a release by the forge.</param>
/// <param name="Registries">The hosts, besides the registries of the ecosystems, that the dependencies of the repository may come from (<c>dependencies.registries</c>, ADR 0084): a private registry or a mirror. The maintainer's own list, never an agent's.</param>
/// <param name="MergeIsTheRelease">The description declares that the merge of a change into the default branch of the repository is its release (<c>promote.mergeIsRelease: true</c>, ADR 0119): a repository that a GitOps controller deploys from. The Git world then merges nothing; the release world merges, and production is read for the applications whose images the repository writes.</param>
/// <param name="DeployStatus">The context of the commit status by which a deployer says that it applied a commit of the release branch (<c>promote.deployStatus</c>, ADR 0122): a repository that publishes no release, whose release branch is applied by something that follows it. The release is then followed by that status and by what Portarr says of the applications of the problem.</param>
/// <param name="ReleasedApplications">The applications that a release of the repository deploys, by their ids in production (<c>promote.applications</c>, ADR 0125): a repository whose application is not named like it, or that builds several. None: the one named like the repository.</param>
/// <param name="WholeStackInStaging">The description of the repository declares that the application needs its whole stack in staging (<c>staging.requirement: full-stack</c>, FR-STG-1, ADR 0066): its compose file is brought up there for every proof.</param>
public sealed record ApplicationDescription(
    string Id,
    string Kind,
    string Source,
    bool MergeDoesNotDeploy = false,
    bool WholeStackInStaging = false,
    int? BudgetMinutes = null,
    int? BudgetAttempts = null,
    string? VerifyCommand = null,
    string? BackupCommand = null,
    string? RestoreCommand = null,
    bool CheckByPort = false,
    IReadOnlyList<string>? Registries = null,
    string? ReleaseBranch = null,
    bool MergeIsTheRelease = false,
    string? DeployStatus = null,
    IReadOnlyList<string>? ReleasedApplications = null)
{
    /// <summary>The forge makes the release, with no machine of a lab: through the release branch (ADR 0098), or by the merge itself (ADR 0119).</summary>
    public bool ReleasedOnTheForge => ReleaseBranch is not null || MergeIsTheRelease;

    /// <summary>Where a published release of <paramref name="repository"/> is read in production: the applications that the description names, else the one named like the repository (ADR 0125).</summary>
    public IReadOnlyList<string> ApplicationsReleasedBy(string repository) => ReleasedApplications ?? [repository];

    /// <summary>What the repository declares to be run around its deployment, or none.</summary>
    public DeclaredCommands? Declared => VerifyCommand is null && BackupCommand is null && !CheckByPort ? null : new DeclaredCommands(VerifyCommand, BackupCommand, RestoreCommand, CheckByPort);
}

/// <summary>
/// What a repository declares to be run around its deployment (ADR 0073, 0074), the maintainer's own lines and never an agent's: the check of its effect, the backup before and the restore after (a migration), and how its liveness is asked.
/// The release runner reads it from its claim and the conductor reads it again from the description when a release is judged.
/// </summary>
public sealed record DeclaredCommands(string? Verify, string? Backup, string? Restore, bool CheckByPort)
{
    /// <summary>Whether the deployment carries data: a backup is taken first and loaded again after, and a release is granted only on the runner's word that both were done.</summary>
    public bool Migrates => Backup is not null;
}

/// <summary>
/// An application of the description that is written wrong: it is set aside and the rest is read. Nothing is done for its repository until it is corrected, because what it declared (where it releases, how it is
/// saved) is then unknown, and an unknown protection is never taken for none (ADR 0129).
/// </summary>
/// <param name="Id">The id the entry gives, or where it stands in the list.</param>
/// <param name="Subject">The repository it speaks of, when the entry says one: that is what is set aside.</param>
/// <param name="Reason">What is wrong, in the words the start would have stopped with.</param>
public sealed record RefusedDescription(string Id, string Subject, string Reason);

/// <summary>The descriptions the product knows, and a version that changes whenever one of them does: an approval records it (ADR 0019).</summary>
public interface IApplicationCatalog
{
    /// <summary>A short identifier of the content of the descriptions; empty when there are none.</summary>
    string Version { get; }

    ApplicationDescription? Find(string workItemId);

    /// <summary>Whether the description says that an application of this repository is built for Android (<c>platform: android</c>, ADR 0126).</summary>
    bool DeclaresAndroid(string repository) => false;

    /// <summary>The applications that are written wrong and were set aside (ADR 0129).</summary>
    IReadOnlyList<RefusedDescription> Refused => [];

    /// <summary>Why nothing is done for this repository (an application of the description that speaks of it was set aside), or null.</summary>
    string? RefusalOf(string repository) => Refused.FirstOrDefault(refused => string.Equals(refused.Subject, repository, StringComparison.OrdinalIgnoreCase))?.Reason;
}

public sealed class EmptyApplicationCatalog : IApplicationCatalog
{
    public string Version => string.Empty;

    public ApplicationDescription? Find(string workItemId) => null;
}

/// <summary>The descriptions read from a file of the private configuration (JSON for now; a provider that reads the repository comes later).</summary>
public sealed partial class ApplicationCatalog : IApplicationCatalog
{
    // What an id says when the application is a repository: the commands around a deployment, a budget and a merge are said of it
    private const string RepositoryPrefix = "repository:";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) } };
    private readonly Dictionary<string, ApplicationDescription> _byId;
    private readonly HashSet<string> _android;

    private ApplicationCatalog(Dictionary<string, ApplicationDescription> byId, HashSet<string> android, List<RefusedDescription> refused, string version)
    {
        Refused = refused;
        _byId = byId;
        _android = android;
        Version = version;
    }

    public bool DeclaresAndroid(string repository) => _android.Contains(repository);

    public IReadOnlyList<RefusedDescription> Refused { get; }

    public string Version { get; }

    public ApplicationDescription? Find(string workItemId) => _byId.GetValueOrDefault(workItemId);

    /// <summary>
    /// Reads the file. A file that cannot be read stops the start. An application that is written wrong is set aside with its reason, and the others are read: one line of one repository never takes the control plane
    /// down (ADR 0129).
    /// </summary>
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

        var read = new Entries();
        foreach (var entry in file?.Applications ?? [])
        {
            read.Add(entry);
        }
        var empty = read.ById.Count == 0 && read.Refused.Count == 0;
        return new ApplicationCatalog(read.ById, read.Android, read.Refused, empty ? string.Empty : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)))[..12].ToLowerInvariant());
    }

    // The applications of a file as they are read, one by one: what holds, and what is set aside with its reason
    private sealed class Entries
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private int _position;

        public Dictionary<string, ApplicationDescription> ById { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Android { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<RefusedDescription> Refused { get; } = [];

        public void Add(JsonElement entry)
        {
            _position++;
            try
            {
                var raw = entry.Deserialize<RawApplication>(Json) ?? throw new InvalidOperationException($"The application {_position} is empty.");
                // Said of the source whatever else is wrong: what keeps a repository out of staging is not lost with a mistake on another line
                if (string.Equals(raw.Platform, "android", StringComparison.OrdinalIgnoreCase) && SourceOf(raw.Source) is { } built)
                {
                    _ = Android.Add(built);
                }
                Keep(Describe(raw));
            }
            catch (Exception failure) when (failure is InvalidOperationException or JsonException)
            {
                var id = TextOf(entry, "id");
                Refused.Add(new RefusedDescription(id ?? $"application {_position}", SubjectOf(id, SourceOf(FieldOf(entry, "source")), _position), failure.Message));
            }
        }

        private void Keep(ApplicationDescription description)
        {
            if (_seen.Add(description.Id))
            {
                ById.Add(description.Id, description);
                return;
            }
            // Which of the two is meant is not known: neither holds
            if (ById.Remove(description.Id, out var first) && !string.Equals(first.Source, description.Source, StringComparison.OrdinalIgnoreCase))
            {
                Refused.Add(new RefusedDescription(first.Id, SubjectOf(first.Id, first.Source, _position), $"The application '{first.Id}' is described twice."));
            }
            throw new InvalidOperationException($"The application '{description.Id}' is described twice.");
        }
    }

    private static JsonElement? FieldOf(JsonElement entry, string name) => entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out var field) ? field : null;

    private static string? TextOf(JsonElement entry, string name) => FieldOf(entry, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    // The repository an entry speaks of: the one its id names, or its source
    private static string SubjectOf(string? id, string? source, int position) =>
        id?.StartsWith(RepositoryPrefix, StringComparison.Ordinal) == true ? id[RepositoryPrefix.Length..] : source ?? id ?? $"application {position}";

    private static ApplicationDescription Describe(RawApplication raw)
    {
        var source = SourceOf(raw.Source);
        if (string.IsNullOrWhiteSpace(raw.Id) || string.IsNullOrWhiteSpace(raw.Kind) || string.IsNullOrWhiteSpace(source))
        {
            throw new InvalidOperationException($"The application '{raw.Id}' is described with at least an id, a kind and a source.");
        }
        var mergeDeploys = MergeDeploysOf(raw);
        // Only the description of a repository can say what a merge into it does: written elsewhere it would be read nowhere, and an operator would believe it holds
        if (mergeDeploys is not null && !raw.Id.StartsWith(RepositoryPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The mergeDeploys of '{raw.Id}' is said of a repository: write it on 'repository:<owner>/<name>'.");
        }
        // thirdParty, third-party: both are written
        var kind = raw.Kind == "third-party" ? "thirdParty" : raw.Kind;
        if (kind is not ("own" or "thirdParty"))
        {
            throw new InvalidOperationException($"The kind of '{raw.Id}' is own or thirdParty.");
        }
        var (backup, restore) = BackupAndRestoreOf(raw);
        return new ApplicationDescription(
            raw.Id,
            kind,
            source,
            mergeDeploys == false,
            WholeStackOf(raw),
            BudgetOf(raw, raw.Budget?.Minutes, "minutes"),
            BudgetOf(raw, raw.Budget?.Attempts, "attempts"),
            CommandOf(raw, raw.Promote?.Verify, "verify"),
            backup,
            restore,
            CheckByPortOf(raw),
            RegistriesOf(raw),
            ReleaseBranchOf(raw, mergeDeploys),
            MergeIsTheReleaseOf(raw, mergeDeploys),
            DeployStatusOf(raw),
            ReleasedApplicationsOf(raw));
    }

    // The applications that a release deploys (ADR 0125): plain ids, said with the release branch; where a deployer applies the branch (ADR 0122), the applications of the problem are what is read, so naming others would be read nowhere
    private static List<string>? ReleasedApplicationsOf(RawApplication raw)
    {
        if (raw.Promote?.Applications is not { } names)
        {
            return null;
        }
        if (raw.Promote.Release is null || raw.Promote.DeployStatus is not null)
        {
            throw new InvalidOperationException($"The promote.applications of '{raw.Id}' needs promote.release, and is not said with promote.deployStatus: it names what a published release deploys.");
        }
        if (names.Count is 0 or > MaxReleasedApplications || names.Any(name => name is null || !ApplicationId().IsMatch(name)) || names.Distinct(StringComparer.Ordinal).Count() != names.Count)
        {
            throw new InvalidOperationException($"The promote.applications of '{raw.Id}' are one to {MaxReleasedApplications} different ids of applications (small letters, digits, dash, underscore and dot, starting with a letter or a digit).");
        }
        return names;
    }

    // The most applications that one repository may release
    private const int MaxReleasedApplications = 20;

    [System.Text.RegularExpressions.GeneratedRegex(@"\A[a-z0-9][a-z0-9._-]{0,99}\z", System.Text.RegularExpressions.RegexOptions.None, 250)]
    private static partial System.Text.RegularExpressions.Regex ApplicationId();

    // The status by which a deployer says that the release branch is applied (ADR 0122): one context, said with the release branch it is about
    private static string? DeployStatusOf(RawApplication raw)
    {
        if (raw.Promote?.DeployStatus is not { } text)
        {
            return null;
        }
        if (raw.Promote.Release is null)
        {
            throw new InvalidOperationException($"The promote.deployStatus of '{raw.Id}' needs promote.release: it is the status of a commit of the release branch.");
        }
        var context = text.Trim();
        if (context.Length == 0)
        {
            throw new InvalidOperationException($"The promote.deployStatus of '{raw.Id}' is the context of a commit status: it cannot be empty.");
        }
        return context;
    }

    // The merge is the release (ADR 0119): said of a repository, and never together with a merge that does not deploy or with a release branch, which say the opposite
    private static bool MergeIsTheReleaseOf(RawApplication raw, bool? mergeDeploys)
    {
        var declared = BooleanOf(raw.Promote?.MergeIsRelease, $"The mergeIsRelease of '{raw.Id}' is true or false.");
        if (declared != true)
        {
            return false;
        }
        if (raw.Id?.StartsWith(RepositoryPrefix, StringComparison.Ordinal) != true)
        {
            throw new InvalidOperationException($"The promote.mergeIsRelease of '{raw.Id}' is said of the repository whose merge deploys: write it on 'repository:<owner>/<name>'.");
        }
        if (mergeDeploys == false || raw.Promote?.Release is not null)
        {
            throw new InvalidOperationException($"The promote.mergeIsRelease of '{raw.Id}' cannot be said with promote.mergeDeploys: false or with promote.release: the merge into the default branch either is the release or is not.");
        }
        return true;
    }

    // The branch that a release is merged into (ADR 0098): said of a repository whose merge into its default branch does not deploy (a release is what deploys it), one plain branch name that is not the default branch's own to guess
    private static string? ReleaseBranchOf(RawApplication raw, bool? mergeDeploys)
    {
        if (raw.Promote?.Release is not { } text)
        {
            return null;
        }
        if (raw.Id?.StartsWith(RepositoryPrefix, StringComparison.Ordinal) != true)
        {
            throw new InvalidOperationException($"The promote.release of '{raw.Id}' is said of the repository that is released: write it on 'repository:<owner>/<name>'.");
        }
        if (mergeDeploys != false)
        {
            throw new InvalidOperationException($"The promote.release of '{raw.Id}' needs promote.mergeDeploys: false: a release is a merge into another branch, so the merge into the default branch must not deploy.");
        }
        var branch = text.Trim();
        if (!Orchestrarr.Core.Missions.BranchName.IsValid(branch))
        {
            throw new InvalidOperationException($"The promote.release of '{raw.Id}' is the name of a branch (letters, digits, dot, dash, underscore and slash, at most 100 characters).");
        }
        return branch;
    }


    // The registries, other than the public ones, that a repository takes its dependencies from (ADR 0084): host names only (no port, no IP address), said of a repository; an address, a path or a wildcard is a mistake said at the start
    private static List<string>? RegistriesOf(RawApplication raw)
    {
        if (raw.Dependencies?.Registries is not { Count: > 0 } hosts)
        {
            return null;
        }
        if (raw.Id?.StartsWith(RepositoryPrefix, StringComparison.Ordinal) != true)
        {
            throw new InvalidOperationException($"The dependencies.registries of '{raw.Id}' is said of the repository whose dependencies they are: write it on 'repository:<owner>/<name>'.");
        }
        if (hosts.Count > MaxRegistries || hosts.Any(host => host is null || !RegistryHost().IsMatch(host)))
        {
            throw new InvalidOperationException($"The dependencies.registries of '{raw.Id}' are at most {MaxRegistries} host names (like registry.example.org): no scheme, no port, no path, no IP address.");
        }
        return [.. hosts.Select(host => host.ToLowerInvariant()).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The most registries that one repository may declare.</summary>
    public const int MaxRegistries = 10;

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?!\d+(\.\d+)*$)[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)+$", System.Text.RegularExpressions.RegexOptions.None, 250)]
    private static partial System.Text.RegularExpressions.Regex RegistryHost();

    // The data a deployment carries (CASE-12): a backup is of no use without the way to load it, and a restore without a backup has nothing to load; written together, on a repository
    private static (string? Backup, string? Restore) BackupAndRestoreOf(RawApplication raw)
    {
        var backup = CommandOf(raw, raw.Promote?.Backup, "backup");
        var restore = CommandOf(raw, raw.Promote?.Restore, "restore");
        if ((backup is null) != (restore is null))
        {
            throw new InvalidOperationException($"The promote.backup and the promote.restore of '{raw.Id}' are written together: a backup is of no use without the way to load it.");
        }
        // The data is looked at before a backup is taken (a deployment that is sick is not saved over a good one) and after it is loaded: no migration without the way to see it
        if (backup is not null && raw.Promote?.Verify is null)
        {
            throw new InvalidOperationException($"The promote.backup of '{raw.Id}' needs a promote.verify: a migration shows that the data is there.");
        }
        return (backup, restore);
    }

    // How a deployment is known to be alive when it has no web route (CASE-12): only "tcp" says something; the other forms of the key (a route, an object) were never read and still are not. A repository's own: written elsewhere it would be read nowhere
    private static bool CheckByPortOf(RawApplication raw)
    {
        if (raw.Promote?.Check is not { ValueKind: JsonValueKind.String } text || text.GetString() != "tcp")
        {
            return false;
        }
        return raw.Id?.StartsWith(RepositoryPrefix, StringComparison.Ordinal) == true
            ? true
            : throw new InvalidOperationException($"The promote.check of '{raw.Id}' is said of the repository that is deployed: write it on 'repository:<owner>/<name>'.");
    }

    // A command that a repository declares to be run around its deployment (CASE-18 verify, CASE-12 backup and restore): said of a repository (its deployment is the one that runs it), one line of text, never empty; anything else is a mistake said at the start
    private static string? CommandOf(RawApplication raw, string? text, string name)
    {
        if (text is null)
        {
            return null;
        }
        if (raw.Id?.StartsWith(RepositoryPrefix, StringComparison.Ordinal) != true)
        {
            throw new InvalidOperationException($"The promote.{name} of '{raw.Id}' is said of the repository that is deployed: write it on 'repository:<owner>/<name>'.");
        }
        var command = text.Trim();
        if (command.Length == 0 || command.Length > MaxVerifyLength || command.IndexOfAny(['\r', '\n', '\0']) >= 0)
        {
            throw new InvalidOperationException($"The promote.{name} of '{raw.Id}' is one line of at most {MaxVerifyLength} characters.");
        }
        return command;
    }

    /// <summary>The longest declared command: a line of a shell, not a script.</summary>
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
        if (raw.Id?.StartsWith(RepositoryPrefix, StringComparison.Ordinal) != true)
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
        if (raw.Id?.StartsWith(RepositoryPrefix, StringComparison.Ordinal) != true)
        {
            throw new InvalidOperationException($"The staging requirement of '{raw.Id}' is said of the repository whose compose file describes it: write it on 'repository:<owner>/<name>'.");
        }
        return requirement == "full-stack";
    }

    // true or false, written as a boolean or as the text of one (a YAML description is read as text); anything else is a mistake said at the start
    private static bool? MergeDeploysOf(RawApplication raw) => BooleanOf(raw.Promote?.MergeDeploys, $"The mergeDeploys of '{raw.Id}' is true or false.");

    private static bool? BooleanOf(JsonElement? written, string mistake) => written switch
    {
        null or { ValueKind: JsonValueKind.Null } => null,
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        { ValueKind: JsonValueKind.String } text when bool.TryParse(text.GetString(), out var value) => value,
        _ => throw new InvalidOperationException(mistake),
    };

    // The source is written as a name (a repository, an image) or as an object that says which: { repository: ... } or { image: ... }
    private static string? SourceOf(JsonElement? source) => source switch
    {
        { ValueKind: JsonValueKind.String } text => text.GetString(),
        { ValueKind: JsonValueKind.Object } fields when fields.TryGetProperty("repository", out var repository) && repository.ValueKind == JsonValueKind.String => repository.GetString(),
        { ValueKind: JsonValueKind.Object } fields when fields.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.String => image.GetString(),
        _ => null,
    };

    private sealed record FileShape(List<JsonElement>? Applications);

    private sealed record RawApplication(string? Id, string? Kind, JsonElement? Source, RawPromote? Promote, RawStaging? Staging = null, RawBudget? Budget = null, RawDependencies? Dependencies = null, string? Platform = null);

    private sealed record RawDependencies(List<string>? Registries);

    private sealed record RawBudget(int? Minutes, int? Attempts);

    private sealed record RawStaging(string? Requirement);

    private sealed record RawPromote(JsonElement? MergeDeploys, string? Verify = null, string? Backup = null, string? Restore = null, JsonElement? Check = null, string? Release = null, JsonElement? MergeIsRelease = null, string? DeployStatus = null, List<string>? Applications = null);
}
