using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Orchestrarr.Core.Forge;

namespace Orchestrarr.Providers.GitHub;

/// <summary>
/// The events of GitHub (webhooks, ADR 0060): the forge says that a repository changed (a pull request opened or moved, a check finished, a push), and what reads that repository is told at once,
/// instead of finding it at its next poll. An event is taken only when it is signed with the shared secret (HMAC-SHA256 of the body, compared in constant time); a delivery that comes twice is taken
/// once. The event carries no order: it only says where to read again, and the reading is the readers' own, on the forge, as before.
/// </summary>
public sealed partial class GitHubForgeEvents : IForgeEvents
{
    /// <summary>The kinds of event that are taken; what each one changes is told by <see cref="ReachOf"/>.</summary>
    public static readonly IReadOnlySet<string> Kinds = new HashSet<string>(StringComparer.Ordinal) { "pull_request", "check_suite", "check_run", "status", "push", "workflow_run", "create", "delete" };

    // What a pull request event changes in what the table shows: it opened, moved, closed, its labels or its draft changed
    private static readonly IReadOnlySet<string> TableActions = new HashSet<string>(StringComparer.Ordinal) { "opened", "reopened", "closed", "synchronize", "labeled", "unlabeled", "ready_for_review", "converted_to_draft", "edited" };

    /// <summary>The biggest body that is read: an event that says where to read again is small.</summary>
    public const int MaxBody = 1024 * 1024;

    /// <summary>The shortest secret: the route is open to anyone who can reach it, and a short secret could be guessed by trying.</summary>
    public const int MinSecretLength = 32;

    // Two keys an event (its identifier and its body), so a thousand events remembered. The body guards against a captured body sent again under another identifier, which the identifier does not sign.
    // A legitimate second event of the same bytes is rare (an event carries its own times and identifiers), and dropping it costs at most a read that the polls make anyway
    private const int RememberedDeliveries = 2000;
    private readonly byte[] _key;
    private readonly TimeProvider _time;
    private readonly Queue<string> _deliveries = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private long _accepted;

    public GitHubForgeEvents(string secret, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if (secret.Length < MinSecretLength)
        {
            throw new InvalidOperationException($"GitHub:WebhookSecret must have at least {MinSecretLength} characters.");
        }
        _key = Encoding.UTF8.GetBytes(secret);
        _time = time ?? TimeProvider.System;
    }

    public int MaxBodyBytes => MaxBody;

    private long _ignored;
    private long _refused;
    private DateTimeOffset? _lastAt;

    /// <summary>A repository (owner/name) changed in what the table shows (a pull request moved, a suite of checks finished): the table reads it again. A listener must not wait.</summary>
    public event Action<string>? RepositoryChanged;

    /// <summary>Work ended or moved on a repository (a push, a run that finished): what waits for the forge (the missions) asks again. Nothing is read because of it alone. A listener must not wait.</summary>
    public event Action<string>? RepositoryWorked;

    public ForgeEventsState State()
    {
        lock (_seen)
        {
            return new(Interlocked.Read(ref _accepted), Interlocked.Read(ref _ignored), Interlocked.Read(ref _refused), _lastAt);
        }
    }

    /// <summary>Whether the headers have the form of an event of GitHub (its kind, its identifier, a signature of the right form): one that has not is refused before its body is read.</summary>
    public bool Plausible(Func<string, string?> header)
    {
        ArgumentNullException.ThrowIfNull(header);
        return !string.IsNullOrEmpty(header("X-GitHub-Event")) && !string.IsNullOrEmpty(header("X-GitHub-Delivery"))
            && HasSignatureShape(header("X-Hub-Signature-256"));
    }

    public ForgeEventOutcome Receive(Func<string, string?> header, byte[] body)
    {
        ArgumentNullException.ThrowIfNull(header);
        return Receive(header("X-GitHub-Event"), header("X-GitHub-Delivery"), header("X-Hub-Signature-256"), body);
    }

