using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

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

    // How many of the newest pull requests of a pair of branches are looked at to find the one of a commit
    private const int Recent = 30;

    public async Task<ReleasePullRequest?> LatestPullRequestAsync(string repositoryFullName, string releaseBranch, string integrationBranch, string? ofCommit, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName) || !BranchName.IsValid(releaseBranch) || !BranchName.IsValid(integrationBranch))
        {
            return null;
        }
        var owner = repositoryFullName[..repositoryFullName.IndexOf('/', StringComparison.Ordinal)];
        using var list = await GetAsync($"repos/{repositoryFullName}/pulls?state=all&sort=created&direction=desc&per_page={(ofCommit is null ? 1 : Recent)}&base={Uri.EscapeDataString(releaseBranch)}&head={Uri.EscapeDataString($"{owner}:{integrationBranch}")}", cancellationToken);
        if (list?.RootElement is not { ValueKind: JsonValueKind.Array } pulls || pulls.GetArrayLength() == 0)
        {
            return null;
        }
        // The release of a commit is the newest pull request at that commit; a later one of the same branches does not hide it
        var pull = pulls.EnumerateArray().FirstOrDefault(one => ofCommit is not null && string.Equals(HeadOf(one), ofCommit, StringComparison.Ordinal));
        return PullRequestOf(pull.ValueKind == JsonValueKind.Object ? pull : pulls[0]);
    }

    private static string? HeadOf(JsonElement pull) =>
        pull.TryGetProperty("head", out var head) && head.TryGetProperty("sha", out var sha) && sha.ValueKind == JsonValueKind.String ? sha.GetString() : null;

    // One pull request as the forge lists it; null when it has no number or no head
    private static ReleasePullRequest? PullRequestOf(JsonElement pull)
    {
        var head = HeadOf(pull);
        if (!pull.TryGetProperty("number", out var number) || !number.TryGetInt32(out var n) || string.IsNullOrEmpty(head))
        {
            return null;
        }
        var merged = pull.TryGetProperty("merged_at", out var mergedAt) && mergedAt.ValueKind == JsonValueKind.String ? mergedAt.GetDateTimeOffset() : (DateTimeOffset?)null;
        if (merged is not null)
        {
            return new ReleasePullRequest(n, ReleasePullRequest.Merged, head, merged, pull.TryGetProperty("merge_commit_sha", out var commit) ? commit.GetString() : null);
        }
        var open = pull.TryGetProperty("state", out var state) && state.GetString() == "open";
        return new ReleasePullRequest(n, open ? ReleasePullRequest.Open : ReleasePullRequest.Closed, head, null, null);
    }

    [GeneratedRegex("^[0-9a-f]{40}$", RegexOptions.None, 250)]
    private static partial Regex CommitName();

    // One status as the forge lists it: a state that is one of the four words, and what its author wrote beside it
    private static CommitStatusRead? StatusOf(JsonElement status)
    {
        static string? Text(JsonElement status, string name) => status.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        return Text(status, "state") is CommitStatus.Success or CommitStatus.Pending or CommitStatus.Failure or CommitStatus.Error ? new CommitStatusRead(Text(status, "state")!, CommitStatus.SaidOf(Text(status, "description"))) : null;
    }

    public async Task<CommitStatusRead?> CommitStatusAsync(string repositoryFullName, string commit, string context, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName) || !CommitName().IsMatch(commit))
        {
            return null;
        }
        // The forge lists the statuses of a commit newest first: the first one of the context is what its author says now
        using var listed = await GetAsync($"repos/{repositoryFullName}/commits/{commit}/statuses?per_page=100", cancellationToken);
        if (listed?.RootElement is not { ValueKind: JsonValueKind.Array } statuses)
        {
            return null;
        }
        foreach (var status in statuses.EnumerateArray())
        {
            if (status.TryGetProperty("context", out var named) && named.ValueKind == JsonValueKind.String && string.Equals(named.GetString(), context, StringComparison.Ordinal))
            {
                return StatusOf(status);
            }
        }
        return null;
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
