using System.Collections.Concurrent;

namespace Orchestrarr.Host.Missions;

/// <summary>A validated row that the lead is planning: what it is, on which lot, since when, and its rank in the route of its lot (ADR 0055, ADR 0056), the order in which it is planned.</summary>
public sealed record PlannedRow(string ProblemId, string Title, string? Kind, string Repository, DateTimeOffset Since, int Rank = Orchestrarr.Core.Missions.RouteRank.Other);

/// <summary>A validated row that could not be started (the repository is not admitted, the lead could not plan it, the row moved): a decision taken, put aside with its reason, never offered again as one to take.</summary>
public sealed record RefusedRow(PlannedRow Row, string Reason, string? Detail, DateTimeOffset At);

/// <summary>
/// The validated rows whose plan the lead is making (ADR 0056): between the validation and the line, a decision is taken and not placed yet. The table of decisions does not offer them again, and the Flow screen shows them at the entry of
/// the line, as the lead plans them. In memory, for the time of a validation.
/// </summary>
public sealed class ProblemPlanning
{
    private readonly ConcurrentDictionary<string, PlannedRow> _planning = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RefusedRow> _refused = new(StringComparer.Ordinal);
    private CancellationTokenSource _abandon = new();

    /// <summary>Cancelled when the global stop is engaged: the validations planned before it are abandoned, and do not go on once the stop is released (a person who stops everything does not expect it to start again by itself).</summary>
    public CancellationToken Abandoned => Volatile.Read(ref _abandon).Token;

    /// <summary>The global stop is engaged: what is being planned is abandoned. A validation made after it plans as usual.</summary>
    public void Abandon()
    {
        var old = Interlocked.Exchange(ref _abandon, new CancellationTokenSource());
        old.Cancel();
        // The tokens already given stay cancelled; only the source is let go
        old.Dispose();
    }

    /// <summary>A validated row was refused when it was planned or started: it is kept, with why, as a decision taken that was put aside (the maintainer, 2026-12-01: a validated row never comes back to the decisions to take).</summary>
    public void Refuse(PlannedRow row, string reason, string? detail, DateTimeOffset at) => _refused[row.ProblemId] = new RefusedRow(row, reason, detail, at);

    /// <summary>The validated rows that were refused, the newest first.</summary>
    public IReadOnlyList<RefusedRow> Refused() => [.. _refused.Values.OrderByDescending(refused => refused.At)];

    /// <summary>
    /// The rows refused since <paramref name="notBefore"/>, the newest first, the older ones let go: what the screens show as put aside and what the table does not offer again is the same list, for the same time (a day, as a
    /// problem put aside in the store).
    /// </summary>
    public IReadOnlyList<RefusedRow> Refused(DateTimeOffset notBefore)
    {
        foreach (var old in _refused.Where(pair => pair.Value.At < notBefore).ToList())
        {
            _ = _refused.TryRemove(old);
        }
        return Refused();
    }

    // A row validated again is planned again: what was refused of it before is forgotten
    public void Add(PlannedRow row)
    {
        _refused.TryRemove(row.ProblemId, out _);
        _planning[row.ProblemId] = row;
    }

    public void Remove(string problemId) => _planning.TryRemove(problemId, out _);

    /// <summary>Removes this marker only: a validation of the same row that started later keeps its own.</summary>
    public void Remove(PlannedRow row) => _planning.TryRemove(KeyValuePair.Create(row.ProblemId, row));

    /// <summary>
    /// Takes the rows that no validation is planning yet, in one step per row, and shows them as being planned until the returned scope ends: two validations of the same row at once (a double click, a second tab) cannot both
    /// take it, so the lead is asked once. The rows that were already being planned are not in <c>Claimed</c>.
    /// </summary>
    public (IDisposable Scope, IReadOnlyList<PlannedRow> Claimed) TryTrack(IEnumerable<PlannedRow> rows)
    {
        var claimed = new List<PlannedRow>();
        foreach (var row in rows.Where(row => _planning.TryAdd(row.ProblemId, row)))
        {
            _ = _refused.TryRemove(row.ProblemId, out _);
            claimed.Add(row);
        }
        return (new Scope(this, claimed), claimed);
    }

    /// <summary>The rows of one validation, shown as being planned until the returned scope ends, however the validation ends (placed, refused, failed or cancelled).</summary>
    public IDisposable Track(IEnumerable<PlannedRow> rows)
    {
        var added = new List<PlannedRow>();
        foreach (var row in rows)
        {
            Add(row);
            added.Add(row);
        }
        return new Scope(this, added);
    }

    // Removes only the markers this validation put: a validation of the same row that started after it keeps its own
    private sealed class Scope(ProblemPlanning planning, List<PlannedRow> added) : IDisposable
    {
        public void Dispose()
        {
            foreach (var row in added)
            {
                planning.Remove(row);
            }
        }
    }

    public IReadOnlyList<PlannedRow> All() => [.. _planning.Values.OrderBy(row => row.Since)];
}
