using System.Text.RegularExpressions;
using Orchestrarr.Core.Forge;

namespace Orchestrarr.Core.Missions;

/// <summary>A change that may have sent a secret out: the file, the secrets it reaches, and what it does with them, in words for the maintainer.</summary>
public sealed record ExposureSign(string Path, IReadOnlyList<string> Secrets, string What)
{
    /// <summary>How the note of a problem escalated on a suspected exposure starts: the bell reads it.</summary>
    public const string NotePrefix = "suspected exposure:";

    /// <summary>The reason given when the problem is stopped and the maintainer told (ADR 0065).</summary>
    public string Reason =>
        $"{NotePrefix} the change reads {string.Join(", ", Secrets)}, which the CI gives to the agent's branch ({What}, {Path}); the CI may already have run it: revoke it where it was issued";
}

/// <summary>
/// The control afterwards of a branch that the agent pushed (ADR 0065, the maintainer's decision of 2026-11-30): the agent pushes, the CI runs what it pushed with the
/// secrets that the repository gives to its branches (accepted and noted, ADR 0063), and the control plane, when it reads the change, looks for what would make that
/// code take one of those secrets: a line that names one of them, or that dumps the whole environment. It only looks where the CI gives a secret, and only at the lines
/// added outside the prose (Markdown and reStructuredText). A file the forge shows no lines of (too large, binary) is not read: a lock file of a dependency update is one. Only the final change of the branch is read, not each push. Pure.
/// </summary>
public static partial class SecretExposure
{
    /// <summary>
    /// What the CI gives to the agent's branches, as the frame read it: a frame that could not tell whether a branch reaches a credential cannot tell which secrets reach it either, so every secret may (the dump of the
    /// environment and a credential-like read are looked for).
    /// </summary>
    public static IReadOnlyList<string> Given(RepositoryFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return frame.BranchCanReachWriteCredential is null ? [.. frame.GivenSecrets.Append(RepositoryFrame.EverySecret).Distinct(StringComparer.Ordinal)] : frame.GivenSecrets;
    }

    /// <summary>The first sign in the change, or null. <paramref name="given"/> is what the frame of the repository says its CI gives to the agent's branches.</summary>
    public static ExposureSign? Sign(BranchChange change, IReadOnlyList<string> given)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(given);
        if (given.Count == 0)
        {
            return null;
        }
        // The forge's names of secrets are not case-sensitive: a workflow may write the name in any case
        var named = given.Where(name => !string.Equals(name, RepositoryFrame.EverySecret, StringComparison.Ordinal)).ToList();
        var everything = given.Contains(RepositoryFrame.EverySecret, StringComparer.Ordinal);
        foreach (var file in change.Files.Where(file => !IsDocumentation(file.Path)))
        {
            foreach (var line in Added(file.Patch))
            {
                var reached = named.Where(name => Regex.IsMatch(line, $@"(?<![A-Za-z0-9_]){Regex.Escape(name)}(?![A-Za-z0-9_])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100))).ToList();
                if (reached.Count > 0)
                {
                    return new ExposureSign(file.Path, reached, "a line names it");
                }
                if (EnvironmentDump().IsMatch(line))
                {
                    return new ExposureSign(file.Path, named.Count > 0 ? named : [RepositoryFrame.EverySecret], "a line dumps the whole environment");
                }
                // A workflow that hands the whole context over: the names are not known, so a line that reads a credential-like variable is a sign (the token of the run is read-only, ADR 0063)
                if (everything && CredentialRead().Match(line) is { Success: true } read && !string.Equals(read.Groups["name"].Value, "GITHUB_TOKEN", StringComparison.OrdinalIgnoreCase))
                {
                    return new ExposureSign(file.Path, [read.Groups["name"].Value], "a line reads a credential-like variable");
                }
            }
        }
        return null;
    }

    // Prose only: a script kept under docs/ or a .txt file read at build time (CMakeLists.txt) runs as well
    private static bool IsDocumentation(string path) =>
        path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".rst", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Added(string? patch) =>
        (patch ?? string.Empty).Split('\n').Where(line => line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal)).Select(line => line[1..]);

    // The whole environment written somewhere: printed, serialised, listed
    [GeneratedRegex(@"\bprintenv\b|(^\s*|run:\s*|[|;&]\s*|\$\(\s*|`\s*|\b(sudo|nohup|exec|time|xargs)\s+)env\s*($|[|>)`]|\d+>)|^\s*set\s*$|JSON\.stringify\(\s*process\.env|Object\.(entries|keys|values)\(\s*process\.env\s*\)|\bdict\(\s*os\.environ\s*\)|print\(\s*os\.environ\s*\)|os\.environ\.items\(\)|Environment\.GetEnvironmentVariables\(\)|Get-ChildItem\s+env:|\bgci\s+env:|System\.getenv\(\s*\)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex EnvironmentDump();

    // A variable whose name says it is a credential, read from the environment
    [GeneratedRegex(@"(os\.environ(\.get)?\s*[\[(]\s*['""]|os\.getenv\(\s*['""]|process\.env\.|process\.env\[\s*['""]|GetEnvironmentVariable\(\s*""|System\.getenv\(\s*""|\$\{?|\$env:)(?<name>[A-Za-z_]*(TOKEN|SECRET|PASSWORD|PASSWD|API_KEY|PRIVATE_KEY|CREDENTIAL)[A-Za-z0-9_]*)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex CredentialRead();
}
