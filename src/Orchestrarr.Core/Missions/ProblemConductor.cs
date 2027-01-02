using System.Globalization;

namespace Orchestrarr.Core.Missions;

/// <summary>The settings of the conductor: which paths no mission may touch, the bounds of the loop.</summary>
public sealed record ConductorOptions(IReadOnlyList<string> ForbiddenPaths, LoopPolicy Loop)
{
    public static ConductorOptions Default { get; } = new(ForbiddenPathsDefaults.Floor, LoopPolicy.Default);
}

/// <summary>
/// What an operation of the conductor gives back: the new state of the mission, the mandate issued if any, or why it was refused. **Ok false with no mission: nothing happened. Ok false with a mission:
/// a check of the code failed and the mission moved (it was sent back, escalated or ended), the stores were written; when the release did not verify the problem goes back to the first world and the
/// result carries the new mission **and its mandate**: a caller that dispatches on the mandate, not only on Ok, runs it.**
/// </summary>
public sealed record ConductResult(bool Ok, string? Refusal, IReadOnlyList<PreconditionFailure> Failures, Mission? Mission, Mandate? Mandate)
{
    /// <summary>Whether the refusal changed something: the mission moved even though a check failed.</summary>
    public bool Moved => !Ok && Mission is not null;

    public static ConductResult Fail(string refusal, IReadOnlyList<PreconditionFailure>? failures = null) => new(false, refusal, failures ?? [], null, null);

    public static ConductResult Success(Mission mission, Mandate? mandate = null) => new(true, null, [], mission, mandate);

    /// <summary>What the source of the facts showed of the frame of the repository when a problem was not admitted (ADR 0063): which workflow, which setting, what the description lacks. Empty otherwise.</summary>
    public IReadOnlyList<string> FrameReasons { get; init; } = [];

    /// <summary>What the frame of the repository only noted when the problem was admitted (ADR 0063): a plain secret that its CI gives to the branches the agent pushes, accepted. Empty otherwise.</summary>
    public IReadOnlyList<string> FrameNotices { get; init; } = [];
}

/// <summary>What the conductor reaches outside itself: the facts it reads, the runners it names, the audit trail, the clock and the source of identifiers.</summary>
public sealed record ConductorServices(IFactsSource Facts, IRunnerDirectory Runners, IMissionAudit Audit, TimeProvider Time, Func<string> NewId, Applications.IApplicationCatalog Applications, IProblemRestarts? Restarts = null);

/// <summary>
/// Told when a problem starts its work again from a new base (a merge that turned the integration branch red, ADR 0055): what the host keeps of the problem's earlier change (a repair, the pull request that carried it) is about a
/// change that is merged, and is forgotten.
/// </summary>
public interface IProblemRestarts
{
    void Restarted(string problemId);
}

/// <summary>
/// Conducts a problem through the worlds (FUNCTIONAL 4, ADR 0030 to 0032, 0036): it issues the first mandate from the plan **on a proved approval**, applies what the controller decides, issues
/// the next mandate only after the checks of the code, bounds the loop, and ends everything cleanly on a stop, an expiry or a budget. It holds no agent and starts nothing: runners and agents
/// are reached through mandates. Every refusal says why, nothing the controller says can waive a check of the code, **every operation on a problem is serialised**, and **every mandate, decision and
/// end is written to the audit trail**.
/// </summary>
public sealed partial class ProblemConductor(MissionStores stores, PowerSources powers, ConductorServices services, ConductorOptions options, ProblemLocks? problemLocks = null)
{
    private const string RefusedTransition = "refused";
    private readonly IFactsSource facts = services.Facts;
    private readonly IRunnerDirectory runners = services.Runners;
    private readonly IMissionAudit audit = services.Audit;
    private readonly TimeProvider time = services.Time;
    private readonly Func<string> newId = services.NewId;
    private readonly IProblemRestarts? restarts = services.Restarts;
    private readonly IMissionStore missions = stores.Missions;
    private readonly IMandateLedger mandates = stores.Mandates;
    private readonly IProblemStore problems = stores.Problems;
    private readonly IDossierStore dossiers = stores.Dossiers;
    private readonly IMissionUnit unit = stores.Unit;
    private readonly IApprovalSource approvals = powers.Approvals;
    private readonly IGrantSource grants = powers.Grants;
    private readonly IStopSignal stop = powers.Stop;
    private readonly ProblemLocks locks = problemLocks ?? new ProblemLocks();

    /// <summary>The acts a world lists in its mandates: the ones that have consequences outside the workspace.</summary>
    public static IReadOnlyList<GatedAct> ActsOf(World world) => WorldActs.Of(world);

    /// <summary>
    /// The highest world the powers reach **now**: the lowest of what the plan entry asked, what the maintainer's approval says and the grant of the application read at this moment (D-10, D-11, D-53). Null: no power.
    /// </summary>
    private World? HighestNow(PlanEntry entry, Approval approval)
    {
        var approved = entry.MaxWorld < approval.MaxWorld ? entry.MaxWorld : approval.MaxWorld;
        // The plan of the lead can only stop the work earlier than the powers allow, never go further (ADR 0046)
        if (entry.Plan is { Steps.Count: > 0 } plan && plan.Last < approved)
        {
            approved = plan.Last;
        }
        return EffectivePower.Of(approved, grants.MaxWorldFor(entry.ApplicationId));
    }

    // What the lead decided, for the trail of the start: the worlds, in a few words (the audit detail is cut short; the reasons have lines of their own)
    private static string LeadSummary(LeadPlan? plan)
    {
        if (plan is null)
        {
            return string.Empty;
        }
        return Text($"; lead plan {plan.Summary}{(plan.Complex ? ", marked complex" : string.Empty)}");
    }

    // The reasons of the plan and the complexity mark, one line each, so that none is cut with the rest
    private async Task RecordLeadAsync(PlanEntry entry)
    {
        if (entry.Plan is not { } plan)
        {
            return;
        }
        foreach (var reason in plan.Reasons)
        {
            await BestEffortAsync(MissionAuditEvents.LeadPlanned, entry.ProblemId, Text($"reason: {reason}"));
        }
        if (plan.Complex)
        {
            await BestEffortAsync(MissionAuditEvents.LeadPlanned, entry.ProblemId, Text($"marked complex: {plan.ComplexReason ?? "no reason given"}"));
        }
    }

