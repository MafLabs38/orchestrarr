using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Providers.GitHub;

/// <summary>
/// The merge of a pull request on GitHub, **squash**, on the head that the gateway authorised: GitHub refuses (409) when the branch has moved since, and the protections of the repository (the required check, the rulesets) still apply.
/// The token that does it is the control plane's own and goes to the configured address only; redirects are never followed. A runner never holds it.
/// </summary>
public sealed partial class GitHubForgeActs : IForgeActs
{
    private readonly HttpClient _http;

    private readonly TimeSpan _retryDelay;

    private GitHubForgeActs(HttpClient http, TimeSpan retryDelay)
    {
        _http = http;
        _retryDelay = retryDelay;
    }

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?/[A-Za-z0-9._-]{1,100}$", RegexOptions.None, 250)]
    private static partial Regex RepositoryName();

    [GeneratedRegex("^[0-9a-f]{40}$", RegexOptions.None, 250)]
    private static partial Regex Sha();

    public static GitHubForgeActs Create(GitHubOptions options, HttpMessageHandler? handler = null, TimeSpan? retryDelay = null)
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
        return new GitHubForgeActs(http, retryDelay ?? TimeSpan.FromSeconds(2));
    }

    public Task<MergeResult> MergePullRequestAsync(string repositoryFullName, int number, string expectedHeadSha, CancellationToken cancellationToken) =>
        MergeAsync(repositoryFullName, number, expectedHeadSha, "squash", cancellationToken);

    // A release is merged with a merge commit and never squashed (ADR 0098): the release tooling reads the commits that it carries
    public Task<MergeResult> MergeReleasePullRequestAsync(string repositoryFullName, int number, string expectedHeadSha, CancellationToken cancellationToken) =>
        MergeAsync(repositoryFullName, number, expectedHeadSha, "merge", cancellationToken);

    private async Task<MergeResult> MergeAsync(string repositoryFullName, int number, string expectedHeadSha, string method, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName) || number < 1 || !Sha().IsMatch(expectedHeadSha))
        {
            return new MergeResult(false, null, "the repository, the pull request or the commit is not well formed");
        }
        try
        {
            using var response = await _http.PutAsJsonAsync(new Uri($"repos/{repositoryFullName}/pulls/{number}/merge", UriKind.Relative), new { sha = expectedHeadSha, merge_method = method }, cancellationToken);
            using var body = await ReadAsync(response, cancellationToken);
            if (response.IsSuccessStatusCode && body?.RootElement.TryGetProperty("sha", out var sha) == true && sha.GetString() is { Length: > 0 } commit)
            {
                return new MergeResult(true, commit, null);
            }
            var message = body?.RootElement.TryGetProperty("message", out var text) == true ? text.GetString() : null;
            return new MergeResult(false, null, $"{(int)response.StatusCode}: {message ?? "the forge refused the merge"}", ChecksNotOverYet(message), ReviewMissing(message), Transient: (int)response.StatusCode >= 500, NotMergeable: NotMergeable(message));
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException or JsonException)
        {
            // The merge may have been made before the answer was lost: it is said, and the next read of the pull request tells
            return new MergeResult(false, null, "the forge did not answer; the merge may have been made, the pull request is read again to know", Transient: true);
        }
    }


    public async Task<OpenedPullRequest> OpenReleasePullRequestAsync(string repositoryFullName, string releaseBranch, string integrationBranch, string expectedSha, string title, string body, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName) || !Sha().IsMatch(expectedSha) || !BranchName.IsValid(releaseBranch) || !BranchName.IsValid(integrationBranch) || string.Equals(releaseBranch, integrationBranch, StringComparison.Ordinal))
        {
            return new OpenedPullRequest(false, 0, null, "the repository, the branches or the commit are not well formed");
        }
        try
        {
            // The release carries what the integration branch holds: it is opened only if that is the commit that the controller accepted (a commit pushed after it was read by nobody)
            using var tip = await SendAsync(HttpMethod.Get, $"repos/{repositoryFullName}/git/ref/heads/{integrationBranch}", null, cancellationToken);
            var now = tip.Body?.RootElement.TryGetProperty("object", out var target) == true && target.TryGetProperty("sha", out var sha) ? sha.GetString() : null;
            if (!string.Equals(now, expectedSha, StringComparison.Ordinal))
            {
                return new OpenedPullRequest(false, 0, null, $"the {integrationBranch} branch is not at the commit that the controller accepted: it moved since, and a release carries it whole");
            }
            var owner = repositoryFullName[..repositoryFullName.IndexOf('/', StringComparison.Ordinal)];
            using var pull = await SendAsync(HttpMethod.Post, $"repos/{repositoryFullName}/pulls", new { title, head = integrationBranch, @base = releaseBranch, body }, cancellationToken);
            if (pull.Ok && pull.Body?.RootElement.TryGetProperty("number", out var number) == true && number.TryGetInt32(out var n))
            {
                return new OpenedPullRequest(true, n, expectedSha, null);
            }
            // The forge refuses a second pull request for the same pair of branches: the one that is open is the one to use
            using var existing = await SendAsync(HttpMethod.Get, $"repos/{repositoryFullName}/pulls?state=open&base={Uri.EscapeDataString(releaseBranch)}&head={Uri.EscapeDataString($"{owner}:{integrationBranch}")}", null, cancellationToken);
            if (existing.Ok && existing.Body?.RootElement is { ValueKind: JsonValueKind.Array } list && list.GetArrayLength() > 0 && list[0].TryGetProperty("number", out var found) && found.TryGetInt32(out var open))
            {
                return new OpenedPullRequest(true, open, expectedSha, null);
            }
            return Failed("the pull request of the release cannot be opened", pull);
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException || failure is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new OpenedPullRequest(false, 0, null, "the forge did not answer");
        }
    }


    public async Task<OpenedPullRequest> OpenPullRequestFromBranchAsync(string repositoryFullName, string baseBranch, string branch, string expectedSha, string title, string body, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName) || !Sha().IsMatch(expectedSha) || !AgentBranch.IsName(branch) || string.IsNullOrWhiteSpace(baseBranch) || baseBranch.Length > 100)
        {
            return new OpenedPullRequest(false, 0, null, "the repository, the branch or the commit is not well formed");
        }
        try
        {
            // The branch is the agent's: the gateway opens a pull request from it only if it still is at the commit that was audited (the agent may have pushed again after it said it had finished)
            using var tip = await SendAsync(HttpMethod.Get, $"repos/{repositoryFullName}/git/ref/heads/{branch}", null, cancellationToken);
            var now = tip.Body?.RootElement.TryGetProperty("object", out var target) == true && target.TryGetProperty("sha", out var sha) ? sha.GetString() : null;
            if (!string.Equals(now, expectedSha, StringComparison.Ordinal))
            {
                return new OpenedPullRequest(false, 0, null, "the branch is not at the commit that was audited: the agent pushed again, or the branch is gone");
            }
            // The forge answers a 5xx now and then, and the pull request may even have been made before the answer was lost: a few tries, each preceded by a look for the pull request that the branch already carries
            var owner = repositoryFullName[..repositoryFullName.IndexOf('/', StringComparison.Ordinal)];
            Task<Answer> PostAsync() => SendAsync(HttpMethod.Post, $"repos/{repositoryFullName}/pulls", new { title, head = branch, @base = baseBranch, body }, cancellationToken);
            Answer pull = await PostAsync();
            var posts = 1;
            while (pull.Status >= 500)
            {
                var lastStatus = pull.Status;
                pull.Dispose();
                await Task.Delay(_retryDelay * posts, cancellationToken);
                using var existing = await SendAsync(HttpMethod.Get, $"repos/{repositoryFullName}/pulls?state=open&head={Uri.EscapeDataString($"{owner}:{branch}")}", null, cancellationToken);
                if (existing.Ok && existing.Body?.RootElement is { ValueKind: JsonValueKind.Array } list && list.GetArrayLength() > 0)
                {
                    pull = new Answer(true, 200, JsonDocument.Parse(list[0].GetRawText()));
                    break;
                }
                if (posts >= OpenAttempts)
                {
                    // The last look is the last word: after the third failure the pull request was looked for and is not made again
                    pull = new Answer(false, lastStatus, null);
                    break;
                }
                pull = await PostAsync();
                posts++;
            }
            using var held = pull;
            if (!pull.Ok || pull.Body?.RootElement.TryGetProperty("number", out var number) != true || !number.TryGetInt32(out var n))
            {
                return Failed("the pull request cannot be opened", pull);
            }
            // The agent could have pushed between the read of the branch and the opening: the pull request is of the commit that was audited or it is closed at once
            var opened = pull.Body.RootElement.TryGetProperty("head", out var head) && head.TryGetProperty("sha", out var openedSha) ? openedSha.GetString() : null;
            if (!string.Equals(opened, expectedSha, StringComparison.Ordinal))
            {
                using var closed = await SendAsync(new HttpMethod("PATCH"), $"repos/{repositoryFullName}/pulls/{n}", new { state = "closed" }, cancellationToken);
                return new OpenedPullRequest(false, 0, null, "the branch moved while the pull request was opened: it was closed, the commit is not the one that was audited");
            }
            return new OpenedPullRequest(true, n, expectedSha, null);
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException || failure is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new OpenedPullRequest(false, 0, null, "the forge did not answer");
        }
    }

    public async Task<bool> ClosePullRequestAsync(string repositoryFullName, int number, string comment, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName) || number < 1)
        {
            return false;
        }
        try
        {
            using var commented = await SendAsync(HttpMethod.Post, $"repos/{repositoryFullName}/issues/{number}/comments", new { body = comment }, cancellationToken);
            using var closed = await SendAsync(new HttpMethod("PATCH"), $"repos/{repositoryFullName}/pulls/{number}", new { state = "closed" }, cancellationToken);
            return closed.Ok;
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException or JsonException)
        {
            return false;
        }
    }

    // The command is one of the bot's own (a short line, no mention of anyone else): the comment is the only thing written
    public async Task<bool> RequestBotRebaseAsync(string repositoryFullName, int number, string command, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName) || number < 1 || string.IsNullOrWhiteSpace(command) || command.Length > 100 || command.Contains('\n', StringComparison.Ordinal))
        {
            return false;
        }
        try
        {
            using var commented = await SendAsync(HttpMethod.Post, $"repos/{repositoryFullName}/issues/{number}/comments", new { body = command }, cancellationToken);
            return commented.Ok;
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException or JsonException)
        {
            return false;
        }
    }

    private const int UpdateReads = 8;

    // "Update branch" as a developer does it: the base is merged into the branch, on the head that was authorised (the forge refuses with 422 when it has moved, or when the merge conflicts). The forge does it a moment later (202), so the head is read
    // again until it moves; the commit it made must be the merge commit on top of the head that was authorised (two parents, that head first), so that nothing else is taken for our own work. A stop or a shutdown is not a refusal of the forge
    public async Task<BranchUpdate> UpdateBranchAsync(string repositoryFullName, int number, string expectedHeadSha, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName) || number < 1 || !Sha().IsMatch(expectedHeadSha))
        {
            return new BranchUpdate(false, null, "the repository, the pull request or the commit is not well formed");
        }
        try
        {
            using var asked = await SendAsync(HttpMethod.Put, $"repos/{repositoryFullName}/pulls/{number}/update-branch", new { expected_head_sha = expectedHeadSha }, cancellationToken);
            if (!asked.Ok)
            {
                return new BranchUpdate(false, null, Failed("the forge did not update the branch", asked).Error);
            }
            for (var read = 0; read < UpdateReads; read++)
            {
                using var pull = await SendAsync(HttpMethod.Get, $"repos/{repositoryFullName}/pulls/{number}", null, cancellationToken);
                var head = pull.Body?.RootElement.TryGetProperty("head", out var h) == true && h.TryGetProperty("sha", out var sha) ? sha.GetString() : null;
                if (head is not null && !string.Equals(head, expectedHeadSha, StringComparison.OrdinalIgnoreCase))
                {
                    return await ChildOfAsync(repositoryFullName, head, expectedHeadSha, cancellationToken);
                }
                await Task.Delay(_retryDelay, cancellationToken);
            }
            return new BranchUpdate(false, null, "the forge accepted the update but the branch did not move in time");
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException || (failure is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new BranchUpdate(false, null, "the forge did not answer");
        }
    }

    private async Task<BranchUpdate> ChildOfAsync(string repository, string head, string parent, CancellationToken cancellationToken)
    {
        using var commit = await SendAsync(HttpMethod.Get, $"repos/{repository}/git/commits/{head}", null, cancellationToken);
        var parents = commit.Ok && commit.Body?.RootElement.TryGetProperty("parents", out var list) == true && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Select(candidate => candidate.TryGetProperty("sha", out var sha) ? sha.GetString() : null)]
            : new List<string?>();
        var isChild = parents.Count == 2 && string.Equals(parents[0], parent, StringComparison.OrdinalIgnoreCase);
        return isChild ? new BranchUpdate(true, head, null) : new BranchUpdate(false, null, "the branch moved, but not by the update that was asked for: someone else pushed to it");
    }

    private const int OpenAttempts = 3;

    private sealed record Answer(bool Ok, int Status, JsonDocument? Body) : IDisposable
    {
        public void Dispose() => Body?.Dispose();
    }

    private async Task<Answer> SendAsync(HttpMethod method, string path, object? payload, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (payload is not null)
        {
            request.Content = JsonContent.Create(payload);
        }
        using var response = await _http.SendAsync(request, cancellationToken);
        return new Answer(response.IsSuccessStatusCode, (int)response.StatusCode, await ReadAsync(response, cancellationToken));
    }

    private static OpenedPullRequest Failed(string what, Answer answer) =>
        new(false, 0, null, $"{what} ({answer.Status}: {(answer.Body?.RootElement.TryGetProperty("message", out var message) == true ? message.GetString() : "no message")})");

    private static async Task<JsonDocument?> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // What GitHub says (405) of a pull request that cannot be merged as it is: "Pull Request is not mergeable"
    internal static bool NotMergeable(string? message) =>
        message is not null && message.Contains("not mergeable", StringComparison.OrdinalIgnoreCase);

    // What GitHub says when the rules of the branch require an approving review (a ruleset or a branch protection), or a review of the code owners, that the pull request does not have
    internal static bool ReviewMissing(string? message) =>
        message is not null && (message.Contains("approving review", StringComparison.OrdinalIgnoreCase) || message.Contains("Review required", StringComparison.OrdinalIgnoreCase)
            || message.Contains("code owner review", StringComparison.OrdinalIgnoreCase) || message.Contains("Changes requested", StringComparison.OrdinalIgnoreCase));

    // What GitHub says when a check that the rules of the branch require has not reported yet: "Required status check \"build\" is queued" (or in progress, or expected, or pending)
    internal static bool ChecksNotOverYet(string? message) =>
        message is not null && message.Contains("Required status check", StringComparison.OrdinalIgnoreCase)
        && (message.Contains("is queued", StringComparison.OrdinalIgnoreCase) || message.Contains("is in progress", StringComparison.OrdinalIgnoreCase) || message.Contains("is expected", StringComparison.OrdinalIgnoreCase) || message.Contains("is pending", StringComparison.OrdinalIgnoreCase));
}
