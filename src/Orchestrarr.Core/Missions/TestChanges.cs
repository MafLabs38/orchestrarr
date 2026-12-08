using System.Text.RegularExpressions;

namespace Orchestrarr.Core.Missions;

/// <summary>
/// What a change does to the tests, read on what the forge says of the change and never on a runner's word (ADR 0084). A test that is taken out or skipped can be a repair (a test of a function that no longer exists) or a way to
/// make a check pass; no rule can tell which, so the control plane **says it** and the controller judges it with the problem in hand. Language-agnostic on purpose: a path that looks like a test, and the few lines that every
/// framework writes to skip one.
/// </summary>
public static partial class TestChanges
{
    /// <summary>The observation on one file of a change, or null when it neither removes a test file nor adds a skipped test.</summary>
    public static string? Of(string path, string status, IEnumerable<string> addedLines)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(addedLines);
        if (!IsTest(path))
        {
            return null;
        }
        if (string.Equals(status, "removed", StringComparison.Ordinal))
        {
            return $"{path}: removes a test file";
        }
        var skipped = addedLines.FirstOrDefault(line => Skips().IsMatch(line));
        return skipped is null ? null : $"{path}: adds a test that is skipped or the only one run ({Shown(skipped)})";
    }

    /// <summary>Whether a path is a test file or in a folder of tests, by the names that the usual frameworks and layouts use.</summary>
    public static bool IsTest(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var segments = path.Split('/');
        var name = segments[^1];
        return segments[..^1].Any(segment => TestFolders.Contains(segment, StringComparer.OrdinalIgnoreCase)) || TestName().IsMatch(name);
    }

    private static readonly string[] TestFolders = ["test", "tests", "__tests__", "spec", "specs", "e2e", "__snapshots__"];

    private static string Shown(string line)
    {
        var trimmed = line.Trim();
        return trimmed.Length > 100 ? trimmed[..100] : trimmed;
    }

    [GeneratedRegex(@"(\.(test|spec)\.[a-z]+$)|(^test_.*\.py$)|(_test\.(py|go|rb|exs?)$)|(_spec\.rb$)|(Tests?\.(cs|java|kt|php)$)|(Test\.php$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex TestName();

    // What each framework writes to leave a test out or to run only one: a skip or only call, the x and f forms of the JavaScript runners, the skip marks of Python, xUnit, Go and the JVM
    [GeneratedRegex(@"\.(skip|only)\(|^\s*(xit|xtest|xdescribe|fit|fdescribe)\(|@pytest\.mark\.(skip|xfail)|@unittest\.skip|\bpytest\.skip\(|\[\s*(Fact|Theory)\s*\([^)]*Skip\s*=|\bt\.Skip(Now)?\(|@Disabled\b|@Ignore\b", RegexOptions.CultureInvariant, 250)]
    private static partial Regex Skips();
}
