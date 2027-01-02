using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Live;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// Drives the crossings (FUNCTIONAL 4, steps 5 and 7): when a mission has handed over, the controller agent reads the dossier next to the facts the control plane fetched itself, and its decision is applied by the
/// conductor, which makes its own checks first and can refuse a grant that the controller gave. A controller that cannot answer is never a grant: the mission waits and is asked again later.
/// </summary>
internal sealed class MissionDriver(IMissionStore missions, IProblemStore problems, IDossierStore dossiers, IFactsSource facts, ControllerAgent controller, ProblemConductor conductor, MissionProgress progress, ILiveNotifier live, TimeProvider time,
    MissionsOptions options, IServiceProvider services, ILogger<MissionDriver> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(45);
    private readonly Dictionary<string, DateTimeOffset> _askedAt = new(StringComparer.Ordinal);

    // How often the forge is asked whether a paused merge may go on now (a person reviewed it): a minute, sooner when the forge said that work moved on its repository
    private static readonly TimeSpan ReviewRetry = TimeSpan.FromSeconds(60);
    private readonly Dictionary<string, DateTimeOffset> _reviewReadAt = new(StringComparer.Ordinal);
    // The problems that were resumed because no review was required any more: if one pauses again, that verdict is not trusted for it (memory: a restart forgets it, the mandate count still bounds the cycle)
    private readonly HashSet<string> _resumedOnNoReview = new(StringComparer.Ordinal);
    // The repositories that the forge said moved since the last pass, and the missions whose controller gave no decision (an event never makes the controller be asked again sooner for those)
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _nudges = new();
    private readonly HashSet<string> _controllerFailed = new(StringComparer.Ordinal);
    // The grants that wait for a pipeline that is not over, and since when: the same decision is applied again at the next asking, the controller is not asked again for it (it already judged that dossier)
    private readonly Dictionary<string, (ControllerDecision Decision, DateTimeOffset Since)> _waitingGrants = new(StringComparer.Ordinal);
    // The releases whose production Portarr could not be read, and since when: the controller is not asked on what is not known while the time allowed runs (ADR 0104)
    private readonly Dictionary<string, DateTimeOffset> _productionUnread = new(StringComparer.Ordinal);

    // Since when a red pipeline whose failure cannot be read yet is waited for, by mission (ADR 0124)
    private readonly Dictionary<string, DateTimeOffset> _redUnread = new(StringComparer.Ordinal);
    private static readonly TimeSpan NudgedRetry = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The forge said that work moved on a repository (an event, ADR 0060): the missions of that repository that wait for the retry delay are asked about again at the next pass, not in up to 45 seconds; never one
    /// asked less than ten seconds ago, nor one whose controller gave no decision, so that a stream of events cannot make the controller be asked in a loop.
    /// </summary>
    public void Nudge(string repository) => _nudges.Enqueue(repository);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await PassAsync(stoppingToken);
                }
                catch (Exception failure) when (failure is not OperationCanceledException)
                {
                    logger.LogWarning(failure, "A pass of the crossings failed; the next one tries again");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping
        }
    }

    internal async Task PassAsync(CancellationToken cancellationToken)
    {
        // A push credential outlives neither its mission nor the stop (ADR 0057)
        if (services.GetService<PushCredentialLedger>() is { } ledger)
        {
            await ledger.SweepAsync(cancellationToken);
        }
        var nudged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (_nudges.TryDequeue(out var repository))
        {
            nudged.Add(repository);
        }
        await ReviewsAsync(nudged, cancellationToken);
        // Among the missions that are not over, never among the newest: a mission is created when its problem starts and may hand over hours later, behind a hundred newer ones
        var waiting = missions.Open().Where(candidate => candidate.State == MissionState.HandingOver).ToList();
        // What is kept of a mission goes when it no longer waits
        _controllerFailed.IntersectWith(waiting.Select(mission => mission.Id));
        var stillWaiting = waiting.Select(mission => mission.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _waitingGrants.Keys.Concat(_productionUnread.Keys).Concat(_redUnread.Keys).Where(id => !stillWaiting.Contains(id)).ToList())
        {
            _waitingGrants.Remove(gone);
            _productionUnread.Remove(gone);
            _redUnread.Remove(gone);
        }
        foreach (var mission in waiting)
        {
            DateTimeOffset? asked = _askedAt.TryGetValue(mission.Id, out var at) ? at : null;
            if (!AsksNow(asked, nudged.Count > 0 && mission.Frame.Repositories.Any(nudged.Contains), _controllerFailed.Contains(mission.Id), time.GetUtcNow()))
            {
                continue;
            }
            _askedAt[mission.Id] = time.GetUtcNow();
            await DecideAsync(mission, cancellationToken);
        }
    }

    /// <summary>
    /// The problems whose merge waits for a person's review (CASE-15): the forge is asked whether the pull request may be merged now. When it may (a person reviewed it, or merged it), the work goes on by itself; a pull request
    /// that a person closed ends the problem. Nothing of this holds a machine or a lane.
    /// </summary>
    internal async Task ReviewsAsync(IReadOnlySet<string> nudged, CancellationToken cancellationToken)
    {
        var paused = problems.InProgress().Where(run => run.WaitsForReview).ToList();
        foreach (var gone in _reviewReadAt.Keys.Except(paused.Select(run => run.ProblemId), StringComparer.Ordinal).ToList())
        {
            _reviewReadAt.Remove(gone);
        }
        if (paused.Count == 0 || services.GetService<IPullRequestFacts>() is not { } forge || services.GetService<IReviewDecisions>() is not { } reviews)
        {
            return;
        }
        var repairs = services.GetService<RepairRegistry>();
        foreach (var run in paused)
        {
            var repository = run.Entry.Repositories.Count == 1 ? run.Entry.Repositories[0] : null;
            var number = repairs?.Effective(run.ProblemId, run.Entry)?.Number ?? run.Entry.PullRequest;
            var now = time.GetUtcNow();
            if (repository is null || number is null || (_reviewReadAt.TryGetValue(run.ProblemId, out var read) && now - read < ReviewRetry && !nudged.Contains(repository)))
            {
                continue;
            }
            _reviewReadAt[run.ProblemId] = now;
            try
            {
                await ReviewOneAsync(run, repository, number.Value, forge, reviews, cancellationToken);
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                // One forge that does not answer for one problem must not stop the others, nor the questions to the controller that follow in the same pass
                logger.LogWarning(failure, "The review of the pull request #{Number} of problem {Problem} could not be read; the next pass tries again", number, run.ProblemId);
            }
        }
    }

    private async Task ReviewOneAsync(ProblemRun run, string repository, int number, IPullRequestFacts forge, IReviewDecisions reviews, CancellationToken cancellationToken)
    {
        var pull = await forge.ReadAsync(repository, number, cancellationToken);
        if (pull is null)
        {
            return;
        }
        var decision = ReviewDecision.Approved;
        if (!pull.Merged && !pull.Closed)
        {
            // The forge's own verdict on the reviews says whether a person reviewed it (or no review is required now); what it cannot tell yet is asked again later
            decision = await reviews.ReadReviewAsync(repository, number, cancellationToken);
            // A problem that paused again after a resume on "no review required" is held by a rule that the verdict does not show: from then on only a review that is given resumes it, not the cycle of pause and resume
            if (decision is not (ReviewDecision.Approved or ReviewDecision.NotRequired) || (decision == ReviewDecision.NotRequired && _resumedOnNoReview.Contains(run.ProblemId)))
            {
                return;
            }
        }
        var result = pull.Closed && !pull.Merged
            ? await conductor.StopAsync(run.ProblemId, $"pull request #{number} was closed while its merge waited for a review", cancellationToken)
            : await conductor.ResumeAfterReviewAsync(run.ProblemId, cancellationToken);
        if (result.Ok && decision == ReviewDecision.NotRequired)
        {
            _ = _resumedOnNoReview.Add(run.ProblemId);
        }
        logger.LogInformation("Problem {Problem}: the forge let its pull request #{Number} go on ({Outcome})", run.ProblemId, number, result.Ok ? "resumed" : result.Refusal);
        live.Publish(LiveTopics.Missions);
        live.Publish(LiveTopics.Status);
    }

    /// <summary>
    /// Whether a mission that waits is asked about now: never asked, or asked longer ago than the retry delay; or, when the forge said that work moved on its repository, asked at least ten seconds ago,
    /// unless its controller gave no decision (an event never makes a controller that failed be asked sooner, ADR 0060).
    /// </summary>
    internal static bool AsksNow(DateTimeOffset? askedAt, bool nudged, bool controllerFailed, DateTimeOffset now)
    {
        if (askedAt is not { } asked)
        {
            return true;
        }
        var since = now - asked;
        return since >= Retry || (nudged && !controllerFailed && since >= NudgedRetry);
    }

    // The worker of the staging world made the change and justified each change to a pipeline file (ADR 0057); the worlds after it merge and release that same change, so their controller reads the same justification. Read
    // from the staging dossier the controller accepted, never written into this world's dossier
    internal static Dossier WithStagingJustification(IMissionStore missions, IDossierStore dossiers, Mission mission, Dossier dossier)
    {
        // In the worlds after staging it is always staging's text: the controller reads it as the staging worker's
        if (mission.World == World.Staging)
        {
            return dossier;
        }
        // The latest staging mission that was accepted is the one whose change this world carries (a fix forward makes a newer one)
        var staged = missions.ForProblem(mission.ProblemId).Where(other => other.World == World.Staging && other.State == MissionState.Accepted).Select(other => other.Id).ToList();
        // Its own justification, or none: an older staging change is another change, and its text never describes this one
        var justification = staged.Count == 0 ? null : dossiers.Get(staged[^1])?.PipelineJustification;
        return dossier with { PipelineJustification = justification };
    }

    private async Task DecideAsync(Mission mission, CancellationToken cancellationToken)
    {
        if (dossiers.Get(mission.Id) is not { } dossier)
        {
            return;
        }
        // A refusal that no agent mends in this world (a conflict with the base, a pull request that moved) ends the problem at once, by the code: no question to the model, no send-back, and the next problem of the repository goes on.
        // The marker is a claim of the runner, and what it can do with it is to stop work, never to widen a power
        if (mission.World == World.Staging && MissionEvidence.RefusalOf(dossier.EvidenceDigests) is { } refusal)
        {
            await EndRefusedAsync(mission, refusal, cancellationToken);
            return;
        }
        // The work could not be done for a cause outside the change (ADR 0110): the mission is taken up again later by the code, with no question to the model and no attempt used. The marker is a claim of the runner, and
        // what it can do with it is to delay its own work a bounded number of times
        // It counts only where an honest runner says it: in staging, on a dossier that carries no work (no commit, no branch, no other marker). Anywhere else the controller judges the dossier as before
        if (mission.World == World.Staging && dossier.Commit is null && MissionEvidence.RefusalOf(dossier.EvidenceDigests) is null && MissionEvidence.InfrastructureOf(dossier.EvidenceDigests) is { } fault)
        {
            var retried = await conductor.RetryAfterInfrastructureAsync(mission.Id, fault, cancellationToken, dossier.WhatChangedAndWhy);
            progress.Add(mission.Id, retried.Ok
                ? $"the work could not be done ({fault}), which is not a result of the work: it is taken up again at {retried.Mission?.NotBefore:HH:mm} UTC, and no attempt is used"
                : $"the work could not be done ({fault}): {retried.Refusal}");
            if (retried.Ok || retried.Moved)
            {
                _askedAt.Remove(mission.Id);
            }
            live.Publish(LiveTopics.Missions, mission.Id);
            return;
        }
        // A conflict that the gateway read on the forge at the merge and the runner passed on is the Git world's to pass on (the marker is a claim of the runner: a wrong one costs a round in staging, which the bound of the loop limits): the problem goes back to staging, where the free agent resolves it and the runner proves the resolved tree again (ADR 0083)
        if (mission.World == World.Git && MissionEvidence.RefusalOf(dossier.EvidenceDigests) == MissionEvidence.RefusedConflict)
        {
            progress.Add(mission.Id, "the pull request conflicts with its base: the Git world passes it back to staging");
            var back = await conductor.BackToStagingOnConflictAsync(mission.Id, "the pull request conflicts with its base branch", cancellationToken);
            progress.Add(mission.Id, back.Ok || back.Moved ? $"the conductor sent it back: {back.Mission?.World} {back.Mission?.State}" : $"the conductor refused: {back.Refusal}");
            if (back.Ok || back.Moved)
            {
                _askedAt.Remove(mission.Id);
            }
            live.Publish(LiveTopics.Missions, mission.Id);
            return;
        }
        if (mission.World == World.Git && dossier.Commit is null && dossier.EvidenceDigests.Contains(MissionEvidence.PipelineNeverStarted))
        {
            await EscalateNeverStartedAsync(mission, cancellationToken);
            return;
        }
        if (_waitingGrants.TryGetValue(mission.Id, out var waiting))
        {
            // The pipeline is read again for a grant that waits: it may have ended red, or the head may have moved (ADR 0103)
            await ApplyAsync(mission, waiting.Decision, waiting.Since, cancellationToken, await FactsOfAsync(mission, dossier, cancellationToken));
            return;
        }
        var observed = await FactsOfAsync(mission, dossier, cancellationToken);
        if (await PassedBackOnRedPipelineAsync(mission, observed, cancellationToken))
        {
            return;
        }
        // Portarr could not be read: what runs in production is not known, which is not a release that failed (the application released may be Portarr itself, restarting). A developer looks again in a minute: the controller is
        // asked again at the next asking, and judges on what is not known only once the time allowed has run out (ADR 0104)
        // The same holds for an application that Portarr shows not healthy right after its deployment: it may still be starting, and Portarr released reads itself while it restarts. It is read again for the same time allowed,
        // and the controller judges a release that stays down
        var unreadable = mission.World == World.Release && (ProductionHealth.IsUnreadable(observed.Health) || ProductionHealth.IsNotHealthy(observed.Health));
        if (unreadable)
        {
            var since = _productionUnread.TryGetValue(mission.Id, out var first) ? first : time.GetUtcNow();
            if (time.GetUtcNow() - since < TimeSpan.FromMinutes(options.ProductionReadWaitMinutes))
            {
                if (_productionUnread.TryAdd(mission.Id, since))
                {
                    progress.Add(mission.Id, ProductionHealth.IsUnreadable(observed.Health)
                        ? "Portarr cannot be read now, so what runs in production is not known: it is read again in a moment before the controller judges the release"
                        : "Portarr shows the application not healthy right after its deployment, which may still be starting: it is read again in a moment before the controller judges the release");
                }
                live.Publish(LiveTopics.Missions, mission.Id);
                return;
            }
        }
        // The time allowed is kept while Portarr stays unreadable: a controller that gives no decision then does not start another wait
        if (!unreadable)
        {
            _productionUnread.Remove(mission.Id);
        }
        progress.Add(mission.Id, "the controller reads the dossier and the facts");
        var asked = PipelineReruns.AskedOf(dossier);
        // A fixed sentence of the control plane: the worker's reason stays in its dossier, which the controller reads as data
        var askedSaid = asked is not null && observed.CiGreenOnExactCommit == false ? "; the worker says in its dossier that the failure does not come from the change and asks that its failed jobs be run again" : string.Empty;
        // Where the merge is the release (ADR 0119), the controller is told so by the control plane, not left to read it in the worker's dossier
        var heldSaid = observed.MergeLeftToTheRelease ? "; in this repository the merge is the release: the Git world merges nothing and the release world merges" : string.Empty;
        var view = new FactsView(observed.ChangedPaths ?? [], $"checks of the head commit: {observed.CiGreenOnExactCommit?.ToString() ?? "not known"}{askedSaid}{heldSaid}", mission.World == World.Staging ? "not applicable in the staging world" : observed.Health ?? "not read", [], observed.ChangeReading, observed.PullRequestReading);
        // The controller judges the try against the flaws that are open now, as the worker was told them (ADR 0130)
        var openFlaws = services.GetService<IDependencyFindings>() is { } findings ? await OpenFlaws.ReadAsync(problems.Get(mission.ProblemId)?.Entry, mission.World, findings, cancellationToken) : null;
        var outcome = await controller.DecideAsync(new ControllerInput(mission, WithStagingJustification(missions, dossiers, mission, dossier), view, problems.Get(mission.ProblemId)?.Entry.Brief, problems.Get(mission.ProblemId)?.Entry.Plan?.Reasons, EarlierTriesReader.Of(services.GetService<IAuditLog>(), missions, mission.ProblemId)) { Lot = problems.Get(mission.ProblemId)?.Entry.Members, OpenFindings = openFlaws }, cancellationToken);
        if (outcome.Decision is not { } decision)
        {
            _controllerFailed.Add(mission.Id);
            progress.Add(mission.Id, $"the controller gave no decision ({outcome.Failure}); it will be asked again");
            live.Publish(LiveTopics.Missions, mission.Id);
            return;
        }
        _controllerFailed.Remove(mission.Id);
        if (decision.Kind == ControllerDecisionKind.SendBack && decision.Remarks is { } remarks)
        {
            progress.Remark(mission.Id, remarks);
        }
        progress.Add(mission.Id, $"the controller decided: {decision.Kind} ({string.Join(" | ", decision.Reasons)})");
        await ApplyAsync(mission, decision, null, cancellationToken, observed, asked);
    }

    // A pull request whose pipeline ended red before the merge is the Git world's to pass on, like a conflict: it holds no tool to change code, and sent back where it is it only asks for the same merge again until its
    // attempts are used up. The problem goes back to staging, where the free agent mends the change, told what the pipeline said (ADR 0124). The conductor reads the facts again itself: when it does not find the
    // pipeline red before the merge, nothing moves (false) and the controller judges as before
    private async Task<bool> PassedBackOnRedPipelineAsync(Mission mission, ObservedFacts observed, CancellationToken cancellationToken)
    {
        if (mission.World != World.Git || observed is not { CiGreenOnExactCommit: false, Merged: not true, Repository: { } repository, HeadCommit: { } head })
        {
            return false;
        }
        var said = services.GetService<PipelineReruns>() is { } reader ? await reader.SaidAsync(repository, head, cancellationToken) : null;
        // One job that failed makes the pipeline red while its other jobs still run, and what failed is listed only once the pipeline is over: it is waited for, for the time allowed to a pipeline, so that the
        // problem does not go back with nothing to mend it by
        if (said is null && services.GetService<PipelineReruns>() is not null && WaitsForWhatFailed(mission))
        {
            return true;
        }
        var back = await conductor.BackToStagingOnRedPipelineAsync(mission.Id, said, cancellationToken);
        _redUnread.Remove(mission.Id);
        if (back.Mission is null)
        {
            return false;
        }
        progress.Add(mission.Id, $"{back.Refusal ?? "the pipeline of the pull request is red before the merge"} ({back.Mission.World} {back.Mission.State})");
        _askedAt.Remove(mission.Id);
        live.Publish(LiveTopics.Missions, mission.Id);
        return true;
    }

    // True while what failed in a red pipeline cannot be read yet and the time allowed to a pipeline is not over
    private bool WaitsForWhatFailed(Mission mission)
    {
        var since = _redUnread.TryGetValue(mission.Id, out var first) ? first : time.GetUtcNow();
        if (time.GetUtcNow() - since >= TimeSpan.FromMinutes(options.PipelineWaitMinutes))
        {
            return false;
        }
        if (_redUnread.TryAdd(mission.Id, since))
        {
            progress.Add(mission.Id, "the pipeline of the pull request is red and what failed cannot be read yet (it may still run): it is read again in a moment, before the problem goes back to staging");
        }
        live.Publish(LiveTopics.Missions, mission.Id);
        return true;
    }

    // The decision is applied by the conductor, which makes its own checks first. A grant that only waits for the pipeline of the change is kept, with the moment it began to wait, and applied again without asking the
    // controller (the conductor reads the power and the facts again each time); after the time allowed a person decides
    // asked: the worker's request that the pipeline be run again, when its dossier makes one (read once, when the controller decides: a grant that waits does not make it again)
    private async Task ApplyAsync(Mission mission, ControllerDecision decision, DateTimeOffset? waitingSince, CancellationToken cancellationToken, ObservedFacts? observed = null, string? asked = null)
    {
        // A red pipeline under a grant is what a developer meets: the failed jobs are run again once for that commit, and the grant waits for them (the proof made in this world stands); when it is red again, the worker is told
        // what failed **before** the conductor sends the mission back, because a runner takes the next try at once (ADR 0103). The commit is the one the facts read now
        string? redJobs = null;
        if (decision.Kind == ControllerDecisionKind.Grant && observed is { CiGreenOnExactCommit: false, Repository: { } repository, HeadCommit: { } head } && services.GetService<PipelineReruns>() is { } reruns)
        {
            if (await reruns.TryAsync(mission, repository, head, cancellationToken, asked))
            {
                _waitingGrants[mission.Id] = (decision, waitingSince ?? time.GetUtcNow());
                live.Publish(LiveTopics.Missions, mission.Id);
                return;
            }
            redJobs = await reruns.RemarkAsync(mission, repository, head, cancellationToken);
        }
        var result = waitingSince is null
            ? await conductor.DecideAsync(mission.Id, decision, cancellationToken)
            : await conductor.ContinueGrantAsync(mission.Id, decision, cancellationToken);
        if (result is { Ok: false, Mission: null, Refusal: ProblemConductor.PipelineNotOver })
        {
            var allowed = TimeSpan.FromMinutes(options.PipelineWaitMinutes);
            if (WaitsForPipeline(mission, decision, waitingSince, allowed))
            {
                return;
            }
            result = await conductor.PipelineGaveNoResultAsync(mission.Id, allowed, cancellationToken);
        }
        _waitingGrants.Remove(mission.Id);
        // Sent back because the pipeline is red: the worker was told what failed, instead of proving the same change again (ADR 0103)
        if (redJobs is not null && result.Moved && result.Failures.Contains(PreconditionFailure.CiNotGreenOnExactCommit) && result.Mission is { IsOver: false })
        {
            progress.Add(mission.Id, $"sent back with what the pipeline says: {redJobs}");
        }
        await RecordResultAsync(mission, result, cancellationToken);
    }

    // A grant that only waits for the pipeline of the change is kept, with the moment it began to wait, for the time allowed; true while it waits, false when the time is up
    private bool WaitsForPipeline(Mission mission, ControllerDecision decision, DateTimeOffset? waitingSince, TimeSpan allowed)
    {
        var since = waitingSince ?? time.GetUtcNow();
        if (time.GetUtcNow() - since >= allowed)
        {
            return false;
        }
        if (_waitingGrants.TryAdd(mission.Id, (decision, since)))
        {
            progress.Add(mission.Id, "the pipeline of the change is not over (or the forge cannot be read): the grant waits for it, and the controller is not asked again");
        }
        live.Publish(LiveTopics.Missions, mission.Id);
        return true;
    }

    // What the conductor did with the decision: said on the mission, a repair that stops here published, and the retry clock of a mission that moved forgotten
    private async Task RecordResultAsync(Mission mission, ConductResult result, CancellationToken cancellationToken)
    {
        var failed = result.Failures.Count > 0 ? $", its own checks failed: {string.Join(", ", result.Failures)}" : string.Empty;
        progress.Add(mission.Id, result.Ok || result.Moved ? $"the conductor applied it: {result.Mission?.World} {result.Mission?.State}{failed}" : $"the conductor refused: {result.Refusal}");
        // A repair accepted where the work stops has no Git world to open its pull request
        if ((result.Ok || result.Moved) && services.GetService<RepairPublisher>() is { } publisher)
        {
            await publisher.PublishProvedAsync(mission.Id, cancellationToken);
        }
        // A mission that moved is not asked about again; one that the conductor refused stays handed over, and is asked again only after the retry delay (not at every pass)
        if (result.Ok || result.Moved)
        {
            _askedAt.Remove(mission.Id);
        }
        live.Publish(LiveTopics.Missions, mission.Id);
    }

    private ValueTask<ObservedFacts> FactsOfAsync(Mission mission, Dossier dossier, CancellationToken cancellationToken) =>
        facts.FactsAsync(new FactsQuery(mission.ProblemId, mission.Id, mission.World, mission.Frame, dossier, dossier.Commit), cancellationToken);

    // No pipeline started on the pull request (ADR 0123): the controller is not asked whether to wait again, a person is told why at once
    private async Task EscalateNeverStartedAsync(Mission mission, CancellationToken cancellationToken)
    {
        progress.Add(mission.Id, "no pipeline started on the pull request: nothing was merged, and a person decides");
        var escalated = await conductor.PipelineNeverStartedAsync(mission.Id, cancellationToken);
        progress.Add(mission.Id, escalated.Ok || escalated.Moved ? $"the conductor escalated it: {escalated.Mission?.World} {escalated.Mission?.State}" : $"the conductor refused: {escalated.Refusal}");
        if (escalated.Ok || escalated.Moved)
        {
            _askedAt.Remove(mission.Id);
        }
        live.Publish(LiveTopics.Missions, mission.Id);
    }

    private async Task EndRefusedAsync(Mission mission, string refusal, CancellationToken cancellationToken)
    {
        var why = refusal == MissionEvidence.RefusedConflict
            ? "the pull request conflicts with its base branch: it needs a new pull request (the bot rebases its own), and the work goes on with the next problem"
            : "the pull request moved since the maintainer approved it: a bot's goes back in the line on the commit it is now at, anyone else's waits for a new validation, and the work goes on with the next problem";
        progress.Add(mission.Id, $"the runner refused before building: {why}");
        var result = await conductor.EndRefusedAsync(mission.Id, why, cancellationToken);
        progress.Add(mission.Id, result.Ok || result.Moved ? $"the conductor ended the problem: {result.Mission?.World} {result.Mission?.State}" : $"the conductor refused: {result.Refusal}");
        if (result.Ok || result.Moved)
        {
            _askedAt.Remove(mission.Id);
            // A bot's pull request that was made again while it was proved goes back in the line on its new head (ADR 0055); anyone else's stays ended
            if (services.GetService<ProblemStarter>() is { } starter)
            {
                await starter.RequeueAfterRefusalAsync(mission.ProblemId, cancellationToken);
            }
        }
        live.Publish(LiveTopics.Missions, mission.Id);
    }
}
