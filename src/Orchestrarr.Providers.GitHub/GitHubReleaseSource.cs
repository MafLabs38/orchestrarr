using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orchestrarr.Core.Forge;

namespace Orchestrarr.Providers.GitHub;

/// <summary>
/// Reads how a release by the release branch stands (ADR 0098): the newest pull request between two branches, and the release that the repository published last. Read-only, redirects never followed, the token goes to the configured address only.
/// </summary>
public sealed partial class GitHubReleaseSource : IReleaseSource
{
    private readonly HttpClient _http;

    private GitHubReleaseSource(HttpClient http) => _http = http;

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?/[A-Za-z0-9._-]{1,100}$", RegexOptions.None, 250)]
    private static partial Regex RepositoryName();

    [GeneratedRegex(@"^(?!.*\.\.)(?!.*//)[A-Za-z0-9](?:[A-Za-z0-9._/-]{0,98}[A-Za-z0-9_-])?$", RegexOptions.None, 250)]
    private static partial Regex BranchName();

    public static GitHubReleaseSource Create(GitHubOptions options, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Token))
        {
            throw new InvalidOperationException("GitHub:Token is not set.");
        }
        var http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = options.ApiUrl, Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("orchestrarr", "1"));
        http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return new GitHubReleaseSource(http);
    }

    public async Task<ReleasePullRequest?> LatestPullRequestAsync(string repositoryFullName, string releaseBranch, string integrationBranch, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName) || !BranchName().IsMatch(releaseBranch) || !BranchName().IsMatch(integrationBranch))
        {
            return null;
        }
        var owner = repositoryFullName[..repositoryFullName.IndexOf('/', StringComparison.Ordinal)];
        using var list = await GetAsync($"repos/{repositoryFullName}/pulls?state=all&sort=created&direction=desc&per_page=1&base={Uri.EscapeDataString(releaseBranch)}&head={Uri.EscapeDataString($"{owner}:{integrationBranch}")}", cancellationToken);
        if (list?.RootElement is not { ValueKind: JsonValueKind.Array } pulls || pulls.GetArrayLength() == 0)
        {
            return null;
        }
        var pull = pulls[0];
        var merged = pull.TryGetProperty("merged_at", out var mergedAt) && mergedAt.ValueKind == JsonValueKind.String ? mergedAt.GetDateTimeOffset() : (DateTimeOffset?)null;
        var open = pull.TryGetProperty("state", out var state) && state.GetString() == "open";
        var head = pull.TryGetProperty("head", out var h) && h.TryGetProperty("sha", out var sha) ? sha.GetString() : null;
        if (!pull.TryGetProperty("number", out var number) || !number.TryGetInt32(out var n) || string.IsNullOrEmpty(head))
        {
            return null;
        }
        var mergeCommit = merged is not null && pull.TryGetProperty("merge_commit_sha", out var commit) ? commit.GetString() : null;
        var kind = ReleasePullRequest.Closed;
        if (merged is not null)
        {
            kind = ReleasePullRequest.Merged;
        }
        else if (open)
        {
            kind = ReleasePullRequest.Open;
        }
        return new ReleasePullRequest(n, kind, head, merged, mergeCommit);
    }

    public async Task<PublishedRelease?> LatestReleaseAsync(string repositoryFullName, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName))
        {
            return null;
        }
        // The forge's own answer for "the latest release": a draft or a pre-release is not one, which is what a pipeline that publishes a release means by it
        using var latest = await GetAsync($"repos/{repositoryFullName}/releases/latest", cancellationToken);
        if (latest is null || !latest.RootElement.TryGetProperty("tag_name", out var tag) || tag.GetString() is not { Length: > 0 } name
            || !latest.RootElement.TryGetProperty("published_at", out var at) || at.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        return new PublishedRelease(name, at.GetDateTimeOffset());
    }

    // Null when the forge does not answer, refuses, or says something that is not JSON: the caller counts that as not known
    private async Task<JsonDocument?> GetAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.GetAsync(new Uri(path, UriKind.Relative), cancellationToken);
            return response.IsSuccessStatusCode ? await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken) : null;
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException || failure is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
