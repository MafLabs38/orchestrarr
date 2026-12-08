using Orchestrarr.Core.Forge;

namespace Orchestrarr.Core.Missions;

/// <summary>
/// What may be **integrated** when a free agent makes a change, for a problem that has no pull request or for a pull request that does not pass (ADR 0048, ADR 0077). Inside the machine the agent is free: it installs, builds, tests and breaks what it needs, and no rule says how it works.
/// The frame is on what it hands over, because that is what reaches a repository and then production: never the files that carry secrets, the files that instruct an agent or the repository's own metadata; the pipelines are maintenance like the rest (the maintainer, 2026-11-26, ADR 0055). Whatever the
/// agent did with the tests and the dependencies is its own judgement, and the pipelines and the controller judge it afterwards. It is read by the control plane that opens the pull request:
/// the control plane's own reading is the one that counts.
/// </summary>
public static partial class ChangePolicy
{
    /// <summary>The forge lists 300 files of a comparison at most, and a list that fills its three pages may have been cut: so 299 files at most. The controller lists them all.</summary>
    public const int MaxFiles = 299;
    /// <summary>The bounds are on the patch that the forge gives (its characters), which is what the controller and the policy read.</summary>
    public const int MaxFilePatch = 1_000_000;
    public const int MaxTotalPatch = 4_000_000;

    /// <summary>The paths that never leave the machine, whatever the problem: the repository's own metadata, where the dependencies come from, what carries a secret, what instructs an agent.</summary>
    public static readonly IReadOnlyList<string> ProtectedPaths =
    [
        ".git/**", "**/.git/**", "**/.gitmodules", "**/.gitattributes",
        // Where the dependencies come from: a registry that a change points elsewhere is a change of what is installed, not of what is asked for
        "**/.npmrc", "**/.yarnrc*", "**/pip.conf", "**/.pypirc", "**/.netrc", "**/NuGet.config", "**/nuget.config", "**/NuGet.Config", "**/.pnpmfile.cjs", "**/bunfig.toml", "**/.cargo/config*",
        "**/.claude/**", "**/CLAUDE.md", "**/CLAUDE.local.md", "**/AGENTS.md", "**/.cursorrules", "**/.cursor/**", "**/.mcp.json",
        "**/.env", "**/.env.*", "**/*.pem", "**/*.key", "**/*.p12", "**/*.pfx", "**/id_rsa*", "**/id_ed25519*", "**/*.enc.yaml", "**/*.enc.yml", "**/*.enc.json", "**/secrets/**", "**/credentials*",
    ];

    /// <summary>Whether the path may not leave the machine: the protected paths, and the floor of the frame that no mission lifts.</summary>
    public static bool IsProtected(string path) => PathPatterns.AnyMatches(ProtectedPaths, [path]) || PathPatterns.AnyMatches(ForbiddenPathsDefaults.Floor, [path]);

    /// <summary>The statuses of a file that a change may have: what a developer's change does to a file (ADR 0078). A file that was copied is not one: the forge says it when a file is added with the same content, which it does not here.</summary>
    private static readonly string[] CarriedStatuses = ["added", "modified", "changed", "removed", "renamed"];

