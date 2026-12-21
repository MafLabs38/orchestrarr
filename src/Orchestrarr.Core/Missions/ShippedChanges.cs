using System.Text.Json;
using System.Text.Json.Nodes;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Forge;

namespace Orchestrarr.Core.Missions;

/// <summary>
/// Whether a merged change ships nothing, so that a release tool that releases by what a change carries publishes no release for it, and that is not a failure (ADR 0098 point 14, ADR 0108). Three kinds only, all judged from the files of
/// the merged change as the forge says them, never from the title of the pull request: (1) every file is a pipeline file (<see cref="PipelineChanges.ShipsNothing"/>); (2) for an ordinary update only (not a security fix), every file is
/// an npm manifest or lock file, every lock file sits beside a manifest of the change, and every manifest changes only its <c>devDependencies</c>; (3) both at once: pipeline files beside such development dependencies, as a lot of bot updates makes. A bundler may put a development dependency into what it ships, which a version bump
/// accepts, but a fix of a vulnerability must reach a release. Any other change that publishes nothing is still a failure.
/// </summary>
public static class ShippedChanges
{
    /// <summary>The reason of a change of the pipeline only.</summary>
    public const string PipelineOnly = "touches only its pipeline";

    /// <summary>The reason of a change of the development dependencies only.</summary>
    public const string DevelopmentOnly = "changes only its development dependencies";

    /// <summary>The reason of a change that carries both: a change of the pipeline and a change of the development dependencies, and nothing else (a lot of bot updates puts the two in one pull request, ADR 0109).</summary>
    public const string PipelineAndDevelopment = "touches only its pipeline and its development dependencies";

    private const string Manifest = "package.json";

    private static readonly HashSet<string> LockFiles = new(StringComparer.Ordinal) { "yarn.lock", "package-lock.json", "npm-shrinkwrap.json", "pnpm-lock.yaml" };

    /// <summary>Why the change ships nothing (<see cref="PipelineOnly"/> or <see cref="DevelopmentOnly"/>), or null when it ships something or cannot be read in full. Only a plain dependency update (<see cref="PlainUpdate"/>) may ship nothing through its development dependencies.</summary>
    public static async Task<string?> WhyNothingAsync(IBranchSource branches, string repository, PullRequestFacts facts, ProblemBrief? brief, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(branches);
        ArgumentNullException.ThrowIfNull(facts);
        if (PipelineChanges.ShipsNothing(facts.ChangedPaths, facts.PathsComplete))
        {
            return PipelineOnly;
        }
        if (!PlainUpdate(brief) || !facts.PathsComplete || facts.ChangedPaths.Count == 0)
        {
            return null;
        }
        // The pipeline files are set aside: what is left must be development dependencies only (a lot of updates may carry a workflow beside a manifest)
        var pipeline = facts.ChangedPaths.Count(PipelineChanges.IsPipeline);
        var rest = facts.ChangedPaths.Where(path => !PipelineChanges.IsPipeline(path)).ToList();
        if (rest.Count == 0 || !rest.All(IsManifestOrLock))
        {
            return null;
        }
        var manifests = rest.Where(path => FileName(path) == Manifest).ToList();
        // A lock file changed with no manifest beside it is a refresh of what runs: it ships
        var folders = manifests.Select(FolderOf).ToHashSet(StringComparer.Ordinal);
        if (manifests.Count == 0 || rest.Any(path => !folders.Contains(FolderOf(path))))
        {
            return null;
        }
        foreach (var path in manifests)
        {
            var before = await branches.FileAtAsync(repository, facts.BaseSha, path, cancellationToken);
            var after = await branches.FileAtAsync(repository, facts.HeadSha, path, cancellationToken);
            if (!DevelopmentOnlyChange(before?.Text, after?.Text))
            {
                return null;
            }
        }
        return pipeline == 0 ? DevelopmentOnly : PipelineAndDevelopment;
    }

    /// <summary>Whether the problem is a plain dependency update, with no severity: any other kind of problem, or one whose brief is not known, must reach a release (ADR 0108 point 2).</summary>
    public static bool PlainUpdate(ProblemBrief? brief) =>
        brief is not null && brief.Kind == nameof(ProblemKind.DependencyUpdate) && string.IsNullOrEmpty(brief.Severity);

    /// <summary>Whether an npm manifest changes only its <c>devDependencies</c>: both versions are read, and everything else in them is the same. A manifest that cannot be read or parsed ships.</summary>
    private static bool DevelopmentOnlyChange(string? before, string? after)
    {
        if (Parse(before) is not { } was || Parse(after) is not { } now)
        {
            return false;
        }
        was.Remove("devDependencies");
        now.Remove("devDependencies");
        return JsonNode.DeepEquals(was, now);
    }

    private static bool IsManifestOrLock(string path) => FileName(path) is var name && (name == Manifest || LockFiles.Contains(name));

    private static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string FolderOf(string path) => path[..Math.Max(path.LastIndexOf('/'), 0)];

    private static JsonObject? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        try
        {
            // A key written twice is refused, as npm would read only the last one: what is compared is what npm reads, or nothing
            return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return null;
        }
    }
}
