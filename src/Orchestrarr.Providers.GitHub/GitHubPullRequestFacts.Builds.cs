using System.Text.Json;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Providers.GitHub;

/// <summary>Whether Gradle builds a repository (ADR 0126), read from the tree of its default branch.</summary>
public sealed partial class GitHubPullRequestFacts : IRepositoryBuilds
{
    public async Task<bool?> UsesGradleAsync(string repository, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repository))
        {
            return null;
        }
        try
        {
            using var tree = await GetAsync($"repos/{repository}/git/trees/HEAD?recursive=1", cancellationToken);
            if (tree is null)
            {
                return null;
            }
            var found = tree.RootElement.GetProperty("tree").EnumerateArray()
                .Any(entry => entry.GetProperty("type").GetString() == "blob" && entry.GetProperty("path").GetString() is { } path && GradleBuild.IsBuildFile(path));
            // A tree that the forge cut short, with none found in what it gave, says nothing
            return !found && tree.RootElement.TryGetProperty("truncated", out var truncated) && truncated.ValueKind == JsonValueKind.True ? null : found;
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException || (failure is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }
}
