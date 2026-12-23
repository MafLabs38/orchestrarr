namespace Orchestrarr.Providers.GitHub;

/// <summary>Settings of the GitHub provider (<c>GitHub</c> section). Without a <see cref="Token"/>, the forge is not connected.</summary>
public sealed class GitHubOptions
{
    public const string SectionName = "GitHub";

    /// <summary>
    /// The check runs that are not judged when the checks of a commit are, **when the repository's rules name no required check** (when they do, only the required checks are judged): the update jobs of Dependabot, for example, appear
    /// as check runs of the commit they ran on and fail for reasons of their own. Whole names, case-insensitive. None by default: what is ignored is the operator's decision.
    /// </summary>
    public string[] IgnoredChecks { get; set; } = [];

    /// <summary>
    /// The runners that are not the forge's (self-hosted) are machines the operator accepts to run what an agent changed (ADR 0112): a pipeline that runs on one after a merge is noted and refuses nothing. False by default:
    /// such a runner has the powers of its host, and a repository whose pipeline runs on one is not admitted. Set it only when those machines are isolated from what matters.
    /// </summary>
    public bool OwnRunnersAccepted { get; set; }

    public static readonly string[] DefaultBotLogins = ["dependabot[bot]", "renovate[bot]"];

    /// <summary>Address of the REST API. It must be https (http only to the local machine): the token is sent in a header. Redirects are not followed.</summary>
    public Uri ApiUrl { get; set; } = new("https://api.github.com/");

    /// <summary>Address of the web site, used to build the links to pull requests (never taken from the API's answer). Must be https.</summary>
    public Uri WebUrl { get; set; } = new("https://github.com/");

    /// <summary>
    /// A token that can only read: <c>Pull requests: read</c>, <c>Checks: read</c> and <c>Commit statuses: read</c> on the repositories.
    /// Never put it in a file that is committed: use <c>GitHub__Token</c> or <c>dotnet user-secrets</c>.
    /// </summary>
    public string? Token { get; set; }

    /// <summary>
    /// A token for reading the code of the repositories named in the description (<c>Contents: read</c>), on those repositories only. Unset: <see cref="Token"/> is used,
    /// and then it must carry <c>Contents: read</c> on them as well, which a fine-grained token grants on every repository it selects.
    /// </summary>
    public string? ContentsToken { get; set; }

    /// <summary>The secret shared with the forge that signs its events (webhooks, ADR 0060). Without one, the events are not received and the forge is polled as before. At least 32 characters.</summary>
    public string? WebhookSecret { get; set; }

    /// <summary>The share of each rate limit that what only shows things (the table, the code) leaves untouched (ADR 0060): lower it when the token is not shared with other tools.</summary>
    public double DisplayReserve { get; set; } = 0.2;

    /// <summary>The share of each rate limit that the facts of a mission leave to the acts (ADR 0060).</summary>
    public double MissionReserve { get; set; } = 0.05;

    /// <summary>The same address and limits with another token: the one of an act, which is never the one that reads.</summary>
    public GitHubOptions WithToken(string? token) => new()
    {
        IgnoredChecks = IgnoredChecks,
        OwnRunnersAccepted = OwnRunnersAccepted,
        ApiUrl = ApiUrl,
        WebUrl = WebUrl,
        Token = token,
        TimeoutSeconds = TimeoutSeconds,
        MaxResponseBytes = MaxResponseBytes,
    };

    /// <summary>The options of the reader of the code: the same address and limits, and the token that carries <c>Contents: read</c> (<see cref="ContentsToken"/>, else <see cref="Token"/>).</summary>
    public GitHubOptions ForContents() => new()
    {
        ApiUrl = ApiUrl,
        WebUrl = WebUrl,
        Token = string.IsNullOrWhiteSpace(ContentsToken) ? Token : ContentsToken,
        TimeoutSeconds = TimeoutSeconds,
        MaxResponseBytes = MaxResponseBytes,
    };

    /// <summary>
    /// The logins whose pull requests are dependency updates. Null: Dependabot and Renovate. A list given in the configuration replaces
    /// this default (a configuration array would otherwise be added to a default one).
    /// </summary>
    public string[]? BotLogins { get; set; }

    /// <summary>At most this many pull requests are read per repository: each costs requests, and the rate limit is shared.</summary>
    public int MaxPullRequests { get; set; } = 30;

    /// <summary>At most this many pages of 100 pull requests are read per repository.</summary>
    public int MaxPages { get; set; } = 5;

    /// <summary>How long what was read for a repository is kept, to spare the rate limit, unless a refresh is asked.</summary>
    public int CacheSeconds { get; set; } = 300;

    public int TimeoutSeconds { get; set; } = 20;

    public long MaxResponseBytes { get; set; } = 5 * 1024 * 1024;

    internal static readonly IReadOnlyList<string> DefaultChecksThatNeedSecrets = ["sonarqube", "ai-review*"];

    /// <summary>
    /// The names of the checks (a <c>*</c> at the end matches any ending) that cannot run for a bot's pull request, because the forge does not give secrets to a bot:
    /// a pull request whose only failing checks are these is "not run", not "failing". Null: SonarQube and the review agents. A list replaces the default.
    /// </summary>
    public string[]? ChecksThatNeedSecrets { get; set; }

    internal IReadOnlyList<string> NeedSecrets => ChecksThatNeedSecrets ?? DefaultChecksThatNeedSecrets;

    internal IReadOnlyList<string> Bots => BotLogins is { Length: > 0 } ? BotLogins : DefaultBotLogins;
}