    public ForgeEventOutcome Receive(string? kind, string? delivery, string? signature, byte[] body)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (!Signed(signature, body))
        {
            Interlocked.Increment(ref _refused);
            return ForgeEventOutcome.Refused;
        }
        // A delivery always says who it is; one that came already (by its identifier, or by its body, which the identifier does not sign) is taken once
        if (string.IsNullOrEmpty(delivery))
        {
            Interlocked.Increment(ref _refused);
            return ForgeEventOutcome.Refused;
        }
        lock (_seen)
        {
            _lastAt = _time.GetUtcNow();
        }
        // A signed event of a kind that is not taken (the ping of a new webhook, an issue) is ignored, whatever its body holds
        if (kind is null || !Kinds.Contains(kind))
        {
            Interlocked.Increment(ref _ignored);
            return ForgeEventOutcome.Ignored;
        }
        // Read before it is remembered: a body that cannot be read does not use up its identifier
        if (!Parsed(body, out var repository, out var action, out var state))
        {
            Interlocked.Increment(ref _refused);
            return ForgeEventOutcome.Refused;
        }
        if (!FirstTime(delivery) || !FirstTime("body:" + Convert.ToHexString(SHA256.HashData(body))))
        {
            Interlocked.Increment(ref _ignored);
            return ForgeEventOutcome.Ignored;
        }
        // An event that changes nothing that is read or waited for (a job that started, one check of a suite) costs nothing: the suite that finishes says it once (ADR 0060)
        var reach = ReachOf(kind, action, state);
        if (reach == ForgeEventReach.None)
        {
            Interlocked.Increment(ref _ignored);
            return ForgeEventOutcome.Ignored;
        }
        Interlocked.Increment(ref _accepted);
        if (reach == ForgeEventReach.TableAndWork)
        {
            RepositoryChanged?.Invoke(repository);
        }
        RepositoryWorked?.Invoke(repository);
        return ForgeEventOutcome.Accepted;
    }

    private const string SignaturePrefix = "sha256=";

    // "sha256=" and the 64 hexadecimal digits of an HMAC-SHA256
    private static bool HasSignatureShape(string? signature) =>
        signature is { Length: 71 } && signature.StartsWith(SignaturePrefix, StringComparison.Ordinal);

    private bool Signed(string? signature, byte[] body)
    {
        if (!HasSignatureShape(signature))
        {
            return false;
        }
        byte[] given;
        try
        {
            given = Convert.FromHexString(signature!.AsSpan(SignaturePrefix.Length));
        }
        catch (FormatException)
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(_key, body), given);
    }

    // A delivery is taken once: the forge sends one again when it was not answered in time
    private bool FirstTime(string delivery)
    {
        lock (_seen)
        {
            if (!_seen.Add(delivery))
            {
                return false;
            }
            _deliveries.Enqueue(delivery);
            if (_deliveries.Count > RememberedDeliveries)
            {
                _seen.Remove(_deliveries.Dequeue());
            }
            return true;
        }
    }

    /// <summary>What an event changes: what the table shows and what the missions wait for, only what the missions wait for, or nothing.</summary>
    public static ForgeEventReach ReachOf(string kind, string? action, string? state) => kind switch
    {
        "pull_request" when action is not null && TableActions.Contains(action) => ForgeEventReach.TableAndWork,
        "check_suite" when action == "completed" => ForgeEventReach.TableAndWork,
        "status" when state is "success" or "failure" or "error" => ForgeEventReach.TableAndWork,
        "workflow_run" when action == "completed" => ForgeEventReach.Work,
        "push" or "create" or "delete" => ForgeEventReach.Work,
        _ => ForgeEventReach.None,
    };

    // The repository that the event is about, as owner/name with only what a repository name holds, and its action and state when it has them
    private static bool Parsed(byte[] body, out string repository, out string? action, out string? state)
    {
        repository = string.Empty;
        action = null;
        state = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("repository", out var named) || named.ValueKind != JsonValueKind.Object
                || !named.TryGetProperty("full_name", out var name) || name.GetString() is not { } fullName || !RepositoryName().IsMatch(fullName))
            {
                return false;
            }
            repository = fullName;
            action = root.TryGetProperty("action", out var said) && said.ValueKind == JsonValueKind.String ? said.GetString() : null;
            state = root.TryGetProperty("state", out var status) && status.ValueKind == JsonValueKind.String ? status.GetString() : null;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // The same shape as a repository name that the readers of the forge accept: an owner that does not end with a hyphen, a name that is not only dots
    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?/(?!\.+$)[A-Za-z0-9_.-]{1,100}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant, 250)]
    private static partial System.Text.RegularExpressions.Regex RepositoryName();
}
