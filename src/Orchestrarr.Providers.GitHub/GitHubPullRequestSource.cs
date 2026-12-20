using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orchestrarr.Core.Forge;

namespace Orchestrarr.Providers.GitHub;

/// <summary>Reads the dependency pull requests of a repository from GitHub's REST API. Read-only: it never writes to GitHub.</summary>
public sealed partial class GitHubPullRequestSource : IPullRequestSource
{
    private const char UrlSeparator = '/';

    private const int RegexTimeoutMilliseconds = 250;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly HttpClient _http;
    private readonly GitHubOptions _options;
    private readonly Uri _webUrl;
    private readonly TimeProvider _time;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, PullRequestList List)> _cache = new(StringComparer.OrdinalIgnoreCase);

    // One reading at a time per repository (two asks for the same one wait for each other and share the cache), never one for the whole forge: the catalog reads several repositories at once (ForgeParallelism)
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    // How many pull requests of one repository are read at the same time (each is a few calls): the rate limit is shared with the other repositories
    private const int PullRequestParallelism = 4;

    internal GitHubPullRequestSource(HttpClient http, GitHubOptions options, Uri webUrl, TimeProvider time)
    {
        _http = http;
        _options = options;
        _webUrl = webUrl;
        _time = time;
    }

    public string Kind => "github";

    public bool Configured => true;

    public Uri? WebUrl => _webUrl;

    // owner/name: what GitHub allows (an owner neither starts nor ends with a hyphen), nothing that could change a route (a name made of dots is refused below)
    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?/[A-Za-z0-9._-]{1,100}$", RegexOptions.None, RegexTimeoutMilliseconds)]
    private static partial Regex RepositoryName();

    // A commit id, as it goes into a path: 40 hexadecimal characters (64 with SHA-256)
    [GeneratedRegex(@"^[0-9a-f]{40}(?:[0-9a-f]{24})?$", RegexOptions.None, RegexTimeoutMilliseconds)]
    private static partial Regex CommitId();

    [GeneratedRegex(@"<(?<url>[^>]+)>\s*;\s*rel=""next""", RegexOptions.None, RegexTimeoutMilliseconds)]
    private static partial Regex NextLink();

    /// <summary>
    /// Builds the source. Redirects are never followed: the token must go to the configured address only. <paramref name="handler"/>
    /// replaces the network in tests. A setting that cannot be used stops the start, naming the key and never the value.
    /// </summary>
    public static GitHubPullRequestSource Create(GitHubOptions options, TimeProvider time, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Token))
        {
            throw new InvalidOperationException("GitHub:Token is not set.");
        }

        var apiUrl = Normalize(options.ApiUrl, "GitHub:ApiUrl", allowLoopbackHttp: true);
        var webUrl = Normalize(options.WebUrl, "GitHub:WebUrl", allowLoopbackHttp: false);
        Positive(options.MaxPullRequests, "GitHub:MaxPullRequests");
        Positive(options.MaxPages, "GitHub:MaxPages");
        Positive(options.TimeoutSeconds, "GitHub:TimeoutSeconds");
        Positive(options.MaxResponseBytes, "GitHub:MaxResponseBytes");
        Positive(options.CacheSeconds + 1, "GitHub:CacheSeconds");

        handler ??= new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2) };
        var http = new HttpClient(handler)
        {
            BaseAddress = apiUrl,
            Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds),
            MaxResponseContentBufferSize = options.MaxResponseBytes,
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Orchestrarr");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", options.Token);
        return new GitHubPullRequestSource(http, options, webUrl, time);
    }

    public async Task<PullRequestList> ListDependencyPullRequestsAsync(string repositoryFullName, bool refresh, CancellationToken cancellationToken)
    {
        ValidateRepository(repositoryFullName);

        var gate = _locks.GetOrAdd(repositoryFullName, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await ListHeldAsync(repositoryFullName, refresh, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    // The reading of one repository, with its gate held by the caller
    private async Task<PullRequestList> ListHeldAsync(string repositoryFullName, bool refresh, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (!refresh && _cache.TryGetValue(repositoryFullName, out var cached) && now - cached.At < TimeSpan.FromSeconds(_options.CacheSeconds))
        {
            return cached.List;
        }

        var list = await ReadAsync(repositoryFullName, cancellationToken);
        _cache[repositoryFullName] = (now, list);
        return list;
    }

    private static Uri Normalize(Uri url, string key, bool allowLoopbackHttp)
    {
        var secure = url.Scheme == Uri.UriSchemeHttps || (allowLoopbackHttp && url.Scheme == Uri.UriSchemeHttp && url.IsLoopback);
        if (!url.IsAbsoluteUri || !secure)
        {
            throw new InvalidOperationException($"{key} must be an https address.");
        }

        // A base address always ends with one separator, so that a relative path is added to it, not in place of its last segment
        return new Uri(url.AbsoluteUri.TrimEnd(UrlSeparator) + UrlSeparator);
    }

    private static void Positive(long value, string key)
    {
        if (value <= 0)
        {
            throw new InvalidOperationException($"{key} must be greater than zero.");
        }
    }

    private static void ValidateRepository(string fullName)
    {
        var slash = fullName.IndexOf('/', StringComparison.Ordinal);
        var name = slash < 0 ? fullName : fullName[(slash + 1)..];
        if (!RepositoryName().IsMatch(fullName) || name is "." or "..")
        {
            throw new ArgumentException("Not a repository name (owner/name).", nameof(fullName));
        }
    }

    private async Task<PullRequestList> ReadAsync(string repository, CancellationToken cancellationToken)
    {
        var listed = new List<GitHubPullRequest>();
        var next = $"repos/{repository}/pulls?state=open&per_page=100";
        var morePages = false;
        var page = 0;
        while (next is not null)
        {
            page++;
            var (body, link) = await GetAsync<List<GitHubPullRequest>>(next, cancellationToken);
            // Offset pagination can give a pull request twice when the list shifts between two pages: one copy is kept
            listed.AddRange((body ?? []).Where(pullRequest => listed.TrueForAll(known => known.Number != pullRequest.Number)));
            next = link;
            if (next is not null && page >= _options.MaxPages)
            {
                morePages = true;
                break;
            }
        }

        var bots = listed
            .Where(pr => pr.User?.Login is { } login && _options.Bots.Contains(login, StringComparer.OrdinalIgnoreCase))
            .OrderBy(pr => pr.Number)
            .ToList();

        // Read a few at a time, kept in the order of their numbers
        var taken = bots.Take(_options.MaxPullRequests).ToList();
        var result = new PullRequestInfo[taken.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, taken.Count), new ParallelOptions { MaxDegreeOfParallelism = PullRequestParallelism, CancellationToken = cancellationToken },
            async (index, token) => result[index] = await ReadOneAsync(repository, taken[index], token));

        return new PullRequestList(result, Truncated: morePages || bots.Count > _options.MaxPullRequests);
    }

    // One pull request that cannot be read (closed meanwhile, a hiccup of the forge) is shown with what is unknown about it,
    // it does not take the rest of the repository down. A refusal or a rate limit is about everything, and goes up.
    private async Task<PullRequestInfo> ReadOneAsync(string repository, GitHubPullRequest listed, CancellationToken cancellationToken)
    {
        var sha = listed.Head?.Sha is { } head && CommitId().IsMatch(head) ? head : string.Empty;
        try
        {
            var (detail, _) = await GetAsync<GitHubPullRequest>($"repos/{repository}/pulls/{listed.Number}", cancellationToken);
            var checks = sha.Length > 0 ? await ChecksAsync(repository, sha, cancellationToken) : ChecksState.Unknown;
            return Map(repository, listed, detail ?? listed, checks, sha);
        }
        catch (HttpRequestException ex) when (ex is not ForgeRateLimitedException && (ex.StatusCode == HttpStatusCode.NotFound || ex.StatusCode >= HttpStatusCode.InternalServerError))
        {
            return Map(repository, listed, listed, ChecksState.Unknown, sha);
        }
    }

    private async Task<ChecksState> ChecksAsync(string repository, string sha, CancellationToken cancellationToken)
    {
        try
        {
            var (runs, _) = await GetAsync<GitHubCheckRuns>($"repos/{repository}/commits/{sha}/check-runs?per_page=100", cancellationToken);
            if (runs?.CheckRuns is { Count: > 0 } checkRuns)
            {
                return ChecksOf(checkRuns, _options.NeedSecrets);
            }
        }
        catch (HttpRequestException ex) when (ex is not ForgeRateLimitedException && ex.StatusCode == HttpStatusCode.Forbidden)
        {
            // A fine-grained token may not read the check runs of a private repository: the commit statuses are what is left to it, and the pull requests are still read
        }

        // No check run: older CI systems report a commit status instead. A token without that permission reads nothing here, which is unknown.
        try
        {
            var (status, _) = await GetAsync<GitHubCombinedStatus>($"repos/{repository}/commits/{sha}/status", cancellationToken);
            return status is null or { TotalCount: 0 }
                ? ChecksState.Unknown
                : status.State?.ToLowerInvariant() switch
                {
                    "success" => ChecksState.Passing,
                    "failure" or "error" => ChecksState.Failing,
                    "pending" => ChecksState.Pending,
                    _ => ChecksState.Unknown,
                };
        }
        catch (HttpRequestException ex) when (ex is not ForgeRateLimitedException && ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            return ChecksState.Unknown;
        }
    }

    internal static ChecksState ChecksOf(IReadOnlyList<GitHubCheckRun> runs, IReadOnlyList<string>? needSecrets = null)
    {
        static bool Failed(GitHubCheckRun run) => run.Conclusion?.ToLowerInvariant() is "failure" or "cancelled" or "timed_out" or "action_required" or "startup_failure";

        // A run cancelled by a later run of the same check (same name, same app) was replaced, as the forge shows it; a failure is never hidden by another run
        runs = [.. runs.Where(run => !(run is { Name: { } name, Id: { } id } && string.Equals(run.Conclusion, "cancelled", StringComparison.OrdinalIgnoreCase)
            && runs.Any(later => later.Id > id && string.Equals(later.Name, name, StringComparison.Ordinal) && string.Equals(later.App?.Slug, run.App?.Slug, StringComparison.Ordinal))))];
        var failed = runs.Where(Failed).ToList();
        if (failed.Count > 0)
        {
            // These are pull requests of bots: a check that needs a secret cannot run for them, and its failure says nothing about the code
            if (needSecrets is { Count: > 0 } && failed.All(run => NeedsSecret(run.Name, needSecrets)))
            {
                // The others may still fail for a real reason: while one runs, it is running
                return runs.Any(run => !string.Equals(run.Status, "completed", StringComparison.OrdinalIgnoreCase)) ? ChecksState.Pending : ChecksState.NotRun;
            }
            return ChecksState.Failing;
        }

        return runs.Any(run => !string.Equals(run.Status, "completed", StringComparison.OrdinalIgnoreCase)) ? ChecksState.Pending : ChecksState.Passing;
    }

    private PullRequestInfo Map(string repository, GitHubPullRequest listed, GitHubPullRequest detail, ChecksState checks, string sha)
    {
        var title = listed.Title ?? string.Empty;
        return new PullRequestInfo(
            Number: listed.Number,
            Title: title,
            Url: new Uri(_webUrl, $"{repository}/pull/{listed.Number}"),
            Author: listed.User?.Login ?? string.Empty,
            HeadBranch: listed.Head?.Ref ?? string.Empty,
            Draft: listed.Draft,
            Checks: checks,
            Merge: MergeOf(detail.MergeableState),
            Labels: [.. (listed.Labels ?? []).Select(l => l.Name).OfType<string>()],
            Changes: DependencyTitle.Parse(title),
            CreatedAt: listed.CreatedAt ?? default,
            HeadSha: sha);
    }

    private static bool NeedsSecret(string? name, IReadOnlyList<string> patterns) =>
        name is not null && patterns.Any(pattern => pattern.EndsWith('*') ? name.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase) : string.Equals(name, pattern, StringComparison.OrdinalIgnoreCase));

    internal static MergeState MergeOf(string? state)
    {
        return state?.ToLowerInvariant() switch
        {
            "clean" => MergeState.Clean,
            "unstable" => MergeState.Unstable,
            "behind" => MergeState.Behind,
            "blocked" => MergeState.Blocked,
            "dirty" => MergeState.Conflicting,
            "draft" => MergeState.Draft,
            _ => MergeState.Unknown,
        };
    }

    // The next page is only followed when it is on the configured API: the token goes nowhere else
    private string? NextPath(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Link", out var values))
        {
            return null;
        }

        var match = values.Select(v => NextLink().Match(v)).FirstOrDefault(m => m.Success);
        if (match is null || !Uri.TryCreate(match.Groups["url"].Value, UriKind.Absolute, out var url))
        {
            return null;
        }

        var basePath = _http.BaseAddress!.AbsolutePath;
        var sameApi = url.Scheme == _http.BaseAddress.Scheme && url.Authority == _http.BaseAddress.Authority && url.AbsolutePath.StartsWith(basePath, StringComparison.Ordinal);
        return sameApi ? url.PathAndQuery[basePath.Length..] : null;
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        return header?.Delta ?? (header?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
    }

    // GitHub answers a rate limit with 429, or with 403 and no request left: that is not a refusal of the credentials
    private static bool IsRateLimited(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return true;
        }

        return response.StatusCode == HttpStatusCode.Forbidden
            && (response.Headers.RetryAfter is not null || (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0")));
    }

    // Conditional requests, merging and the budget are the transport's (ForgeTransport, ADR 0060), under every client of the forge
    private async Task<(T? Body, string? Next)> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(path, cancellationToken);
        if (IsRateLimited(response))
        {
            throw new ForgeRateLimitedException(response.StatusCode, RetryAfter(response));
        }

        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken), NextPath(response));
    }
}
