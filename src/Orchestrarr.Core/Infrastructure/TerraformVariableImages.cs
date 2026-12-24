using System.Text.RegularExpressions;

namespace Orchestrarr.Core.Infrastructure;

/// <summary>
/// The images that Terraform files write with a version that lives in a variable: <c>image = "name"</c> beside <c>tag = var.versions.name</c>, or <c>"name:${var.versions.name}"</c>, with the default
/// of the variable as the version. No line holds such an image whole, so a reader of lines does not see it (the readers of <see cref="VersionParsers"/>). It is read leniently, for the runner that starts
/// what a change writes (ADR 0121): the files are text, never evaluated, and a reference that the defaults do not complete is not an image.
/// </summary>
public static partial class TerraformVariableImages
{
    /// <summary>Reads the text of Terraform files, one after the other in any order, and returns the images whose version a default completes.</summary>
    public static IReadOnlyList<ImageReference> Read(string files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var lines = files.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        var defaults = Defaults(lines);
        var found = new List<ImageReference>();
        string? name = null;
        string? version = null;
        foreach (var line in lines)
        {
            // The end of a block of the top: a name and a version of two blocks are never put together
            if (line.StartsWith('}'))
            {
                (name, version) = (null, null);
                continue;
            }
            foreach (Match inline in Interpolated().Matches(line))
            {
                Add(found, inline.Groups["name"].Value, Default(defaults, inline));
            }
            if (ImageName().Match(line) is { Success: true } image)
            {
                name = image.Groups["name"].Value;
            }
            else if (TagOfVariable().Match(line) is { Success: true } tag)
            {
                version = Default(defaults, tag);
            }
            if (name is not null && version is not null)
            {
                Add(found, name, version);
                (name, version) = (null, null);
            }
        }
        return [.. found.Distinct()];
    }

    private static void Add(List<ImageReference> found, string name, string? version)
    {
        if (version is not null && ImageReference.Parse($"{name}:{version}") is { Tag: not null, IsPullable: true } image)
        {
            found.Add(image);
        }
    }

    private static string? Default(Dictionary<string, string> defaults, Match use) =>
        defaults.GetValueOrDefault(use.Groups["key"].Success ? $"{use.Groups["variable"].Value}.{use.Groups["key"].Value}" : use.Groups["variable"].Value);

    // The defaults of the variables: "name" for a string, "name.key" for each entry of a map
    private static Dictionary<string, string> Defaults(List<string> lines)
    {
        var defaults = new Dictionary<string, string>(StringComparer.Ordinal);
        string? variable = null;
        var inMap = false;
        foreach (var line in lines)
        {
            if (VariableStart().Match(line) is { Success: true } start)
            {
                (variable, inMap) = (start.Groups["name"].Value, false);
            }
            else if (line.StartsWith('}'))
            {
                (variable, inMap) = (null, false);
            }
            else if (variable is not null && DefaultString().Match(line) is { Success: true } text)
            {
                defaults[variable] = text.Groups["value"].Value;
            }
            else if (variable is not null && DefaultMap().IsMatch(line))
            {
                inMap = true;
            }
            else if (inMap && variable is not null && MapEntry().Match(line) is { Success: true } entry)
            {
                defaults[$"{variable}.{entry.Groups["key"].Value}"] = entry.Groups["value"].Value;
            }
            else if (inMap && line.TrimStart().StartsWith('}'))
            {
                inMap = false;
            }
        }
        return defaults;
    }

    [GeneratedRegex(@"^variable\s+""(?<name>[A-Za-z0-9_-]+)""", RegexOptions.None, 250)]
    private static partial Regex VariableStart();

    [GeneratedRegex(@"^\s*default\s*=\s*""(?<value>[^""$]*)""\s*(?:#.*)?$", RegexOptions.None, 250)]
    private static partial Regex DefaultString();

    [GeneratedRegex(@"^\s*default\s*=\s*\{\s*(?:#.*)?$", RegexOptions.None, 250)]
    private static partial Regex DefaultMap();

    [GeneratedRegex(@"^\s*""?(?<key>[A-Za-z0-9_-]+)""?\s*=\s*""(?<value>[^""$]*)""\s*,?\s*(?:#.*)?$", RegexOptions.None, 250)]
    private static partial Regex MapEntry();

    [GeneratedRegex(@"^\s*image\s*=\s*""(?<name>[^""$:\s]+)""\s*(?:#.*)?$", RegexOptions.None, 250)]
    private static partial Regex ImageName();

    [GeneratedRegex(@"^\s*tag\s*=\s*var\.(?<variable>[A-Za-z0-9_-]+)(?:\.(?<key>[A-Za-z0-9_-]+)|\[""(?<key>[A-Za-z0-9_-]+)""\])?\s*(?:#.*)?$", RegexOptions.None, 250)]
    private static partial Regex TagOfVariable();

    [GeneratedRegex(@"""(?<name>[^""$:\s]+):\$\{var\.(?<variable>[A-Za-z0-9_-]+)(?:\.(?<key>[A-Za-z0-9_-]+)|\[""(?<key>[A-Za-z0-9_-]+)""\])?\}""", RegexOptions.None, 250)]
    private static partial Regex Interpolated();
}
