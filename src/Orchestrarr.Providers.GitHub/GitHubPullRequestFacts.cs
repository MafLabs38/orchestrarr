using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Providers.GitHub;

/// <summary>Reads one pull request from GitHub's REST API: its head and base commits, the checks of the head and the paths that change. Read-only, redirects never followed, the token goes to the configured address only.</summary>
public sealed partial class GitHubPullRequestFacts : IPullRequestFacts, IDefaultBranchSource, IBranchSource, IPipelineFailures, IDependencyFindings
{
    private const string FailureConclusion = "failure";
    private const string ConclusionField = "conclusion";
    private const string WorkflowRunsField = "workflow_runs";
    private const string StatusField = "status";
    private const string CancelledConclusion = "cancelled";
    private const string CompletedStatus = "completed";
    private const string SuiteField = "check_suite_id";
    private const string FullNameField = "full_name";
    private const int MaxPages = 10;

    private readonly HttpClient _http;

    private readonly string[] _ignored;

    private readonly bool _ownRunnersAccepted;

    private GitHubPullRequestFacts(HttpClient http, string[] ignored, bool ownRunnersAccepted)
    {
        _http = http;
        _ignored = ignored;
        _ownRunnersAccepted = ownRunnersAccepted;
    }

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?/[A-Za-z0-9._-]{1,100}$", RegexOptions.None, 250)]
    private static partial Regex RepositoryName();

