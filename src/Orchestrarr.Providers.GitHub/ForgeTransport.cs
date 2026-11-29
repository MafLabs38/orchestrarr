using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Orchestrarr.Core.Forge;

namespace Orchestrarr.Providers.GitHub;

/// <summary>How much a reader of the forge may spend of the rate limit: the acts are never held back, the facts of a mission keep a small reserve for the acts, and what only shows things keeps a larger one (ADR 0060).</summary>
public enum ForgeCallPriority
{
    /// <summary>The table and the code reader: what a person looks at; it stops first when the rate limit runs low.</summary>
    Display,

    /// <summary>The facts that a mission and the controller read before a decision.</summary>
    Mission,

    /// <summary>A merge, a branch, a pull request, a credential: never held back by the budget.</summary>
    Act,
}

/// <summary>What the forge was asked since the start, by family of address, and what it says is left of its rate limits (ADR 0060). Read by the status of the forge; nothing here is a secret.</summary>
public sealed record ForgeUsage(IReadOnlyList<ForgeCallCount> Calls, IReadOnlyList<ForgeLimit> Limits, long Merged, long HeldBack);

/// <summary>One family of address (<c>pulls</c>, <c>commits/check-runs</c>, <c>graphql</c>...) and how its calls ended: <c>Full</c> cost the rate limit, <c>NotModified</c> did not (304).</summary>
public sealed record ForgeCallCount(string Family, ForgeCallPriority Priority, long Full, long NotModified, long Failed);

/// <summary>A rate limit as the forge last said it (<c>X-RateLimit-Resource</c>: core, graphql, search...).</summary>
public sealed record ForgeLimit(string Resource, int Remaining, int Limit, DateTimeOffset? ResetsAt);

/// <summary>
/// The one way to the forge for every reader and writer of the product (ADR 0060). It sits under the HTTP clients of the GitHub providers and makes the calls cheap without their knowing:
/// <list type="bullet">
/// <item>every read is a conditional request: the last answer of an address is kept with its ETag, and a 304 Not Modified, which the forge does not count against the rate limit, is answered with it;</item>
/// <item>the same read asked twice at once is sent once, and both callers get the answer;</item>
/// <item>the rate limit that the forge reports is kept, and a read is held back before it is sent when what is left is below the reserve of its priority (the acts are never held back);</item>
/// <item>every call is counted by family of address and by how it ended.</item>
/// </list>
/// What is kept is in memory only, keyed by the address and a digest of the credential that asked (two credentials may see different things), and bounded.
/// </summary>
public sealed partial class ForgeTransport
{
    /// <summary>How many answers are kept for conditional requests; past it the oldest half is let go.</summary>
    public const int MaxKeptAnswers = 5000;

