using System.Text.RegularExpressions;

namespace Orchestrarr.Core.Missions;

/// <summary>A branch name that is safe to put in a path of the forge (the release and integration branches, ADR 0098): one definition for the catalog that reads it and the providers that use it. No empty or doubled segment, no <c>..</c>, no dot or slash at the end.</summary>
public static partial class BranchName
{
    [GeneratedRegex(@"^(?!.*\.\.)(?!.*//)[A-Za-z0-9](?:[A-Za-z0-9._/-]{0,98}[A-Za-z0-9_-])?$", RegexOptions.None, 250)]
    private static partial Regex Shape();

    public static bool IsValid(string? name) => name is not null && Shape().IsMatch(name);
}
