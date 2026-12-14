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

/// <summary>A rate limit as the forge last said it (<c>X-RateLimit-Resource</c>: core, graphql, search...), for the credential of one kind of reader (each token has its own).</summary>
public sealed record ForgeLimit(string Resource, int Remaining, int Limit, DateTimeOffset? ResetsAt, ForgeCallPriority Reader);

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
    // The rate limits as the forge last said them, for each credential (each has its own) and resource
    private readonly ConcurrentDictionary<(string Credential, string Resource), ForgeLimit> _limits = new();
    private readonly TimeProvider _time;
    private readonly TimeSpan _flightTimeout;
    private readonly long _maxBodyBytes;
    private long _merged;
    private long _heldBack;
    private long _sequence;
    private long _keptBytes;
    private readonly Lock _keeping = new();

    /// <summary>One transport for the calls to the forge: it counts them, keeps the answers that may be asked again for free and holds each kind back before a rate limit.</summary>
    /// <param name="time">The clock of the deadlines and of the resets of the rate limits.</param>
    /// <param name="displayReserve">The share of a rate limit that what only shows things leaves untouched (<c>GitHub:DisplayReserve</c>).</param>
    /// <param name="missionReserve">The share of a rate limit that the facts of a mission leave to the acts (<c>GitHub:MissionReserve</c>).</param>
    /// <param name="flightTimeout">How long one read may take, whoever waits for it: a read that hangs never keeps its place.</param>
    /// <param name="maxBodyBytes">The biggest answer that is read; a bigger one is refused before it is kept.</param>
    public ForgeTransport(TimeProvider? time = null, double displayReserve = 0.2, double missionReserve = 0.05, TimeSpan? flightTimeout = null, long maxBodyBytes = 16 * 1024 * 1024)
    {
        _time = time ?? TimeProvider.System;
        DisplayReserve = displayReserve;
        MissionReserve = missionReserve;
        _flightTimeout = flightTimeout ?? TimeSpan.FromSeconds(60);
        _maxBodyBytes = maxBodyBytes;
    }

    /// <summary>How many bytes of answers are kept at most; past it the oldest half is let go. An answer bigger than <see cref="MaxKeptAnswerBytes"/> is never kept.</summary>
    public const long MaxKeptBytes = 64L * 1024 * 1024;

    public const long MaxKeptAnswerBytes = 1024 * 1024;

    /// <summary>The share of a rate limit that what only shows things leaves untouched.</summary>
    public double DisplayReserve { get; }

    /// <summary>The share of a rate limit that the facts of a mission leave to the acts.</summary>
    public double MissionReserve { get; }

    /// <summary>A handler for one client: the transport, then the network (or <paramref name="inner"/> in tests). Redirects are never followed: a credential goes to the configured address only.</summary>
    public HttpMessageHandler Handler(ForgeCallPriority priority, HttpMessageHandler? inner = null) =>
        new ForgeHandler(this, priority) { InnerHandler = inner ?? new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2), ConnectTimeout = TimeSpan.FromSeconds(15) } };

    /// <summary>What was asked and what is left, now.</summary>
    public ForgeUsage Usage() => new(
        [.. _counts.OrderBy(entry => entry.Key.Family, StringComparer.Ordinal).ThenBy(entry => entry.Key.Priority).Select(entry => new ForgeCallCount(entry.Key.Family, entry.Key.Priority, entry.Value.Full, entry.Value.NotModified, entry.Value.Failed))],
        [.. _limits.Values.OrderBy(limit => limit.Resource, StringComparer.Ordinal).ThenBy(limit => limit.Remaining)],
        Interlocked.Read(ref _merged),
        Interlocked.Read(ref _heldBack));

    // The family of an address: what follows the repository, without numbers, identifiers or the query ("pulls/{n}/files" is "pulls/files"); "graphql" for the GraphQL endpoint
    internal static string FamilyOf(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (path.EndsWith("/graphql", StringComparison.Ordinal))
        {
            return "graphql";
        }
        var match = RepositoryPath().Match(path);
        if (!match.Success)
        {
            // An address outside a repository (an installation, a user) is counted under its first word only: the names of an organisation or a user are never in the counts
            return path.Trim('/').Split('/').FirstOrDefault(word => word.Length > 0 && !Identifier().IsMatch(word)) is { } first ? $"{first}/*" : "other";
        }
        var words = match.Groups[1].Value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return "repository";
        }
        // What follows a word that names a branch, a file or a ref is a name of the repository's (a branch, a path): never in the counts
        return words[0] switch
        {
            "contents" or "branches" or "rules" => $"{words[0]}/*",
            "git" when words.Length > 1 => $"git/{words[1]}",
            _ => string.Join('/', words.Where(word => !Identifier().IsMatch(word)).Take(2)) is { Length: > 0 } family ? family : "repository",
        };
    }

    private static string ResourceOf(Uri uri) => FamilyOf(uri) == "graphql" ? "graphql" : "core";

    private Counter CountOf(Uri uri, ForgeCallPriority priority) => _counts.GetOrAdd((FamilyOf(uri), priority), _ => new Counter());

    // Held back before it is sent: a read whose priority keeps a reserve, of a rate limit known to be below it
    private bool HoldsBack(Uri uri, ForgeCallPriority priority, string credential)
    {
        if (priority == ForgeCallPriority.Act)
        {
            return false;
        }
        if (!_limits.TryGetValue((credential, ResourceOf(uri)), out var limit) || limit.Limit <= 0)
        {
            return false;
        }
        // A limit whose reset is not known, or has passed, holds nothing back: a read that is held back is never sent, so nothing else would ever tell it that the limit came back
        if (limit.ResetsAt is not { } resets || resets <= _time.GetUtcNow())
        {
            return false;
        }
        var reserve = priority == ForgeCallPriority.Display ? DisplayReserve : MissionReserve;
        return limit.Remaining < limit.Limit * reserve;
    }

    // The limits of the credentials of what reads (the act credentials are short-lived: one App token a call, one installation token a mission; they are never held back, so their limits are not kept).
    // A limit whose reset passed is let go
    private void Note(HttpResponseMessage response, string credential, ForgeCallPriority priority)
    {
        if (priority == ForgeCallPriority.Act)
        {
            return;
        }
        foreach (var passed in _limits.Where(entry => entry.Value.ResetsAt is { } at && at <= _time.GetUtcNow()).Select(entry => entry.Key).ToList())
        {
            _limits.TryRemove(passed, out _);
        }
        if (!response.Headers.TryGetValues("X-RateLimit-Remaining", out var remainingValues) || !int.TryParse(remainingValues.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var remaining))
        {
            return;
        }
        var limit = response.Headers.TryGetValues("X-RateLimit-Limit", out var limitValues) && int.TryParse(limitValues.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        DateTimeOffset? resets = response.Headers.TryGetValues("X-RateLimit-Reset", out var resetValues) && long.TryParse(resetValues.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch)
            ? DateTimeOffset.FromUnixTimeSeconds(epoch)
            : null;
        var resource = response.Headers.TryGetValues("X-RateLimit-Resource", out var resourceValues) ? resourceValues.FirstOrDefault() ?? "core" : "core";
        _limits[(credential, resource)] = new ForgeLimit(resource, remaining, limit, resets, priority);
    }

    // Bounded by count and by bytes: past either, the oldest half is let go; an answer too big to be worth keeping is not kept
    // Bounded by count and by bytes: past either, the oldest half is let go; an answer too big to be worth keeping is not kept. One keeper at a time, so that the count of the bytes stays true
    private void Keep(string key, KeptAnswer answer)
    {
        if (answer.Answer.Body.Length > MaxKeptAnswerBytes)
        {
            return;
        }
        lock (_keeping)
        {
            if (_answers.Count >= MaxKeptAnswers || _keptBytes + answer.Answer.Body.Length > MaxKeptBytes)
            {
                foreach (var old in _answers.OrderBy(entry => entry.Value.Sequence).Take(Math.Max(1, _answers.Count / 2)).Select(entry => entry.Key).ToList())
                {
                    if (_answers.TryRemove(old, out var gone))
                    {
                        _keptBytes -= gone.Answer.Body.Length;
                    }
                }
            }
            if (_answers.TryGetValue(key, out var replaced))
            {
                _keptBytes -= replaced.Answer.Body.Length;
            }
            _answers[key] = answer;
            _keptBytes += answer.Answer.Body.Length;
        }
    }

    // A digest of the credential that asked: what is kept, merged and budgeted is per credential
    private static string CredentialOf(HttpRequestMessage request) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Headers.Authorization?.ToString() ?? string.Empty)))[..16];

    // The key of a read: the address, what it accepts (another form of the same address is another answer) and the digest of the credential that asked
    private static string KeyOf(HttpRequestMessage request) => $"{CredentialOf(request)} {request.Headers.Accept} {request.RequestUri}";

    // The body of an answer, refused past the bound: the size limit of the client would only be checked after it was all read
    private async Task<byte[]> BodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > _maxBodyBytes)
        {
            throw new HttpRequestException($"The answer of the forge is bigger than {_maxBodyBytes} bytes.");
        }
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > _maxBodyBytes)
            {
                throw new HttpRequestException($"The answer of the forge is bigger than {_maxBodyBytes} bytes.");
            }
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
        return buffer.ToArray();
    }

    // The read that a flight sends: bounded in time whoever waits for it, so that a read that hangs never keeps its place
    // The read that a flight sends: bounded in time whoever waits for it, so that a read that hangs never keeps its place; its deadline is a failure of the read, never taken for the caller giving up
    private async Task<Answer> SendOnceAsync(HttpRequestMessage request, ForgeCallPriority priority, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
    {
        using var deadline = new CancellationTokenSource(_flightTimeout, _time);
        try
        {
            return await ReadOnceAsync(request, priority, send, deadline.Token);
        }
        catch (OperationCanceledException exception) when (deadline.IsCancellationRequested)
        {
            throw new HttpRequestException($"The forge did not answer within {_flightTimeout.TotalSeconds:0} seconds.", new TimeoutException(exception.Message, exception));
        }
    }

    // Conditional, counted, and kept when the forge gives an ETag
    private async Task<Answer> ReadOnceAsync(HttpRequestMessage request, ForgeCallPriority priority, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri ?? throw new InvalidOperationException("A read of the forge has no address.");
        var counter = CountOf(uri, priority);
        var key = KeyOf(request);
        if (_answers.TryGetValue(key, out var kept))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", kept.ETag);
        }
        using var response = await send(request, cancellationToken);
        Note(response, CredentialOf(request), priority);
        if (response.StatusCode == HttpStatusCode.NotModified && kept is not null)
        {
            Interlocked.Increment(ref counter.NotModified);
            return kept.Answer with { Status = HttpStatusCode.OK };
        }
        var answer = Answer.Of(response, await BodyAsync(response, cancellationToken));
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
        var uri = request.RequestUri ?? throw new InvalidOperationException("A call of the forge has no address.");
        var credential = CredentialOf(request);
        if (HoldsBack(uri, priority, credential))
        {
            Interlocked.Increment(ref _heldBack);
            TimeSpan? wait = _limits.TryGetValue((credential, ResourceOf(uri)), out var limit) && limit.ResetsAt is { } resets ? resets - _time.GetUtcNow() : null;
            throw new ForgeRateLimitedException(HttpStatusCode.TooManyRequests, wait);
        }
        // A write is sent as it is, counted, never kept nor merged; so is every call of an act, which reads what it has just written and must not be given an older answer
        return request.Method != HttpMethod.Get || priority == ForgeCallPriority.Act
            ? await SendUnmergedAsync(request, uri, priority, credential, send, cancellationToken)
            : await SendMergedAsync(request, priority, send, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendUnmergedAsync(HttpRequestMessage request, Uri uri, ForgeCallPriority priority, string credential, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken cancellationToken)
    {
        var counter = CountOf(uri, priority);
        var response = await send(request, cancellationToken);
        Note(response, credential, priority);
        Interlocked.Increment(ref response.IsSuccessStatusCode ? ref counter.Full : ref counter.Failed);
        return response;
    }

    // The same read asked while it is going on is not sent again: the first caller sends it (whatever happens to its own wait), the others share its answer
    private async Task<HttpResponseMessage> SendMergedAsync(HttpRequestMessage request, ForgeCallPriority priority, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken cancellationToken)
    {
        var key = KeyOf(request);
        var mine = new Lazy<Task<Answer>>(() => SendOnceAsync(request, priority, send));
        var flight = _inFlight.GetOrAdd(key, mine);
        var owner = ReferenceEquals(flight, mine);
        if (owner)
        {
            _ = LetGoWhenDoneAsync(key, flight);
        }
        var answer = await flight.Value.WaitAsync(cancellationToken);
        if (!owner)
        {
            Interlocked.Increment(ref _merged);
        }
        return answer.ToResponse(request);
    }

    // A flight leaves the list when its read ends, whatever its callers do; only that flight's own entry is removed (a newer flight of the same address is another entry)
    private async Task LetGoWhenDoneAsync(string key, Lazy<Task<Answer>> flight)
    {
        try
        {
            await flight.Value;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or InvalidOperationException or IOException)
        {
            // The callers have the failure; the flight goes all the same
        }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<Answer>>>(key, flight));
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
