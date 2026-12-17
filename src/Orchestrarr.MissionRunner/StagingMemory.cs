namespace Orchestrarr.MissionRunner;

/// <summary>
/// What the runner knows of the state of its staging machines, **in its own memory and never on the machine** (ADR 0099): the agent is root on the machine and can write any file there, so a name or a result kept on the
/// machine could be forged by the agent of one problem to reach the next. A machine is <i>unknown</i> until the runner has restored it itself (a runner that restarted knows nothing: it restores), <i>clean</i> once it did,
/// and <i>held</i> by a problem once a mission of that problem took it. A machine is kept for the problem that holds it and for no other.
/// </summary>
public sealed class StagingMemory
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> machines = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What the first try of a problem found before the agent worked, kept for the tries that follow.</summary>
    public sealed record Resume(string Head, string Branch, IReadOnlyList<string> Evidence, string? Steps, string? Failure);

    private sealed record Entry(string? Problem, bool Clean, Resume? Resume);

    /// <summary>The machine was restored by the runner and checked: it holds nothing of any problem.</summary>
    public void MarkClean(string machine)
    {
        lock (gate)
        {
            machines[machine] = new Entry(null, true, null);
        }
    }

    /// <summary>What the machine holds is not known any more (a restore that failed): the next mission restores it.</summary>
    public void Forget(string machine)
    {
        lock (gate)
        {
            _ = machines.Remove(machine);
        }
    }

    /// <summary>
    /// Takes the machine for a problem. True when it can be worked on as it is: it is held by that problem (what the earlier tries left is kept) or it is clean. False when it is held by another problem or
    /// unknown: the caller restores it first and calls <see cref="MarkClean"/>, then takes it.
    /// </summary>
    public bool Take(string machine, string problem)
    {
        lock (gate)
        {
            if (machines.TryGetValue(machine, out var entry) && (entry.Problem == problem || entry.Clean))
            {
                machines[machine] = entry with { Problem = problem, Clean = false };
                return true;
            }
            return false;
        }
    }

    /// <summary>Keeps what the first try found, for the machine as long as it is held by that problem.</summary>
    public void KeepResume(string machine, string problem, Resume resume)
    {
        lock (gate)
        {
            if (machines.TryGetValue(machine, out var entry) && entry.Problem == problem)
            {
                machines[machine] = entry with { Resume = resume };
            }
        }
    }

    /// <summary>What the first try of the problem kept, or null when the machine is held by another problem or nothing was kept.</summary>
    public Resume? ResumeOf(string machine, string problem)
    {
        lock (gate)
        {
            return machines.TryGetValue(machine, out var entry) && entry.Problem == problem ? entry.Resume : null;
        }
    }
}
