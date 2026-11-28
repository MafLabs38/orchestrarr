namespace Orchestrarr.Core.Missions;

/// <summary>
/// Whether a path of a change is a test, a test file or the configuration of a test runner: what a change that makes failing checks pass could weaken (ADR 0059 point 4, the first check by the code before the controller).
/// Read by name only, case-insensitive: a folder named for tests, a file named as a test in the usual languages, or the configuration file of a usual test runner. The manifests of dependencies are not counted.
/// </summary>
public static class TestPaths
{
    private static readonly string[] Folders = ["test", "tests", "__tests__", "spec", "specs", "testing"];
    private static readonly string[] Configurations = ["pytest.ini", "conftest.py", "tox.ini", "noxfile.py", ".coveragerc", "phpunit.xml", "phpunit.xml.dist", ".runsettings"];
    private static readonly string[] ConfigurationPrefixes = ["jest.config.", "vitest.config.", "karma.conf.", ".mocharc", "playwright.config.", "cypress.config.", "jest.setup.", "vitest.setup."];

    public static bool IsTest(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return false;
        }
        var name = parts[^1].ToLowerInvariant();
        return parts[..^1].Any(folder => Folders.Contains(folder, StringComparer.OrdinalIgnoreCase))
            || Configurations.Contains(name, StringComparer.Ordinal)
            || ConfigurationPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))
            || name.StartsWith("test_", StringComparison.Ordinal)
            || name.Contains(".test.", StringComparison.Ordinal)
            || name.Contains(".spec.", StringComparison.Ordinal)
            || name.Contains("_test.", StringComparison.Ordinal)
            || name.EndsWith("tests.cs", StringComparison.Ordinal)
            || name.EndsWith("test.cs", StringComparison.Ordinal)
            || name.EndsWith("test.java", StringComparison.Ordinal)
            || name.EndsWith("test.kt", StringComparison.Ordinal);
    }
}