    /// <summary>
    /// The highest world a problem can reach on what the maintainer asked and the grant of its application (the approval is checked when it starts): what the lead is told, so that it plans within what the
    /// conductor will accept. Null: no power.
    /// </summary>
    public World? PowersFor(PlanEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return EffectivePower.Of(entry.MaxWorld, grants.MaxWorldFor(entry.ApplicationId));
    }

    // The highest world the powers reach without the plan of the lead, which is what the plan is checked against (the plan itself narrows HighestNow)
    private World? HighestWithoutPlan(PlanEntry entry, Approval approval) => HighestNow(entry with { Plan = null }, approval);

    // The approval must say at least what the entry asks: the problem, the application, the repositories, the budget (the source of approvals is a port, so what it gives is checked at the door)
    private static bool Covers(Approval approval, PlanEntry entry) =>
        string.Equals(approval.ApplicationId, entry.ApplicationId, StringComparison.Ordinal)
        && string.Equals(approval.ProblemId, entry.ProblemId, StringComparison.Ordinal)
        && entry.Repositories.All(repository => approval.Repositories.Contains(repository, StringComparer.Ordinal))
        && entry.Budget.MaxMinutes <= approval.Budget.MaxMinutes && entry.Budget.MaxAttempts <= approval.Budget.MaxAttempts && entry.Budget.MaxTurns <= approval.Budget.MaxTurns;

    /// <summary>Starts a problem that is in the plan: the stop, the proved approval, the staging gate, the powers, then the first mandate in the first world.</summary>
    public async Task<ConductResult> StartAsync(PlanEntry entry, StagingDeclaration declaration, StagingRequirement requirement, StagingState state, CancellationToken cancellationToken, int priority = FlowPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return await LockedAsync(entry.ProblemId, async () =>
        {
            if (stop.Engaged)
            {
                return ConductResult.Fail("the global stop is engaged");
            }
            if (!OneRepository.Is(entry.Repositories))
            {
                return ConductResult.Fail("a problem is on exactly one repository: a problem on several is as many problems (ADR 0041)");
            }
            var previous = problems.Get(entry.ProblemId);
            // An escalated problem waits for the maintainer: a new approval is his decision, and starts it again (the same approval does not: see below)
            if (previous is { State: ProblemState.InProgress })
            {
                return ConductResult.Fail("the problem is already being worked on");
            }
            if (approvals.For(entry) is not { } approval)
            {
                return ConductResult.Fail("the maintainer's approval of this plan entry is not proved");
            }
            // An approval is for one run: a problem that was stopped, failed or closed is started again only on a new approval (a stop is not undone by calling Start again, nor an old approval brought back after a newer one)
            if ((previous is not null && string.Equals(previous.Approval.Id, approval.Id, StringComparison.Ordinal)) || mandates.CountForApproval(approval.Id) > 0)
            {
                return ConductResult.Fail("this approval was already used by this problem: the maintainer approves again");
            }
            if (!Covers(approval, entry))
            {
                return ConductResult.Fail("the approval does not cover this plan entry");
            }
            var verdict = StagingGate.Decide(declaration, requirement, state);
            if (verdict is not (StagingVerdict.Usable or StagingVerdict.UsableWithNoNet))
            {
                return ConductResult.Fail($"the staging is not usable: {verdict}", [PreconditionFailure.StagingNotUsable]);
            }
            var usesStaging = verdict == StagingVerdict.Usable;
            var first = usesStaging ? World.Staging : World.Git;
            if (HighestNow(entry, approval) is not { } highest || first > highest)
            {
                return ConductResult.Fail("the powers given do not reach the first world: the grant is off until the maintainer enables it");
            }
            // A plan of the lead is checked before anything starts, against the powers as they are now: one that aims further than they reach is cut there, one that fails otherwise is refused, and nothing runs on a default that nobody chose
            var reach = HighestWithoutPlan(entry, approval) ?? highest;
            var proposed = entry.Plan;
            if (proposed is not null)
            {
                entry = entry with { Plan = LeadPlanChecks.CutAt(proposed, reach) };
            }
            if (entry.Plan is not null && LeadPlanChecks.Problems(entry.Plan, first, reach) is { Count: > 0 } refused)
            {
                return ConductResult.Fail($"the plan of the lead is refused: {string.Join("; ", refused)}");
            }
            // The run is kept by Open once the first mandate exists: a start that fails leaves nothing in progress
            // The priority a person gave it in the line goes with it from its first mission (ADR 0056)
            var run = new ProblemRun(entry.ProblemId, entry.ApplicationId, ProblemState.InProgress, time.GetUtcNow(), entry, highest, usesStaging, approval, first, Priority: Math.Clamp(priority, FlowPriority.Lowest, FlowPriority.Highest));
            // The frame of the repository (ADR 0063), read before anything is recorded as started, so that no work is spent on a change that could never be merged
            var frame = await AdmissionFailuresAsync(run, highest, cancellationToken);
            if (frame.Failures.Count > 0)
            {
                // The audit says what decided, as the forge showed it, not only which check failed
                await BestEffortAsync(MissionAuditEvents.ProblemNotAdmitted, entry.ProblemId, Text($"application {entry.ApplicationId}: {string.Join(", ", frame.Failures)}; {string.Join("; ", frame.Reasons)}"));
                // A problem that stops in staging is refused for the reach of its pushed branch alone: no merge was judged, and the words say so
                var what = highest >= World.Git ? "the repository is not admitted to the Git world" : "the repository is not admitted";
                return ConductResult.Fail($"{what}: {string.Join("; ", frame.Failures.Select(FrameRefusal))}", frame.Failures) with { FrameReasons = frame.Reasons };
            }
            if (!await RequiredAsync(MissionAuditEvents.ProblemStarted, entry.ProblemId, Text($"application {entry.ApplicationId}, validated by {entry.Validation.By}, up to {highest}, staging {(usesStaging ? "used" : "declared none")}{LeadSummary(entry.Plan)}"), cancellationToken))
            {
                return ConductResult.Fail("the audit trail cannot be written: no power is granted");
            }
            await RecordLeadAsync(entry);
            if (proposed is not null && LeadPlanChecks.CutNote(proposed, entry.Plan!) is { } cut)
            {
                await BestEffortAsync(MissionAuditEvents.LeadPlanned, entry.ProblemId, cut);
            }
            // What the frame only noted (a plain secret given to the branches the agent pushes, accepted) goes with the first mission, for the screens
            var opened = await OpenAsync(run, first, MandateSource.PlanValidation);
            return opened.Ok ? opened with { FrameNotices = frame.Notices } : opened;
        }, cancellationToken);
    }