    public static GitHubPullRequestFacts Create(GitHubOptions options, HttpMessageHandler? handler = null)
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
        return new GitHubPullRequestFacts(http, options.IgnoredChecks, options.OwnRunnersAccepted);
    }

    public async Task<PullRequestFacts?> ReadAsync(string repositoryFullName, int number, CancellationToken cancellationToken) =>
        (await AskAsync(repositoryFullName, number, cancellationToken)).Facts;

    public async Task<DefaultBranchHead?> ReadAsync(string repositoryFullName, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName))
        {
            return null;
        }
        try
        {
            return await HeadAsync(repositoryFullName, cancellationToken);
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException || failure is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<(PullRequestFacts? Facts, bool Answered)> AskAsync(string repositoryFullName, int number, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName) || number < 1)
        {
            return (null, true);
        }
        try
        {
            return (await PullRequestAsync(repositoryFullName, number, cancellationToken), true);
        }
        catch (Exception failure) when (failure is HttpRequestException || (failure is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return (null, false);
        }
        catch (Exception failure) when (failure is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (null, true);
        }
    }

    private async Task<DefaultBranchHead?> HeadAsync(string repositoryFullName, CancellationToken cancellationToken)
    {
        using var repository = await GetAsync($"repos/{repositoryFullName}", cancellationToken);
        if (repository is null || !repository.RootElement.TryGetProperty("default_branch", out var name) || name.GetString() is not { Length: > 0 } branch)
        {
            return null;
        }
        using var head = await GetAsync($"repos/{repositoryFullName}/branches/{Uri.EscapeDataString(branch)}", cancellationToken);
        return head is not null && head.RootElement.TryGetProperty("commit", out var commit) && commit.TryGetProperty("sha", out var sha) && sha.GetString() is { Length: > 0 } headSha
            ? new DefaultBranchHead(branch, headSha)
            : null;
    }

    private async Task<PullRequestFacts?> PullRequestAsync(string repositoryFullName, int number, CancellationToken cancellationToken)
    {
        using var pull = await GetAsync($"repos/{repositoryFullName}/pulls/{number}", cancellationToken);
        if (pull is null)
        {
            return null;
        }
        var head = pull.RootElement.GetProperty("head").GetProperty("sha").GetString();
        var baseSha = pull.RootElement.GetProperty("base").GetProperty("sha").GetString();
        if (string.IsNullOrEmpty(head) || string.IsNullOrEmpty(baseSha))
        {
            return null;
        }
        var draft = pull.RootElement.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True;
        var (paths, complete) = await ChangedPathsAsync(repositoryFullName, number, cancellationToken);
        var baseRef = pull.RootElement.GetProperty("base").TryGetProperty("ref", out var br) ? br.GetString() : null;
        var defaultBranch = pull.RootElement.GetProperty("base").TryGetProperty("repo", out var repo) && repo.TryGetProperty("default_branch", out var db) ? db.GetString() : null;
        var required = baseRef is null ? [] : await RequiredChecksAsync(repositoryFullName, baseRef, cancellationToken);
        var (checks, _, _, noChecks, _) = await ReadChecksAsync(repositoryFullName, head, required, cancellationToken, ownWorkflowsOnly: false);
        var merged = pull.RootElement.TryGetProperty("merged", out var m) && m.ValueKind == JsonValueKind.True;
        var mergeCommit = merged && pull.RootElement.TryGetProperty("merge_commit_sha", out var mc) ? mc.GetString() : null;
        var author = pull.RootElement.TryGetProperty("user", out var user) && user.TryGetProperty("login", out var login) ? login.GetString() : null;
        var closed = pull.RootElement.TryGetProperty("state", out var state) && state.GetString() == "closed";
        var mergeState = GitHubPullRequestSource.MergeOf(pull.RootElement.TryGetProperty("mergeable_state", out var ms) ? ms.GetString() : null);
        var read = new PullRequestFacts(head, baseSha, draft, checks, paths, complete, BaseRef: baseRef, DefaultBranch: defaultBranch);
        return !merged || string.IsNullOrEmpty(mergeCommit)
            ? await OpenAsync(read with { Author = author, Merge = mergeState, Closed = closed, NoChecks = noChecks }, repositoryFullName, number, pull.RootElement.GetProperty("head"), cancellationToken)
            : await MergedAsync(read, repositoryFullName, mergeCommit, cancellationToken);
    }

    // The forge works out the merge state of a pull request lazily, a while after the base moved; how many commits of the base the head lacks is known at once
    private async Task<PullRequestFacts> OpenAsync(PullRequestFacts read, string repositoryFullName, int number, JsonElement headOf, CancellationToken cancellationToken)
    {
        var behind = read.BaseRef is null ? null : await BehindByAsync(repositoryFullName, read.BaseRef, read.HeadSha, cancellationToken);
        var commits = await CommitAuthorsAsync(repositoryFullName, number, cancellationToken);
        var pushedBy = await HeadPushedByAsync(repositoryFullName, headOf, read.HeadSha, cancellationToken);
        return read with { BehindBy = behind, CommitAuthors = commits, HeadPushedBy = pushedBy };
    }

    // Once it is merged, what runs is the commit that the merge made on the base branch: its tree and the checks of its pipeline are the facts of the later worlds
    private async Task<PullRequestFacts> MergedAsync(PullRequestFacts read, string repositoryFullName, string mergeCommit, CancellationToken cancellationToken)
    {
        // The checks of the commit that the merge made are those that ran on it (a push), not the checks that the rules require of a pull request, which may run on pull requests only
        var mergeChecks = await MergeChecksAsync(repositoryFullName, mergeCommit, read.BaseRef, cancellationToken);
        // A merge commit that is red turned the branch red only if the base before it was green (a push-only job that fails on every commit is not the merge's doing). A base that cannot be read, or whose pipeline is not over
        // or never ran, is not known: null, and the merge is not blamed for a red it may not have made
        bool? baseWasRed = false;
        if (mergeChecks == ChecksState.Failing)
        {
            var before = await FirstParentAsync(repositoryFullName, mergeCommit, cancellationToken) is { } parent ? await ChecksOfAsync(repositoryFullName, parent, [], cancellationToken, ownWorkflowsOnly: true) : ChecksState.Unknown;
            baseWasRed = before switch { ChecksState.Failing => true, ChecksState.Passing => false, _ => null };
        }
        return read with { Merged = true, MergeCommit = mergeCommit, MergeTree = await TreeOfAsync(repositoryFullName, mergeCommit, cancellationToken), MergeChecks = mergeChecks, BaseWasRed = baseWasRed };
    }

    [GeneratedRegex("^[0-9a-f]{40}$", RegexOptions.None, 250)]
    private static partial Regex Sha();

    // The last run of each workflow of the repository on its default branch, newest first as the forge lists them; the forge's own jobs (`dynamic/...`) are not the repository's pipelines
    async Task<IReadOnlyList<string>> IPipelineFailures.ReadAsync(string repositoryFullName, CancellationToken cancellationToken)
    {
        if (await ReadAsync(repositoryFullName, cancellationToken) is not { } head)
        {
            return [];
        }
        try
        {
            using var runs = await GetAsync($"repos/{repositoryFullName}/actions/runs?branch={Uri.EscapeDataString(head.Branch)}&exclude_pull_requests=true&per_page=100", cancellationToken);
            if (runs is null || !runs.RootElement.TryGetProperty(WorkflowRunsField, out var list))
            {
                return [];
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var failing = new List<string>();
            foreach (var run in list.EnumerateArray())
            {
                // Only the runs of the repository itself on its branch (a fork's pull request from a branch of the same name is someone else's text), and only the events that run the default branch
                if (!run.TryGetProperty("path", out var pathValue) || pathValue.GetString() is not { Length: > 0 } path || IsForgeServiceRun(path)
                    || !OwnRun(run, repositoryFullName) || run.GetProperty(StatusField).GetString() != CompletedStatus || !seen.Add(path))
                {
                    continue;
                }
                var conclusion = run.TryGetProperty(ConclusionField, out var ended) ? ended.GetString() : null;
                if (conclusion is FailureConclusion or "timed_out" or "startup_failure" or CancelledConclusion or "action_required")
                {
                    var name = run.TryGetProperty("name", out var runName) ? runName.GetString() : null;
                    // Why it failed, as the forge recorded it (the failed step and the first error it annotated), for the first few: the worker repairs what failed, and the controller checks a repair against it (ADR 0057)
                    var why = failing.Count < MaxExplainedFailures && run.TryGetProperty("id", out var runId) && runId.TryGetInt64(out var id) ? await WhyItFailedAsync(repositoryFullName, id, cancellationToken) : null;
                    failing.Add(Plain($"pipeline {path}{(name is { Length: > 0 } ? $" ({name})" : "")}: its last run on {head.Branch} ended {conclusion}{(why is null ? "" : $"; {why}")}"));
                }
            }
            return failing;
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException || failure is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return [];
        }
    }

    // The job a failure is in, which names the version of a matrix ("test (16)")
    private static string InJob(string? jobName) => jobName is { Length: > 0 } ? $"in the job '{jobName}', " : string.Empty;

    // At most this many red pipelines are read for why they failed (two reads each)
    private const int MaxExplainedFailures = 10;

    // At most this much of the error the forge annotated is told
    private const int MaxErrorLength = 300;

    // The step of the first failed job, and the first error the forge annotated on that job: the text is the run's own output (the repository's text), told as data
    private async Task<string?> WhyItFailedAsync(string repositoryFullName, long runId, CancellationToken cancellationToken)
    {
        using var jobs = await GetAsync($"repos/{repositoryFullName}/actions/runs/{runId}/jobs?per_page=50", cancellationToken);
        if (jobs is null || !jobs.RootElement.TryGetProperty("jobs", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        foreach (var job in list.EnumerateArray())
        {
            if (!job.TryGetProperty(ConclusionField, out var ended) || ended.GetString() is not (FailureConclusion or "timed_out" or CancelledConclusion) || !job.TryGetProperty("id", out var jobId) || !jobId.TryGetInt64(out var id))
            {
                continue;
            }
            var jobName = job.TryGetProperty("name", out var named) ? named.GetString() : null;
            var step = job.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array
                ? steps.EnumerateArray().Where(candidate => candidate.TryGetProperty(ConclusionField, out var stepEnded) && stepEnded.GetString() is FailureConclusion or "timed_out" or CancelledConclusion)
                    .Select(candidate => candidate.TryGetProperty("name", out var stepName) ? stepName.GetString() : null).FirstOrDefault()
                : null;
            using var annotations = await GetAsync($"repos/{repositoryFullName}/check-runs/{id}/annotations?per_page=20", cancellationToken);
            var error = annotations is { RootElement.ValueKind: JsonValueKind.Array }
                ? annotations.RootElement.EnumerateArray().Where(note => note.TryGetProperty("annotation_level", out var level) && level.GetString() == "failure")
                    .Select(note => note.TryGetProperty("message", out var message) ? message.GetString() : null).FirstOrDefault(message => message is { Length: > 0 })
                : null;
            if (error is null)
            {
                return step is null ? null : $"{InJob(jobName)}the step '{step}' failed";
            }
            var flat = error.ReplaceLineEndings(" ");
            return $"{InJob(jobName)}the step '{step ?? "unknown"}' failed: {flat[..Math.Min(flat.Length, MaxErrorLength)]}";
        }
        return null;
    }

    // The open security alerts of the forge on the dependencies of the repository (Dependabot's), one finding per package: the version that fixes every alert of the package (the highest of their first patched versions), the
    // highest severity and how many advisories. A package with an alert that has no patched version says so. Data for the lead, never an order; nothing that cannot be read is guessed
    async Task<IReadOnlyList<DependencyFinding>> IDependencyFindings.ReadAsync(string repository, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repository))
        {
            return [];
        }
        try
        {
            using var alerts = await GetAsync($"repos/{repository}/dependabot/alerts?state=open&per_page=100", cancellationToken);
            if (alerts is null || alerts.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }
            var byPackage = new Dictionary<string, List<(string? Fix, string? Severity, string? Summary, string? Range)>>(StringComparer.OrdinalIgnoreCase);
            var files = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var alert in alerts.RootElement.EnumerateArray())
            {
                if (!alert.TryGetProperty("dependency", out var dependency) || !dependency.TryGetProperty("package", out var package) || package.GetProperty("name").GetString() is not { Length: > 0 } name
                    || !alert.TryGetProperty("security_vulnerability", out var vulnerability))
                {
                    continue;
                }
                var fix = vulnerability.TryGetProperty("first_patched_version", out var patched) && patched.ValueKind == JsonValueKind.Object ? patched.GetProperty("identifier").GetString() : null;
                var range = vulnerability.TryGetProperty("vulnerable_version_range", out var vulnerable) ? vulnerable.GetString() : null;
                var advisory = alert.TryGetProperty("security_advisory", out var found) ? found : default;
                var severity = advisory.ValueKind == JsonValueKind.Object && advisory.TryGetProperty("severity", out var level) ? level.GetString() : null;
                var summary = advisory.ValueKind == JsonValueKind.Object && advisory.TryGetProperty("summary", out var text) ? text.GetString() : null;
                if (!byPackage.TryGetValue(name, out var list))
                {
                    byPackage[name] = list = [];
                    files[name] = new SortedSet<string>(StringComparer.Ordinal);
                }
                if (dependency.TryGetProperty("manifest_path", out var manifest) && manifest.GetString() is { Length: > 0 } path)
                {
                    files[name].Add(Plain(path));
                }
                list.Add((fix, severity, summary, range));
            }
            return [.. byPackage.Take(50).Select(package => Finding(package.Key, package.Value) with { Files = [.. files[package.Key]] })];
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException || failure is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return [];
        }
    }

    private static DependencyFinding Finding(string package, List<(string? Fix, string? Severity, string? Summary, string? Range)> alerts)
    {
        // One alert with no patched version leaves the package with no fixed version: a higher version does not remove that flaw
        var fix = alerts.Any(alert => alert.Fix is null) ? null : alerts.Select(alert => alert.Fix!).MaxBy(VersionKey, VersionComparer.Instance);
        var severity = alerts.Select(alert => alert.Severity).MaxBy(level => level switch { "critical" => 4, "high" => 3, "medium" => 2, "low" => 1, _ => 0 });
        var ranges = string.Join(", ", alerts.Select(alert => alert.Range).OfType<string>().Distinct(StringComparer.Ordinal).Take(3));
        var summary = Plain($"{alerts.Count} advisor{(alerts.Count == 1 ? "y" : "ies")} (vulnerable: {ranges}); {alerts[0].Summary}");
        return new DependencyFinding("advisory", package, null, fix, severity, summary, null);
    }

    // A version as numbers for the comparison (1.26.20 after 1.26.3); what is not a number sorts first
    private static int[] VersionKey(string version) =>
        [.. version.Split('.', '-', '+').Select(part => int.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : -1)];

    private sealed class VersionComparer : IComparer<int[]>
    {
        public static readonly VersionComparer Instance = new();

        public int Compare(int[]? x, int[]? y)
        {
            x ??= [];
            y ??= [];
            for (var index = 0; index < Math.Max(x.Length, y.Length); index++)
            {
                var difference = (index < x.Length ? x[index] : 0).CompareTo(index < y.Length ? y[index] : 0);
                if (difference != 0)
                {
                    return difference;
                }
            }
            return 0;
        }
    }

    private static readonly string[] BranchEvents = ["push", "workflow_dispatch", "schedule"];

    private static bool OwnRun(JsonElement run, string repository) =>
        run.TryGetProperty("event", out var trigger) && BranchEvents.Contains(trigger.GetString(), StringComparer.Ordinal)
        && run.TryGetProperty("head_repository", out var head) && head.ValueKind == JsonValueKind.Object && head.TryGetProperty(FullNameField, out var name)
        && string.Equals(name.GetString(), repository, StringComparison.OrdinalIgnoreCase);

    // One line of plain text, bounded: what the forge says is data for an agent, never a fence or a page
    private static string Plain(string value)
    {
        var flat = value.ReplaceLineEndings(" ").Replace("<", " ", StringComparison.Ordinal).Replace(">", " ", StringComparison.Ordinal).Trim();
        return flat.Length <= 300 ? flat : flat[..300];
    }

    private async Task<string?> FirstParentAsync(string repository, string sha, CancellationToken cancellationToken)
    {
        using var commit = await GetAsync($"repos/{repository}/commits/{sha}", cancellationToken);
        return commit is not null && commit.RootElement.TryGetProperty("parents", out var parents) && parents.ValueKind == JsonValueKind.Array && parents.GetArrayLength() > 0
            && parents[0].TryGetProperty("sha", out var parent) && parent.GetString() is { } found && Sha().IsMatch(found) ? found : null;
    }

    public async Task<FileAt?> FileAtAsync(string repositoryFullName, string sha, string path, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName) || !Sha().IsMatch(sha) || !Orchestrarr.Core.Missions.ChangePolicy.IsPlainPath(path))
        {
            return null;
        }
        try
        {
            using var response = await _http.GetAsync(new Uri($"repos/{repositoryFullName}/contents/{path}?ref={sha}", UriKind.Relative), cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new FileAt(false, null);
            }
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }
            using var file = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            // A file over the forge's limit comes with no content: it was not read
            return file.RootElement.ValueKind == JsonValueKind.Object && file.RootElement.TryGetProperty("encoding", out var encoding) && encoding.GetString() == "base64"
                && file.RootElement.TryGetProperty("content", out var content) && content.GetString() is { } text
                ? new FileAt(true, System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(text.Replace("\n", string.Empty, StringComparison.Ordinal))))
                : null;
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException || failure is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<string?> HeadOfAsync(string repositoryFullName, string branch, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName) || !Orchestrarr.Core.Missions.AgentBranch.IsName(branch))
        {
            return null;
        }
        try
        {
            using var reference = await GetAsync($"repos/{repositoryFullName}/git/ref/heads/{branch}", cancellationToken);
            return reference is not null && reference.RootElement.TryGetProperty("object", out var target) && target.TryGetProperty("sha", out var sha) ? sha.GetString() : null;
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException || failure is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private const int ComparePageSize = 100;
    private const int ComparePages = 3;

    public async Task<BranchChange?> CompareAsync(string repositoryFullName, string baseBranch, string headSha, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName) || !Sha().IsMatch(headSha) || string.IsNullOrWhiteSpace(baseBranch) || baseBranch.Length > 100)
        {
            return null;
        }
        try
        {
            // The forge lists up to 300 files, 100 a page: the pages are read until one is not full, and a list that fills the three pages may have been cut
            var files = new List<BranchFile>();
            string? baseSha = null;
            var behind = 1;
            var ahead = 0;
            for (var page = 1; page <= ComparePages; page++)
            {
                using var comparison = await GetAsync($"repos/{repositoryFullName}/compare/{Uri.EscapeDataString(baseBranch)}...{headSha}?per_page={ComparePageSize}&page={page}", cancellationToken);
                if (comparison is null || !comparison.RootElement.TryGetProperty("merge_base_commit", out var mergeBase) || mergeBase.GetProperty("sha").GetString() is not { Length: > 0 } sha)
                {
                    return null;
                }
                var root = comparison.RootElement;
                // The pages are one comparison: a default branch that moved between two of them leaves a list that is not whole
                if (baseSha is not null && !string.Equals(baseSha, sha, StringComparison.Ordinal))
                {
                    return null;
                }
                baseSha = sha;
                behind = root.TryGetProperty("behind_by", out var behindBy) ? behindBy.GetInt32() : 1;
                ahead = root.TryGetProperty("ahead_by", out var aheadBy) ? aheadBy.GetInt32() : 0;
                var read = root.TryGetProperty("files", out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().Select(file => new BranchFile(
                        file.GetProperty("filename").GetString() ?? string.Empty,
                        file.GetProperty(StatusField).GetString() ?? string.Empty,
                        file.TryGetProperty("changes", out var changes) && changes.TryGetInt32(out var count) ? count : 0,
                        file.TryGetProperty("patch", out var patch) ? patch.GetString() : null,
                        file.TryGetProperty("previous_filename", out var previous) ? previous.GetString() : null)).ToList()
                    : [];
                files.AddRange(read);
                if (read.Count < ComparePageSize)
                {
                    break;
                }
            }
            return new BranchChange(baseSha!, behind, ahead, files, files.Count < ComparePages * ComparePageSize);
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException || failure is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    // The checks that the rules of the base branch require (the rulesets of the repository, whatever sets them): the pipeline, as opposed to everything else that reports on a commit. None when the rules cannot be read or require none.
    private async Task<IReadOnlyList<string>> RequiredChecksAsync(string repository, string branch, CancellationToken cancellationToken)
    {
        using var rules = await GetAsync($"repos/{repository}/rules/branches/{Uri.EscapeDataString(branch)}", cancellationToken);
        if (rules is null || rules.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        return [.. rules.RootElement.EnumerateArray()
            .Where(rule => rule.TryGetProperty("type", out var type) && type.GetString() == "required_status_checks" && rule.TryGetProperty("parameters", out _))
            .SelectMany(rule => rule.GetProperty("parameters").TryGetProperty("required_status_checks", out var list) ? list.EnumerateArray() : default)
            .Select(check => check.TryGetProperty("context", out var context) ? context.GetString() : null).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private async Task<string?> TreeOfAsync(string repository, string sha, CancellationToken cancellationToken)
    {
        using var commit = await GetAsync($"repos/{repository}/git/commits/{sha}", cancellationToken);
        return commit is not null && commit.RootElement.TryGetProperty("tree", out var tree) && tree.TryGetProperty("sha", out var treeSha) ? treeSha.GetString() : null;
    }

    private async Task<(IReadOnlyList<string> Paths, bool Complete)> ChangedPathsAsync(string repository, int number, CancellationToken cancellationToken)
    {
        var paths = new List<string>();
        for (var page = 1; page <= MaxPages; page++)
        {
            using var files = await GetAsync($"repos/{repository}/pulls/{number}/files?per_page=100&page={page}", cancellationToken);
            if (files is null)
            {
                return (paths, false);
            }
            var batch = files.RootElement.EnumerateArray().ToList();
            // Both sides of a rename: a file renamed into a pipeline or a lock file is still the file it was
            paths.AddRange(batch.SelectMany(file => new[] { file.GetProperty("filename").GetString(), file.TryGetProperty("previous_filename", out var previous) ? previous.GetString() : null }).OfType<string>());
            if (batch.Count < 100)
            {
                return (paths, true);
            }
        }
        return (paths, false);
    }

    // Passing: every check run of the head is over and none failed; Pending: one is not over; Failing: one failed; Unknown: none, or not all of them could be read.
    // The runs of the forge's own dependency service (GitHub runs Dependabot's updates and its dependency graph as workflows of its own, `dynamic/dependabot/...`, on the commits of the default branch) are not
    // the project's pipeline: their failure says nothing about the commit (an image of the service that could not be pulled), and they are left out of the verdict
    // The checks of the commit of a merge. A pipeline cancelled on it, when a newer push on its branch replaced the run (a concurrency group), was not red: the head of the branch carries the merge, as a developer reads the branch.
    // Only when every run of the merge that is not green was cancelled, the head comes after the merge, and the head ran again every check that was cancelled: then the head's green is the merge's, a run still going is waited
    // for, and anything else (a red head, a check that did not run again) is not known: a red that a later commit made is not blamed on the merge, and a green that skipped the cancelled checks is not taken for theirs
    private async Task<ChecksState> MergeChecksAsync(string repository, string mergeCommit, string? branch, CancellationToken cancellationToken)
    {
        var merge = await ReadChecksAsync(repository, mergeCommit, [], cancellationToken, ownWorkflowsOnly: true);
        // A merge commit is called red once its pipeline is over, as a developer reads it (ADR 0055): until then no run of the commit counts as failed, so its failed jobs are not run again, their log is not read, and whoever is sent to mend is told nothing
        if (merge.State == ChecksState.Failing && merge.Running)
        {
            return ChecksState.Pending;
        }
        if (merge.State != ChecksState.Failing || !merge.OnlyCancelled || branch is null || await BranchHeadAsync(repository, branch, cancellationToken) is not { } head || head == mergeCommit
            || !await ComesAfterAsync(repository, mergeCommit, head, cancellationToken))
        {
            return merge.State;
        }
        var later = await ReadChecksAsync(repository, head, [], cancellationToken, ownWorkflowsOnly: true);
        var ranAgain = merge.Runs.Where(run => run.IsCancelled).All(cancelled => cancelled.Name is { } name && later.Runs.Any(run => string.Equals(run.Name, name, StringComparison.OrdinalIgnoreCase)));
        return later.State switch
        {
            ChecksState.Passing when ranAgain => ChecksState.Passing,
            ChecksState.Pending => ChecksState.Pending,
            _ => ChecksState.Unknown,
        };
    }

    // The commit a branch of the repository points at, the branch named by the forge itself (the base of a merged pull request)
    private async Task<string?> BranchHeadAsync(string repository, string branch, CancellationToken cancellationToken)
    {
        if (!IsBranchName(branch))
        {
            return null;
        }
        using var reference = await GetAsync($"repos/{repository}/git/ref/heads/{branch}", cancellationToken);
        return reference is not null && reference.RootElement.TryGetProperty("object", out var target) && target.TryGetProperty("sha", out var sha) && sha.GetString() is { } commit && Sha().IsMatch(commit) ? commit : null;
    }

    // A plain branch name, as the forge gives the base of a pull request: letters, digits, '.', '_', '-' and '/' (its slashes are path segments of the reference), no segment that walks up
    private static bool IsBranchName(string branch) =>
        branch.Length is > 0 and <= 100 && !branch.Contains("..", StringComparison.Ordinal) && !branch.StartsWith('/') && branch.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or '/');

    // Whether a commit comes after another on its history: the forge's comparison says the later one is ahead of the earlier
    private async Task<bool> ComesAfterAsync(string repository, string earlier, string later, CancellationToken cancellationToken)
    {
        using var comparison = await GetAsync($"repos/{repository}/compare/{earlier}...{later}", cancellationToken);
        return comparison is not null && comparison.RootElement.TryGetProperty(StatusField, out var status) && status.GetString() == "ahead";
    }

    private async Task<ChecksState> ChecksOfAsync(string repository, string sha, IReadOnlyList<string> required, CancellationToken cancellationToken, bool ownWorkflowsOnly = false) =>
        (await ReadChecksAsync(repository, sha, required, cancellationToken, ownWorkflowsOnly)).State;

    // The state of the checks of a commit, whether every run that ended and is not green was cancelled, and the runs that were judged
    // None: the list was read whole, it is empty and no run of a workflow is unfinished on the commit (ADR 0123), which a list or runs that could not be read never say
    // Running: a run of a workflow or a judged check on the commit is not over
    private async Task<(ChecksState State, bool OnlyCancelled, IReadOnlyList<CheckRunRead> Runs, bool None, bool Running)> ReadChecksAsync(string repository, string sha, IReadOnlyList<string> required, CancellationToken cancellationToken, bool ownWorkflowsOnly)
    {
        // A green that was read only in part is not a green: unknown counts as failing for whoever asks
        if (await ReadAllCheckRunsAsync(repository, sha, cancellationToken) is not { } runs)
        {
            return (ChecksState.Unknown, false, [], false, false);
        }
        var (judged, unfinished) = await JudgedAsync(repository, sha, required, runs, ownWorkflowsOnly, cancellationToken);
        // A run of a workflow that waits (for a concurrency group, for its first job) has no check yet: it is read, only when the list is empty, before "none" is said
        var none = runs.Count == 0 && !unfinished && await NoWorkflowRunIsUnfinishedAsync(repository, sha, cancellationToken) == true;
        if (judged.Count == 0 && required.Count == 0)
        {
            return (unfinished ? ChecksState.Pending : ChecksState.Unknown, false, [], none, unfinished);
        }
        var running = unfinished || judged.Any(run => !run.IsCompleted);
        if (judged.Any(run => run.IsCompleted && !run.IsGreen))
        {
            return (ChecksState.Failing, judged.Where(run => run.IsCompleted && !run.IsGreen).All(run => run.IsCancelled), judged, false, running);
        }
        // A required check that has not appeared yet is a pipeline that is not over
        var present = judged.Select(run => run.Name).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A workflow of the repository that is not over is a pipeline that is not over: a run still in the queue has no job yet, and a job that waits for others (needs) does not exist yet, so the checks alone would call it green
        return (running || required.Any(context => !present.Contains(context)) ? ChecksState.Pending : ChecksState.Passing, false, judged, none, running);
    }

    // Whether every run of a workflow on the commit is over (there may be none), whatever started it; null when the runs cannot be read, which says nothing
    private async Task<bool?> NoWorkflowRunIsUnfinishedAsync(string repository, string sha, CancellationToken cancellationToken)
    {
        using var document = await GetAsync($"repos/{repository}/actions/runs?head_sha={sha}&per_page=100", cancellationToken);
        if (document is null || !document.RootElement.TryGetProperty(WorkflowRunsField, out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        return list.EnumerateArray().All(run => run.TryGetProperty(StatusField, out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "completed");
    }

    // Every check run of a commit, page by page; null when they could not be read whole
    private async Task<List<CheckRunRead>?> ReadAllCheckRunsAsync(string repository, string sha, CancellationToken cancellationToken)
    {
        var runs = new List<CheckRunRead>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var (document, refused) = await GetOrRefusedAsync($"repos/{repository}/commits/{sha}/check-runs?per_page=100&page={page}", cancellationToken);
            using var read = document;
            if (refused && page == 1)
            {
                // The forge refuses the check runs of a private repository to a personal token (it has no right to give for them): the jobs of the repository's own workflows are read instead (ADR 0114)
                return await JobsAsCheckRunsAsync(repository, sha, cancellationToken);
            }
            if (document is null || !document.RootElement.TryGetProperty("check_runs", out var list))
            {
                return null;
            }
            runs.AddRange(list.EnumerateArray().Select(CheckRunRead.Of));
            var total = document.RootElement.TryGetProperty("total_count", out var count) && count.TryGetInt32(out var number) ? number : runs.Count;
            if (runs.Count >= total)
            {
                return runs;
            }
            if (list.GetArrayLength() == 0)
            {
                return null;
            }
        }
        return null;
    }

    // The jobs of the workflow runs of a commit, read as its check runs are (a job of a workflow is a check run of the forge's own app, under the same name and number). A workflow run that is not over
    // counts as one more run that is not over: its jobs may not all exist yet, and the ones that do would read as green. What another app reports on the commit is not read this way; null when it could not be read whole
    private async Task<List<CheckRunRead>?> JobsAsCheckRunsAsync(string repository, string sha, CancellationToken cancellationToken)
    {
        using var document = await GetAsync($"repos/{repository}/actions/runs?head_sha={sha}&per_page=100", cancellationToken);
        if (document is null || !document.RootElement.TryGetProperty(WorkflowRunsField, out var workflows) || workflows.GetArrayLength() >= 100)
        {
            return null;
        }
        var runs = new List<CheckRunRead>();
        foreach (var workflow in workflows.EnumerateArray())
        {
            if (await JobsOfAsync(repository, workflow, cancellationToken) is not { } jobs)
            {
                return null;
            }
            runs.AddRange(jobs);
        }
        return runs;
    }

    // The jobs of one workflow run, as check runs of its suite; null when they cannot be read whole
    private async Task<List<CheckRunRead>?> JobsOfAsync(string repository, JsonElement workflow, CancellationToken cancellationToken)
    {
        if (!workflow.TryGetProperty("id", out var number) || !number.TryGetInt64(out var id))
        {
            return null;
        }
        using var jobs = await GetAsync($"repos/{repository}/actions/runs/{id}/jobs?per_page=100", cancellationToken);
        if (jobs is null || !jobs.RootElement.TryGetProperty("jobs", out var list) || list.GetArrayLength() >= 100)
        {
            return null;
        }
        long? suite = workflow.TryGetProperty(SuiteField, out var owner) && owner.TryGetInt64(out var suiteId) ? suiteId : null;
        var over = workflow.TryGetProperty(StatusField, out var status) && status.GetString() == CompletedStatus;
        var conclusion = over && workflow.TryGetProperty(ConclusionField, out var ended) ? ended.GetString() : null;
        List<CheckRunRead> runs = [.. list.EnumerateArray().Select(job => CheckRunRead.Of(job) with { Suite = suite })];
        // A run that is not over is one more run of its own (its jobs may not all exist yet), and so is a run that ended badly with no job to say so (a workflow that could not start).
        // A run that ended badly and has jobs is told by its jobs alone: a job the operator listed as ignored makes its run fail too. The stand-in has no name: no listed name takes it out
        if (!over || (runs.Count == 0 && !CheckRunRead.Green(conclusion) && conclusion != CancelledConclusion))
        {
            runs.Add(new CheckRunRead(null, over, false, suite));
        }
        return runs;
    }

    // What is judged of the check runs of a commit, and whether a workflow of the repository itself is not over
    private async Task<(List<CheckRunRead> Judged, bool Unfinished)> JudgedAsync(string repository, string sha, IReadOnlyList<string> required, List<CheckRunRead> runs, bool ownWorkflowsOnly, CancellationToken cancellationToken)
    {
        // What is judged: the checks that the rules of the branch require, when they name some; else every check but the ones that the operator listed
        var judged = runs.Where(run => required.Count > 0 ? run.Name is not null && required.Contains(run.Name, StringComparer.OrdinalIgnoreCase) : run.Name is null || !_ignored.Contains(run.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        // The forge's own service is read only when it could change the verdict: a run that is not green
        if (judged.Any(run => !run.IsGreen) && await ServiceSuitesAsync(repository, sha, cancellationToken) is { Count: > 0 } service)
        {
            judged = [.. judged.Where(run => run.Suite is not { } suite || !service.Contains(suite))];
        }
        // The commit of a merge is judged on the pipelines of the repository itself (its workflows), not on what another app reports on it: a red integration branch is what sends the problem back to fix it forward (ADR 0055)
        IReadOnlySet<long> unfinishedSuites = new HashSet<long>();
        if (ownWorkflowsOnly && await OwnSuitesAsync(repository, sha, cancellationToken) is { } own)
        {
            judged = [.. judged.Where(run => run.Suite is { } suite && own.Suites.Contains(suite))];
            unfinishedSuites = own.Unfinished;
        }
        var unfinished = unfinishedSuites.Any(suite => !WaitsOnlyForIgnored(runs, suite));
        // A run that did not end green and has a later run of the same check (a newer run of its workflow on the same commit) was replaced, as the forge shows it on the pull request: only among what is judged, so that a run left out never hides one
        if (judged.Any(run => run is { IsCompleted: true, IsGreen: false }) && await WorkflowsBySuiteAsync(repository, sha, cancellationToken) is { Count: > 0 } workflows)
        {
            (judged, var again) = Replaced(judged, workflows, repository);
            // The pipeline that replaced a failure is waited for whole: its jobs may not all exist yet, and the ones of the first run that were skipped behind the failure would read as green
            unfinished = unfinished || again.Any(suite => !workflows[suite].Over);
        }
        return (judged, unfinished);
    }

    // A run that ended and is not green is dropped only when a later run (the forge numbers them in order) is the same check: the same name, the same app and the same workflow (read from the suites of both runs).
    // A cancelled run is replaced by any such run. A run that failed is replaced only by the same pipeline run again on the same commit (a second pull request on that commit, a pipeline whose runner was lost):
    // another run of the workflow (never a job of the same name in the same run), started by the same event (never by hand) from the repository itself, whose job ran or is running (a skipped or cancelled job says
    // nothing about the failure), and once only: a check that failed twice on the commit stays red. The later run is judged in its place, green, red or not over; its suite is given back, so that its whole pipeline is waited for.
    // A run whose workflow is not known is never dropped: a failure is never hidden by a job of the same name in another workflow
    private static (List<CheckRunRead> Judged, HashSet<long> Again) Replaced(List<CheckRunRead> runs, Dictionary<long, WorkflowOfSuite> workflows, string repository)
    {
        var again = new HashSet<long>();
        WorkflowOfSuite? WorkflowOf(CheckRunRead run) => run.Suite is { } suite && workflows.TryGetValue(suite, out var workflow) ? workflow : null;
        bool SameCheck(CheckRunRead later, CheckRunRead run, WorkflowOfSuite workflow, out WorkflowOfSuite? other)
        {
            other = WorkflowOf(later);
            return later.Id > run.Id && string.Equals(later.Name, run.Name, StringComparison.Ordinal) && string.Equals(later.App, run.App, StringComparison.Ordinal)
                && other is not null && string.Equals(other.Path, workflow.Path, StringComparison.Ordinal);
        }
        bool RunAgain(CheckRunRead later, CheckRunRead run, WorkflowOfSuite workflow) =>
            SameCheck(later, run, workflow, out var other) && later.Suite != run.Suite && later is { IsCancelled: false, IsSkipped: false }
            && workflow.Event is { } started && started != "workflow_dispatch" && string.Equals(other!.Event, started, StringComparison.Ordinal)
            && string.Equals(workflow.Repository, repository, StringComparison.OrdinalIgnoreCase) && string.Equals(other.Repository, repository, StringComparison.OrdinalIgnoreCase) && SameTarget(workflow, other);
        bool IsReplaced(CheckRunRead run)
        {
            if (run is not { IsCompleted: true, IsGreen: false, Name: not null, Id: not null } || WorkflowOf(run) is not { } workflow)
            {
                return false;
            }
            if (run.IsCancelled)
            {
                return runs.Any(later => SameCheck(later, run, workflow, out _));
            }
            // Once: a check that failed twice on the commit stays red, whatever a third run says (a pipeline is not run again until it passes)
            if (runs.Any(other => !ReferenceEquals(other, run) && other is { IsCompleted: true, IsGreen: false, IsCancelled: false } && string.Equals(other.Name, run.Name, StringComparison.Ordinal)
                && string.Equals(other.App, run.App, StringComparison.Ordinal) && WorkflowOf(other) is { } same && string.Equals(same.Path, workflow.Path, StringComparison.Ordinal)))
            {
                return false;
            }
            var replacing = runs.Where(later => RunAgain(later, run, workflow)).ToList();
            again.UnionWith(replacing.Select(later => later.Suite!.Value));
            return replacing.Count > 0;
        }
        List<CheckRunRead> judged = [.. runs.Where(run => !IsReplaced(run))];
        return (judged, again);
    }

    // The same pipeline is the pipeline of the same branch: two pushes of one commit to two branches are two pipelines (a step that only the release branch runs). The runs of a pull request are told by
    // their base instead (their branch is the one the change comes from, and a second pull request on the commit has another): a run whose pull requests go towards two bases, or two runs whose bases
    // are known and differ, are not one pipeline
    private static bool SameTarget(WorkflowOfSuite run, WorkflowOfSuite later) =>
        run.Event is "pull_request" or "pull_request_target"
            ? run.Bases.Count <= 1 && later.Bases.Count <= 1 && (run.Bases.Count == 0 || later.Bases.Count == 0 || string.Equals(run.Bases[0], later.Bases[0], StringComparison.Ordinal))
            : run.Branch is { } branch && string.Equals(later.Branch, branch, StringComparison.Ordinal);

    // The workflow file of a check suite, the event that started its run, the repository and the branch it ran from, the bases of its pull requests when the forge says them, and whether the run is over
    private sealed record WorkflowOfSuite(string Path, string? Event, string? Repository, bool Over, string? Branch, IReadOnlyList<string> Bases);

    // The workflow of each check suite of a commit (its workflow runs); empty when they cannot be read, and then nothing is replaced
    private async Task<Dictionary<long, WorkflowOfSuite>> WorkflowsBySuiteAsync(string repository, string sha, CancellationToken cancellationToken)
    {
        var workflows = new Dictionary<long, WorkflowOfSuite>();
        using var document = await GetAsync($"repos/{repository}/actions/runs?head_sha={sha}&per_page=100", cancellationToken);
        if (document is null || !document.RootElement.TryGetProperty(WorkflowRunsField, out var list))
        {
            return workflows;
        }
        foreach (var run in list.EnumerateArray())
        {
            if (run.TryGetProperty("path", out var path) && path.GetString() is { Length: > 0 } file && run.TryGetProperty(SuiteField, out var suite) && suite.TryGetInt64(out var id))
            {
                workflows[id] = new WorkflowOfSuite(file, Text(run, "event"), run.TryGetProperty("head_repository", out var head) && head.ValueKind == JsonValueKind.Object ? Text(head, FullNameField) : null,
                    Text(run, StatusField) == CompletedStatus, Text(run, "head_branch"), BasesOf(run));
            }
        }
        return workflows;
    }

    // A field of text of what the forge answered, or nothing
    private static string? Text(JsonElement element, string field) =>
        element.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // The base branches of the pull requests of a workflow run, each once, as the forge lists them (it may list none)
    private static List<string> BasesOf(JsonElement run) =>
        run.TryGetProperty("pull_requests", out var pulls) && pulls.ValueKind == JsonValueKind.Array
            ? [.. pulls.EnumerateArray().Select(pull => pull.TryGetProperty("base", out var target) && target.ValueKind == JsonValueKind.Object && target.TryGetProperty("ref", out var name) ? name.GetString() : null)
                .OfType<string>().Distinct(StringComparer.Ordinal)]
            : [];

    // The check suites of a commit that the repository's own workflows made for the branch itself (`.github/workflows/`, on the repository itself); null when they cannot be read (then nothing is left out).
    // A run of another pull request whose head is that commit (the release pull request opened from the integration branch) is that pull request's pipeline, not the branch's: a slow job of it (a mutation test of an
    // hour) would keep the merge waiting for a pipeline that says nothing about it
    private async Task<(HashSet<long> Suites, HashSet<long> Unfinished)?> OwnSuitesAsync(string repository, string sha, CancellationToken cancellationToken)
    {
        using var document = await GetAsync($"repos/{repository}/actions/runs?head_sha={sha}&per_page=100", cancellationToken);
        if (document is null || !document.RootElement.TryGetProperty(WorkflowRunsField, out var list))
        {
            return null;
        }
        var suites = new HashSet<long>();
        var unfinished = new HashSet<long>();
        foreach (var run in list.EnumerateArray())
        {
            if (run.TryGetProperty("path", out var path) && path.GetString() is { } file && file.StartsWith(".github/workflows/", StringComparison.Ordinal)
                && !(run.TryGetProperty("event", out var trigger) && trigger.GetString() is "pull_request" or "pull_request_target")
                && run.TryGetProperty("head_repository", out var head) && head.ValueKind == JsonValueKind.Object && head.TryGetProperty(FullNameField, out var name) && string.Equals(name.GetString(), repository, StringComparison.OrdinalIgnoreCase)
                && run.TryGetProperty(SuiteField, out var suite) && suite.TryGetInt64(out var id))
            {
                _ = suites.Add(id);
                if (run.TryGetProperty(StatusField, out var status) && status.GetString() != CompletedStatus)
                {
                    _ = unfinished.Add(id);
                }
            }
        }
        return (suites, unfinished);
    }

    // A run whose only jobs still going are ones the operator listed to ignore is not waited for. A run with no job going (none yet, or the next one not made yet) is
    private bool WaitsOnlyForIgnored(List<CheckRunRead> runs, long suite)
    {
        var going = runs.Where(run => run.Suite == suite && !run.IsCompleted).ToList();
        return going.Count > 0 && going.All(run => run.Name is not null && _ignored.Contains(run.Name, StringComparer.OrdinalIgnoreCase));
    }

    private static bool IsForgeServiceRun(string path) => path.StartsWith("dynamic/dependabot/", StringComparison.Ordinal);

    // The check suites of a commit that the forge's dependency service made (its workflow runs under `dynamic/dependabot/`): read once, and an answer that cannot be read leaves nothing out
    private async Task<HashSet<long>> ServiceSuitesAsync(string repository, string sha, CancellationToken cancellationToken)
    {
        var suites = new HashSet<long>();
        using var document = await GetAsync($"repos/{repository}/actions/runs?head_sha={sha}&event=dynamic&per_page=100", cancellationToken);
        if (document is null || !document.RootElement.TryGetProperty(WorkflowRunsField, out var list))
        {
            return suites;
        }
        foreach (var run in list.EnumerateArray())
        {
            if (run.TryGetProperty("path", out var path) && path.GetString() is { } file && IsForgeServiceRun(file)
                && run.TryGetProperty(SuiteField, out var suite) && suite.TryGetInt64(out var id))
            {
                _ = suites.Add(id);
            }
        }
        return suites;
    }

    // One check run as it was read: its name, whether it is over and green, and the suite it belongs to
    private sealed record CheckRunRead(string? Name, bool IsCompleted, bool IsGreen, long? Suite, bool IsCancelled = false, long? Id = null, string? App = null, bool IsSkipped = false)
    {
        public static bool Green(string? conclusion) => conclusion is "success" or "neutral" or "skipped";

        public static CheckRunRead Of(JsonElement run)
        {
            var completed = run.GetProperty(StatusField).GetString() == CompletedStatus;
            var conclusion = completed ? run.GetProperty(ConclusionField).GetString() : null;
            var green = Green(conclusion);
            long? suite = run.TryGetProperty("check_suite", out var owner) && owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty("id", out var id) && id.TryGetInt64(out var number) ? number : null;
            long? runId = run.TryGetProperty("id", out var runNumber) && runNumber.TryGetInt64(out var numbered) ? numbered : null;
            string? app = run.TryGetProperty("app", out var by) && by.ValueKind == JsonValueKind.Object && by.TryGetProperty("slug", out var slug) ? slug.GetString() : null;
            return new CheckRunRead(run.TryGetProperty("name", out var name) ? name.GetString() : null, completed, green, suite, conclusion == CancelledConclusion, runId, app, conclusion is "skipped" or "neutral");
        }
    }

    // The account each commit is linked to, as the forge links it (from the e-mail that whoever wrote the commit chose: it says who claims to have written it, not who pushed it)
    private async Task<IReadOnlyList<string>?> CommitAuthorsAsync(string repository, int number, CancellationToken cancellationToken)
    {
        using var commits = await GetAsync($"repos/{repository}/pulls/{number}/commits?per_page=100", cancellationToken);
        return commits is null || commits.RootElement.ValueKind != JsonValueKind.Array || commits.RootElement.GetArrayLength() >= 100
            ? null
            : [.. commits.RootElement.EnumerateArray().Select(commit => LoginOf(commit, "author"))];
    }

    // Who pushed the head to its branch, as the forge recorded the push with the account that was signed in (its activity log): no one can write that in a commit. A branch of another repository (a fork), a head that no
    // push of the log produced, or a log that cannot be read, is no one's
    private async Task<string?> HeadPushedByAsync(string repository, JsonElement headOfPull, string head, CancellationToken cancellationToken)
    {
        if (!headOfPull.TryGetProperty("ref", out var refName) || refName.GetString() is not { Length: > 0 and <= 200 } branch
            || !headOfPull.TryGetProperty("repo", out var headRepository) || headRepository.ValueKind != JsonValueKind.Object
            || !headRepository.TryGetProperty(FullNameField, out var fullName) || !string.Equals(fullName.GetString(), repository, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var fullRef = $"refs/heads/{branch}";
        using var activity = await GetAsync($"repos/{repository}/activity?ref={Uri.EscapeDataString(fullRef)}&per_page=100", cancellationToken);
        if (activity is null || activity.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        // Newest first: the push that made the head is the newest one on this branch whose result is the head
        var push = activity.RootElement.EnumerateArray().FirstOrDefault(item =>
            item.TryGetProperty("ref", out var itemRef) && string.Equals(itemRef.GetString(), fullRef, StringComparison.Ordinal)
            && item.TryGetProperty("after", out var after) && string.Equals(after.GetString(), head, StringComparison.Ordinal));
        return push.ValueKind == JsonValueKind.Object && LoginOf(push, "actor") is { Length: > 0 } actor ? actor : null;
    }

    private static string LoginOf(JsonElement commit, string role) =>
        commit.TryGetProperty(role, out var account) && account.ValueKind == JsonValueKind.Object && account.TryGetProperty("login", out var login) ? login.GetString() ?? string.Empty : string.Empty;

    private async Task<int?> BehindByAsync(string repositoryFullName, string baseRef, string head, CancellationToken cancellationToken)
    {
        if (!Sha().IsMatch(head) || !IsBranchName(baseRef))
        {
            return null;
        }
        using var compared = await GetAsync($"repos/{repositoryFullName}/compare/{Uri.EscapeDataString(baseRef)}...{head}?per_page=1", cancellationToken);
        return compared is not null && compared.RootElement.TryGetProperty("behind_by", out var behind) && behind.TryGetInt32(out var count) ? count : null;
    }

    // A reading, which also says when the forge refused it to this key for want of a right (a 403 that says the resource is not accessible): that is not what is missing, what failed, or a limit of rate, which is a 403 too
    private async Task<(JsonDocument? Document, bool Refused)> GetOrRefusedAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(new Uri(path, UriKind.Relative), cancellationToken);
        ThrowIfNoAnswer(response);
        if (response.IsSuccessStatusCode)
        {
            return (await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken), false);
        }
        return (null, response.StatusCode == System.Net.HttpStatusCode.Forbidden
            && (await response.Content.ReadAsStringAsync(cancellationToken)).Contains("Resource not accessible", StringComparison.OrdinalIgnoreCase));
    }

    // No answer (the quota, a failure on the forge's side) is not "not found" nor "refused": thrown like a read held back before it is sent, so that what waits can read again
    private static void ThrowIfNoAnswer(HttpResponseMessage response)
    {
        if (GitHubPullRequestSource.IsRateLimited(response))
        {
            throw new ForgeRateLimitedException(response.StatusCode, null);
        }
        if ((int)response.StatusCode >= 500)
        {
            throw new HttpRequestException("The forge failed to answer.", null, response.StatusCode);
        }
    }

    private async Task<JsonDocument?> GetAsync(string path, CancellationToken cancellationToken) => (await GetOrRefusedAsync(path, cancellationToken)).Document;
}
