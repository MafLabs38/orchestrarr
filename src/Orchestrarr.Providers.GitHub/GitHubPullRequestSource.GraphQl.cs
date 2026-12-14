using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.WorkItems;

namespace Orchestrarr.Providers.GitHub;

/// <summary>
/// The pull requests of several repositories in one GraphQL query (ADR 0060): for each repository its open pull requests, with what the table shows of each (its mergeability and the checks of its head), where
/// the REST API takes one call for the list and two or three for each pull request. GraphQL has a rate limit of its own, in points: such a query costs about three points a repository (about thirty for ten).
/// A repository with more open pull requests than one page, or that the query cannot read, is read the REST way: what GraphQL does not say whole is never taken for whole.
/// </summary>
public sealed partial class GitHubPullRequestSource : IPullRequestBatchSource
{
    /// <summary>How many repositories one query reads.</summary>
    public const int RepositoriesPerQuery = 10;

    // GraphQL names its fields in camelCase, where the REST API uses snake_case
    private static readonly JsonSerializerOptions GraphQlJson = new(JsonSerializerDefaults.Web);

    private const string PullRequestFields = """
        pullRequests(states: OPEN, first: 100, orderBy: {field: CREATED_AT, direction: ASC}) {
          pageInfo { hasNextPage }
          nodes {
            number title isDraft createdAt headRefName headRefOid mergeStateStatus
            author { __typename login }
            labels(first: 20) { nodes { name } }
            commits(last: 1) { nodes { commit { statusCheckRollup { state contexts(first: 100) { pageInfo { hasNextPage } nodes {
              __typename
              ... on CheckRun { name status conclusion }
              ... on StatusContext { context state }
            } } } } } }
          }
        }
        """;

