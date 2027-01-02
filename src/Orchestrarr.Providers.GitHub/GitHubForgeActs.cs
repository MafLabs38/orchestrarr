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

    // The logs of a job are served from another address that the forge redirects to: they are read with a client that carries no token
    private readonly HttpClient _logs;

    private readonly TimeSpan _retryDelay;

    private GitHubForgeActs(HttpClient http, HttpClient logs, TimeSpan retryDelay)
    {
        _http = http;
        _logs = logs;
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
        var inner = handler ?? new HttpClientHandler { AllowAutoRedirect = false };
        var http = new HttpClient(inner, disposeHandler: false) { BaseAddress = options.ApiUrl, Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds) };
        var logs = new HttpClient(inner, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds) };
        logs.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("orchestrarr", "1"));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("orchestrarr", "1"));
        http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return new GitHubForgeActs(http, logs, retryDelay ?? TimeSpan.FromSeconds(2));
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
            return new MergeResult(false, null, $"{(int)response.StatusCode}: {message ?? "the forge refused the merge"}", ChecksNotOverYet(message), ReviewMissing(message), Transient: (int)response.StatusCode >= 500 || BaseBranchMoved(message), NotMergeable: NotMergeable(message));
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
            return new OpenedPullRequest(false, 0, null, ForgeSilent);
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
            return new OpenedPullRequest(false, 0, null, ForgeSilent);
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

    private string? _account;

    // The account of the token, read once: a token that cannot read it (an app's) gives null, and the bot is then not asked to make its pull request again
    public async Task<string?> AccountAsync(CancellationToken cancellationToken)
    {
        if (_account is not null)
        {
            return _account;
        }
        try
        {
            using var user = await SendAsync(HttpMethod.Get, "user", null, cancellationToken);
            var login = user.Ok && user.Body?.RootElement.TryGetProperty("login", out var value) == true && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            _account = string.IsNullOrWhiteSpace(login) ? null : login;
            return _account;
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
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
            return new BranchUpdate(false, null, ForgeSilent);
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

    // A run that failed: what "re-run failed jobs" applies to (a cancelled run is someone's choice, not a failure)
    private static bool FailedConclusion(JsonElement element) =>
        element.TryGetProperty("conclusion", out var conclusion) && conclusion.GetString() is "failure" or "timed_out";

    private const int ExcerptLines = 12;
    // What the steps that ran after the failure printed (the report of a quality gate, the logs of a service): a list of findings, so it is given more room
    private const int ReportChars = 2800;

    private const int ExcerptChars = 700;

    // At most this many bytes of a log are read, and this many characters of a line are looked at
    private const int LogBytes = 8 * 1024 * 1024;

    private const int LineChars = 4 * ExcerptChars;

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T[0-9:.]+Z\s?", RegexOptions.None, 250)]
    private static partial Regex LogTimestamp();

    [GeneratedRegex(@"(?i)\b(error|failed|failure|fail|exception)\b", RegexOptions.None, 250)]
    private static partial Regex FailureLine();

    public async Task<PipelineRerun> RerunFailedJobsAsync(string repositoryFullName, string headSha, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName) || !Sha().IsMatch(headSha))
        {
            return new PipelineRerun(false, "the repository or the commit is not well formed");
        }
        try
        {
            var runs = await FailedRunsAsync(repositoryFullName, headSha, cancellationToken);
            if (runs.Count == 0)
            {
                return new PipelineRerun(false, "no pipeline of this commit failed");
            }
            foreach (var run in runs)
            {
                using var asked = await SendAsync(HttpMethod.Post, $"repos/{repositoryFullName}/actions/runs/{run}/rerun-failed-jobs", null, cancellationToken);
                if (!asked.Ok)
                {
                    return new PipelineRerun(false, Failed("the forge did not run the failed jobs again", asked).Error);
                }
            }
            // The forge takes a moment to set the run going again: until then its checks still read as failed, and the grant that waits would be sent back on them
            for (var read = 1; read <= UpdateReads; read++)
            {
                if (await AllStartedAsync(repositoryFullName, runs, cancellationToken))
                {
                    return new PipelineRerun(true, null);
                }
                if (read < UpdateReads)
                {
                    await Task.Delay(_retryDelay, cancellationToken);
                }
            }
            return new PipelineRerun(false, "the forge accepted the re-run but the jobs did not start in time");
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException || (failure is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new PipelineRerun(false, ForgeSilent);
        }
    }

    public async Task<PipelineFailure?> ReadPipelineFailureAsync(string repositoryFullName, string headSha, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName) || !Sha().IsMatch(headSha))
        {
            return null;
        }
        try
        {
            var runs = await FailedRunsAsync(repositoryFullName, headSha, cancellationToken);
            return runs.Count == 0 ? null : await FailureOfAsync(repositoryFullName, runs, cancellationToken);
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException || (failure is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    private async Task<List<long>> FailedRunsAsync(string repository, string sha, CancellationToken cancellationToken)
    {
        using var listed = await SendAsync(HttpMethod.Get, $"repos/{repository}/actions/runs?head_sha={sha}&per_page=50", null, cancellationToken);
        return listed.Ok && listed.Body?.RootElement.TryGetProperty("workflow_runs", out var runs) == true && runs.ValueKind == JsonValueKind.Array
            ? [.. runs.EnumerateArray().Where(run => run.TryGetProperty("status", out var status) && status.GetString() == "completed" && FailedConclusion(run) && run.TryGetProperty("id", out _))
                .Select(run => run.GetProperty("id").GetInt64())]
            : [];
    }

    private async Task<bool> AllStartedAsync(string repository, List<long> runs, CancellationToken cancellationToken)
    {
        foreach (var run in runs)
        {
            using var read = await SendAsync(HttpMethod.Get, $"repos/{repository}/actions/runs/{run}", null, cancellationToken);
            if (!read.Ok || read.Body?.RootElement.TryGetProperty("status", out var status) != true || status.GetString() == "completed")
            {
                return false;
            }
        }
        return true;
    }

    // The jobs that failed in those runs, and the lines of the log of the first of them that say why (a developer reads the first failure first)
    private async Task<PipelineFailure?> FailureOfAsync(string repository, List<long> runs, CancellationToken cancellationToken)
    {
        var jobs = new List<(long Id, string Name)>();
        foreach (var run in runs)
        {
            using var listed = await SendAsync(HttpMethod.Get, $"repos/{repository}/actions/runs/{run}/jobs?filter=latest&per_page=100", null, cancellationToken);
            if (listed.Ok && listed.Body?.RootElement.TryGetProperty("jobs", out var list) == true && list.ValueKind == JsonValueKind.Array)
            {
                jobs.AddRange(list.EnumerateArray().Where(job => FailedConclusion(job) && job.TryGetProperty("id", out _))
                    .Select(job => (job.GetProperty("id").GetInt64(), job.TryGetProperty("name", out var name) ? name.GetString() ?? "a job" : "a job")));
            }
        }
        if (jobs.Count == 0)
        {
            return null;
        }
        var (excerpt, report) = await ExcerptAsync(repository, jobs[0].Id, cancellationToken);
        return new PipelineFailure([.. jobs.Select(job => job.Name)], excerpt, report);
    }

    private async Task<(string Excerpt, string? Report)> ExcerptAsync(string repository, long job, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"repos/{repository}/actions/jobs/{job}/logs", UriKind.Relative));
        using var redirect = await _http.SendAsync(request, cancellationToken);
        // The forge answers with the address of the log, signed for a short time: it is read without the token, and only over https
        if (redirect.Headers.Location is not { IsAbsoluteUri: true } location || location.Scheme != Uri.UriSchemeHttps)
        {
            return ("the log of the job could not be read", null);
        }
        // The log is the change's own output: its read is bounded in time and in bytes (so a line is too), and a line is kept only up to the size of the excerpt
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_logs.Timeout);
        try
        {
            using var log = await _logs.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (!log.IsSuccessStatusCode)
            {
                return ("the log of the job could not be read", null);
            }
            await using var stream = await log.Content.ReadAsStreamAsync(limit.Token);
            return await ExcerptOfAsync(stream, limit.Token);
        }
        catch (Exception failure) when (failure is RegexMatchTimeoutException || (failure is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return ("the log of the job could not be read in time", null);
        }
    }

    // The lines of a log that speak of a failure, read up to the bounds of the excerpt
    private static async Task<(string Excerpt, string? Report)> ExcerptOfAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(new BoundedStream(stream, LogBytes));
        var lines = new FailureLines();
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            lines.Add(line);
        }
        return (lines.Text(), lines.Printed());
    }

    // What the runner of the forge writes around the header of a step, and where the steps of a job end
    private const string StepMark = "##[group]Run ";
    private const string GroupEnd = "##[endgroup]";
    private const string CleanupMark = "Post job cleanup";

    /// <summary>The last lines of a log that speak of a failure, with the few lines just above the mark of an error (the cause is often said there, in no word of failure), without their time stamps, bounded: what a developer reads first.</summary>
    internal static string Excerpt(string log) => LinesOf(log).Text();

    /// <summary>What the steps that ran after the failure printed, without their header and the clean-up of the job, bounded; null when there is none.</summary>
    internal static string? Report(string log) => LinesOf(log).Printed();

    private static FailureLines LinesOf(string log)
    {
        var lines = new FailureLines();
        foreach (var line in log.Split('\n'))
        {
            lines.Add(line);
        }
        return lines;
    }

    // How many lines just above the mark of an error are kept with it
    private const int LinesAboveAnError = 3;

    // What the runner of the forge writes in front of the line that ends a failed step
    private const string ErrorMark = "##[error]";

    private sealed class FailureLines
    {
        private readonly Queue<string> _kept = new();

        private readonly Queue<string> _above = new();

        private readonly System.Text.StringBuilder _report = new();

        private bool _failed;

        private bool _header;

        private bool _reporting;

        private bool _over;

        public void Add(string whole)
        {
            var cut = whole.Length > LineChars ? whole[..LineChars] : whole;
            var line = LogTimestamp().Replace(cut.TrimEnd('\r'), string.Empty);
            Collect(line);
            if (FailureLine().IsMatch(line))
            {
                if (line.Contains(ErrorMark, StringComparison.Ordinal))
                {
                    foreach (var above in _above)
                    {
                        Keep(above);
                    }
                }
                _above.Clear();
                Keep(line);
                return;
            }
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }
            _above.Enqueue(line);
            if (_above.Count > LinesAboveAnError)
            {
                _above.Dequeue();
            }
        }

        public string Text()
        {
            var text = string.Join('\n', _kept);
            if (text.Length == 0)
            {
                return "the log of the job says no more than that it failed";
            }
            return text.Length > ExcerptChars ? text[^ExcerptChars..] : text;
        }

        /// <summary>What the steps that ran after the failure printed, its first findings kept; null when there is none.</summary>
        public string? Printed()
        {
            if (_report.Length == 0)
            {
                return null;
            }
            return _report.ToString(0, Math.Min(_report.Length, ReportChars)).TrimEnd('\n');
        }

        // The output of the steps that start after the first error: not their header (the script and its variables), nothing of the clean-up that ends the job
        private void Collect(string line)
        {
            if (_over || !_failed)
            {
                _failed |= line.Contains(ErrorMark, StringComparison.Ordinal);
                return;
            }
            if (line.StartsWith(CleanupMark, StringComparison.Ordinal))
            {
                _over = true;
            }
            else if (line.StartsWith(StepMark, StringComparison.Ordinal))
            {
                _header = true;
                _reporting = true;
            }
            else if (line.StartsWith(GroupEnd, StringComparison.Ordinal))
            {
                _header = false;
            }
            else if (_reporting && !_header && _report.Length < ReportChars && !string.IsNullOrWhiteSpace(line))
            {
                _ = _report.Append(line).Append('\n');
            }
        }

        private void Keep(string line)
        {
            var bounded = line.Length > ExcerptChars ? line[..ExcerptChars] : line;
            if (_kept.Contains(bounded))
            {
                return;
            }
            _kept.Enqueue(bounded);
            if (_kept.Count > ExcerptLines)
            {
                _kept.Dequeue();
            }
        }
    }

    private const int OpenAttempts = 3;

    private const string ForgeSilent = "the forge did not answer";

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

    // What GitHub says (405) when the base branch moved, or its mergeability was not worked out yet, between the moment the pull request was read and the merge: "Base branch was modified. Review and try the merge again." It is what a person
    // answers by trying again; it is a wait, not a refusal (the same words about the *head* branch are not: the commit that was accepted is no longer the one on the pull request)
    internal static bool BaseBranchMoved(string? message) =>
        message is not null && message.Contains("Base branch was modified", StringComparison.OrdinalIgnoreCase);

    // What GitHub says (405) of a pull request that cannot be merged as it is: "Pull Request is not mergeable"
    internal static bool NotMergeable(string? message) =>
        message is not null && message.Contains("not mergeable", StringComparison.OrdinalIgnoreCase);

    // What GitHub says when the rules of the branch require an approving review (a ruleset or a branch protection), or a review of the code owners, that the pull request does not have
    internal static bool ReviewMissing(string? message) =>
        message is not null && (message.Contains("approving review", StringComparison.OrdinalIgnoreCase) || message.Contains("Review required", StringComparison.OrdinalIgnoreCase)
            || message.Contains("code owner review", StringComparison.OrdinalIgnoreCase) || message.Contains("Changes requested", StringComparison.OrdinalIgnoreCase));

    // What GitHub says when a check that the rules of the branch require has not reported yet: "Required status check \"build\" is queued" (or in progress, or expected, or pending), and of several at once "2 of 9 required status checks are expected",
    // or, when they are not all in one state, "2 of 9 required status checks have not succeeded". The last one names no state: it is a wait unless it says that one ended without succeeding, and asking again merges nothing by itself, since the
    // pipeline of the head is read before each merge and a red one is refused there
    internal static bool ChecksNotOverYet(string? message) =>
        message is not null && message.Contains("required status check", StringComparison.OrdinalIgnoreCase)
        && (NotReported.Any(state => message.Contains(state, StringComparison.OrdinalIgnoreCase))
            || (message.Contains("have not succeeded", StringComparison.OrdinalIgnoreCase) && !Ended.Any(state => message.Contains(state, StringComparison.OrdinalIgnoreCase))));

    // How the forge words a check that is over and will not turn green by itself
    private static readonly string[] Ended = ["fail", "cancel", "timed out", "error", "action required", "stale"];

    private static readonly string[] NotReported = ["is queued", "is in progress", "is expected", "is pending", "are queued", "are in progress", "are expected", "are pending"];
}

/// <summary>A stream that ends after a number of bytes: what is read of a log that the change wrote.</summary>
file sealed class BoundedStream(Stream inner, long limit) : Stream
{
    private long _left = limit;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush()
    {
        // Read only
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_left <= 0)
        {
            return 0;
        }
        var read = inner.Read(buffer, offset, (int)Math.Min(count, _left));
        _left -= read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_left <= 0)
        {
            return 0;
        }
        var read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _left)], cancellationToken);
        _left -= read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