    private readonly ConcurrentDictionary<string, KeptAnswer> _answers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<Answer>>> _inFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Family, ForgeCallPriority Priority), Counter> _counts = new();
    private readonly ConcurrentDictionary<string, ForgeLimit> _limits = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _time;
    private long _merged;
    private long _heldBack;
    private long _sequence;

    public ForgeTransport(TimeProvider? time = null, double displayReserve = 0.2, double missionReserve = 0.05)
    {
        _time = time ?? TimeProvider.System;
        DisplayReserve = displayReserve;
        MissionReserve = missionReserve;
    }

    /// <summary>The share of a rate limit that what only shows things leaves untouched.</summary>
    public double DisplayReserve { get; }

    /// <summary>The share of a rate limit that the facts of a mission leave to the acts.</summary>
    public double MissionReserve { get; }

    /// <summary>A handler for one client: the transport, then the network (or <paramref name="inner"/> in tests). Redirects are never followed: a credential goes to the configured address only.</summary>
    public HttpMessageHandler Handler(ForgeCallPriority priority, HttpMessageHandler? inner = null) =>
        new ForgeHandler(this, priority) { InnerHandler = inner ?? new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2) } };

    /// <summary>What was asked and what is left, now.</summary>
    public ForgeUsage Usage() => new(
        [.. _counts.OrderBy(entry => entry.Key.Family, StringComparer.Ordinal).ThenBy(entry => entry.Key.Priority).Select(entry => new ForgeCallCount(entry.Key.Family, entry.Key.Priority, entry.Value.Full, entry.Value.NotModified, entry.Value.Failed))],
        [.. _limits.Values.OrderBy(limit => limit.Resource, StringComparer.Ordinal)],
        Interlocked.Read(ref _merged),
        Interlocked.Read(ref _heldBack));

    /// <summary>Lets go of what is kept for a repository: an event of the forge said it changed (ADR 0060), so the next read of its addresses is a full one, not a conditional one that could be answered from an older ETag.</summary>
    public void Forget(string repository)
    {
        var prefix = $"/repos/{repository}/";
        foreach (var key in _answers.Keys.Where(key => key.Contains(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            _answers.TryRemove(key, out _);
        }
    }

    // The family of an address: what follows the repository, without numbers, identifiers or the query ("pulls/{n}/files" is "pulls/files"); "graphql" for the GraphQL endpoint
    internal static string FamilyOf(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (path.EndsWith("/graphql", StringComparison.Ordinal))
        {
            return "graphql";
        }
        var match = RepositoryPath().Match(path);
        var rest = match.Success ? match.Groups[1].Value : path.Trim('/');
        var words = rest.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(word => !Identifier().IsMatch(word));
        return string.Join('/', words) is { Length: > 0 } family ? family : "repository";
    }

    private static string ResourceOf(Uri uri) => FamilyOf(uri) == "graphql" ? "graphql" : "core";

    private Counter CountOf(Uri uri, ForgeCallPriority priority) => _counts.GetOrAdd((FamilyOf(uri), priority), _ => new Counter());

    // Held back before it is sent: a read whose priority keeps a reserve, of a rate limit known to be below it
    private bool HoldsBack(Uri uri, ForgeCallPriority priority)
    {
        if (priority == ForgeCallPriority.Act)
        {
            return false;
        }
        if (!_limits.TryGetValue(ResourceOf(uri), out var limit) || limit.Limit <= 0)
        {
            return false;
        }
        if (limit.ResetsAt is { } resets && resets <= _time.GetUtcNow())
        {
            return false;
        }
        var reserve = priority == ForgeCallPriority.Display ? DisplayReserve : MissionReserve;
        return limit.Remaining < limit.Limit * reserve;
    }

    private void Note(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("X-RateLimit-Remaining", out var remainingValues) || !int.TryParse(remainingValues.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var remaining))
        {
            return;
        }
        var limit = response.Headers.TryGetValues("X-RateLimit-Limit", out var limitValues) && int.TryParse(limitValues.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        DateTimeOffset? resets = response.Headers.TryGetValues("X-RateLimit-Reset", out var resetValues) && long.TryParse(resetValues.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch)
            ? DateTimeOffset.FromUnixTimeSeconds(epoch)
            : null;
        var resource = response.Headers.TryGetValues("X-RateLimit-Resource", out var resourceValues) ? resourceValues.FirstOrDefault() ?? "core" : "core";
        _limits[resource] = new ForgeLimit(resource, remaining, limit, resets);
    }

    private void Keep(string key, KeptAnswer answer)
    {
        if (_answers.Count >= MaxKeptAnswers)
        {
            foreach (var old in _answers.OrderBy(entry => entry.Value.Sequence).Take(MaxKeptAnswers / 2).Select(entry => entry.Key).ToList())
            {
                _answers.TryRemove(old, out _);
            }
        }
        _answers[key] = answer;
    }

    // The key of a read: the address and a digest of the credential that asked
    private static string KeyOf(HttpRequestMessage request)
    {
        var credential = request.Headers.Authorization?.ToString() ?? string.Empty;
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credential)))[..16];
        return $"{digest} {request.RequestUri}";
    }

    private async Task<Answer> SendOnceAsync(HttpRequestMessage request, ForgeCallPriority priority, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var counter = CountOf(uri, priority);
        var key = KeyOf(request);
        if (_answers.TryGetValue(key, out var kept))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", kept.ETag);
        }
        using var response = await send(request, cancellationToken);
        Note(response);
        if (response.StatusCode == HttpStatusCode.NotModified && kept is not null)
        {
            Interlocked.Increment(ref counter.NotModified);
            return kept.Answer with { Status = HttpStatusCode.OK };
        }
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        var answer = Answer.Of(response, body);
        if (response.IsSuccessStatusCode)
        {
            Interlocked.Increment(ref counter.Full);
            if (response.Headers.ETag?.ToString() is { Length: > 0 } etag)
            {
                Keep(key, new KeptAnswer(etag, answer, Interlocked.Increment(ref _sequence)));
            }
        }
        else
        {
            Interlocked.Increment(ref counter.Failed);
        }
        return answer;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, ForgeCallPriority priority, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        if (HoldsBack(uri, priority))
        {
            Interlocked.Increment(ref _heldBack);
            var resource = ResourceOf(uri);
            TimeSpan? wait = _limits.TryGetValue(resource, out var limit) && limit.ResetsAt is { } resets ? resets - _time.GetUtcNow() : null;
            throw new ForgeRateLimitedException(HttpStatusCode.TooManyRequests, wait);
        }
        // A write is sent as it is, counted, never kept nor merged
        if (request.Method != HttpMethod.Get)
        {
            var counter = CountOf(uri, priority);
            var response = await send(request, cancellationToken);
            Note(response);
            Interlocked.Increment(ref response.IsSuccessStatusCode ? ref counter.Full : ref counter.Failed);
            return response;
        }
        // The same read asked while it is going on is not sent again: the first caller sends it (whatever happens to its own wait), the others share its answer
        var key = KeyOf(request);
        var mine = new Lazy<Task<Answer>>(() => SendOnceAsync(request, priority, send, CancellationToken.None));
        var flight = _inFlight.GetOrAdd(key, mine);
        var owner = ReferenceEquals(flight, mine);
        try
        {
            var answer = await flight.Value.WaitAsync(cancellationToken);
            if (!owner)
            {
                Interlocked.Increment(ref _merged);
            }
            return answer.ToResponse(request);
        }
        finally
        {
            if (owner)
            {
                _ = flight.Value.ContinueWith(_ => _inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<Answer>>>(key, flight)), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    [GeneratedRegex(@"^/(?:api/v3/)?repos/[^/]+/[^/]+/?(.*)$")]
    private static partial Regex RepositoryPath();

    // A number, a commit identifier, or a word with a digit in it (a branch, a tag): not part of the family
    [GeneratedRegex(@"^(\d+|[0-9a-f]{7,64}|.*\d.*|.*\.\.\..*)$")]
    private static partial Regex Identifier();

    private sealed class Counter
    {
        public long Full;
        public long NotModified;
        public long Failed;
    }

    private sealed record KeptAnswer(string ETag, Answer Answer, long Sequence);

    // An answer as bytes and the headers the readers use, so that it can be given to several callers and kept
    private sealed record Answer(HttpStatusCode Status, byte[] Body, string? MediaType, IReadOnlyList<KeyValuePair<string, string[]>> Headers)
    {
        private static readonly string[] Kept = ["Link", "ETag", "Retry-After", "X-RateLimit-Remaining", "X-RateLimit-Limit", "X-RateLimit-Reset", "X-RateLimit-Resource", "Location"];

        public static Answer Of(HttpResponseMessage response, byte[] body) => new(
            response.StatusCode,
            body,
            response.Content.Headers.ContentType?.MediaType,
            [.. response.Headers.Where(header => Kept.Contains(header.Key, StringComparer.OrdinalIgnoreCase)).Select(header => new KeyValuePair<string, string[]>(header.Key, [.. header.Value]))]);

        public HttpResponseMessage ToResponse(HttpRequestMessage request)
        {
            var response = new HttpResponseMessage(Status) { RequestMessage = request, Content = new ByteArrayContent(Body) };
            if (MediaType is not null)
            {
                response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(MediaType);
            }
            foreach (var header in Headers)
            {
                response.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            return response;
        }
    }

    private sealed class ForgeHandler(ForgeTransport transport, ForgeCallPriority priority) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            transport.SendAsync(request, priority, base.SendAsync, cancellationToken);
    }
}
