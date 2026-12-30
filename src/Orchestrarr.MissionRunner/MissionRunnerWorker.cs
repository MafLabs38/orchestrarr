using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orchestrarr.Core.Machines;
using Orchestrarr.Core.Traces;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.MissionRunner;

/// <summary>A place where one mission at a time is worked on: a machine of the staging or release world, or one of the slots of the Git world (no machine). The runner has as many lanes as the capacity it was given (ADR 0053).</summary>
internal sealed record Lane(string World, string? Machine);

/// <summary>
/// Asks the control plane for a mission of its own, says that it starts, works, reports and hands the dossier over, then asks again. **One loop per lane**: a staging machine, a deployment machine and each slot of the Git world work at the same time,
/// each on one mission, so that a lab machine is never idle while a mission waits for it (ADR 0053).
/// </summary>
public sealed partial class MissionRunnerWorker(IMissionControlPlane controlPlane, IEnumerable<IWorldWork> works, MissionRunnerOptions options, ILogger<MissionRunnerWorker> logger, MachineQualifier? qualifier = null, ITraceLog? traces = null) : BackgroundService
{
    private const int HandOverAttempts = 3;
    private static readonly string[] WorldOrder = ["Staging", "Git", "Release"];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) =>
        await Task.WhenAll(LanesOf().Select(lane => RunLaneAsync(lane, stoppingToken)));

    /// <summary>The lanes of the worlds that the runner serves and has work for, the later worlds first: a machine of each, a slot of the Git world (and of the releases by the forge) for each of its lanes.</summary>
    internal IReadOnlyList<Lane> LanesOf()
    {
        var known = works.Select(work => work.World).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lanes = new List<Lane>();
        foreach (var world in WorldOrder.Reverse().Where(name => known.Contains(name) && options.Worlds.Contains(name, StringComparer.OrdinalIgnoreCase)))
        {
            lanes.AddRange(world switch
            {
                "Staging" => MachineLanes(world, options.StagingMachineList()),
                "Release" => options.ReleasesByForge ? Slots(world, options.ReleaseLanes) : MachineLanes(world, options.DeployMachineList()),
                _ => Slots(world, options.GitLanes),
            });
        }
        return lanes;
    }

    // Lanes that hold no machine: a set number of missions at once
    private static IEnumerable<Lane> Slots(string world, int count) => Enumerable.Range(0, count).Select(_ => new Lane(world, null));

    // A lane for each machine; a runner that was given none (validation refuses it, a test may) has one lane with no machine, as it always had
    private static IEnumerable<Lane> MachineLanes(string world, IReadOnlyList<string> machines) => machines.Count == 0 ? [new Lane(world, null)] : machines.Select(machine => new Lane(world, machine));

    private async Task RunLaneAsync(Lane lane, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await TakeOneAsync(lane, stoppingToken))
                {
                    if (lane.Machine is not null)
                    {
                        await MaintainSafelyAsync(lane.Machine, stoppingToken);
                    }
                    await Task.Delay(TimeSpan.FromSeconds(options.PollSeconds), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                LogFailure(failure.Message);
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(options.PollSeconds, 10)), stoppingToken);
            }
        }
    }

    /// <summary>One mission on this lane, if there is one. True when work was done.</summary>
    internal async Task<bool> TakeOneAsync(Lane lane, CancellationToken cancellationToken)
    {
        // A lane serves one world, and one machine when the world has machines; a world it has no work for is not asked about
        var work = works.FirstOrDefault(known => string.Equals(known.World, lane.World, StringComparison.OrdinalIgnoreCase));
        var machine = lane.Machine;
        if (work is null)
        {
            return false;
        }
        var mission = machine is null ? await controlPlane.ClaimAsync(lane.World, cancellationToken) : await controlPlane.ClaimAsync(lane.World, machine, cancellationToken);
        if (mission is null)
        {
            return false;
        }
        mission = mission with { Machine = machine };
        // The machine is worked on only if the control plane says that this mission holds it: a control plane that does not know the machine, or that gave it to another, is not a reason to work on what the last job left
        if (machine is not null && !await HoldsLeaseAsync(machine, mission.MissionId, cancellationToken))
        {
            LogFailure($"the control plane did not confirm that mission {mission.MissionId} holds {machine}: nothing is done on it");
            return false;
        }
        // A staging machine is given back without being restored only when its mission handed a dossier over that the control plane took (the next attempt of the same problem goes on from what is on it); a mission that was
        // stopped, refused or failed leaves it restored at once, so that nothing it left runs on (ADR 0107)
        var restoreAtEnd = true;
        try
        {
            if (!await PrepareMachineAsync(machine, mission, cancellationToken))
            {
                return false;
            }
            if (!await BeginAsync(mission, cancellationToken))
            {
                return false;
            }
            // The global stop reaches the work that is going on: it is read while the work runs, and the work is cancelled (the machine is restored when it is given back)
            using var stopped = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var why = new StopReason();
            var watcher = WatchStopAsync(stopped, machine, mission.MissionId, why);
            using var scope = TraceScope.Begin($"{mission.World}-{mission.MissionId}");
            using var measured = StepReport.Use((step, state, outcome) => controlPlane.StepAsync(mission.MissionId, step, state, outcome, cancellationToken));
            try
            {
                var dossier = await work.RunAsync(mission, line =>
                {
                    // The timeline of the mission, in its trace, beside what the commands printed
                    (traces ?? NoTraceLog.Instance).Write(TraceScope.Subject, "progress", line);
                    return controlPlane.ProgressAsync(mission.MissionId, line, cancellationToken);
                }, stopped.Token);
                if (await HandOverAsync(mission.MissionId, dossier, cancellationToken))
                {
                    restoreAtEnd = false;
                }
                else
                {
                    LogRefused(mission.MissionId);
                }
            }
            // Only the stop ends the work like this: a call that timed out is not a stop
            catch (OperationCanceledException) when (stopped.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                await controlPlane.ProgressAsync(mission.MissionId, why.Line, cancellationToken);
            }
            finally
            {
                await stopped.CancelAsync();
                await watcher;
            }
            return true;
        }
        finally
        {
            // The mission is over, in any way: the machine is given back, then restored and checked before it can take another job (ADR 0047)
            if (machine is not null)
            {
                await GiveBackAsync(machine, mission.MissionId, restoreAtEnd, cancellationToken);
            }
        }
    }

    // A proof that took minutes is not lost to one network error: the hand-over is tried a few times (a refusal of the control plane is final)
    private async Task<bool> HandOverAsync(string missionId, MissionHandOver dossier, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt < HandOverAttempts; attempt++)
        {
            try
            {
                return await controlPlane.HandOverAsync(missionId, dossier, cancellationToken);
            }
            catch (Exception failure) when (failure is HttpRequestException || (failure is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                LogFailure(failure.Message);
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.PollSeconds)), cancellationToken);
            }
        }
        // The last attempt is not caught: the loop of the runner says why it failed
        return await controlPlane.HandOverAsync(missionId, dossier, cancellationToken);
    }

    // Why the watcher stopped the work, so that the line of the mission says it: a stop that is engaged is not a machine that was taken back
    private sealed class StopReason
    {
        public string Line { get; set; } = "The global stop is engaged: the work was stopped and nothing is handed over.";
    }

    private async Task WatchStopAsync(CancellationTokenSource work, string? machine, string missionId, StopReason why)
    {
        try
        {
            var unread = 0;
            while (!work.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.StopPollSeconds)), work.Token);
                if (!await HeartbeatAsync(machine, missionId, work.Token))
                {
                    LogFailure($"the lease of {machine} is gone: the work of mission {missionId} stops");
                    why.Line = $"The machine {machine} is no longer held by this mission (the control plane started again, or the lease expired): the work was stopped and nothing is handed over; the mission is offered again.";
                    await work.CancelAsync();
                    break;
                }
                var engaged = await ReadStopAsync(work.Token);
                unread = engaged is null ? unread + 1 : 0;
                // A stop that has not been readable for a while is a stop that cannot be confirmed: the work does not go on blind
                if (engaged is true || unread >= Math.Max(1, options.StopReadFailuresAllowed))
                {
                    if (engaged is not true)
                    {
                        why.Line = "The global stop could not be read for a while: the work was stopped and nothing is handed over.";
                    }
                    await work.CancelAsync();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The work ended, or the runner is stopping
        }
    }

    // A staging machine that worked on another problem is restored first, and one that cannot be made ready is not worked on
    private async Task<bool> PrepareMachineAsync(string? machine, ClaimedMission mission, CancellationToken cancellationToken)
    {
        if (machine is null || qualifier is null || !options.StagingMachineList().Contains(machine, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }
        var prepared = await qualifier.PrepareForProblemAsync(machine, mission.ProblemId, cancellationToken);
        if (prepared.Failed is { } failed)
        {
            LogFailure($"{machine} could not be made ready for problem {mission.ProblemId}: {failed.Name}: {failed.Detail}");
            return false;
        }
        if (prepared.Restored)
        {
            await controlPlane.ProgressAsync(mission.MissionId, "The staging machine had worked on another problem: it was restored to its reference first", cancellationToken);
        }
        return true;
    }

    // A mission that was sent back is already started: it goes on, told what the controller asked
    private async Task<bool> BeginAsync(ClaimedMission mission, CancellationToken cancellationToken)
    {
        if (!mission.Rework)
        {
            return await controlPlane.StartedAsync(mission.MissionId, cancellationToken);
        }
        await controlPlane.ProgressAsync(mission.MissionId, (mission.Resumed, mission.AfterFault) switch
        {
            (true, _) => "Taken up again: the previous pass stopped before it handed anything over.",
            (_, true) => "Taken up again: the previous pass could not work for a cause outside the change.",
            _ => $"Sent back by the controller: {mission.Remarks ?? "no remarks"}",
        }, cancellationToken);
        return true;
    }

    private async Task<bool> HoldsLeaseAsync(string machine, string missionId, CancellationToken cancellationToken) =>
        await controlPlane.MachineStateAsync(machine, cancellationToken) is { State: "InProcess" } state && string.Equals(state.MissionId, missionId, StringComparison.Ordinal);

    // A sign of life while the work goes on, so that the lease is not taken for the lease of a runner that has gone; a heartbeat that fails is lost, not a reason to stop
    // Returns false only when the control plane says that the mission no longer holds the machine: the work must stop then (nothing can be handed over safely from a machine that is not ours any more)
    private async Task<bool> HeartbeatAsync(string? machine, string missionId, CancellationToken cancellationToken)
    {
        if (machine is null)
        {
            return true;
        }
        try
        {
            return await controlPlane.MachineHeartbeatAsync(machine, missionId, cancellationToken);
        }
        catch (Exception failure) when (failure is HttpRequestException || (failure is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            LogFailure(failure.Message);
            return true;
        }
    }

    // The mission is over: give the machine back, then qualify it. The give-back is not cancelled with the runner (it is short and it must be said); a qualification that is cut short is made again when the runner starts
    private async Task GiveBackAsync(string machine, string missionId, bool restore, CancellationToken cancellationToken)
    {
        try
        {
            await controlPlane.MachineReleaseAsync(machine, missionId, null, CancellationToken.None);
            await QualifyAsync(machine, restore, cancellationToken);
        }
        catch (Exception failure) when (!IsShutdown(failure, cancellationToken))
        {
            // The give-back runs in a finally: nothing it meets may hide what the mission ended with. A machine that was not given back or qualified is taken up again by the maintenance of the idle runner
            LogFailure($"{machine}: {failure.Message}");
        }
    }

    // A failure that is the runner stopping is not swallowed; any other is a failure of one operation
    private static bool IsShutdown(Exception failure, CancellationToken cancellationToken) => failure is OperationCanceledException && cancellationToken.IsCancellationRequested;

    // The restore and the checks of one machine, and what they found told to the control plane: Idle if every check passed, Down with why if one failed
    // restore: whether a staging machine is put back to its reference (always, unless the mission that ends leaves it to the next attempt of the same problem)
    private async Task QualifyAsync(string machine, bool restore, CancellationToken cancellationToken)
    {
        if (qualifier is null)
        {
            return;
        }
        await controlPlane.MachineQualifyingAsync(machine, cancellationToken);
        var staging = options.StagingMachineList().Contains(machine, StringComparer.OrdinalIgnoreCase);
        var checks = await qualifier.QualifyAsync(machine, restore: restore && staging, cancellationToken);
        if (staging && !restore)
        {
            // Not restored on purpose, and said so: the control plane accepts it only right after a mission (ADR 0107)
            checks = [new MachineCheck(MachineRules.Kept, true, "left as the mission ended it, for the next attempt of the same problem; restored before another problem takes it"), .. checks];
        }
        await controlPlane.MachineQualifiedAsync(machine, checks, cancellationToken);
    }

    // One machine that fails is told and does not keep the other from being maintained, nor stop the lane that serves it
    // When a lane has no mission, its machine, if it is Finished or Qualifying (the control plane started, a person asked, a mission ended while the runner was down), is restored and checked; if it is InProcess it is held by a mission
    // that this runner is no longer working on (a machine is served by one lane, which is idle now), so the lease is given back
    internal async Task MaintainSafelyAsync(string machine, CancellationToken cancellationToken)
    {
        try
        {
            await MaintainMachineAsync(machine, cancellationToken);
        }
        catch (Exception failure) when (!IsShutdown(failure, cancellationToken))
        {
            LogFailure($"{machine}: {failure.Message}");
        }
    }

    private async Task MaintainMachineAsync(string machine, CancellationToken cancellationToken)
    {
        var served = options.Worlds.Contains(options.StagingMachineList().Contains(machine, StringComparer.OrdinalIgnoreCase) ? "Staging" : "Release", StringComparer.OrdinalIgnoreCase);
        if (!served || await controlPlane.MachineStateAsync(machine, cancellationToken) is not { } state)
        {
            return;
        }
        if (state.State == "InProcess" && state.MissionId is { } held)
        {
            await controlPlane.MachineReleaseAsync(machine, held, "the runner that held the machine is no longer working on it", cancellationToken);
        }
        else if (state.State is "Finished" or "Qualifying")
        {
            await QualifyAsync(machine, restore: true, cancellationToken);
        }
    }

    // A stop that cannot be read now is read again at the next turn: the work is not stopped for a failed read
    private async Task<bool?> ReadStopAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await controlPlane.StopEngagedAsync(cancellationToken);
        }
        catch (Exception failure) when (failure is HttpRequestException or System.Text.Json.JsonException or InvalidOperationException || (failure is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            LogFailure(failure.Message);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mission runner: {Message}")]
    private partial void LogFailure(string message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The control plane did not accept the dossier of mission {MissionId}")]
    private partial void LogRefused(string missionId);
}
