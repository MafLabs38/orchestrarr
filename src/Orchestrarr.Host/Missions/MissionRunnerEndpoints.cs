using Orchestrarr.Core.Approvals;
using Microsoft.AspNetCore.Mvc;
using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Machines;
using Orchestrarr.Core.Metrics;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.Tasks;
using Orchestrarr.Host.Live;
using Orchestrarr.Host.Tasks;

namespace Orchestrarr.Host.Missions;

/// <summary>What a mission shows while it runs: the lines the runner reported, in the order they came. Kept in memory (the dossier is the record), bounded in lines per mission and in missions kept.</summary>
public sealed class MissionProgress(TimeProvider time)
{
    private const int MaxLines = 300;
    private const int MaxMissions = 200;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<string>> _lines = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _order = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Line, DateTimeOffset At)> _last = new(StringComparer.Ordinal);

    /// <summary>The last thing a mission reported and when: what a person reads to tell a mission that works from one that has gone quiet.</summary>
    public (string? Line, DateTimeOffset? At) LastNews(string missionId) => _last.TryGetValue(missionId, out var last) ? (last.Line, last.At) : (null, null);

    public void Add(string missionId, string line)
    {
        if (!_lines.TryGetValue(missionId, out var list))
        {
            var added = new List<string>();
            list = _lines.GetOrAdd(missionId, added);
            if (ReferenceEquals(list, added))
            {
                _order.Enqueue(missionId);
                // The oldest missions are forgotten first: what a screen shows of an old mission is its dossier, not these lines
                while (_lines.Count > MaxMissions && _order.TryDequeue(out var oldest))
                {
                    _lines.TryRemove(oldest, out _);
                    _last.TryRemove(oldest, out _);
                    _heard.TryRemove(oldest, out _);
                }
            }
        }
        var shown = line.Length > 500 ? line[..500] : line;
        _last[missionId] = (shown, time.GetUtcNow());
        lock (list)
        {
            list.Add($"{time.GetUtcNow():HH:mm:ss} {shown}");
            if (list.Count > MaxLines)
            {
                list.RemoveAt(0);
            }
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, string? Machine)> _offered = new(StringComparer.Ordinal);

    /// <summary>How long a mission that was offered to a lane is not offered to another while it has not started: a claim is answered in a moment, a lane that was offered a mission starts it at once.</summary>
    public static readonly TimeSpan OfferHolds = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Whether the mission was offered to another lane a moment ago and has not started: with several lanes asking at once, a mission goes to one of them. The lane of a machine that asks again for the mission it was offered gets it again
    /// (a runner that restarted before it could start it); the lanes of the Git world have no machine to tell them apart, so none of them does.
    /// </summary>
    public bool RecentlyOffered(string missionId, string? machine) =>
        _offered.TryGetValue(missionId, out var offer) && time.GetUtcNow() - offer.At < OfferHolds && (machine is null || !string.Equals(machine, offer.Machine, StringComparison.OrdinalIgnoreCase));

    private readonly Lock _claimGate = new();

    /// <summary>The lanes of a runner claim at the same time: choosing a mission, taking its machine and noting that it was offered are one step, with no other claim in between (one control-plane process, ADR 0053).</summary>
    public T Claiming<T>(Func<T> claim)
    {
        lock (_claimGate)
        {
            return claim();
        }
    }

    public void Offered(string missionId, string? machine)
    {
        var now = time.GetUtcNow();
        _offered[missionId] = (now, machine);
        // Old entries are forgotten with the lines of old missions: only a mission that is still waiting is of interest
        if (_offered.Count > MaxMissions)
        {
            foreach (var old in _offered.Where(pair => now - pair.Value.At > OfferHolds).Select(pair => pair.Key).ToList())
            {
                _offered.TryRemove(old, out _);
            }
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _remarks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _reworked = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _resumed = new(StringComparer.Ordinal);

    /// <summary>How many times a mission whose work stopped with nothing handed over is offered again, for one lifetime of the control plane (the count is not kept across a start): a work that stops each time is
    /// left to the sweep, which ends it when its mandate expires, and that expiry bounds it in every case.</summary>
    public const int ResumesAllowed = 2;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _heard = new(StringComparer.Ordinal);
    private readonly DateTimeOffset _since = time.GetUtcNow();

    /// <summary>How long a runner may say nothing of a mission it works on: it calls about it every few seconds, and the longest answer it waits for takes five minutes.</summary>
    public static readonly TimeSpan SilenceAllowed = TimeSpan.FromMinutes(10);

    /// <summary>The runner of the mission called about it.</summary>
    public void Heard(string missionId) => _heard[missionId] = time.GetUtcNow();

    /// <summary>Whether nothing was heard of the mission for too long: nobody works on it. After a start of the control plane, the silence counts from that start, so that a runner that works has the time to call.</summary>
    public bool GoneSilent(string missionId) => time.GetUtcNow() - _heard.GetValueOrDefault(missionId, _since) >= SilenceAllowed;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _handOvers = new(StringComparer.Ordinal);

    /// <summary>One hand-over of a mission at a time, until the answer is disposed: a runner that gave up waiting sends the same dossier again while the first is still being judged, and the second must find what the first did.</summary>
    public async Task<IDisposable> HandOverTurnAsync(string missionId, CancellationToken cancellationToken)
    {
        var gate = _handOvers.GetOrAdd(missionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Turn(gate);
    }

    private sealed class Turn(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    /// <summary>Whether a mission whose work stopped with nothing handed over may be offered again (it does not count it).</summary>
    public bool CanResume(string missionId)
    {
        lock (_resumed)
        {
            return _resumed.GetValueOrDefault(missionId) < ResumesAllowed;
        }
    }

    /// <summary>A mission whose work stopped with nothing handed over was offered again.</summary>
    public void Resumed(string missionId)
    {
        lock (_resumed)
        {
            _resumed[missionId] = _resumed.GetValueOrDefault(missionId) + 1;
        }
    }

    /// <summary>What the controller asked to be done again when it sent a mission back (kept with the lines: the dossier is the record, this is only what the next pass of the runner is told).</summary>
    /// <summary>What a remark of a send-back may hold: enough for the report of a red pipeline, which is a list of findings.</summary>
    public const int MaxRemarkChars = 5000;

    public void Remark(string missionId, string remarks) => _remarks[missionId] = remarks.Length > MaxRemarkChars ? remarks[..MaxRemarkChars] : remarks;

    public string? RemarksOf(string missionId) => _remarks.GetValueOrDefault(missionId);

    /// <summary>Whether the rework for this send-back was already handed out (it does not hand it out).</summary>
    public bool WasOffered(string missionId, int sendBacks)
    {
        lock (_reworked)
        {
            return _reworked.GetValueOrDefault(missionId) >= sendBacks;
        }
    }

    /// <summary>Whether a mission that was sent back for the <paramref name="sendBacks"/>th time has already been offered for another pass: it is offered once for each send-back.</summary>
    public bool TakeRework(string missionId, int sendBacks)
    {
        lock (_reworked)
        {
            if (_reworked.GetValueOrDefault(missionId) >= sendBacks)
            {
                return false;
            }
            _reworked[missionId] = sendBacks;
            return true;
        }
    }

    public IReadOnlyList<string> Lines(string missionId)
    {
        if (!_lines.TryGetValue(missionId, out var list))
        {
            return [];
        }
        lock (list)
        {
            return [.. list];
        }
    }
}

/// <summary>
/// The routes of a runner that serves missions (ADR 0031, 0033), under the token of the runner like the others: it asks for a mission of its own, says that it started, reports what it does and hands the dossier over.
/// A mission is a runner's only if its mandate names that runner, whatever the runner asks.
/// </summary>
internal static partial class MissionRunnerEndpoints
{

    public static void MapMissionRunnerRoutes(this RouteGroupBuilder group, Func<HttpContext, string> runnerName)
    {
        // Every call of a runner about a mission of its own, the acts included (they are mapped on this group), is its sign of life: what tells a mission that is worked on from one that was dropped
        group.AddEndpointFilter(async (invocation, next) =>
        {
            var http = invocation.HttpContext;
            if (http.Request.RouteValues.TryGetValue("id", out var value) && value is string id && Owns(id, runnerName(http), http.RequestServices.GetRequiredService<IMissionStore>(), http.RequestServices.GetRequiredService<IMandateLedger>()))
            {
                http.RequestServices.GetRequiredService<MissionProgress>().Heard(id);
            }
            return await next(invocation);
        });

        group.MapPost("/missions/claim", async (ClaimRequest? request, string? world, string? machine, HttpContext context) =>
        {
            var desk = ClaimDesk.Of(context.RequestServices);
            var name = runnerName(context);
            if (request?.Hello is { } hello)
            {
                // A runner of missions is seen like the others: what it accepts decides what the table offers
                context.RequestServices.GetRequiredService<RunnerRegistry>().Seen(name, hello);
            }
            // The lanes of a runner ask at the same time: choosing a mission, taking its machine and noting that it was offered are one step, so that a mission goes to one lane
            var claimed = desk.Progress.Claiming(() => Claim(desk, world, machine, name));
            // The source of findings is asked outside the gate: it may be slow, and no other lane waits for it
            return Results.Ok(new MissionClaimResponse(claimed is null ? null : await WithOpenFlawsAsync(claimed, desk.Problems, context.RequestServices.GetRequiredService<IDependencyFindings>())));
        });

        group.MapPost("/missions/{id}/started", async (string id, HttpContext context, IMissionStore missions, IMandateLedger mandates, ProblemConductor conductor, ILiveNotifier live, CancellationToken ct) =>
        {
            if (!Owns(id, runnerName(context), missions, mandates))
            {
                return Results.NotFound();
            }
            var result = await conductor.StartedAsync(id, ct);
            live.Publish(LiveTopics.Missions, id);
            return result.Ok ? Results.Ok() : Results.Conflict(new { error = result.Refusal });
        });

        group.MapPost("/missions/{id}/progress", (string id, MissionProgressRequest request, HttpContext context, IMissionStore missions, IMandateLedger mandates, MissionProgress progress, ILiveNotifier live) =>
        {
            if (!Owns(id, runnerName(context), missions, mandates) || string.IsNullOrWhiteSpace(request.Line) || missions.Get(id) is not { State: MissionState.Mandated or MissionState.Running })
            {
                return Results.NotFound();
            }
            progress.Add(id, request.Line);
            live.Publish(LiveTopics.Missions, id);
            return Results.Ok();
        });

        // A step of the runner's work begins or ends (ADR 0100): the time is the control plane's own, so that the clocks of two machines are never compared
        group.MapPost("/missions/{id}/steps", (string id, MissionStepRequest request, HttpContext context, RunnerStepReports reports) => reports.Accept(id, runnerName(context), request));

        group.MapPost("/missions/{id}/handover", async (string id, MissionHandOver request, HttpContext context, IMissionStore missions, IMandateLedger mandates, IProblemStore problems, ProblemConductor conductor, BotPullRequests bots, RepairRegistry? repairs, IBranchSource branches, IDefaultBranchSource defaults, IExposedSecrets secrets, ILiveNotifier live, [FromServices] FrameReadings? frames, IDossierStore dossiers, MissionProgress progress, CancellationToken ct) =>
        {
            if (!Owns(id, runnerName(context), missions, mandates) || string.IsNullOrWhiteSpace(request.Claim) || string.IsNullOrWhiteSpace(request.WhatChangedAndWhy))
            {
                return Results.NotFound();
            }
            // Only a mission that waits for a hand-over takes one, and one at a time: what follows records the branch of the agent and forgets the pull request the gateway opened for the last one, so a dossier sent
            // again (the runner gave up waiting for the answer) would undo what the first one led to
            using var turn = await progress.HandOverTurnAsync(id, ct);
            if (missions.Get(id) is { State: not MissionState.Running })
            {
                // Sent again for a mission that is past it: the same dossier is acknowledged, another one is refused
                return IsSentAgain(dossiers.Get(id), request) ? Results.Ok() : Results.Conflict(new { error = "the mission does not wait for a hand-over" });
            }
            // What is masked of an exposed secret in what the worker wrote (ADR 0061): read with the branch below; nothing for any other problem
            var redaction = SecretRedaction.None;
            // A sign that the change the agent pushed may have sent out a secret that the CI gives to its branch (ADR 0065): the CI already ran it, so the problem goes to the maintainer, whatever else is said of the change
            ExposureSign? exposure = null;
            IReadOnlyList<LotMember>? lotKept = null;
            // The branch of a free agent that says it has finished (ADR 0048): the control plane reads it on the forge, at the commit named, and keeps what it read. What the runner or the agent says of it is a claim
            if (request.Branch is { Length: > 0 } branch)
            {
                var staged = missions.Get(id);
                var entry = staged is null ? null : problems.Get(staged.ProblemId)?.Entry;
                if (staged is not { World: World.Staging } || repairs is null || entry is not { Repositories.Count: 1 })
                {
                    return Results.Json(new { error = "only the staging world hands over a branch" }, statusCode: StatusCodes.Status409Conflict);
                }
                if (!AgentBranch.Belongs(branch, staged.ProblemId) || request.Commit is not { } pushed || !CommitShape().IsMatch(pushed))
                {
                    return Results.Json(new { error = "the branch or the commit it finished at is not well formed" }, statusCode: StatusCodes.Status409Conflict);
                }
                var repository = entry.Repositories[0];
                // What the control plane cannot accept is **not lost**: the dossier is kept with the reason as an open point, no branch is kept, and the controller (and the maintainer, on the Missions screen) read it and send the work back
                string? refused = null;
                // What the agent says of each pull request of a lot, read once (ADR 0109)
                var lotAnswer = entry.IsLot ? LotAnswer.Parse(request.OpenPoints ?? []) : null;
                var (atCommit, change) = await RepairBase.ReadBranchAsync(branches, defaults, repository, branch, pushed, ct);
                if (change is not null)
                {
                    redaction = await RedactionOfAsync(entry, repository, change, secrets, ct);
                    exposure = await ExposureOfAsync(frames, repository, pushed, change, ct);
                }
                if (!atCommit)
                {
                    refused = "the branch is not at the commit it was said to finish at, or cannot be read on the forge";
                }
                else if (exposure is not null)
                {
                    refused = exposure.Reason;
                }
                else if (change is null)
                {
                    refused = "the change cannot be read on the forge";
                }
                // An exposed secret whose places the source no longer names is not judged: the refusal by code needs them (ADR 0061)
                else if (redaction.Unplaced)
                {
                    refused = "the places of the exposed secret cannot be read again: the change is not judged without them";
                }
                else if (await RepairBase.WorkflowsAsync(branches, repository, change, pushed, ct) is var (before, after) && PolicyRefusalOf(entry, staged.Frame.ForbiddenPaths, change, before, after, RegistriesOf(context, entry)) is { } policy)
                {
                    refused = policy;
                }
                // An exposed secret (ADR 0061): a change that writes the value again is refused by the control plane, whatever the controller would say
                else if (redaction.WrittenAgain(change) is { } again)
                {
                    refused = again;
                }
                // A lot (ADR 0109): the agent says what became of each pull request it was given, and the control plane holds it to that: a branch whose answer leaves one out is sent back
                else if (lotAnswer?.Refusal(entry.Members!) is { } unanswered)
                {
                    refused = unanswered;
                }
                // A pull request that the agent kept must still be the bot's, as it was ticked: one that was merged, closed by a person or moved by someone other than its bot is not in the lot (the check of ADR 0055 that a lot has no entry-level pull request to apply)
                else if (lotAnswer is not null && await LotMemberRefusalAsync(entry, lotAnswer, bots, ct) is { } moved)
                {
                    refused = moved;
                }
                else
                {
                    // What is shown to the controller is what the forge says, not what the agent or the runner wrote about it
                    var seen = entry.PullRequest is not null && entry.HeadSha is { Length: > 0 } head ? head : null;
                    var started = seen is null ? null : await RepairBase.ReadPullRequestAsync(branches, defaults, repository, seen, ct);
                    var asItStarted = started is null ? "it could not be read" : ChangePolicy.Reading(started, redaction);
                    repairs.KeepBranch(staged.ProblemId, seen ?? change.MergeBase, new PendingBranch(branch, pushed, [.. change.Files.Select(file => file.Path)], ChangePolicy.Reading(change, redaction, ChangePolicy.Observations(change, before, after)),
                        seen is null ? null : asItStarted));
                    // A lot is what the agent kept of it: a pull request it dropped goes back to the table as it was, and is no part of what is merged (ADR 0109); the conductor saves it once the handover is accepted
                    lotKept = lotAnswer?.KeptOf(entry.Members!);
                }
                if (refused is not null)
                {
                    repairs.Forget(staged.ProblemId);
                    var note = $"The control plane did not accept the branch {branch}: {refused}.";
                    request = request with { WhatChangedAndWhy = $"{note} {request.WhatChangedAndWhy}", OpenPoints = [.. request.OpenPoints ?? [], note], Commit = null };
                }
            }
            else if (repairs is not null && missions.Get(id) is { World: World.Staging } staged)
            {
                // A staging pass that repaired nothing is the last word on the problem: a repair that an earlier pass held is not the one that this pass proved
                repairs.Forget(staged.ProblemId);
            }
            // The worker's own text is masked too: it read the file that holds the value (ADR 0061)
            var dossier = new Dossier(id, Cut(redaction.Mask(request.Claim)), Cut(redaction.Mask(request.WhatChangedAndWhy)), Bounded(request.EvidenceDigests), Bounded(request.OpenPoints?.Select(redaction.Mask).ToList()), request.Complex,
                request.ComplexReason is null ? null : Cut(redaction.Mask(request.ComplexReason)), request.Commit is { } commit && CommitShape().IsMatch(commit) ? commit : null,
                string.IsNullOrWhiteSpace(request.PipelineJustification) ? null : Cut(redaction.Mask(request.PipelineJustification)),
                // What the agent found beside its task is its own text: masked like the rest, few and short (ADR 0079)
                Bounded(request.Findings?.Where(finding => !string.IsNullOrWhiteSpace(finding)).Take(MaxFindings).Select(redaction.Mask).ToList()));
            var result = await conductor.HandOverAsync(id, dossier, ct, lotKept);
            if (result.Ok && exposure is not null)
            {
                result = await conductor.EscalateSuspectedExposureAsync(id, exposure, ct);
                live.Publish(LiveTopics.Status);
            }
            if (result.Ok && dossier.Findings is { Count: > 0 })
            {
                // The bell tells the findings as they are written, not at its next reading
                live.Publish(LiveTopics.Status);
            }
            live.Publish(LiveTopics.Missions, id);
            return result.Ok ? Results.Ok() : Results.Conflict(new { error = result.Refusal });
        });
    }

    // The dossier that the control plane holds already, which the runner took for lost: the same evidence, and the same commit unless the control plane kept none (it refused the branch)
    private static bool IsSentAgain(Dossier? held, MissionHandOver request) => held is not null && (held.Commit is null || held.Commit == request.Commit) && held.EvidenceDigests.SequenceEqual(Bounded(request.EvidenceDigests), StringComparer.Ordinal);

    // The secrets that the CI gives to the agent's branches are read on the frame of the repository, the pushed commit's workflows included (they ran on the push); with no reader of the frame, every secret may be given
    private static async Task<ExposureSign?> ExposureOfAsync(FrameReadings? frames, string repository, string pushed, BranchChange change, CancellationToken ct)
    {
        var frame = frames is null ? RepositoryFrame.Unknown("no reader of the frame") : await frames.ReadAsync(repository, pushed, ct);
        return SecretExposure.Sign(change, SecretExposure.Given(frame));
    }

    /// <summary>
    /// The mission to offer first among those that could be: the more urgent problem first (a release that failed goes ahead of the normal ones, ADR 0050), then the later worlds (what is on its way to production is finished
    /// before something new is started), then the order of the line (the rank in the route, then the oldest problem, ADR 0055: a runtime that has waited longest is not overtaken by an update that came later), then the
    /// identifier. A mission whose problem is unknown goes last. A running mission is never taken from its runner for it.
    /// </summary>
    internal static Mission? FirstNext(this IEnumerable<Mission> candidates, IProblemStore problems)
    {
        var list = candidates.ToList();
        var runs = problems.GetMany([.. list.Select(candidate => candidate.ProblemId)]);
        return list.OrderByDescending(candidate => runs.TryGetValue(candidate.ProblemId, out var run) ? run.Priority : FlowPriority.Lowest)
            .ThenByDescending(candidate => candidate.World)
            .ThenBy(candidate => runs.TryGetValue(candidate.ProblemId, out var run) ? RouteRank.Of(run.Entry) : RouteRank.Other)
            .ThenBy(candidate => runs.TryGetValue(candidate.ProblemId, out var run) ? run.StartedAt : DateTimeOffset.MaxValue)
            .ThenBy(candidate => candidate.Id, StringComparer.Ordinal).FirstOrDefault();
    }

    // What choosing a mission reads and writes
    private sealed record ClaimDesk(IMissionStore Missions, IMandateLedger Mandates, IProblemStore Problems, ProblemConductor Conductor, IDossierStore Dossiers, MissionProgress Progress, TimeProvider Time, IServiceProvider Services)
    {
        public static ClaimDesk Of(IServiceProvider services) => new(services.GetRequiredService<IMissionStore>(), services.GetRequiredService<IMandateLedger>(), services.GetRequiredService<IProblemStore>(),
            services.GetRequiredService<ProblemConductor>(), services.GetRequiredService<IDossierStore>(), services.GetRequiredService<MissionProgress>(), services.GetRequiredService<TimeProvider>(), services);

        public MachinePool? Pool => Services.GetService<MachinePool>();
        public RepairRegistry? Repairs => Services.GetService<RepairRegistry>();
        public IApplicationCatalog Catalog => Services.GetRequiredService<IApplicationCatalog>();
    }

    // Choosing a mission, taking the lease of its machine and noting that it was offered: one step, under the gate of the claims
    private static ClaimedMission? Claim(ClaimDesk desk, string? world, string? machine, string name)
    {
        var mission = NextToOffer(desk, world, machine, name);
        if (mission is null || MandateOf(mission, desk.Mandates) is not { } mandate || desk.Problems.Get(mission.ProblemId)?.Entry is not { Repositories.Count: 1 } entry)
        {
            return null;
        }
        // A mission of a world that works on a lab machine is claimed with a lease on its machine (ADR 0047): one holder, and only an Idle machine. No machine free, the mission waits
        var description = desk.Catalog.Find($"repository:{entry.Repositories[0]}");
        // A release by the forge (a release branch is declared, ADR 0098) is worked through the forge: it holds no machine, and waits for none
        var takesMachine = TakesMachine(mission.World, description);
        var leaseTaken = false;
        if (takesMachine && desk.Pool is { } pool)
        {
            var (leased, taken) = MachineEndpoints.TryLeaseFor(pool, desk.Services.GetRequiredService<MissionsOptions>(), machine, name, mission);
            if (!leased)
            {
                return null;
            }
            leaseTaken = taken;
        }
        var rework = mission.State == MissionState.Running;
        // A running mission is offered for the pass its send-back asks for, or, when that pass was already handed out, because its work stopped with nothing handed over
        var resumed = rework && !IsReworkDue(mission, desk.Dossiers, desk.Progress, desk.Time);
        if (rework && !resumed && !desk.Progress.TakeRework(mission.Id, mission.Passes))
        {
            // Nothing is offered after all: a lease that was just taken is given back (one that the mission already held is not touched: its runner is working on it)
            if (leaseTaken && machine is not null)
            {
                desk.Pool?.Release(machine, mission.Id, "the claim offered nothing");
            }
            return null;
        }
        NoteOffered(desk.Progress, mission.Id, machine, rework, resumed);
        return Describe(desk, mission, mandate, entry, description, takesMachine ? machine : null, resumed);
    }

    // A mission is offered when its mandate has just been issued, or when the controller sent it back after a dossier (once for each send-back): the same mandate goes on with the remarks
    private static Mission? NextToOffer(ClaimDesk desk, string? world, string? machine, string name)
    {
        var pool = desk.Pool;
        var catalog = desk.Catalog;
        var stop = desk.Services.GetService<IStopSignal>();
        return desk.Missions.Open()
            .Where(candidate => (candidate.State == MissionState.Mandated && !desk.Progress.RecentlyOffered(candidate.Id, machine)) || IsReworkDue(candidate, desk.Dossiers, desk.Progress, desk.Time) || IsInterrupted(candidate, pool, stop, catalog, desk.Problems, desk.Dossiers, desk.Progress))
            .Where(candidate => IsForRunner(candidate, desk, name))
            .Where(candidate => world is null || string.Equals(candidate.World.ToString(), world, StringComparison.OrdinalIgnoreCase))
            .Where(candidate => IsItsTurn(candidate, desk.Problems))
            .FirstNext(desk.Problems);
    }

    private static bool IsForRunner(Mission candidate, ClaimDesk desk, string name) =>
        MandateOf(candidate, desk.Mandates) is { } offered && offered.RunnerId == name && offered.ExpiresAt > desk.Time.GetUtcNow();

    private static void NoteOffered(MissionProgress progress, string missionId, string? machine, bool rework, bool resumed)
    {
        if (resumed)
        {
            progress.Resumed(missionId);
        }
        if (!rework)
        {
            progress.Offered(missionId, machine);
        }
        progress.Heard(missionId);
    }

    private static ClaimedMission Describe(ClaimDesk desk, Mission mission, Mandate mandate, PlanEntry entry, ApplicationDescription? description, string? machine, bool resumed)
    {
        var rework = mission.State == MissionState.Running;
        var repairs = desk.Repairs;
        var current = repairs?.Effective(mission.ProblemId, entry);
        return new ClaimedMission(mission.Id, mission.ProblemId, mission.ApplicationId, mission.World.ToString(), mission.Objective, entry.Repositories[0], current?.Number ?? entry.PullRequest, current?.Head ?? entry.HeadSha,
            mandate.ExpiresAt, [.. mandate.Acts.Select(act => act.ToString())], desk.Conductor.AcceptedCommit(mission.Id) ?? entry.HeadSha, rework, rework ? desk.Progress.RemarksOf(mission.Id) : null, repairs?.FixOf(mission.ProblemId) is not null ? entry.PullRequest : null, mission.Instruction, machine,
            // The description of the repository says whether the application is proved as its whole stack in staging (ADR 0066): what is not declared is proved by its tests alone, as before
            WholeStack: description?.WholeStackInStaging == true,
            // What the repository declares to be run around its deployment (CASE-18, CASE-12): only the release world reads it, and only the description of the maintainer can hold it
            Declared: mission.World == World.Release ? description?.Declared : null, Resumed: resumed,
            // What the earlier tries of the problem came to (ADR 0106): the worker of the staging world is told, so that a new try does not make again what was sent back
            EarlierTries: mission.World == World.Staging ? EarlierTriesReader.Of(desk.Services.GetService<IAuditLog>(), desk.Missions, mission.ProblemId) : null,
            // The pull requests that the staging world brings into one branch when the problem is a lot of them (ADR 0109): the runner tells the agent which, as data
            Members: mission.World == World.Staging && entry.IsLot ? entry.Members : null,
            // This pass is the one that a fault of the infrastructure asked for (ADR 0110): the runner says so, instead of saying that the controller sent the work back
            AfterFault: rework && !resumed && mission.NotBefore is not null);
    }

    // No cancellation token: the mission is already offered, and the source bounds its own wait
    private static async Task<ClaimedMission> WithOpenFlawsAsync(ClaimedMission claimed, IProblemStore problems, IDependencyFindings findings) =>
        claimed with { OpenFindings = await OpenFlaws.ReadAsync(problems.Get(claimed.ProblemId)?.Entry, Enum.Parse<World>(claimed.World), findings, CancellationToken.None) };

    /// <summary>Whether a mission of this world works on a lab machine: the staging world does, the release world does unless the repository is released on the forge, through its release branch (ADR 0098) or by its merge (ADR 0119), which needs no machine.</summary>
    internal static bool TakesMachine(World world, ApplicationDescription? description) =>
        world == World.Staging || (world == World.Release && description?.ReleasedOnTheForge != true);

    // Sent back by the controller, or taken up again after a fault of the infrastructure (ADR 0110): both are another pass of the same mission
    private static bool IsSentBack(Mission candidate, IDossierStore dossiers) => candidate.State == MissionState.Running && candidate.Passes > 0 && dossiers.Get(candidate.Id) is not null;

    // The pass that a send-back asks for has not been handed out yet
    private static bool IsReworkPending(Mission candidate, IDossierStore dossiers, MissionProgress progress) => IsSentBack(candidate, dossiers) && !progress.WasOffered(candidate.Id, candidate.Passes);

    // ... and the moment before which it is not taken up again has passed (a fault of the infrastructure is not mended by asking at once)
    private static bool IsReworkDue(Mission candidate, IDossierStore dossiers, MissionProgress progress, TimeProvider time) =>
        IsReworkPending(candidate, dossiers, progress) && (candidate.NotBefore is not { } notBefore || notBefore <= time.GetUtcNow());

    // A running mission whose work stopped with nothing handed over, so that no runner works on it. It is offered again, a few times, rather than holding the line of its repository until its mandate expires. In a world that
    // works on a lab machine, that is a mission no machine holds any more (the control plane started again and put its machines to qualify, or the lease expired because its runner gave no sign of life); in the others (the
    // Git world, a release by a branch), which hold no machine, one the runner has said nothing of for a while (its work died on an error). Never while the global stop is engaged: a work that the stop cut is in the same
    // state, and the sweep ends it at its next pass (a stop released before that pass lets it be taken up)
    private static bool IsInterrupted(Mission candidate, MachinePool? pool, IStopSignal? stop, IApplicationCatalog catalog, IProblemStore problems, IDossierStore dossiers, MissionProgress progress) =>
        candidate.State == MissionState.Running && stop is not { Engaged: true } && !IsReworkPending(candidate, dossiers, progress) && progress.CanResume(candidate.Id)
        && problems.Get(candidate.ProblemId)?.Entry is { Repositories.Count: 1 } entry
        && (TakesMachine(candidate.World, catalog.Find($"repository:{entry.Repositories[0]}"))
            ? pool is not null && !pool.All().Any(held => held.State == MachineState.InProcess && string.Equals(held.MissionId, candidate.Id, StringComparison.Ordinal))
            : progress.GoneSilent(candidate.Id));

    // One problem at a time on one repository (FR-MIS-6): a mission is offered only when its problem is the oldest of those in progress on its repository, so that what was proved in staging is what is merged and deployed. The priority does not enter here: it changes while a problem runs, and the turn of a repository must not change under a change that is half way to production (ADR 0050)
    internal static bool IsItsTurn(Mission candidate, IProblemStore problems)
    {
        if (problems.Get(candidate.ProblemId) is not { Entry.Repositories.Count: 1 } run)
        {
            return false;
        }
        var repository = run.Entry.Repositories[0];
        var oldest = problems.InProgress().Where(other => other.Entry.Repositories.Count == 1 && string.Equals(other.Entry.Repositories[0], repository, StringComparison.Ordinal))
            .OrderBy(other => other.StartedAt).ThenBy(other => other.ProblemId, StringComparer.Ordinal).FirstOrDefault();
        return oldest is null || string.Equals(oldest.ProblemId, candidate.ProblemId, StringComparison.Ordinal);
    }

    // What a runner may put in a dossier is bounded here as it is in the prompt of the controller: a runner that is not trusted cannot fill the store
    internal const int MaxListed = 44;
    // The controller reads a field of the dossier up to 4000 characters: the agent's account of why it changed what it changed must reach it whole (ADR 0106)
    private const int MaxTextLength = 4000;
    private const int MaxItemLength = 2000;

    // What the policy refuses of a branch: the creation of a pipeline carries new files only, where a pipeline lives (ADR 0071); any other operation reads its change as before
    internal static string? PolicyRefusalOf(PlanEntry entry, IEnumerable<string> forbidden, BranchChange change, IReadOnlyDictionary<string, string?> before, IReadOnlyDictionary<string, string?> after, IReadOnlyList<string>? registries = null) =>
        ChangePolicy.Refusal(change, forbidden, before, after, PipelineChanges.CreatesPipeline(entry) ? PipelineChanges.NewPipelinePaths : null, registries);

    // What a kept member of a lot still has to be (ADR 0109): the same judgment as a pull request that waits for its turn, read on the forge now. A pull request that is merged, closed by a person, or that someone other than its bot pushed to, is refused.
    // One that its bot made again, or closed because the base already holds it, is not a reason to refuse the lot
    internal static async Task<string?> LotMemberRefusalAsync(PlanEntry entry, LotAnswer answer, BotPullRequests bots, CancellationToken cancellationToken)
    {
        // A member that has no pull request has nothing to be read on the forge here: the change of the agent is what solves it
        foreach (var member in answer.KeptOf(entry.Members!).Where(member => member.PullRequest is not null))
        {
            var verdict = await bots.JudgeAsync(entry with { PullRequest = member.PullRequest, HeadSha = member.HeadSha, Members = null }, cancellationToken, waitForMergeState: false, unreadIsLeft: true);
            if (verdict.Kind == Freshness.Left)
            {
                return $"pull request {member.Label} cannot be in the lot: {verdict.Reason}";
            }
        }
        return null;
    }

    // The registries that the maintainer declared for the repository, besides those of the ecosystems (ADR 0084)
    internal static IReadOnlyList<string>? RegistriesOf(HttpContext context, PlanEntry entry) =>
        entry.Repositories.Count == 1 ? context.RequestServices.GetRequiredService<IApplicationCatalog>().Find($"repository:{entry.Repositories[0]}")?.Registries : null;

    // What is hidden of the change of an exposed secret, from the places the source names again now; nothing for any other problem (ADR 0061)
    internal static async Task<SecretRedaction> RedactionOfAsync(PlanEntry entry, string repository, BranchChange change, IExposedSecrets secrets, CancellationToken cancellationToken) =>
        entry.Brief?.Kind == nameof(Core.Decisions.ProblemKind.ExposedSecret) ? SecretRedaction.Of(change, await secrets.ReadAsync(repository, cancellationToken)) : SecretRedaction.None;

    // What a runner writes in a dossier is scrubbed of what is shaped like a credential (ADR 0106: the agent quotes the output of its commands as evidence), then bounded
    private static string Cut(string text)
    {
        // Bounded before it is scrubbed, so that a runner cannot make the scrub read without end
        var clean = Orchestrarr.Core.Traces.FileTraceLog.Scrub(text.Length > 2 * MaxTextLength ? text[..(2 * MaxTextLength)] : text);
        return clean.Length > MaxTextLength ? clean[..MaxTextLength] : clean;
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[0-9a-f]{40}$", System.Text.RegularExpressions.RegexOptions.None, 250)]
    private static partial System.Text.RegularExpressions.Regex CommitShape();

    // What an agent may find beside its task, as many as this (ADR 0079): the control plane holds the number, whatever the runner sends
    private const int MaxFindings = 5;

    private static List<string> Bounded(IReadOnlyList<string>? values) =>
        [.. (values ?? []).Take(MaxListed).Select(Orchestrarr.Core.Traces.FileTraceLog.Scrub).Select(value => value.Length > MaxItemLength ? value[..MaxItemLength] : value)];

    private static Mandate? MandateOf(Mission mission, IMandateLedger mandates) => mission.MandateId is { } id ? mandates.Get(id) : null;

    internal static bool Owns(string id, string runner, IMissionStore missions, IMandateLedger mandates) =>
        missions.Get(id) is { } mission && MandateOf(mission, mandates) is { } mandate && mandate.RunnerId == runner;
}
