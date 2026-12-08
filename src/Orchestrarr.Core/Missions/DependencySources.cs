using System.Text.RegularExpressions;

namespace Orchestrarr.Core.Missions;

/// <summary>
/// Where a change makes the dependencies come from (ADR 0055): a maintenance raises a version from the registry of its ecosystem; it does not point a manifest at an address, a git repository or a local path, and a container file does not
/// pipe a downloaded script into a shell. Read on the lines that a change adds (the free agent) or on the whole file (a repair): one rule for both, so neither carries a dependency that no registry vouches for.
/// </summary>
public static partial class DependencySources
{
    // The keys of package.json that say where the project lives, not where a dependency comes from
    private static readonly string[] NpmMetadata = ["homepage", "url", "repository", "bugs", "funding", "author", "email", "web", "$schema", "description", "license"];

    /// <summary>Whether this rule reads the file (a manifest of a package manager or a container file).</summary>
    public static bool Reads(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return RuleFor(path[(path.LastIndexOf('/') + 1)..]) is not null;
    }

    /// <summary>Why these lines of this file fetch a dependency from outside a registry, or null when they do not (or when the file is not a manifest nor a container file).</summary>
    public static string? Foreign(string path, IEnumerable<string> lines, IReadOnlyList<string>? registries = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(lines);
        var name = path[(path.LastIndexOf('/') + 1)..];
        var rule = RuleFor(name);
        if (rule is null)
        {
            return null;
        }
        var npm = name == "package.json";
        // A registry is where a manifest may fetch a package from; a script that a container file downloads and runs is not a package, whatever host it comes from
        var container = IsContainerFile(name);
        var line = lines.FirstOrDefault(candidate => rule.IsMatch(candidate) && !(npm && NpmMetadata.Any(key => candidate.TrimStart().StartsWith($"\"{key}\"", StringComparison.Ordinal))) && (container || !FromRegistries(candidate, registries)));
        return line is null ? null : $"'{path}' fetches something from outside a registry ({Shown(line)}): a maintenance takes its dependencies from the registry of its ecosystem";
    }

    /// <summary>The hosts that a lock file or a manifest may fetch from: the registries of the ecosystems, and the ones that the description of the repository declares (ADR 0084). A file that a change points elsewhere is a change of what is installed.</summary>
    private static readonly string[] Registries = ["registry.npmjs.org", "registry.yarnpkg.com", "pypi.org", "files.pythonhosted.org", "crates.io", "static.crates.io", "index.crates.io", "repo.packagist.org", "rubygems.org"];

    /// <summary>The hosts of the addresses that a line names, as a client reads them: the address ends at the first <c>/</c>, <c>?</c>, <c>#</c> or <c>\</c>, what comes before an <c>@</c> is a user and not a host, and a port is not part of the host.</summary>
    public static IReadOnlyList<string> AddressHosts(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return [.. Address().Matches(line).Select(address => address.Groups[1].Value.Split('@')[^1].Split(':')[0])];
    }

