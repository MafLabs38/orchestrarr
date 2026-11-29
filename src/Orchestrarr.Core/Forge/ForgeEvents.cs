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
/// The events of the forge (webhooks, ADR 0060), whatever the forge: what a repository's readers are told when the forge says it changed. The provider of a forge checks that an event is its own (its signature)
/// and reads what it is about; the host passes it the headers and the body of the request as they came.
/// </summary>
public interface IForgeEvents
{
    /// <summary>The biggest body that is read.</summary>
    int MaxBodyBytes { get; }

    /// <summary>A repository (owner/name) changed in what the table shows: the table reads it again. A listener must not wait.</summary>
    event Action<string>? RepositoryChanged;

    /// <summary>Work ended or moved on a repository: what waits for the forge asks again, and nothing is read because of it alone. A listener must not wait.</summary>
    event Action<string>? RepositoryWorked;

    ForgeEventsState State();

    /// <summary>Whether the headers have the form of an event of this forge: one that has not is refused before its body is read.</summary>
    bool Plausible(Func<string, string?> header);

    /// <summary>One event, as it came: <paramref name="header"/> gives a header of the request by its name.</summary>
    ForgeEventOutcome Receive(Func<string, string?> header, byte[] body);
}