    /// <summary>
    /// Why what a branch holds cannot become a pull request, or null when it can. **The forge's own reading**, never a runner's: how many files, where (this policy and the paths that the frame of the mission forbids), what happened to each,
    /// how big, and whether it is text (the forge gives no patch for a binary file or a very large one: a generated file may have none, anything else without a patch is refused). <paramref name="before"/> and <paramref name="after"/> are the
    /// texts of the workflows that the change touches, at the merge base and at the commit (ADR 0057): a workflow is then read as YAML and compared; a text that could not be read is null, and a workflow
    /// that is new has no text before. <paramref name="newFilesOnly"/>: when given, the change carries only files that are added, and only at these paths (the creation of a pipeline, ADR 0071).
    /// </summary>
    public static string? Refusal(BranchChange change, IEnumerable<string>? forbidden = null, IReadOnlyDictionary<string, string?>? before = null, IReadOnlyDictionary<string, string?>? after = null, IReadOnlyList<string>? newFilesOnly = null, IReadOnlyList<string>? registries = null)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.Files.Count is 0 or > MaxFiles || !change.FilesComplete)
        {
            return $"a change carries between 1 and {MaxFiles} files";
        }
        // The commit that is proved is the one that is merged: a branch that the default branch left behind would land as another tree than the one that staging proved, so the agent rebases it (ADR 0080)
        if (change.BehindBy != 0)
        {
            return "the default branch moved since the change was made: rebase the branch onto it and push it again, the proof is of the tree that will be merged";
        }
        // What the controller reads is the only guard against a subtle line in a permitted file: a change that it could not read in full is refused, and the agent makes it smaller or in several steps (the ceiling is high: a migration that touches a few hundred files is read)
        var readable = change.Files.Where(file => !IsGenerated(file.Path) && !IsRemoval(file)).ToList();
        // The controller reads the list of every file and the changed lines of those that are not generated: a change that it could not read in full is refused, and the agent makes it smaller or in several steps
        if (readable.Sum(file => LineText(file.Patch).Length) > LinesCharacters || Stat(change).Length > StatCharacters)
        {
            return $"the change is too large for the controller to read in full (at most {StatCharacters} characters of the list of files and {LinesCharacters} characters of changed lines)";
        }
        long total = 0;
        foreach (var file in change.Files)
        {
            if (!IsPlainPath(file.Path))
            {
                return $"the path '{file.Path}' is not one that a change may carry";
            }
            if (forbidden is not null && PathPatterns.AnyMatches(forbidden, [file.Path]))
            {
                return $"the path '{file.Path}' is forbidden by the frame of the mission";
            }
            // The creation of a pipeline (CASE-17) carries new files only, and only where a pipeline lives: nothing that exists is touched, no code, no test, no dependency
            if (newFilesOnly is not null && (!string.Equals(file.Status, "added", StringComparison.Ordinal) || !PathPatterns.AnyMatches(newFilesOnly, [file.Path])))
            {
                return $"creating a pipeline carries new files only, a workflow and the declarative configuration of a linter: '{file.Path}' ({file.Status}) is not one";
            }
            // What it creates under .github is a workflow written as the forge reads it (a name in another case is not judged as one), and it keeps to a read-only token and to the pull requests and pushes (ADR 0071)
            if (newFilesOnly is not null && file.Path.StartsWith(".github/", StringComparison.OrdinalIgnoreCase))
            {
                if (!WorkflowStructure.IsWorkflow(file.Path))
                {
                    return $"creating a pipeline carries new files only, a workflow and the declarative configuration of a linter: '{file.Path}' is not a workflow the forge reads";
                }
                // A workflow that was not read cannot be judged: it is refused here, not left to a later check
                if (Text(after, file.Path) is not { } created)
                {
                    return $"the pipeline '{file.Path}' was not read after the change: what cannot be read cannot be judged";
                }
                if (WorkflowStructure.CreationRefusal(file.Path, created) is { } creation)
                {
                    return creation;
                }
            }
            if (IsProtected(file.Path))
            {
                return $"the path '{file.Path}' is protected: a change never carries the files that hold a secret, the files that instruct an agent or where the dependencies come from";
            }
            // A file that was moved is read at both paths: what it was and what it became are both a path of the change (a protected file is not moved to a plain name, nor a plain one onto a protected name)
            if (file.PreviousPath is { } previous && (!IsPlainPath(previous) || IsProtected(previous) || forbidden is not null && PathPatterns.AnyMatches(forbidden, [previous])))
            {
                return $"the path '{previous}' of '{file.Path}' is not one that a change may carry";
            }
            // A pipeline is never taken away, and a move is a way of taking it away (the pipeline at the new path is read as a pipeline only if it is still one)
            if (file.PreviousPath is { } moved && PipelineChanges.IsPipeline(moved))
            {
                return $"the pipeline '{moved}' is moved to '{file.Path}': a pipeline is never taken away";
            }
            if (string.Equals(file.Status, "renamed", StringComparison.Ordinal) && file.PreviousPath is null)
            {
                return $"'{file.Path}' is renamed and the forge did not say from where: it cannot be judged";
            }
            // A pipeline that the frame lets this operation change is never weakened by it (ADR 0055): a workflow read as YAML against the file before it; the image an application runs on is the controller's to read on the patch
            if (PipelineChanges.IsPipeline(file.Path) && PipelineGuard(file, before, after) is { } weakened)
            {
                return weakened;
            }
            // A manifest or a container file takes its dependencies from a registry (ADR 0055): read on the lines that the change adds
            if ((DependencySources.Foreign(file.Path, AddedLines(file.Patch), registries) ?? DependencySources.ScriptWeakening(file.Path, AddedLines(file.Patch))) is { } foreignDependency)
            {
                return foreignDependency;
            }
            if (!CarriedStatuses.Contains(file.Status, StringComparer.Ordinal))
            {
                return $"'{file.Path}' is {file.Status}: a change is carried as files added, modified, removed or renamed";
            }
            // A file with no patch is one that the forge could not show: a binary file, an empty one, or one that is too large. Nothing is integrated that nobody could read, a lock file included.
            // What takes a file away adds nothing that has to be read (a deletion, a rename that changes no line): the controller sees the path, the status and the size
            if (IsRemoval(file))
            {
                continue;
            }
            var size = file.Patch?.Length ?? 0;
            total += size;
            if (IsGenerated(file.Path) && file.Patch is { } lockPatch && ForeignSource(file.Path, lockPatch, registries) is { } foreign)
            {
                return $"the lock file '{file.Path}' points at {foreign}, which is not a registry that this policy knows";
            }
            if (size > MaxFilePatch || total > MaxTotalPatch || file.Patch is null)
            {
                return $"the file '{file.Path}' is too big, or is not text";
            }
        }
        return null;
    }

    // A file that is taken away, or moved without a line changed: nothing in it is added to the repository
    private static bool IsRemoval(BranchFile file) =>
        string.Equals(file.Status, "removed", StringComparison.Ordinal) || string.Equals(file.Status, "renamed", StringComparison.Ordinal) && file.Changes == 0;

    private static readonly string[] GeneratedNames = ["package-lock.json", "npm-shrinkwrap.json", "yarn.lock", "pnpm-lock.yaml", "Pipfile.lock", "poetry.lock", "Cargo.lock", "composer.lock", "Gemfile.lock", "go.sum"];

    /// <summary>The hosts that a lock file may fetch from: the registries of the ecosystems, and the ones that the description of the repository declares (ADR 0084). A lock file that a change points elsewhere is a change of what is installed.</summary>
    private static readonly string[] Registries = ["registry.npmjs.org", "registry.yarnpkg.com", "pypi.org", "files.pythonhosted.org", "crates.io", "static.crates.io", "index.crates.io", "repo.packagist.org", "rubygems.org"];

    /// <summary>A file that a tool writes (a lock file), by its name: its lines are not shown to the controller, so the policy reads them itself.</summary>
    public static bool IsGenerated(string path) => GeneratedNames.Contains(path[(path.LastIndexOf('/') + 1)..], StringComparer.Ordinal);

    /// <summary>A path the control plane and the runner both agree to carry: relative, plain characters, no spaces or quotes (a name that needs quoting in a script is refused, not escaped).</summary>
    public static bool IsPlainPath(string path) => path.Length is > 0 and <= 200 && PlainPath().IsMatch(path) && !path.StartsWith('/') && !path.Split('/').Any(segment => segment is "" or "." or "..");

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9_./@+-]+$", System.Text.RegularExpressions.RegexOptions.None, 250)]
    private static partial System.Text.RegularExpressions.Regex PlainPath();

    [System.Text.RegularExpressions.GeneratedRegex(@"[a-z][a-z0-9+.-]*://([^/\s""']+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant, 250)]
    private static partial System.Text.RegularExpressions.Regex Address();

    // The host of the first address that the lines ADDED to a lock file name and that is not a registry, or null when they all are
    private static readonly string[] NpmFamily = ["package-lock.json", "npm-shrinkwrap.json", "yarn.lock", "pnpm-lock.yaml"];

    private static string? ForeignSource(string path, string patch, IReadOnlyList<string>? registries) =>
        ForeignHost(path, patch.Split('\n').Where(line => line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal)).Select(line => line[1..]), registries);

    /// <summary>The host of the first address that these lines, added to a lock file, fetch from and that is not a registry; null when they all are. Read for a free agent's change and for a repair.</summary>
    public static string? ForeignHost(string path, IEnumerable<string> addedLines, IReadOnlyList<string>? registries = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(addedLines);
        // The lock files of npm and yarn say where a package comes from in a few keys (and carry funding and homepage links beside them); the others (Cargo, poetry, Pipfile, composer, go) are read for every address that they add
        var everything = !NpmFamily.Contains(path[(path.LastIndexOf('/') + 1)..], StringComparer.Ordinal);
        // Only the lines that say where a package comes from (a funding link or a homepage is not where it is fetched from)
        foreach (var line in addedLines.Where(line => everything || line.Contains("resolved", StringComparison.Ordinal) || line.Contains("tarball", StringComparison.Ordinal) || line.Contains("resolution", StringComparison.Ordinal)))
        {
            if (AddressHosts(line).FirstOrDefault(host => !IsRegistry(host, registries)) is { } foreign)
            {
                return foreign;
            }
        }
        return null;
    }

    /// <summary>The hosts of the addresses that a line names (without a user or a port).</summary>
    public static IReadOnlyList<string> AddressHosts(string line) =>
        [.. Address().Matches(line).Select(address => address.Groups[1].Value.Split('@')[^1].Split(':')[0])];

    /// <summary>Whether a host is a registry: one of the ecosystems, or one that the description of the repository declares (ADR 0084).</summary>
    public static bool IsRegistry(string host, IReadOnlyList<string>? declared) =>
        Registries.Contains(host, StringComparer.OrdinalIgnoreCase) || declared is not null && declared.Any(registry => string.Equals(registry.Split(':')[0], host, StringComparison.OrdinalIgnoreCase));

    private static string? Text(IReadOnlyDictionary<string, string?>? texts, string path) => texts is not null && texts.TryGetValue(path, out var text) ? text : null;

    // A pipeline file that the frame lets this operation change: a GitHub workflow is read as YAML at the commit and at the merge base (a text that could not be read is not judged as if it were fine); a pipeline file of another
    // forge is read for the lines that it adds, as text (ADR 0084)
    private static string? PipelineGuard(BranchFile file, IReadOnlyDictionary<string, string?>? before, IReadOnlyDictionary<string, string?>? after)
    {
        if (!WorkflowStructure.IsWorkflow(file.Path))
        {
            return PipelineChanges.Guard(file.Path, null, string.Empty, [.. AddedLines(file.Patch)]);
        }
        if (after is null || !after.TryGetValue(file.Path, out var now) || now is null)
        {
            return $"the pipeline '{file.Path}' could not be read at the commit of the change: it cannot be judged";
        }
        string? was = null;
        if (before is not null && before.TryGetValue(file.Path, out var old))
        {
            if (old is null)
            {
                return $"the pipeline '{file.Path}' could not be read before the change: what the change takes out of it cannot be judged";
            }
            was = old;
        }
        return PipelineChanges.Guard(file.Path, was, now, [.. AddedLines(file.Patch)]);
    }

    /// <summary>
    /// What the control plane read in the change that the controller must weigh and that no rule refuses (ADR 0084): what the change takes out of a pipeline (read as YAML), a pipeline file of another forge that it changes, and
    /// the tests that it removes or skips. Facts, never verdicts: a developer does these things for good reasons, and the controller judges the reason. At most a few, so that they stay readable.
    /// </summary>
    public static IReadOnlyList<string> Observations(BranchChange change, IReadOnlyDictionary<string, string?>? before = null, IReadOnlyDictionary<string, string?>? after = null)
    {
        ArgumentNullException.ThrowIfNull(change);
        var found = new List<string>();
        foreach (var file in change.Files)
        {
            if (PipelineChanges.IsPipeline(file.Path))
            {
                found.AddRange(PipelineChanges.Observations(file.Path, Text(before, file.Path), Text(after, file.Path)));
            }
            if (TestChanges.Of(file.Path, file.Status, AddedLines(file.Patch)) is { } test)
            {
                found.Add(test);
            }
        }
        return found.Count > MaxObservations ? [.. found.Take(MaxObservations), $"and {found.Count - MaxObservations} more"] : found;
    }

    private const int MaxObservations = 20;

    private static IEnumerable<string> AddedLines(string? patch) =>
        (patch ?? string.Empty).Split('\n').Where(line => line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal)).Select(line => line[1..]);

    // The changed lines of a patch (those that start with a plus or a minus), as the controller reads them
    private static string LineText(string? patch) =>
        patch is null ? string.Empty : string.Join('\n', patch.Split('\n').Where(line => line.StartsWith('+') || line.StartsWith('-')).Select(line => line.TrimEnd('\r')));

    // The same, for an exposed secret (ADR 0061): each exposed value is masked, and a file whose value could not be read has its lines taken out said and not shown
    private static string LineText(BranchFile file, SecretRedaction redaction) =>
        string.Join('\n', LineText(file.Patch).Split('\n').Where(line => line.Length > 0).Select(line => line.StartsWith('-') && redaction.HidesRemovedOf(file.Path) ? RemovedNotShown : redaction.Mask(line)));

    private const string RemovedNotShown = "-[a line taken out, not shown]";

    /// <summary>What the controller reads of a change, at most: the files it lists, the characters of the lines it reads. A change above is refused to be made smaller; below, it is read in full.</summary>
    private const int StatCharacters = 30_000;
    private const int LinesCharacters = 60_000;

    /// <summary>The most that <see cref="Reading"/> returns: the list of the files (and the generated ones named again), the changed lines, and a few sentences.</summary>
    public const int MaxReadingCharacters = (2 * StatCharacters) + LinesCharacters + 1_000;

    private static string Stat(BranchChange change) =>
        string.Join("; ", change.Files.Select(file => $"{file.Path} ({file.Status}{(file.PreviousPath is null ? string.Empty : $" from {file.PreviousPath}")}, {file.Changes} lines)"));

    /// <summary>
    /// What the controller reads of a change (ADR 0048): the size of every file, then the changed lines of the files that are not generated, from the forge's patches. A cut is said. The lines are the worker's own text: the
    /// controller reads them as data. For an exposed secret (<paramref name="redaction"/>, ADR 0061) the exposed value is masked wherever it shows, and the lines taken out of a file whose value could not be read are said and not
    /// shown: no prompt and no store of the control plane holds the credential, and the controller still sees every other line. <paramref name="observations"/>: what the control plane read
    /// that no rule refuses (<see cref="Observations"/>), said to the controller after the files.
    /// </summary>
    public static string Reading(BranchChange change, SecretRedaction? redaction = null, IReadOnlyList<string>? observations = null)
    {
        ArgumentNullException.ThrowIfNull(change);
        var stat = Stat(change);
        var shown = change.Files.Where(file => !IsGenerated(file.Path) && !IsRemoval(file) && file.Patch is { Length: > 0 }).ToList();
        var lines = string.Join('\n', shown.Select(file => redaction is null ? LineText(file.Patch) : LineText(file, redaction)));
        // A change that the policy let through is read in full: the cut is what a change that was not put through the policy would meet
        var cut = stat.Length > StatCharacters || lines.Length > LinesCharacters || change.Files.Count > MaxFiles;
        var statText = stat.Length > StatCharacters ? stat[..StatCharacters] : stat;
        var linesText = lines.Length > LinesCharacters ? lines[..LinesCharacters] : lines;
        var text = $"files: {statText}. Lines: {(linesText.Length == 0 ? "none that are not generated" : linesText)}";
        var generated = change.Files.Where(file => IsGenerated(file.Path)).Select(file => file.Path).ToList();
        var observed = observations is { Count: > 0 } ? $". Observed by the control plane (facts for you to weigh, nothing refused): {string.Join("; ", observations)}" : string.Empty;
        return $"{text}{observed}{(generated.Count > 0 ? $". Generated files changed too (their lines are not shown, the control plane checked that every address in them is a registry): {string.Join(", ", generated)}" : string.Empty)}{(cut ? " [CUT: the rest is not shown]" : string.Empty)}";
    }
}