    /// <summary>The runner accepted the mandate and the worker started.</summary>
    public async Task<ConductResult> StartedAsync(string missionId, CancellationToken cancellationToken) => await OnMissionAsync(missionId, mission => Task.FromResult(Move(mission, MissionEvent.Started)), cancellationToken);

    /// <summary>The worker claims it is done: the dossier is kept as an untrusted claim and the mission waits for the controller.</summary>
    public async Task<ConductResult> HandOverAsync(string missionId, Dossier dossier, CancellationToken cancellationToken, IReadOnlyList<LotMember>? lotKept = null)
    {
        ArgumentNullException.ThrowIfNull(dossier);
        if (!string.Equals(dossier.MissionId, missionId, StringComparison.Ordinal))
        {
            return ConductResult.Fail("the dossier is for another mission");
        }
        return await OnMissionAsync(missionId, async mission =>
        {
            // The dossier is kept first: a mission never waits for a decision with no dossier
            if (!MissionMachine.Apply(mission, MissionEvent.HandedOver, options.Loop).Allowed)
            {
                return Move(mission, MissionEvent.HandedOver);
            }
            dossiers.Save(dossier);
            var result = Move(mission, MissionEvent.HandedOver);
            if (result.Ok)
            {
                await BestEffortAsync(MissionAuditEvents.MissionHandedOver, missionId, Text($"complex: {dossier.Complex}"));
                // A lot is what the agent kept of it, saved here under the lock of the problem, once the handover is accepted: a pull request that was dropped is a decision to take again (ADR 0109)
                if (lotKept is not null && problems.Get(mission.ProblemId) is { Entry.Members: { } carried } lotRun)
                {
                    problems.Save(lotRun with { Entry = lotRun.Entry with { Members = lotKept } });
                    await BestEffortAsync(MissionAuditEvents.MissionHandedOver, missionId, Text($"lot: kept {string.Join(", ", lotKept.Select(member => member.Label))}; dropped {string.Join(", ", carried.Where(member => lotKept.All(kept => kept.RowId != member.RowId)).Select(member => member.Label))}"));
                }
                foreach (var finding in dossier.Findings ?? [])
                {
                    await BestEffortAsync(MissionAuditEvents.AgentFinding, missionId, finding);
                }
            }
            return result;
        }, cancellationToken);
    }

    /// <summary>Applies the controller's decision on a mission that handed over.</summary>
    public async Task<ConductResult> DecideAsync(string missionId, ControllerDecision decision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(decision);
        return await OnMissionAsync(missionId, async mission =>
        {
            if (mission.State != MissionState.HandingOver)
            {
                return ConductResult.Fail("only a mission that handed over can be decided");
            }
            if (!decision.IsWellFormed)
            {
                return ConductResult.Fail("a decision needs its reasons, and a send-back its remarks");
            }
            if (problems.Get(mission.ProblemId) is not { } run)
            {
                return ConductResult.Fail("the problem of this mission is unknown");
            }
            // What the controller wants the maintainer to read is kept first, whatever becomes of the decision (ADR 0089)
            if (decision.Flag is { } flag)
            {
                await BestEffortAsync(MissionAuditEvents.ControllerFlagged, missionId, flag);
            }
            // A merge that turned the integration branch red is never only sent back or ended: whatever the controller judged, the facts route it, and the problem goes back to staging to fix it forward (ADR 0055)
            if (mission.World == World.Git && decision.Kind is ControllerDecisionKind.SendBack or ControllerDecisionKind.End
                && await ClosingChecksAsync(run, mission, dossiers.Get(mission.Id), cancellationToken) is { } closing && (closing.Contains(PreconditionFailure.IntegrationBranchRedAfterMerge) || closing.Contains(PreconditionFailure.IntegrationBranchRedBeforeMerge)))
            {
                _ = await RequiredAsync(MissionAuditEvents.ControllerDecided, missionId, Text($"{decision.Kind}: {string.Join(" | ", decision.Reasons)}"), cancellationToken);
                return await RouteFailuresAsync(mission, run, closing);
            }
            // What the facts of the proof in staging overrule, whatever the controller decided (ADR 0059): a person judges, never a grant or a send-back on these
            if (StagingOverrule(mission, decision) is { } overruled)
            {
                _ = await RequiredAsync(MissionAuditEvents.ControllerDecided, missionId, Text($"{decision.Kind}, overridden by the code: {overruled.Audit}: {string.Join(" | ", decision.Reasons)}"), cancellationToken);
                return await EscalateAsync(run, mission, overruled.Why);
            }
            // A release is granted only on its runner's word that the deployment and its verification passed, besides the facts: what answers on the health route may be the version before it (CASE-06). A runner that says
            // the release failed takes the loop up again (a failed push, ADR 0040, 0058); a release with no such word is a person's. Only a grant is overruled: an end or an escalation stands
            if (mission.World == World.Release && decision.Kind == ControllerDecisionKind.Grant && !MissionEvidence.ReleaseVerified(dossiers.Get(mission.Id)?.EvidenceDigests, DeclaredAround(run.Entry)))
            {
                var failedStep = MissionEvidence.ReleaseFailureOf(dossiers.Get(mission.Id)?.EvidenceDigests);
                _ = await RequiredAsync(MissionAuditEvents.ControllerDecided, missionId, Text($"{decision.Kind}, overridden by the code: {(failedStep is null ? "the runner does not say that the deployment and its verification passed" : $"the runner says the release failed ({failedStep})")}: {string.Join(" | ", decision.Reasons)}"), cancellationToken);
                return failedStep is null
                    ? await EscalateAsync(run, mission, "the release has no word of its runner that the deployment and its verification passed: a person decides")
                    : await ReleaseJudgedFailedAsync(mission, run, cancellationToken);
            }
            // A send-back is audited with its remarks: the next tries of the problem read them from the trail (ADR 0106)
            var decided = await RequiredAsync(MissionAuditEvents.ControllerDecided, missionId, Orchestrarr.Core.Traces.FileTraceLog.Scrub(Text($"{decision.Kind}{RemarksOf(decision)}: {string.Join(" | ", decision.Reasons)}")), cancellationToken);
            if (!decided && decision.Kind == ControllerDecisionKind.Grant)
            {
                return ConductResult.Fail("the audit trail cannot be written: no power is granted");
            }
            return decision.Kind switch
            {
                ControllerDecisionKind.Grant => await GrantAsync(run, mission, decision, cancellationToken),
                ControllerDecisionKind.SendBack => mission.World == World.Release ? await ReleaseJudgedFailedAsync(mission, run, cancellationToken) : await SendBackAsync(mission, run),
                ControllerDecisionKind.End => await EndAsync(run, mission, MissionEvent.EndedByController, decision.Reasons[0]),
                _ => await EscalateAsync(run, mission, decision.Reasons[0]),
            };
        }, cancellationToken);
    }

