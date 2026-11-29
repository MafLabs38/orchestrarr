using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Orchestrarr.Core.Forge;

/// <summary>How an event of the forge was taken (ADR 0060).</summary>
public enum ForgeEventOutcome
{
    /// <summary>Signed with the secret, of a kind that says a repository changed: the readers of that repository were told.</summary>
    Accepted,

    /// <summary>Signed, but of a kind that changes nothing that is read (a ping, an issue), or a delivery already taken.</summary>
    Ignored,

    /// <summary>Not signed with the secret, or not readable: nothing is done with it.</summary>
    Refused,
}

/// <summary>What an event changes (ADR 0060).</summary>
public enum ForgeEventReach
{
    /// <summary>Nothing that is read or waited for: a job or a suite that starts, one check of a suite, a status still pending.</summary>
    None,

    /// <summary>Only what the missions wait for (a push, a run that finished): they ask again, and nothing is read because of it alone.</summary>
    Work,

    /// <summary>What the table shows (a pull request that moved, a suite of checks that finished, a final status), and what the missions wait for.</summary>
    TableAndWork,
}

/// <summary>What the events of the forge did since the start: how many were taken, refused, and when the last one came.</summary>
public sealed record ForgeEventsState(long Accepted, long Ignored, long Refused, DateTimeOffset? LastAt);

/// <summary>
/// The events of the forge (webhooks, ADR 0060): the forge says that a repository changed (a pull request opened or moved, a check finished, a push), and what reads that repository is told at once,
/// instead of finding it at its next poll. An event is taken only when it is signed with the shared secret (HMAC-SHA256 of the body, compared in constant time); a delivery that comes twice is taken
/// once. The event carries no order: it only says where to read again, and the reading is the readers' own, on the forge, as before.
/// </summary>
public sealed class ForgeEvents(string secret, TimeProvider? time = null)
{
    /// <summary>The kinds of event that are taken; what each one changes is told by <see cref="ReachOf"/>.</summary>
    public static readonly IReadOnlySet<string> Kinds = new HashSet<string>(StringComparer.Ordinal) { "pull_request", "check_suite", "check_run", "status", "push", "workflow_run", "create", "delete" };

    // What a pull request event changes in what the table shows: it opened, moved, closed, its labels or its draft changed
    private static readonly IReadOnlySet<string> TableActions = new HashSet<string>(StringComparer.Ordinal) { "opened", "reopened", "closed", "synchronize", "labeled", "unlabeled", "ready_for_review", "converted_to_draft", "edited" };

    /// <summary>The biggest body that is read: an event that says where to read again is small.</summary>
    public const int MaxBodyBytes = 1024 * 1024;

    private const int RememberedDeliveries = 1000;
    private readonly byte[] _key = Encoding.UTF8.GetBytes(secret ?? throw new ArgumentNullException(nameof(secret)));
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Queue<string> _deliveries = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private long _accepted;
    private long _ignored;
    private long _refused;
    private DateTimeOffset? _lastAt;

    /// <summary>A repository (owner/name) changed in what the table shows (a pull request moved, a suite of checks finished): the table reads it again. A listener must not wait.</summary>
    public event Action<string>? RepositoryChanged;

    /// <summary>Work ended or moved on a repository (a push, a run that finished): what waits for the forge (the missions) asks again. Nothing is read because of it alone. A listener must not wait.</summary>
    public event Action<string>? RepositoryWorked;

    public ForgeEventsState State() => new(Interlocked.Read(ref _accepted), Interlocked.Read(ref _ignored), Interlocked.Read(ref _refused), _lastAt);

    public ForgeEventOutcome Receive(string? kind, string? delivery, string? signature, byte[] body)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (!Signed(signature, body))
        {
            Interlocked.Increment(ref _refused);
            return ForgeEventOutcome.Refused;
        }
        _lastAt = _time.GetUtcNow();
        if (kind is null || !Kinds.Contains(kind) || !FirstTime(delivery))
        {
            Interlocked.Increment(ref _ignored);
            return ForgeEventOutcome.Ignored;
        }
        if (!Parsed(body, out var repository, out var action, out var state))
        {
            Interlocked.Increment(ref _refused);
            return ForgeEventOutcome.Refused;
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

    private bool Signed(string? signature, byte[] body)
    {
        if (signature is null || !signature.StartsWith("sha256=", StringComparison.Ordinal) || signature.Length != 7 + 64)
        {
            return false;
        }
        byte[] given;
        try
        {
            given = Convert.FromHexString(signature.AsSpan(7));
        }
        catch (FormatException)
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(_key, body), given);
    }

    // A delivery is taken once: the forge sends one again when it was not answered in time
    private bool FirstTime(string? delivery)
    {
        if (string.IsNullOrEmpty(delivery))
        {
            return true;
        }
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
                || !named.TryGetProperty("full_name", out var name) || name.GetString() is not { } fullName || !RepositoryName.IsMatch(fullName))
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

    private static readonly System.Text.RegularExpressions.Regex RepositoryName = new(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9_.-]{1,100}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
}
