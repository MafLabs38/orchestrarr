namespace Orchestrarr.Core.Machines;

/// <summary>What a request on a machine gave: the machine as it is now, or why nothing was done.</summary>
public sealed record MachineResult(bool Ok, Machine? Machine, string? Refusal, bool Taken = false)
{
    public static MachineResult Done(Machine machine, bool taken = false) => new(true, machine, null, taken);

    public static MachineResult Refused(Machine? machine, string why) => new(false, machine, why);
}

/// <summary>
/// The pool of lab machines (ADR 0047): the state of each, who holds it, and the only transitions there are. **One holder at a time**: a lease is taken on an <see cref="MachineState.Idle"/> machine only, and what a job leaves
/// is never given to the next one before a qualification. Every change is written with its transition, and announced.
/// </summary>
public sealed class MachinePool(IMachineStore store, TimeProvider time, MachineOptions? options = null)
{
    private const string NoSuchMachine = "no such machine";
    private readonly Lock _gate = new();
    private readonly MachineOptions _options = options ?? MachineOptions.Default;

    /// <summary>A machine changed: its new state (announced to the screens).</summary>
    public event Action<Machine>? Changed;

    public IReadOnlyList<Machine> All() => store.All();

    public Machine? Get(string id) => store.Get(id);

    public IReadOnlyList<MachineTransition> Transitions(string id) => store.Transitions(id);

    public IReadOnlyList<MachineTransition> Transitions(string id, DateTimeOffset since) => store.Transitions(id, since);

    /// <summary>At the start of the control plane: a machine it knows is put to qualify, because a machine is Idle only after a qualification **by this control plane**; one it does not know is created.</summary>
    public Machine Register(string id, MachineRole role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Machine changed;
        lock (_gate)
        {
            var known = store.Get(id);
            var at = time.GetUtcNow();
            var was = known?.State == MachineState.Down && known.Reason is { Length: > 0 } before ? $" (it was down: {before})" : string.Empty;
            var next = new Machine(id, role, MachineState.Qualifying, at, null, $"the control plane started: the machine must be qualified{was}", LastQualification: known?.LastQualification);
            // A machine that was in process when the control plane stopped is finished, and no mission holds it any more: it goes through a qualification all the same
            if (known is { State: MachineState.Qualifying })
            {
                changed = known;
            }
            else
            {
                MachineState? via = known?.State == MachineState.InProcess ? MachineState.Finished : null;
                changed = Write(known, next, via);
            }
        }
        Changed?.Invoke(changed);
        return changed;
    }

    /// <summary>A mission takes an Idle machine. Anything else is refused: the mission waits.</summary>
    public MachineResult TryLease(string id, string missionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(missionId);
        MachineResult result;
        lock (_gate)
        {
            if (store.Get(id) is not { } machine)
            {
                return MachineResult.Refused(null, NoSuchMachine);
            }
            if (machine.State == MachineState.InProcess && machine.MissionId == missionId)
            {
                // The same mission asks again (a claim that was repeated): it keeps what it has
                result = MachineResult.Done(machine);
            }
            else if (machine.State != MachineState.Idle)
            {
                return MachineResult.Refused(machine, $"the machine is {machine.State}, not Idle");
            }
            else
            {
                var at = time.GetUtcNow();
                result = MachineResult.Done(Write(machine, machine with { State = MachineState.InProcess, Since = at, MissionId = missionId, Reason = null, LeaseRenewedAt = at }), taken: true);
            }
        }
        Changed?.Invoke(result.Machine!);
        return result;
    }

    /// <summary>A sign of life of the runner that holds the machine: the lease lives on.</summary>
    public bool Heartbeat(string id, string missionId)
    {
        lock (_gate)
        {
            if (store.Get(id) is not { State: MachineState.InProcess } machine || machine.MissionId != missionId)
            {
                return false;
            }
            // A renewal is not a change of state: it is kept on the machine and not written as a transition
            store.Save(machine with { LeaseRenewedAt = time.GetUtcNow() }, null);
            return true;
        }
    }