    /// <summary>Whether a host is a registry: one of the ecosystems, or one that the description of the repository declares (ADR 0084).</summary>
    public static bool IsRegistry(string host, IReadOnlyList<string>? declared)
    {
        ArgumentNullException.ThrowIfNull(host);
        return Registries.Contains(host, StringComparer.OrdinalIgnoreCase) || declared is not null && declared.Contains(host, StringComparer.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"[a-z][a-z0-9+.-]*://([^/?#\\\s""']+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex Address();

    // A line that names registries only, the ones of the ecosystems or the ones that the repository declares (ADR 0084), and no repository, no path: a mirror or a private registry is where the dependencies of that repository come from
    private static bool FromRegistries(string line, IReadOnlyList<string>? declared)
    {
        var hosts = AddressHosts(line);
        return hosts.Count > 0 && !NotARegistry().IsMatch(line) && hosts.All(host => IsRegistry(host, declared));
    }

    // What no registry vouches for, whatever the host: a repository, a local path, an editable install
    [GeneratedRegex(@"git\+|\bgit:|\bfile:|\blink:|\bportal:|--editable|^\s*-e\s|\bgithub:|\bgitlab:|\bbitbucket:", RegexOptions.IgnoreCase, 250)]
    private static partial Regex NotARegistry();

    /// <summary>
    /// Why these lines of a <c>package.json</c> make a script that judges the code (test, lint, build, check, type check) unable to fail, or null. What the pipeline runs is as much the judge as the pipeline (ADR 0055): a net, not a
    /// proof, read for every operation.
    /// </summary>
    public static string? ScriptWeakening(string path, IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(lines);
        if (path[(path.LastIndexOf('/') + 1)..] != "package.json")
        {
            return null;
        }
        var line = lines.FirstOrDefault(candidate => NeutralScript().IsMatch(candidate));
        return line is null ? null : $"'{path}' makes a script that judges the code unable to fail ({Shown(line)}): a check is never weakened to pass";
    }

    [GeneratedRegex(@"""(pre)?(test|lint|build|check|ci|verify|typecheck|type-check)[\w:.-]*""\s*:\s*""\s*(exit\s+0|true|:|echo\b[^""]*)\s*""|""(test|lint|build|check|ci|verify|typecheck)[\w:.-]*""\s*:\s*""[^""]*(\|\|\s*(true|exit\s+0|:)|--passWithNoTests|--no-fail)", RegexOptions.IgnoreCase, 250)]
    private static partial Regex NeutralScript();

    private static Regex? RuleFor(string name) => name switch
    {
        "package.json" => Npm(),
        "pyproject.toml" or "Pipfile" or "setup.cfg" or "setup.py" => PythonProject(),
        "go.mod" => Go(),
        "Cargo.toml" => Cargo(),
        "Gemfile" => Bundler(),
        "composer.json" => Composer(),
        "Directory.Packages.props" or "Directory.Build.props" => NuGet(),
        _ when name.StartsWith("requirements", StringComparison.Ordinal) && name.EndsWith(".txt", StringComparison.Ordinal) => Pip(),
        _ when name.EndsWith(".csproj", StringComparison.Ordinal) => NuGet(),
        _ when IsContainerFile(name) => PipedScript(),
        _ => null,
    };

    private static bool IsContainerFile(string name) =>
        name.StartsWith("Dockerfile", StringComparison.Ordinal) || name.StartsWith("Containerfile", StringComparison.Ordinal) || name.EndsWith(".Dockerfile", StringComparison.Ordinal);

    private static string Shown(string line)
    {
        var trimmed = line.Trim();
        return trimmed.Length > 120 ? trimmed[..120] : trimmed;
    }

    [GeneratedRegex(@"""\s*:\s*""(git\+|git:|github:|gitlab:|bitbucket:|https?:|file:|link:|portal:)", RegexOptions.IgnoreCase, 250)]
    private static partial Regex Npm();

    [GeneratedRegex(@"^\s*(-e\s|--editable\b|--index-url\b|--extra-index-url\b|-i\s|--find-links\b|-f\s|--trusted-host\b|git\+|https?://|file:)|@\s*(git\+|https?://|file:)", RegexOptions.IgnoreCase, 250)]
    private static partial Regex Pip();

    [GeneratedRegex(@"@\s*(git\+|https?://|file:)|^\s*(git|url)\s*=\s*""|\{[^}]*\b(git|path|url)\s*=", RegexOptions.IgnoreCase, 250)]
    private static partial Regex PythonProject();

    [GeneratedRegex(@"^\s*replace\b", RegexOptions.None, 250)]
    private static partial Regex Go();

    [GeneratedRegex(@"\{[^}]*\b(git|path)\s*=|^\s*git\s*=|^\s*\[patch\b", RegexOptions.None, 250)]
    private static partial Regex Cargo();

    [GeneratedRegex(@"\b(git|github|path):\s*['""]|:(git|github|path)\s*=>", RegexOptions.None, 250)]
    private static partial Regex Bundler();

    [GeneratedRegex(@"""type""\s*:\s*""(vcs|path|git|artifact)""", RegexOptions.IgnoreCase, 250)]
    private static partial Regex Composer();

    [GeneratedRegex(@"RestoreSources|RestoreAdditionalProjectSources", RegexOptions.None, 250)]
    private static partial Regex NuGet();

    // A script downloaded and run in one step, or a file added from an address
    [GeneratedRegex(@"\b(curl|wget)\b[^|#]*\|\s*(sudo\s+)?(ba|z|da|k)?sh\b|^\s*ADD\s+(--[a-z-]+=\S+\s+)*https?://", RegexOptions.IgnoreCase, 250)]
    private static partial Regex PipedScript();
}