    public async Task<IReadOnlyDictionary<string, PullRequestsRead>> ListManyAsync(IReadOnlyList<string> repositories, bool refresh, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repositories);
        var results = new Dictionary<string, PullRequestsRead>(StringComparer.OrdinalIgnoreCase);
        var now = _time.GetUtcNow();
        var asked = new List<string>();
        foreach (var repository in repositories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                ValidateRepository(repository);
            }
            catch (ArgumentException exception)
            {
                results[repository] = PullRequestsRead.Failure(SourceErrors.From(exception), null);
                continue;
            }
            if (!refresh && _cache.TryGetValue(repository, out var cached) && now - cached.At < TimeSpan.FromSeconds(_options.CacheSeconds))
            {
                results[repository] = PullRequestsRead.Of(cached.List);
                continue;
            }
            asked.Add(repository);
        }

        foreach (var chunk in asked.Chunk(RepositoriesPerQuery))
        {
            // The gates of the repositories of the chunk, taken in one order: a read of one of them by the single-repository path waits for this one and shares what it keeps
            var gates = chunk.OrderBy(repository => repository, StringComparer.OrdinalIgnoreCase).Select(repository => _locks.GetOrAdd(repository, _ => new SemaphoreSlim(1, 1))).ToList();
            var taken = 0;
            try
            {
                foreach (var gate in gates)
                {
                    await gate.WaitAsync(cancellationToken);
                    taken++;
                }
                await ReadChunkAsync(chunk, refresh, results, cancellationToken);
            }
            catch (ForgeRateLimitedException exception)
            {
                // What was read is kept; the repositories not read yet fail on the rate limit, with what was read of them last
                foreach (var repository in asked.Where(repository => !results.ContainsKey(repository)))
                {
                    results[repository] = PullRequestsRead.Failure(SourceErrors.From(exception), _cache.TryGetValue(repository, out var cached) ? PullRequestsRead.Of(cached.List) : null);
                }
                return results;
            }
            finally
            {
                foreach (var gate in gates.Take(taken))
                {
                    gate.Release();
                }
            }
        }
        return results;
    }

    // Called with the gates of the chunk held
    private async Task ReadChunkAsync(string[] chunk, bool refresh, Dictionary<string, PullRequestsRead> results, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, PullRequestList?> read;
        try
        {
            read = await QueryAsync(chunk, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ForgeRateLimitedException)
        {
            throw;
        }
        // The query as a whole did not answer, timed out included (a timeout is not the caller giving up): each repository is read the REST way
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            // The query as a whole did not answer: each repository is read the REST way
            read = chunk.ToDictionary(repository => repository, _ => (PullRequestList?)null, StringComparer.OrdinalIgnoreCase);
        }
        foreach (var repository in chunk)
        {
            results[repository] = read.TryGetValue(repository, out var list) && list is not null
                ? PullRequestsRead.Of(Kept(repository, list))
                : await ByRestAsync(repository, refresh, cancellationToken);
        }
    }

    private PullRequestList Kept(string repository, PullRequestList list)
    {
        _cache[repository] = (_time.GetUtcNow(), list);
        return list;
    }

    private async Task<PullRequestsRead> ByRestAsync(string repository, bool refresh, CancellationToken cancellationToken)
    {
        try
        {
            // The gate of the repository is held by the batch: read under it, never take it again
            return PullRequestsRead.Of(await ListHeldAsync(repository, refresh, cancellationToken));
        }
        catch (Exception exception) when ((exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested) && exception is not ForgeRateLimitedException)
        {
            // One repository that fails, timed out included, fails alone: the others of the batch keep what they read
            return PullRequestsRead.Failure(SourceErrors.From(exception), _cache.TryGetValue(repository, out var cached) ? PullRequestsRead.Of(cached.List) : null);
        }
    }

    // One query for a chunk of repositories, each under an alias, its owner and name passed as variables (never written into the query); a repository the answer does not hold whole is null
    private async Task<IReadOnlyDictionary<string, PullRequestList?>> QueryAsync(IReadOnlyList<string> repositories, CancellationToken cancellationToken)
    {
        var declarations = new List<string>();
        var selections = new List<string>();
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < repositories.Count; index++)
        {
            var parts = repositories[index].Split('/');
            variables[$"o{index}"] = parts[0];
            variables[$"n{index}"] = parts[1];
            declarations.Add($"$o{index}: String!, $n{index}: String!");
            selections.Add($"r{index}: repository(owner: $o{index}, name: $n{index}) {{ {PullRequestFields} }}");
        }
        var query = $"query({string.Join(", ", declarations)}) {{ {string.Join(" ", selections)} }}";
        using var response = await _http.PostAsJsonAsync(GraphQlAddress, new GraphQlRequest(query, variables), GraphQlJson, cancellationToken);
        if (IsRateLimited(response))
        {
            throw new ForgeRateLimitedException(response.StatusCode, RetryAfter(response));
        }
        response.EnsureSuccessStatusCode();
        var answer = await response.Content.ReadFromJsonAsync<GraphQlAnswer>(GraphQlJson, cancellationToken) ?? throw new JsonException("an empty answer");
        if (answer.Errors?.Any(error => string.Equals(error.Type, "RATE_LIMITED", StringComparison.OrdinalIgnoreCase)) == true)
        {
            throw new ForgeRateLimitedException(HttpStatusCode.TooManyRequests, null);
        }
        var lists = new Dictionary<string, PullRequestList?>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < repositories.Count; index++)
        {
            lists[repositories[index]] = answer.Data is { } data && data.TryGetValue($"r{index}", out var repository) && repository?.PullRequests is { } pullRequests && pullRequests.PageInfo?.HasNextPage != true
                ? ListOf(repositories[index], pullRequests.Nodes ?? [])
                : null;
        }
        return lists;
    }

    // What the table shows, as the REST reading gives it: the pull requests of the bots, oldest first, at most the configured number
    private PullRequestList ListOf(string repository, IReadOnlyList<GraphQlPullRequest> nodes)
    {
        var bots = nodes
            .Where(node => LoginOf(node.Author) is { } login && _options.Bots.Contains(login, StringComparer.OrdinalIgnoreCase))
            .OrderBy(node => node.Number)
            .ToList();
        var items = bots.Take(_options.MaxPullRequests).Select(node =>
        {
            var sha = node.HeadRefOid is { } head && CommitId().IsMatch(head) ? head : string.Empty;
            var listed = new GitHubPullRequest(node.Number, node.Title, new GitHubUser(LoginOf(node.Author)), new GitHubRef(node.HeadRefName, sha), node.IsDraft,
                [.. (node.Labels?.Nodes ?? []).Select(label => new GitHubLabel(label.Name))], node.CreatedAt, node.MergeStateStatus);
            return Map(repository, listed, listed, sha.Length > 0 ? ChecksOf(node) : ChecksState.Unknown, sha);
        }).ToList();
        return new PullRequestList(items, Truncated: bots.Count > _options.MaxPullRequests);
    }

    // The checks of the head, as the REST reading judges them: the check runs if there are any, else the commit statuses
    private ChecksState ChecksOf(GraphQlPullRequest node)
    {
        // Checks that GraphQL did not give whole are not judged: a failing one may be past the page
        var rollup = node.Commits?.Nodes?.FirstOrDefault()?.Commit?.StatusCheckRollup;
        if (rollup?.Contexts?.PageInfo?.HasNextPage == true)
        {
            return ChecksState.Unknown;
        }
        var given = rollup?.Contexts?.Nodes ?? [];
        // A token that may not read the check runs (a fine-grained token has no such permission: a private repository) is given nothing for each of them: the forge's own verdict on the commit is what is left, and no check
        // of it can then be excused
        if (given.Any(context => context is null))
        {
            return rollup!.State?.ToUpperInvariant() switch
            {
                "SUCCESS" => ChecksState.Passing,
                "FAILURE" or "ERROR" => ChecksState.Failing,
                "PENDING" or "EXPECTED" => ChecksState.Pending,
                _ => ChecksState.Unknown,
            };
        }
        var contexts = given.OfType<GraphQlContext>().ToList();
        var runs = contexts.Where(context => context.TypeName == "CheckRun").Select(context => new GitHubCheckRun(context.Status?.ToLowerInvariant(), context.Conclusion?.ToLowerInvariant(), context.Name)).ToList();
        if (runs.Count > 0)
        {
            return ChecksOf(runs, _options.NeedSecrets);
        }
        var states = contexts.Where(context => context.TypeName == "StatusContext").Select(context => context.State?.ToUpperInvariant()).ToList();
        if (states.Count == 0)
        {
            return ChecksState.Unknown;
        }
        if (states.Any(state => state is "FAILURE" or "ERROR"))
        {
            return ChecksState.Failing;
        }
        return states.Any(state => state is "PENDING" or "EXPECTED") ? ChecksState.Pending : ChecksState.Passing;
    }

    // GraphQL names a bot without the suffix that the REST API and the settings use ("dependabot" there is "dependabot[bot]" here)
    private static string? LoginOf(GraphQlAuthor? author)
    {
        if (author?.Login is not { Length: > 0 } login)
        {
            return null;
        }
        return author.TypeName == "Bot" && !login.EndsWith("[bot]", StringComparison.Ordinal) ? $"{login}[bot]" : login;
    }

    // GitHub.com answers GraphQL at /graphql beside the REST root; a GitHub Enterprise Server at /api/graphql beside /api/v3
    internal Uri GraphQlAddress
    {
        get
        {
            var root = _http.BaseAddress ?? throw new InvalidOperationException("The client of the forge has no address.");
            return root.AbsolutePath.EndsWith("/api/v3/", StringComparison.OrdinalIgnoreCase) ? new Uri(root, "../graphql") : new Uri(root, "graphql");
        }
    }

    private sealed record GraphQlRequest(string Query, IReadOnlyDictionary<string, string> Variables);

    private sealed record GraphQlAnswer(IReadOnlyDictionary<string, GraphQlRepository?>? Data, IReadOnlyList<GraphQlError>? Errors);

    private sealed record GraphQlError(string? Type, string? Message);

    private sealed record GraphQlRepository(GraphQlPullRequests? PullRequests);

    private sealed record GraphQlPullRequests(GraphQlPageInfo? PageInfo, IReadOnlyList<GraphQlPullRequest>? Nodes);

    private sealed record GraphQlPageInfo(bool HasNextPage);

    private sealed record GraphQlPullRequest(int Number, string? Title, bool IsDraft, DateTimeOffset? CreatedAt, string? HeadRefName, string? HeadRefOid, string? MergeStateStatus, GraphQlAuthor? Author, GraphQlNodes<GraphQlLabel>? Labels, GraphQlNodes<GraphQlCommitNode>? Commits);

    private sealed record GraphQlAuthor([property: JsonPropertyName("__typename")] string? TypeName, string? Login);

    private sealed record GraphQlNodes<T>(IReadOnlyList<T>? Nodes);

    private sealed record GraphQlLabel(string? Name);

    private sealed record GraphQlCommitNode(GraphQlCommit? Commit);

    private sealed record GraphQlCommit(GraphQlRollup? StatusCheckRollup);

    private sealed record GraphQlRollup(string? State, GraphQlPage<GraphQlContext?>? Contexts);

    private sealed record GraphQlPage<T>(GraphQlPageInfo? PageInfo, IReadOnlyList<T>? Nodes);

    private sealed record GraphQlContext([property: JsonPropertyName("__typename")] string? TypeName, string? Name, string? Status, string? Conclusion, string? Context, string? State);
}