    /// <summary>The mission is over, in any way: the machine is Finished and cannot take another job before it is qualified. Only the holder gives it back.</summary>
    public MachineResult Release(string id, string missionId, string? reason = null)
    {
        MachineResult result;
        lock (_gate)
        {
            if (store.Get(id) is not { } machine)
            {
                return MachineResult.Refused(null, NoSuchMachine);
            }
            if (machine.State != MachineState.InProcess || machine.MissionId != missionId)
            {
                return MachineResult.Refused(machine, "the machine is not held by this mission");
            }
            result = MachineResult.Done(Write(machine, machine with { State = MachineState.Finished, Since = time.GetUtcNow(), Reason = reason, LeaseRenewedAt = null }));
        }
        Changed?.Invoke(result.Machine!);
        return result;
    }

    /// <summary>The reason of the qualification that a runner starts itself on a machine it gave back.</summary>
    public const string RunnerQualification = "the machine is being restored and checked";

    // Only there may a staging machine be kept for the next attempt of its problem instead of restored (ADR 0107): the runner's own qualification, right after the mission that held the machine gave it back with no reason (a mission
    // that the control plane ended, a lease that expired, a start of the control plane or a person's request all leave a reason, and a restore is required then)
    private bool FollowsAMissionGivenBack(string id, DateTimeOffset since)
    {
        var recent = store.Transitions(id, since.AddMinutes(-1));
        var qualifying = recent.Count - 1;
        while (qualifying >= 0 && recent[qualifying].To != MachineState.Qualifying)
        {
            qualifying--;
        }
        if (qualifying < 1 || recent[qualifying] is not { From: MachineState.Finished, Reason: RunnerQualification })
        {
            return false;
        }
        return recent[qualifying - 1] is { From: MachineState.InProcess, To: MachineState.Finished, Reason: null };
    }

    /// <summary>The reason that marks a qualification that the control plane asked by itself after a fault, so that the tries can be counted.</summary>
    public const string AutomaticRequalification = "automatic requalification after a fault";

    /// <summary>
    /// A machine that went Down is qualified again by itself after <paramref name="after"/>, at most <paramref name="perHour"/> times an hour, unless a check of <paramref name="never"/> is why it went down (ADR 0055): a passing fault (a route that did not answer for a minute) does not stop the
    /// flow until a person comes, and a machine that keeps failing stays Down for a person. The qualification is the whole one (restore and every check): it only puts back a machine that passes.
    /// </summary>
    public IReadOnlyList<Machine> RequalifyAfterFault(TimeSpan after, int perHour, IReadOnlyList<string>? never = null)
    {
        var now = time.GetUtcNow();
        var asked = new List<Machine>();
        // A machine that went down because one of these checks failed (an isolation that does not hold) stays down for a person: what ran on it may have to be looked at before a restore wipes it
        bool KeptForAPerson(Machine machine) => machine.Reason is { } reason && (never ?? []).Any(check => reason.Contains($"{check}:", StringComparison.OrdinalIgnoreCase));
        foreach (var machine in store.All().Where(machine => machine.State == MachineState.Down && now - machine.Since >= after && !KeptForAPerson(machine)))
        {
            var tries = store.Transitions(machine.Id, now.AddHours(-1)).Count(transition => transition.To == MachineState.Qualifying && transition.Reason?.StartsWith(AutomaticRequalification, StringComparison.Ordinal) == true);
            if (tries < perHour && BeginQualification(machine.Id, $"{AutomaticRequalification} ({machine.Reason})") is { Ok: true, Machine: { } qualifying })
            {
                asked.Add(qualifying);
            }
        }
        return asked;
    }

    /// <summary>A machine that is Finished, Down or Idle goes to be qualified (an Idle one only when it is asked: it is then not given to anyone meanwhile).</summary>
    public MachineResult BeginQualification(string id, string? reason = null)
    {
        MachineResult result;
        lock (_gate)
        {
            if (store.Get(id) is not { } machine)
            {
                return MachineResult.Refused(null, NoSuchMachine);
            }
            if (machine.State == MachineState.Qualifying)
            {
                return MachineResult.Done(machine);
            }
            if (!MachineRules.Allows(machine.State, MachineState.Qualifying))
            {
                return MachineResult.Refused(machine, $"a machine that is {machine.State} is not qualified");
            }
            result = MachineResult.Done(Write(machine, machine with { State = MachineState.Qualifying, Since = time.GetUtcNow(), MissionId = null, Reason = reason }));
        }
        Changed?.Invoke(result.Machine!);
        return result;
    }

