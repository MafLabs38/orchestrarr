using System.Collections.Concurrent;

namespace Orchestrarr.Core.Missions;

/// <summary>
/// A problem that waits for a bot to rebase its pull request (ADR 0055): since when this wait runs, how many times the bot was asked in it and in the whole life of the problem, when it was last read and asked, why, and whether another
/// operation of its lot held the lot since (then its bot's clock did not run, and the base moved).
/// </summary>
public sealed record ParkedProblem(DateTimeOffset Since, int Requests, DateTimeOffset LastChecked, DateTimeOffset? LastRequested, string Reason, int AllRequests = 0, bool LotWasBusy = false);

/// <summary>
/// The problems of the line that are **parked**: they wait for a bot, and the lot goes on with the next operation of its route meanwhile (ADR 0055). In memory, like the line itself: a restart empties both.
/// </summary>
public sealed class ProblemParking
{
    private readonly ConcurrentDictionary<string, ParkedProblem> _parked = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _requeues = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _updates = new(StringComparer.Ordinal);

    public ParkedProblem? Get(string problemId) => _parked.TryGetValue(problemId, out var parked) ? parked : null;

    public bool IsParked(string problemId) => _parked.ContainsKey(problemId);

    public void Set(string problemId, ParkedProblem parked) => _parked[problemId] = parked;

    /// <summary>Another operation of its lot holds the lot: the parked problem is not read meanwhile, and its wait starts again when the lot is free.</summary>
    public void LotBusy(string problemId)
    {
        // A problem released meanwhile (it started, or left the line) has nothing to mark
        var marked = false;
        while (!marked && _parked.TryGetValue(problemId, out var parked) && !parked.LotWasBusy)
        {
            // Another writer changed the record meanwhile: read it again
            marked = _parked.TryUpdate(problemId, parked with { LotWasBusy = true }, parked);
        }
    }

    /// <summary>How many times a problem was put back in the line after the runner refused its pull request (a bot made it again while it was proved).</summary>
    public int Requeues(string problemId) => _requeues.GetValueOrDefault(problemId);

    public int AddRequeue(string problemId) => _requeues.AddOrUpdate(problemId, 1, (_, count) => count + 1);

    /// <summary>How many times the gateway brought the branch of this problem's pull request up to its base itself (ADR 0102).</summary>
    public int Updates(string problemId) => _updates.GetValueOrDefault(problemId);

    public int AddUpdate(string problemId) => _updates.AddOrUpdate(problemId, 1, (_, count) => count + 1);

    /// <summary>The problem is no longer parked (it starts, it left the line, or the bot did its work). False when it was not.</summary>
    public bool Release(string problemId) => _parked.TryRemove(problemId, out _);

    /// <summary>Everything kept of a problem is forgotten: it left the line for good, or it is validated again (a new validation counts its own requests and requeues).</summary>
    public void Forget(string problemId)
    {
        _ = _parked.TryRemove(problemId, out _);
        _ = _requeues.TryRemove(problemId, out _);
        _ = _updates.TryRemove(problemId, out _);
    }
}
