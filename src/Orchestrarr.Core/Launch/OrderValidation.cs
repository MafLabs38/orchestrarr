using System.Text.RegularExpressions;

namespace Orchestrarr.Core.Launch;

/// <summary>
/// The shape of the name of a repository, which comes from findings and requests and is untrusted: nothing outside this pattern is planned, run or written to the audit trail.
/// The pattern ends with <c>\z</c>, because <c>$</c> also accepts a trailing newline.
/// </summary>
public static partial class OrderValidation
{
    public static bool IsRepositoryName(string? repository) => Repository().IsMatch(repository ?? string.Empty);

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}\z", RegexOptions.None, 100)]
    private static partial Regex Repository();
}