    /// <summary>The result of a qualification: Idle if every check passed, Down with the reason if one failed. Only a machine that is being qualified takes it.</summary>
    public MachineResult Report(string id, Qualification qualification)
    {
        ArgumentNullException.ThrowIfNull(qualification);
        MachineResult result;
        lock (_gate)
        {
            if (store.Get(id) is not { } machine)
            {
                return MachineResult.Refused(null, NoSuchMachine);
            }
            if (machine.State != MachineState.Qualifying)
            {
                return MachineResult.Refused(machine, $"the machine is {machine.State}, it is not being qualified");
            }
            var afterMission = FollowsAMissionGivenBack(id, machine.Since);
            var missing = MachineRules.Missing(machine.Role, qualification.Checks, afterMission);
            var passed = qualification.Passed && missing.Count == 0;
            string? reason = null;
            if (!passed)
            {
                reason = qualification.Checks.Count == 0 ? "the qualification made no check" : qualification.Failures;
                if (missing.Count > 0 && reason.Length == 0)
                {
                    reason = $"the qualification lacks a passing check: {string.Join(", ", missing)}";
                }
            }
            var next = machine with { State = passed ? MachineState.Idle : MachineState.Down, Since = time.GetUtcNow(), Reason = reason, LastQualification = qualification };
            result = MachineResult.Done(Write(machine, next));
        }
        Changed?.Invoke(result.Machine!);
        return result;
    }

    /// <summary>A machine that cannot be trusted any more (a check made while it is Idle or held failed): it is Down, with why.</summary>
    public MachineResult MarkDown(string id, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        MachineResult result;
        lock (_gate)
        {
            if (store.Get(id) is not { } machine)
            {
                return MachineResult.Refused(null, NoSuchMachine);
            }
            if (!MachineRules.Allows(machine.State, MachineState.Down))
            {
                return MachineResult.Refused(machine, $"a machine that is {machine.State} cannot be put down");
            }
            result = MachineResult.Done(Write(machine, machine with { State = MachineState.Down, Since = time.GetUtcNow(), MissionId = null, Reason = reason, LeaseRenewedAt = null }));
        }
        Changed?.Invoke(result.Machine!);
        return result;
    }

    /// <summary>The leases whose runner has given no sign of life for too long end: the machine is Finished, so that it is restored, and the lease cannot be kept for ever by a runner that has gone.</summary>
    public IReadOnlyList<Machine> ExpireLeases()
    {
        var expired = new List<Machine>();
        lock (_gate)
        {
            var now = time.GetUtcNow();
            foreach (var machine in store.All().Where(candidate => candidate.State == MachineState.InProcess && now - (candidate.LeaseRenewedAt ?? candidate.Since) > _options.LeaseTimeout))
            {
                expired.Add(Write(machine, machine with { State = MachineState.Finished, Since = now, Reason = "the lease expired: its runner gave no sign of life", LeaseRenewedAt = null }));
            }
        }
        foreach (var machine in expired)
        {
            Changed?.Invoke(machine);
        }
        return expired;
    }

    // Writes a new state with its transition; the caller holds the gate. <paramref name="viaFinished"/>: a machine that was in process is first recorded as finished, so that the time in process ends where it ended
    private Machine Write(Machine? before, Machine after, MachineState? viaFinished = null)
    {
        if (before is not null && viaFinished is { } intermediate)
        {
            store.Save(before with { State = intermediate, Since = after.Since, MissionId = null }, new MachineTransition(before.Id, before.State, intermediate, after.Since, before.MissionId, "the control plane started while the machine was in process"));
            before = before with { State = intermediate };
        }
        if (!MachineRules.Allows(before?.State, after.State))
        {
            throw new InvalidOperationException($"a machine does not go from {before?.State.ToString() ?? "unknown"} to {after.State}");
        }
        store.Save(after, new MachineTransition(after.Id, before?.State, after.State, after.Since, after.MissionId ?? before?.MissionId, after.Reason));
        return after;
    }
}