    // In staging, one fact of the runner's proof overrules the controller in favour of a person (ADR 0059, ADR 0077): a grant on a change that changed the recipe of the checks (what defines them was replaced or removed, a base that
    // could not be read counting as another recipe: out of proportion with a maintenance, ADR 0055). That a change fails with its unchanged base failing too, or passes where its base failed, are facts the controller reads, not
    // rules: the agent worked in staging like a developer and the controller judges the whole (ADR 0076)
    private (string Audit, string Why)? StagingOverrule(Mission mission, ControllerDecision decision)
    {
        if (mission.World != World.Staging || decision.Kind != ControllerDecisionKind.Grant)
        {
            return null;
        }
        return MissionEvidence.RecipeChanged(dossiers.Get(mission.Id)?.EvidenceDigests)
            ? ("the change changes the recipe of the checks", "the change changes the recipe of the checks (what defines them was replaced or removed): a person judges whether it mends the code or replaces what the checks run")
            : null;
    }

    /// <summary>
    /// Ends a mission that handed over a refusal that no agent mends (a pull request that conflicts with its base, or that moved): **the code ends it, not the controller**, and the trail says so (<c>mission.runner-refused</c>, never
    /// <c>controller.decided</c>). It can only stop work. The problem ends with the mission, like any end, and the next problem of the repository goes on.
    /// </summary>
    public async Task<ConductResult> EndRefusedAsync(string missionId, string reason, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return await OnMissionAsync(missionId, async mission =>
        {
            if (mission.State != MissionState.HandingOver)
            {
                return ConductResult.Fail("only a mission that handed over can be ended on a refusal");
            }
            if (problems.Get(mission.ProblemId) is not { } run)
            {
                return ConductResult.Fail("the problem of this mission is unknown");
            }
            await BestEffortAsync(MissionAuditEvents.RunnerRefused, missionId, Text($"{reason}"));
            return await EndAsync(run, mission, MissionEvent.EndedByController, reason);
        }, cancellationToken);
    }

