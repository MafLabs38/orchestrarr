using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace Orchestrarr.Core.Missions;

/// <summary>The filters of branches of a workflow's trigger, as the forge applies them (ADR 0063). A pattern this reading does not translate exactly counts as matching: a branch it might run on is never left out.</summary>
internal static class BranchFilters
{
    /// <summary>Whether a push or a pull request trigger runs for this branch (for a pull request, the branch it targets). A filter of paths is not read: the change may touch them. A trigger filtered on tags only runs for no branch.</summary>
    public static bool Applies(YamlNode? filters, string branch)
    {
        if (filters is not YamlMappingNode map)
        {
            return true;
        }
        if (Yaml.Child(map, "branches") is { } branches)
        {
            return Yaml.Scalars(branches).Any(pattern => Glob(pattern, branch));
        }
        if (Yaml.Child(map, "branches-ignore") is { } ignored)
        {
            return !Yaml.Scalars(ignored).Any(pattern => Glob(pattern, branch) && !Unsure(pattern));
        }
        return Yaml.Child(map, "tags") is null && Yaml.Child(map, "tags-ignore") is null;
    }

    /// <summary>Whether a push trigger runs only for the given branch, named whole: the default branch is protected, so no push of the agent's identity reaches it.</summary>
    public static bool OnlyFor(YamlNode? filters, string branch) =>
        Yaml.Child(filters, "branches") is { } branches && Yaml.Child(filters, "tags") is null && Yaml.Child(filters, "tags-ignore") is null
        && Yaml.Scalars(branches).All(pattern => string.Equals(pattern, branch, StringComparison.Ordinal));

    /// <summary>Whether a pull request trigger runs when a pull request is closed (a merge runs it, on the merge's commit).</summary>
    public static bool OnClose(YamlNode? filters) => Yaml.Scalars(Yaml.Child(filters, "types")).Contains("closed", StringComparer.Ordinal);

    // A pattern this reading does not translate exactly (a negation, a class of characters, a repetition, an optional character)
    private static bool Unsure(string pattern) => pattern.StartsWith('!') || pattern.IndexOfAny(['[', ']', '+', '?']) >= 0;

    // The forge's patterns of branches: * is any run of characters but a slash, ** any run
    private static bool Glob(string pattern, string branch)
    {
        if (Unsure(pattern))
        {
            return true;
        }
        var expression = "^" + Regex.Escape(pattern).Replace(@"\*\*", "\u0001", StringComparison.Ordinal).Replace(@"\*", "[^/]*", StringComparison.Ordinal).Replace("\u0001", ".*", StringComparison.Ordinal) + "$";
        // Linear in the length of the name whatever the pattern (the change's patterns are untrusted): no backtracking
        return Regex.IsMatch(branch, expression, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));
    }
}
