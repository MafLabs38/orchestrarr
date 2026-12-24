using Orchestrarr.Core.Forge;

namespace Orchestrarr.Core.Infrastructure;

/// <summary>One line of a file where the version of an image changed, and nothing else on it: the image as it was written and as the change writes it.</summary>
public sealed record ImageLineChange(string Path, ImageReference From, ImageReference To);

/// <summary>What a change is when it is read as a change of versions of images only: its lines, or why it is not one.</summary>
public sealed record ImageOnlyChange(IReadOnlyList<ImageLineChange> Changes, string? Refusal)
{
    /// <summary>
    /// Reads the lines of a change (the comparison of a branch with its base, ADR 0119). It is a change of versions only when every file is modified in place, and every line taken out is replaced, at the same place,
    /// by the same line with another tag or digest of the same image. A line added or removed, another key, another image, a file created, deleted or renamed, a file whose lines the forge did not give: it is not one,
    /// and the reason says which. The readers are those of the scope, one line at a time, so a version that is written on a line of its own (a <c>newTag</c>) is not read here.
    /// </summary>
    public static ImageOnlyChange Read(BranchChange change, IReadOnlyCollection<string> kinds, string repository)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(kinds);
        if (!change.FilesComplete || change.Files.Count == 0)
        {
            return Refused(change.Files.Count == 0 ? "it changes no file" : "the forge did not give the whole list of its files");
        }
        var changes = new List<ImageLineChange>();
        foreach (var file in change.Files)
        {
            if (!string.Equals(file.Status, "modified", StringComparison.Ordinal) || file.Patch is not { Length: > 0 } patch)
            {
                return Refused($"{file.Path} is {file.Status}, or its lines were not given by the forge");
            }
            if (OfFile(file.Path, patch, kinds, repository, changes) is { } why)
            {
                return Refused($"{file.Path}: {why}");
            }
        }
        return changes.Count == 0 ? Refused("it changes the version of no image") : new ImageOnlyChange(changes, null);
    }

    /// <summary>The images that the added lines of a diff write with a tag, read leniently (any reader): what a runner starts to see that they start. The control plane reads the change strictly, by itself.</summary>
    public static IReadOnlyList<ImageReference> AddedIn(string diff)
    {
        ArgumentNullException.ThrowIfNull(diff);
        return
        [
            .. diff.Split('\n')
                .Where(line => line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal))
                .Select(line => OnLine(line[1..].TrimEnd('\r'), Deployed, "repository", "file"))
                .OfType<ImageReference>()
                .Where(image => image.Tag is not null)
                .Distinct(),
        ];
    }

    // The base image of a build is not an image that is deployed as it is: starting it alone says nothing
    private static readonly string[] Deployed = [.. VersionParsers.Kinds.Where(kind => kind != "dockerfile")];

    private static ImageOnlyChange Refused(string why) => new([], why);

    // The pairs of one file, added to the list; the reason when a hunk is not made of replaced lines only
    private static string? OfFile(string path, string patch, IReadOnlyCollection<string> kinds, string repository, List<ImageLineChange> changes)
    {
        var removed = new List<string>();
        var added = new List<string>();
        foreach (var line in patch.Split('\n').Select(line => line.TrimEnd('\r')).Append(string.Empty))
        {
            if (line.StartsWith('-'))
            {
                removed.Add(line[1..]);
            }
            else if (line.StartsWith('+'))
            {
                added.Add(line[1..]);
            }
            else if (!line.StartsWith('\\'))
            {
                // The forge's note that a file ends with no new line is not a line of the file. A line that did not change, or the start of another hunk, closes the run: what was taken out before it is paired only with what was added right there, never with a line further down
                if (removed.Count != added.Count)
                {
                    return "a line is added or removed";
                }
                foreach (var (before, after) in removed.Zip(added))
                {
                    if (Pair(path, before, after, kinds, repository) is not { } pair)
                    {
                        return "a line changes something else than the tag or the digest of one image";
                    }
                    changes.Add(pair);
                }
                removed.Clear();
                added.Clear();
            }
        }
        return null;
    }

    private static ImageLineChange? Pair(string path, string before, string after, IReadOnlyCollection<string> kinds, string repository)
    {
        if (OnLine(before, kinds, repository, path) is not { } from || OnLine(after, kinds, repository, path) is not { } to)
        {
            return null;
        }
        var same = string.Equals(from.Name, to.Name, StringComparison.Ordinal) && string.Equals(WithoutVersion(before, from), WithoutVersion(after, to), StringComparison.Ordinal);
        return same && to.IsPullable && to.Tag is not null ? new ImageLineChange(path, from, to) : null;
    }

    private static ImageReference? OnLine(string line, IReadOnlyCollection<string> kinds, string repository, string path) =>
        kinds.Select(kind => VersionParsers.Find(kind, repository, path, line)).FirstOrDefault(found => found.Count == 1)?[0].Image;

    // The line with the version taken out: what must be the same before and after
    private static string WithoutVersion(string line, ImageReference image)
    {
        var text = image.Digest is { } digest ? Once(line, "@" + digest) : line;
        return image.Tag is { } tag ? Once(text, ":" + tag) : text;
    }

    private static string Once(string text, string part)
    {
        var at = text.IndexOf(part, StringComparison.Ordinal);
        return at < 0 ? text : text.Remove(at, part.Length);
    }
}