    /// <summary>
    /// Escalates a mission whose handed-over branch may have sent out a secret that the CI gives to the agent's branch (ADR 0065): **the code stops it, not the controller**, and the maintainer is told which secret to revoke.
    /// The CI ran the push before anything read it, so the remedy is the maintainer's (revoke the secret where it was issued); the problem waits as escalated, and its branch is not kept. It can only stop work.
    /// </summary>
    public async Task<ConductResult> EscalateSuspectedExposureAsync(string missionId, ExposureSign sign, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sign);
        return await OnMissionAsync(missionId, async mission =>
        {
            if (mission.State != MissionState.HandingOver)
            {
                return ConductResult.Fail("only a mission that handed over can be escalated on a suspected exposure");
            }
            if (problems.Get(mission.ProblemId) is not { } run)
            {
                return ConductResult.Fail("the problem of this mission is unknown");
            }
            await BestEffortAsync(MissionAuditEvents.SecretSuspectedExposure, run.ProblemId, Text($"{string.Join(", ", sign.Secrets)} in {sign.Path} ({sign.What})"));
            return await EscalateAsync(run, mission, sign.Reason);
        }, cancellationToken);
    }

    private async Task<ConductResult> GrantAsync(ProblemRun run, Mission mission, ControllerDecision decision, CancellationToken cancellationToken)
    {
        var dossier = dossiers.Get(mission.Id);
        // Complex when the worker says so or when the plan said so (the lead's mark, or the control plane's for a framework out of support, ADR 0062): a person tries the application afterwards
        var complex = (dossier?.Complex ?? false) || run.Entry.Plan?.Complex == true;
        if (mission.World == World.Release)
        {
            // The last world: the controller closes the problem on facts (FR-CTL-9), after the same checks
            return await NotClosableAsync(run, mission, dossier, cancellationToken) ?? await CloseAsync(run, mission, complex, null, "release verified", null);
        }
        // The power is read again here, at every crossing: a grant withdrawn since the start stops the problem (the grant of an application is the maintainer's to give and to take back)
        if (HighestNow(run.Entry, run.Approval) is not { } highest)
        {
            return await EndAsync(run, mission, MissionEvent.EndedByController, "the grant of the application was withdrawn");
        }
        var next = mission.World + 1;
        if (next > highest)
        {
            // The powers given stop here: the problem is done up to the world its powers allow, and says so (a plan validated up to the Git world ends there)
            if (await NotClosableAsync(run, mission, dossier, cancellationToken) is { } refused)
            {
                return refused;
            }
            // The work stopped because the lead planned it so, which is not a limit of the powers: the note says which
            return run.Entry.Plan is { } plan && plan.Last == mission.World
                ? await CloseAsync(run, mission, complex, $"done up to the {mission.World} world, as the lead planned", Text($"stopped as planned at the {mission.World} world"), "done as the lead planned")
                : await CloseAsync(run, mission, complex, $"done up to the {highest} world, the highest that its powers allow", Text($"highest world reached: {highest}"), "done up to the highest world its powers allow");
        }
        var failures = await CheckFactsAsync(run, new FactsCheck(next, mission.Frame, mission.Id, dossier, HasPreviousDossier: dossier is not null, Commit: dossier?.Commit, Issuing: true, new FactsScope()), cancellationToken);
        // The pipeline of the change is not over: nothing failed, so the proof made in this world stands and the grant waits. Sending the mission back would make the worker prove it all again (a staging proof takes minutes)
        // for a result that only needs time; a pipeline that is red is a failed check and goes the way of the others
        if (IsWaiting(failures))
        {
            return ConductResult.Fail(PipelineNotOver, failures);
        }
        if (!ControllerLimits.MayGrant(decision, next, highest, failures))
        {
            return failures.Count > 0 ? await RouteFailuresAsync(mission, run, failures) : ConductResult.Fail("the controller may not grant a world that the plan does not allow");
        }
        var accepted = MissionMachine.Apply(mission, MissionEvent.Granted, options.Loop, complex: complex).Mission ?? mission;
        // The mandate of an accepted mission is withdrawn at once: the power never outlives the work, and the two writes go in together
        string? revoked = null;
        unit.Atomically(() =>
        {
            missions.Save(accepted);
            revoked = RevokeStore(mission);
        });
        await TellRevokedAsync(mission, revoked);
        await BestEffortAsync(MissionAuditEvents.MissionAccepted, mission.Id, Text($"next world {next}"));
        return await OpenAsync(run with { CurrentWorld = next }, next, MandateSource.Controller);
    }

    // What stands in the way of closing the problem on a grant, null when nothing does. Only a grant waits here for a forge that gave no answer: a decision that the code overruled is routed elsewhere and is never applied
    // again as the grant it was
    private async Task<ConductResult?> NotClosableAsync(ProblemRun run, Mission mission, Dossier? dossier, CancellationToken cancellationToken)
    {
        var checks = await ClosingChecksAsync(run, mission, dossier, cancellationToken);
        if (MandatePreconditions.OnlyTheForgeNotRead(checks))
        {
            return ConductResult.Fail(PipelineNotOver, checks);
        }
        return checks.Count > 0 ? await RouteFailuresAsync(mission, run, checks) : null;
    }

    /// <summary>What a grant that waits for the pipeline of the change says: the mission stays handed over, and the same grant is applied again later.</summary>
    public const string PipelineNotOver = "the pipeline of the change is not over, or the forge cannot be read for now: the grant waits";

    // Nothing failed that only time will not settle: a pipeline still running, or a forge that gave no answer
    private static bool IsWaiting(IReadOnlyList<PreconditionFailure> failures) =>
        (failures.Contains(PreconditionFailure.CiResultNotKnown) && MandatePreconditions.OnlyThePipeline(failures))
        || MandatePreconditions.OnlyTheForgeNotRead(failures);

    /// <summary>
    /// Applies again a grant that waited for the pipeline of the change (<see cref="PipelineNotOver"/>). The controller decided once and the trail says so once; this reads the power and the facts again, as any grant does,
    /// and moves the problem if the pipeline is green now, waits again if it is not over, sends the mission back if it is red.
    /// </summary>
    public async Task<ConductResult> ContinueGrantAsync(string missionId, ControllerDecision decision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(decision);
        return await OnMissionAsync(missionId, async mission =>
        {
            if (mission.State != MissionState.HandingOver || decision.Kind != ControllerDecisionKind.Grant || problems.Get(mission.ProblemId) is not { } run)
            {
                return ConductResult.Fail("only a grant that waited, on a mission that handed over, is applied again");
            }
            // A grant only waits after DecideAsync passed what overrules it (the dossier of a handed-over mission does not change): the power and the facts are what is read again
            return await GrantAsync(run, mission, decision, cancellationToken);
        }, cancellationToken);
    }

    /// <summary>The pipeline of the change gave no result in the time that was allowed (a repository with no check, a workflow that never starts): a person decides, and the trail says why, not "time limit".</summary>
    public async Task<ConductResult> PipelineGaveNoResultAsync(string missionId, TimeSpan waited, CancellationToken cancellationToken) =>
        await OnMissionAsync(missionId, async mission =>
            mission.State != MissionState.HandingOver || problems.Get(mission.ProblemId) is not { } run
                ? ConductResult.Fail("only a mission that handed over can be escalated for a pipeline that gave no result")
                : await EscalateAsync(run, mission, $"the pipeline of the change gave no result in {(int)waited.TotalMinutes} minutes (or the forge could not be read): a person decides"), cancellationToken);

    /// <summary>
    /// The Git world said that no pipeline started on the pull request (ADR 0123): the forge showed no check at all on its head. Nothing was merged and no work in staging mends it, so a person decides, and the trail says why.
    /// A claim of the runner: a wrong one costs a question to a person, never a merge.
    /// </summary>
    public async Task<ConductResult> PipelineNeverStartedAsync(string missionId, CancellationToken cancellationToken) =>
        await OnMissionAsync(missionId, async mission =>
            mission.World != World.Git || mission.State != MissionState.HandingOver || problems.Get(mission.ProblemId) is not { } run
                ? ConductResult.Fail("only a mission of the Git world that handed over can be escalated for a pipeline that never started")
                : await EscalateAsync(run, mission, "the Git world reports that no pipeline started on the pull request (no check on its head) and that it merged nothing: the repository runs none for this change, or nothing took its jobs; a person decides"), cancellationToken);

    // The mission is accepted and the problem is closed: the mandate is revoked, the problem says how far it went
    private async Task<ConductResult> CloseAsync(ProblemRun run, Mission mission, bool complex, string? problemNote, string acceptedDetail, string? closedDetail)
    {
        var closed = MissionMachine.Apply(mission, MissionEvent.Granted, options.Loop, complex: complex).Mission ?? mission;
        await SettleAsync(mission, closed, run with { State = ProblemState.Closed, CurrentWorld = null, Note = problemNote, EndedAt = time.GetUtcNow() },
            new AuditLine(MissionAuditEvents.MissionAccepted, mission.Id, acceptedDetail), new AuditLine(MissionAuditEvents.ProblemClosed, run.ProblemId, closedDetail));
        return ConductResult.Success(closed);
    }

    // The frame of the merge in the Git world, read now: whether a merge may deploy. Where no crossing makes this check (an application with no staging starts in the Git world, and a problem that goes back to it is in the
    // same case), the conductor makes it before it issues the mandate. What keeps a problem out (FR-WLD-11a) is that alone, and only for a problem whose approval reaches the Git world: a problem that stops in staging
    // merges nothing. What the workflows give to a branch the agent pushes refuses nothing (ADR 0092): it is read all the same, and said as a notice
    private async Task<(List<PreconditionFailure> Failures, IReadOnlyList<string> Reasons, IReadOnlyList<string> Notices)> AdmissionFailuresAsync(ProblemRun run, World highest, CancellationToken cancellationToken)
    {
        var (failures, reasons, notices) = await GitFrameFailuresAsync(run, cancellationToken);
        return highest >= World.Git ? (failures, reasons, notices) : ([], reasons, notices);
    }

    private async Task<(List<PreconditionFailure> Failures, IReadOnlyList<string> Reasons, IReadOnlyList<string> Notices)> GitFrameFailuresAsync(ProblemRun run, CancellationToken cancellationToken)
    {
        // The head of the pull request that the plan entry names, when there is one: its own workflows are judged too (the source reads them, ADR 0063)
        var (failures, observed) = await CheckObservedAsync(run, new FactsCheck(World.Git, FrameFor(run, "start"), null, null, HasPreviousDossier: true, Commit: null, Issuing: false, new FactsScope(ChangeHead: run.Entry.HeadSha)), cancellationToken);
        return ([.. failures.Where(failure => IsFrameFailure(failure) || failure == PreconditionFailure.ForgeNotRead)], observed.FrameReasons ?? [], observed.FrameNotices ?? []);
    }

    /// <summary>A failure that is the repository's frame of the merge (ADR 0063): the agent cannot change it, so a mission is never sent back for it, and a problem is not admitted with it.</summary>
    public static bool IsFrameFailure(PreconditionFailure failure) =>
        failure is PreconditionFailure.MergeMayDeployUnderGitMandate;

    // What a failure of the frame means, in words the maintainer reads (the facts source says what it read: the reasons of the repository's frame)
    private static string FrameRefusal(PreconditionFailure failure) => failure switch
    {
        PreconditionFailure.MergeMayDeployUnderGitMandate => "a merge into it may deploy, which is the release world's act (the release world merges only where the description of the repository says promote.mergeIsRelease)",
        PreconditionFailure.ForgeNotRead => "the forge cannot be read for now (its request quota may be used up): validate again later",
        _ => failure.ToString(),
    };

    private async Task<ConductResult> SendBackAsync(Mission mission, ProblemRun run)
    {
        var transition = MissionMachine.Apply(mission, MissionEvent.SentBack, options.Loop);
        if (transition.Mission is not { } sent)
        {
            return ConductResult.Fail(transition.Refusal ?? RefusedTransition);
        }
        var sentBack = new AuditLine(MissionAuditEvents.MissionSentBack, mission.Id, Text($"send-back {sent.SendBacks}"));
        if (sent.State == MissionState.Ended)
        {
            // Its attempts are used up: not a failure of the work, a budget (CASE-14). The problem waits for the maintainer with what was tried
            var why = $"{BudgetUsedUp}: {sent.EndReason}";
            await SettleAsync(mission, sent, run with { State = ProblemState.Escalated, Note = Reported(why, run.ProblemId, sent), EndedAt = time.GetUtcNow() }, sentBack, new AuditLine(MissionAuditEvents.ProblemEscalated, run.ProblemId, why));
        }
        else
        {
            missions.Save(sent);
            await BestEffortAsync(sentBack);
            await RenewTheTimeAsync(sent, run);
        }
        return ConductResult.Success(sent);
    }

    // The end of a mandate, at its issue and at each attempt: the approved budget of minutes from now, within the approval it falls inside
    private static DateTimeOffset MandateEnd(DateTimeOffset now, TimeSpan length, DateTimeOffset approvalEnd)
    {
        var end = now + length;
        return end < approvalEnd ? end : approvalEnd;
    }

    // A mission that is sent back starts another attempt, and an attempt has the time that the approved budget gives it: the checks and the preparation of the machine alone take minutes, so a mandate that counted
    // from the first attempt cut an agent that was making progress. The time of the whole problem is the sweep's (MaxHoursPerProblem), and the approval bounds the end (ADR 0082). Like the issue of a mandate, the
    // longer power is written to the audit trail first: if the trail cannot take it, the mandate keeps the end it has (the order is not crossed by the save of the mission, which holds no power)
    // after: the wait before the attempt begins (a mission taken up again after a fault of the infrastructure, ADR 0110), which is not time of the attempt
    private async Task RenewTheTimeAsync(Mission mission, ProblemRun run, TimeSpan after = default)
    {
        if (mission.MandateId is not { } id || mandates.Get(id) is not { } mandate || mandates.IsRevoked(id))
        {
            return;
        }
        var until = MandateEnd(time.GetUtcNow() + after, TimeSpan.FromMinutes(mission.Budget.MaxMinutes), run.Approval.ExpiresAt);
        await ExtendMandateAsync(mandate, until, Text($"attempt {mission.SendBacks + 1}{(mission.InfrastructureRetries > 0 ? $", try {mission.InfrastructureRetries} after a fault of the infrastructure" : string.Empty)}, until {until:u}"));
    }

    /// <summary>
    /// A pipeline that the control plane has just set going (its merge, the failed jobs that it runs again) is not time of the agent: the mandate of the mission that follows it gets that wait from now, within the approval it
    /// falls inside (ADR 0082). Without it, a slow pipeline ended a mission whose change was already merged, a few minutes before it went green.
    /// </summary>
    public Task<ConductResult> AllowForPipelineAsync(string missionId, TimeSpan wait, CancellationToken cancellationToken) =>
        OnMissionAsync(missionId, async mission =>
        {
            if (mission.State != MissionState.Running || problems.Get(mission.ProblemId) is not { State: ProblemState.InProgress } run)
            {
                return ConductResult.Fail("no mission is running: nothing waits for this pipeline");
            }
            // Only a mandate in force is extended: one that has ended is not brought back by a pipeline
            if (mission.MandateId is { } id && mandates.Get(id) is { } mandate && !mandates.IsRevoked(id) && mandate.ExpiresAt > time.GetUtcNow())
            {
                // The wait, not the approved minutes of an attempt, is what bounds this: the approval still does, and MaxHoursPerProblem the whole problem
                var until = MandateEnd(time.GetUtcNow(), wait, run.Approval.ExpiresAt);
                await ExtendMandateAsync(mandate, until, Text($"the wait for a pipeline that the control plane set going, until {until:u}"));
            }
            return ConductResult.Success(mission);
        }, cancellationToken);

    // A longer power is written to the trail first: if the trail cannot take it, the mandate keeps the end it has
    private async Task ExtendMandateAsync(Mandate mandate, DateTimeOffset until, string why)
    {
        if (until > mandate.ExpiresAt && await RequiredAsync(MissionAuditEvents.MandateRenewed, mandate.Id, why, CancellationToken.None))
        {
            mandates.Extend(mandate.Id, until);
        }
    }

    // The controller escalated: a decision for the maintainer. The mission ends, its mandate is revoked, and the problem waits as Escalated, told, never as a failure.
    private async Task<ConductResult> EscalateAsync(ProblemRun run, Mission mission, string reason, MissionEvent ending = MissionEvent.EndedByController)
    {
        var transition = MissionMachine.Apply(mission, ending, options.Loop, reason: $"escalated to the maintainer: {reason}");
        if (transition.Mission is not { } ended)
        {
            return ConductResult.Fail(transition.Refusal ?? RefusedTransition);
        }
        await SettleAsync(mission, ended, run with { State = ProblemState.Escalated, Note = Reported(reason, run.ProblemId, ended), EndedAt = time.GetUtcNow() },
            new AuditLine(MissionAuditEvents.MissionEnded, mission.Id, Text($"escalated: {reason}")), new AuditLine(MissionAuditEvents.ProblemEscalated, run.ProblemId, reason));
        return ConductResult.Success(ended);
    }

    private async Task<ConductResult> EndAsync(ProblemRun run, Mission mission, MissionEvent ending, string reason)
    {
        var transition = MissionMachine.Apply(mission, ending, options.Loop, reason: reason);
        if (transition.Mission is not { } ended)
        {
            return ConductResult.Fail(transition.Refusal ?? RefusedTransition);
        }
        await SettleAsync(mission, ended, run with { State = ProblemState.Failed, Note = reason, EndedAt = time.GetUtcNow() },
            new AuditLine(MissionAuditEvents.MissionEnded, mission.Id, Text($"{ended.End}: {reason}")), new AuditLine(MissionAuditEvents.ProblemFailed, run.ProblemId, reason));
        return ConductResult.Success(ended);
    }

    private ConductResult Move(Mission mission, MissionEvent missionEvent)
    {
        var transition = MissionMachine.Apply(mission, missionEvent, options.Loop);
        if (transition.Mission is not { } moved)
        {
            return ConductResult.Fail(transition.Refusal ?? RefusedTransition);
        }
        missions.Save(moved);
        return ConductResult.Success(moved);
    }

    // The end of a mission and the new state of its problem, written once and always in this order: the mission, then the revoke of its mandate, then the problem (a mandate is never left in
    // force under a problem that says it is over), then the trail
    private async Task SettleAsync(Mission before, Mission after, ProblemRun problem, params AuditLine[] trail)
    {
        // The three writes go in together or not at all: a mission that is over, its mandate revoked and the problem that follows
        string? revoked = null;
        unit.Atomically(() =>
        {
            missions.Save(after);
            revoked = RevokeStore(before);
            problems.Save(problem);
        });
        await TellRevokedAsync(before, revoked);
        foreach (var line in trail)
        {
            await BestEffortAsync(line);
        }
    }

    // The write of a revoke: the identifier of the mandate that was revoked now, or null when there was none to revoke
    private string? RevokeStore(Mission mission)
    {
        if (mission.MandateId is not { } id || mandates.IsRevoked(id))
        {
            return null;
        }
        mandates.Revoke(id);
        return id;
    }

    private async Task TellRevokedAsync(Mission mission, string? revoked)
    {
        if (revoked is not null)
        {
            await BestEffortAsync(MissionAuditEvents.MandateRevoked, revoked, Text($"mission {mission.Id}"));
        }
    }

    // The frame of a mission: the repositories of the plan entry, and the forbidden paths of the settings and the floor that every mission carries, written once. The pipelines are open to every operation: a change touches
    // its pipeline when it needs to, like a developer's, under the guard of the policy and the controller's reading (the maintainer, 2026-12-19, ADR 0057)
    private MissionFrame FrameFor(ProblemRun run, string place) =>
        new(run.Entry.Repositories, [.. options.ForbiddenPaths.Union(ForbiddenPathsDefaults.Floor, StringComparer.Ordinal)], place);

    // **Not cancellable**: it runs where the state has already moved (the mission before is accepted or ended and its mandate revoked), so a cancellation here would leave a problem with no mission to follow; the token is
    // read before the first write, never after.
    // A new mission in a world, and the mandate for it: recorded, counted, audited. The stop and the loop are checked here too, not only at a grant.
    private async Task<ConductResult> OpenAsync(ProblemRun run, World world, MandateSource source)
    {
        if (stop.Engaged)
        {
            return await FailedAsync(run, "the global stop is engaged", [PreconditionFailure.KillSwitchEngaged]);
        }
        var entry = run.Entry;
        var loop = options.Loop.Check(mandates.CountForRun(run.ProblemId, run.Approval.Id), run.WorkedFor(time.GetUtcNow()));
        if (loop != LoopVerdict.Allowed)
        {
            return await BudgetUsedUpAsync(run, $"the loop reached its limit: {loop}", [PreconditionFailure.LoopLimitReached]);
        }
        var frame = FrameFor(run, $"{world}:{entry.ApplicationId}");
        var mission = new Mission(newId(), run.ProblemId, run.ApplicationId, world, ObjectiveOf(world, entry), frame, entry.Budget, MissionState.Proposed, Instruction: entry.Plan?.InstructionFor(world));
        var now = time.GetUtcNow();
        // A mandate never outlives the approval it falls inside, and none is issued on an approval that has run out
        if (time.GetUtcNow() >= run.Approval.ExpiresAt)
        {
            return await FailedAsync(run, "the approval has expired");
        }
        // A mandate lives as long as the budget of minutes that the maintainer approved allows, within the approval (CASE-14); the whole problem is bounded by MaxHoursPerProblem (ADR 0082)
        var expires = MandateEnd(now, TimeSpan.FromMinutes(entry.Budget.MaxMinutes), run.Approval.ExpiresAt);
        var mandate = new Mandate(newId(), mission.Id, run.ProblemId, world, runners.RunnerFor(world, run.ApplicationId), WorldActs.Of(world), frame, entry.Budget, now, expires, source, run.Approval.Id, entry.ApplicationId);
        // The mandate is written to the audit trail before it exists: a power is never granted on an entry that cannot be written
        if (!await RequiredAsync(MissionAuditEvents.MandateIssued, mandate.Id, Text($"{world} for {mandate.RunnerId}, {source}, until {mandate.ExpiresAt:u}, acts {string.Join(",", mandate.Acts)}"), CancellationToken.None))
        {
            return await FailedAsync(run, "the audit trail cannot be written: no power is granted");
        }
        var mandated = MissionMachine.Apply(mission, MissionEvent.MandateIssued, options.Loop, mandateId: mandate.Id).Mission ?? mission;
        // The mandate, the mission it is for and the problem that moves to this world are written together or not at all: no mandate without a mission, no mission without the problem that follows it
        unit.Atomically(() =>
        {
            mandates.Record(mandate);
            missions.Save(mandated);
            problems.Save(run with { CurrentWorld = world });
        });
        return ConductResult.Success(mandated, mandate);
    }

    /// <summary>What the note of a problem that ends on a budget starts with (CASE-14): a budget used up is not a failure of the work, the problem waits for the maintainer.</summary>
    public const string BudgetUsedUp = "the budget is used up";

    // A bound of the loop or of the budget was reached when a new mandate would be issued: nothing runs, so nothing is ended; the problem waits for the maintainer with what was tried
    private async Task<ConductResult> BudgetUsedUpAsync(ProblemRun run, string reason, IReadOnlyList<PreconditionFailure> failures)
    {
        var why = $"{BudgetUsedUp}: {reason}";
        problems.Save(run with { State = ProblemState.Escalated, Note = Reported(why, run.ProblemId), EndedAt = time.GetUtcNow() });
        await BestEffortAsync(MissionAuditEvents.ProblemEscalated, run.ProblemId, why);
        return ConductResult.Fail(why, failures);
    }

    // The reason, then what was tried on the problem (each mission, how it ended, what its worker said), the mission that is ending as it is now. A suspected exposure of a secret is the code's sentence alone: the
    // bell shows it word for word, and the worker whose change is suspected never speaks in it (ADR 0065)
    private string Reported(string reason, string problemId, Mission? ending = null)
    {
        if (reason.StartsWith(ExposureSign.NotePrefix, StringComparison.Ordinal))
        {
            return reason;
        }
        var all = missions.ForProblem(problemId).Select(mission => ending is not null && mission.Id == ending.Id ? ending : mission).ToList();
        return TriedReport.Of(all, dossiers.Get) is { } tried ? $"{reason}. {tried}" : reason;
    }

    // A mandate that cannot be issued ends the problem as failed, with the reason and an entry in the trail: nothing is left in progress with no mission and no way forward
    private async Task<ConductResult> FailedAsync(ProblemRun run, string reason, IReadOnlyList<PreconditionFailure>? failures = null)
    {
        problems.Save(run with { State = ProblemState.Failed, Note = reason, EndedAt = time.GetUtcNow() });
        await BestEffortAsync(MissionAuditEvents.ProblemFailed, run.ProblemId, reason);
        return ConductResult.Fail(reason, failures);
    }

    // Every operation on a problem runs alone: two calls that overlap cannot both pass the same check of the state and issue two mandates
    private async Task<ConductResult> OnMissionAsync(string missionId, Func<Mission, Task<ConductResult>> work, CancellationToken cancellationToken)
    {
        if (missions.Get(missionId) is not { } first)
        {
            return ConductResult.Fail("unknown mission");
        }
        return await LockedAsync(first.ProblemId, async () => missions.Get(missionId) is { } mission ? await work(mission) : ConductResult.Fail("unknown mission"), cancellationToken);
    }

    // Every operation on a problem runs alone, and waits for its turn without holding a thread: the lock is one semaphore per problem
    private async Task<T> LockedAsync<T>(string problemId, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        var gate = locks.Of(problemId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await work();
        }
        finally
        {
            _ = gate.Release();
        }
    }

    // Granting a power is written first and refused when it cannot be written; withdrawing a power never waits for the trail
    private async Task<bool> RequiredAsync(string eventName, string subject, string? detail, CancellationToken cancellationToken) => await audit.RecordAsync(eventName, subject, detail, cancellationToken);

    private async Task BestEffortAsync(string eventName, string subject, string? detail) => _ = await audit.RecordAsync(eventName, subject, detail, CancellationToken.None);

    private async Task BestEffortAsync(AuditLine line) => await BestEffortAsync(line.Event, line.Subject, line.Detail);

    // One line of the audit trail, kept to be written after the state is saved
    private readonly record struct AuditLine(string Event, string Subject, string? Detail);

    private static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private const int MaxAuditedRemarks = 1000;

    private static string RemarksOf(ControllerDecision decision)
    {
        if (decision is not { Kind: ControllerDecisionKind.SendBack, Remarks: { Length: > 0 } remarks })
        {
            return string.Empty;
        }
        // The remarks come first: they are what the next try acts on, and a line that is cut keeps them
        return $" (remarks: {(remarks.Length > MaxAuditedRemarks ? remarks[..MaxAuditedRemarks] : remarks)})";
    }

    // Each world is told its own part of the problem, and only that: a controller or a worker that reads "merge it and verify the release" in the Git world
    // asks it for what the release world produces. A pull request is named by its number and repository (trusted values); another problem is quoted whole.
    private string ObjectiveOf(World world, PlanEntry entry) =>
        StatedFor(world, entry, entry.Repositories.Count > 0 && services.Applications.Find($"repository:{entry.Repositories[0]}")?.MergeIsTheRelease == true);

    private static string StatedFor(World world, PlanEntry entry, bool mergeIsTheRelease)
    {
        if (world == World.Staging)
        {
            return entry.Objective;
        }
        var change = entry.PullRequest is { } number && entry.Repositories.Count == 1 ? Text($"pull request #{number} of {entry.Repositories[0]}") : Text($"\"{entry.Objective}\"");
        if (mergeIsTheRelease)
        {
            // Where the merge is the release (ADR 0119), the Git world must not be asked for a merge, nor the release world for a change that is already merged
            return world == World.Git
                ? Text($"The change of {change} is in a pull request that is open, with its pipeline green on the head that staging proved. In this repository the merge is the release: nothing is merged and nothing is released at this stage.")
                : Text($"The pull request of the change of {change} is merged, which in this repository is its release, and production runs the versions it writes and is verified healthy.");
        }
        return world == World.Git
            ? Text($"The change of {change} is merged into the integration branch with every pipeline green. If it had to be repaired in staging, the pull request that replaces it is the one merged. Nothing is released at this stage.")
            : Text($"The change of {change}, or of the pull request that replaced it after a repair, runs in production and is verified: its health check answers with a success.");
    }
}
