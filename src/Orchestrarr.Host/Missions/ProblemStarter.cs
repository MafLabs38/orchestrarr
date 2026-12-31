using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>A row that is ready to start (its plan entry with the problem as read and the lead's plan), or why it will not start: one of the two, never both.</summary>
internal sealed record PreparedProblem(string RowId, PlanEntry? Entry, ValidatedProblem? Refused);

/// <summary>
/// Starts the problems of the test bed, **one work site at a time on a repository** (ADR 0049): the decision "start now, or wait in line" and the start itself are made under one gate per repository, by the endpoint that validates and by the
/// driver that takes the line, so that two requests, or a request and a pass of the driver, never both find the repository free. A problem that waits is planned and not started: it has no mandate and uses no approval until it starts.
/// </summary>
internal sealed class ProblemStarter(IServiceProvider services, MissionsOptions options, BotPullRequests bots, ProblemParking parking, ProblemHolds holds, IProblemStore problems, ProblemQueue line, ProblemLocks locks, ProblemConductor conductor, MissionProgress progress, IMissionAudit audit, IStopSignal stop, TimeProvider time)
{
    // The problems taken out of the line whose start is not over: neither in the line nor recorded as in progress yet (the start reads the forge), they are still decisions taken (ADR 0056)
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _starting = new(StringComparer.Ordinal);

    /// <summary>The problems that left the line and are being started: the table counts them as taken, so that a row never shows as a decision to take while its start runs.</summary>
    internal IReadOnlyCollection<string> Starting() => [.. _starting.Keys];

    /// <summary>Whether a problem is in progress on the repository.</summary>
    internal bool Busy(string repository) =>
        problems.InProgress().Any(run => run.Entry.Repositories.Count == 1 && string.Equals(run.Entry.Repositories[0], repository, StringComparison.Ordinal));

    /// <summary>The problem starts when its repository is free and nothing waits before it; otherwise it goes behind the others (it is not started, and the answer says so).</summary>
    public async Task<ValidatedProblem> StartOrQueueAsync(PreparedProblem one, CancellationToken cancellationToken)
    {
        // Nothing enters the line while the global stop is engaged: a stop that is engaged and released between two passes of the starter must not leave a problem waiting that the stop should have ended
        if (stop.Engaged)
        {
            return new ValidatedProblem(one.RowId, one.Entry?.ProblemId, null, null, "stopEngaged");
        }
        // A problem on several repositories (or none) is the conductor's to refuse: it does not wait for any of them
        if (one.Entry is not { Repositories.Count: 1 } entry)
        {
            return await StartAsync(one, cancellationToken);
        }
        var repository = entry.Repositories[0];
        var gate = locks.Of(GateKey(repository));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (line.Contains(entry.ProblemId))
            {
                return new ValidatedProblem(one.RowId, entry.ProblemId, null, null, "alreadyQueued");
            }
            // A new validation of the same row starts its own count of requests and requeues
            parking.Forget(entry.ProblemId);
            // A pull request that its bot made before an earlier operation of the lot was merged is behind its base: the bot is asked to rebase it and the lot goes on with the next operation (ADR 0055)
            if (problems.Get(entry.ProblemId) is not { State: ProblemState.InProgress })
            {
                var (fresh, answer) = await FreshenAtValidationAsync(one, entry, repository, cancellationToken);
                if (answer is not null)
                {
                    return answer;
                }
                one = fresh;
                entry = fresh.Entry!;
            }
            // A problem already in progress is the conductor's to refuse ("already being worked on"), not a reason to queue it again
            if (problems.Get(entry.ProblemId) is { State: ProblemState.InProgress } || (!line.Waits(repository, waiting => CannotStart(waiting.Entry.ProblemId)) && !Busy(repository)))
            {
                return await StartAsync(one, cancellationToken);
            }
            _ = line.Enqueue(new QueuedProblem(one.RowId, entry, time.GetUtcNow()));
            // The trail is written whatever the client does with its request
            _ = await audit.RecordAsync(MissionAuditEvents.ProblemQueued, entry.ProblemId, $"waits for its turn on {repository}: another problem is being done there", CancellationToken.None);
            return new ValidatedProblem(one.RowId, entry.ProblemId, null, null, null, Queued: true);
        }
        finally
        {
            _ = gate.Release();
        }
    }

    // What the forge says of the ticked pull request at its validation (ADR 0055, ADR 0102): the problem as it starts (on the head it follows or that the gateway made), or the answer when it does not start now
    private async Task<(PreparedProblem One, ValidatedProblem? Answer)> FreshenAtValidationAsync(PreparedProblem one, PlanEntry entry, string repository, CancellationToken cancellationToken)
    {
        var verdict = await bots.JudgeAsync(entry, cancellationToken);
        switch (verdict.Kind)
        {
            case Freshness.Left:
                _ = await audit.RecordAsync(MissionAuditEvents.QueuedProblemRefused, entry.ProblemId, $"not started: {verdict.Reason}", CancellationToken.None);
                return (one, new ValidatedProblem(one.RowId, entry.ProblemId, null, null, "thePullRequestMoved"));
            case Freshness.Superseded:
                // The same outcome as in the line: its bot closed it because another change brought it, so the operation is done by another one
                await bots.DoneByAnotherAsync(entry, verdict, cancellationToken);
                return (one, new ValidatedProblem(one.RowId, entry.ProblemId, null, null, "doneByAnotherOperation"));
            case Freshness.Followed:
                entry = entry with { HeadSha = verdict.Head };
                await bots.FollowedAsync(entry.ProblemId, verdict.Head, cancellationToken);
                return (one with { Entry = entry }, null);
            case Freshness.NeedsRebase:
                // Behind its base and about to start (its lot is free, nothing waits before it): it is brought up to it now and starts on that head (ADR 0102)
                var update = !Busy(repository) && bots.IsItsTurn(entry) ? await bots.TryUpdateBranchAsync(entry, verdict, cancellationToken) : null;
                if (update is { Updated: true, HeadSha: { } updated })
                {
                    return (one with { Entry = entry with { HeadSha = updated } }, null);
                }
                _ = line.Enqueue(new QueuedProblem(one.RowId, verdict.Head is { } newer ? entry with { HeadSha = newer } : entry, time.GetUtcNow()));
                // A bot that cannot be asked puts it aside at once: the answer says so, as the flow does
                var parked = await bots.ParkAsync(entry, verdict, null, update is not null, cancellationToken);
                return (one, parked ? new ValidatedProblem(one.RowId, entry.ProblemId, null, null, null, Queued: true) : new ValidatedProblem(one.RowId, entry.ProblemId, null, null, "putAside"));
            default:
                return (one, null);
        }
    }

    /// <summary>
    /// A pass over the line: with the global stop engaged the line is emptied (nothing starts on a validation that a stop interrupted); a problem that waited longer than its approval lasts leaves; then the first problem of each repository
    /// that is free starts. Whatever happens to one problem, the others are still looked at.
    /// </summary>
    public async Task StartReadyAsync(CancellationToken cancellationToken)
    {
        // What is being planned is abandoned with the line: neither goes on once the stop is released
        if (stop.Engaged)
        {
            services.GetService<ProblemPlanning>()?.Abandon();
        }
        if (line.Waiting().Count == 0)
        {
            return;
        }
        if (stop.Engaged)
        {
            foreach (var dropped in line.Clear().Select(waiting => waiting.Entry.ProblemId))
            {
                parking.Forget(dropped);
                _ = await audit.RecordAsync(MissionAuditEvents.QueuedProblemRefused, dropped, "left the line without starting: the global stop is engaged", CancellationToken.None);
            }
            return;
        }
        // A problem that waited longer than the line allows (Missions:QueuedLifetimeHours) is not started on a validation that old: it is put aside with why, in the decisions taken, and the maintainer validates it again
        foreach (var old in line.Waiting().Where(waiting => time.GetUtcNow() - waiting.QueuedAt >= options.QueuedLifetime).Where(waiting => line.Remove(waiting.Entry.ProblemId)).Select(waiting => waiting.Entry).ToList())
        {
            parking.Forget(old.ProblemId);
            const string Why = "it waited longer than the line allows: validate it again";
            _ = await audit.RecordAsync(MissionAuditEvents.QueuedProblemRefused, old.ProblemId, $"left the line without starting: {Why}", CancellationToken.None);
            await bots.PutAsideAsync(old, Why, cancellationToken);
        }
        foreach (var repository in line.Waiting().Select(waiting => waiting.Entry.Repositories.Count == 1 ? waiting.Entry.Repositories[0] : null).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            var gate = locks.Of(GateKey(repository));
            await gate.WaitAsync(cancellationToken);
            try
            {
                if (!Busy(repository))
                {
                    await FreshenAsync(repository, cancellationToken);
                }
                else
                {
                    // The lot is held by another operation: what waits for its bot there is not read now, and its clock starts again when the lot is free
                    foreach (var parked in line.Waiting().Where(waiting => waiting.Entry.Repositories.Count == 1 && waiting.Entry.Repositories[0] == repository && parking.IsParked(waiting.Entry.ProblemId)))
                    {
                        parking.LotBusy(parked.Entry.ProblemId);
                    }
                }
                var readies = line.TakeReady(other => !string.Equals(other, repository, StringComparison.Ordinal) || Busy(other), waiting => !CannotStart(waiting.Entry.ProblemId));
                foreach (var ready in readies)
                {
                    _starting[ready.Entry.ProblemId] = 0;
                }
                foreach (var ready in readies)
                {
                    try
                    {
                        parking.Release(ready.Entry.ProblemId);
                        await StartQueuedAsync(ready, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && problems.Get(ready.Entry.ProblemId) is null)
                    {
                        // The control plane stops while the problem starts and nothing was made of it yet: it goes back to the line, which is kept, instead of being lost between the two (ADR 0049)
                        _ = line.Enqueue(ready);
                        throw;
                    }
                    finally
                    {
                        _ = _starting.TryRemove(ready.Entry.ProblemId, out _);
                    }
                }
            }
            finally
            {
                _ = gate.Release();
            }
        }
    }

    // The pull requests of a free lot that wait for their turn, in the order of the route: each is read on the forge, and what a bot did (or must do) is applied. The first one that is ready stops the pass (it is the one that starts); a
    // parked one is read again only every half minute, and the lot goes on with the next operation of its route meanwhile
    private async Task FreshenAsync(string repository, CancellationToken cancellationToken)
    {
        // In the order the line goes (priority, route, arrival), and never a held one: a hold stops all work on the operation, the reading of its pull request and the request to its bot included (ADR 0056)
        var candidates = ProblemQueue.InOrder(line.Waiting().Where(waiting => waiting.Entry.Repositories.Count == 1 && waiting.Entry.Repositories[0] == repository && waiting.Entry.PullRequest is not null && waiting.Held is null))
            .Select(waiting => waiting.Entry).ToList();
        foreach (var entry in candidates)
        {
            var id = entry.ProblemId;
            if (parking.Get(id) is { } parked && time.GetUtcNow() - parked.LastChecked < TimeSpan.FromSeconds(Math.Max(0, options.BotRebaseRecheckSeconds)))
            {
                continue;
            }
            if (await bots.ApplyInLineAsync(entry, await bots.JudgeAsync(entry, cancellationToken, waitForMergeState: false), cancellationToken))
            {
                return;
            }
        }
    }

    // A problem that waits for its bot or that a person held does not start, and does not hold its lot (ADR 0055, ADR 0056)
    private bool CannotStart(string problemId) => parking.IsParked(problemId) || holds.IsHeld(problemId);


    // A problem that leaves the line without starting says why in the trail; an exception of the start is a refusal like any other, so that it neither loses the problem silently nor stops the others
    private async Task StartQueuedAsync(QueuedProblem ready, CancellationToken cancellationToken)
    {
        string? refusal;
        try
        {
            // The priority that a person gave it in the line goes with it, from its first mission (ADR 0056)
            refusal = (await StartAsync(new PreparedProblem(ready.RowId, ready.Entry, null), cancellationToken, ready.Priority)).Refusal;
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            refusal = $"the start failed ({failure.GetType().Name})";
        }
        if (refusal is not null)
        {
            _ = await audit.RecordAsync(MissionAuditEvents.QueuedProblemRefused, ready.Entry.ProblemId, $"left the line without starting: {refusal}", CancellationToken.None);
            // A decision taken that could not start is put aside with why, as one refused at its validation is: it is not offered again as a decision to take. A run of it that is under way (or waits for a person) is
            // never overwritten
            if (problems.Get(ready.Entry.ProblemId) is not { State: ProblemState.InProgress or ProblemState.Escalated })
            {
                await bots.PutAsideAsync(ready.Entry, refusal, cancellationToken);
            }
        }
    }

    internal async Task<ValidatedProblem> StartAsync(PreparedProblem one, CancellationToken cancellationToken, int priority = FlowPriority.Normal)
    {
        if (one.Entry is not { } entry)
        {
            return one.Refused ?? new ValidatedProblem(one.RowId, null, null, null, "refused");
        }
        var id = one.RowId;
        // The approval is the validation of the signed-in account (ADR 0072): a record, made here, that the conductor reads when it starts the problem
        if (services.GetService<PreparedApprovals>() is not { } approvals)
        {
            return new ValidatedProblem(id, entry.ProblemId, null, null, "noApproval");
        }
        // A repository whose description was set aside has no known protection: nothing is started for it, a problem that waited in the line included (ADR 0129)
        if (SetAside(entry) is { } refused)
        {
            return new ValidatedProblem(id, entry.ProblemId, null, null, "descriptionRefused", Detail: refused);
        }
        // The one door of every start, a problem that waited in the line included: what staging cannot compile does not go through while the option is on (ADR 0126)
        if (await KeptOutAsync(entry, cancellationToken) is { } keptOut)
        {
            return new ValidatedProblem(id, entry.ProblemId, null, null, "stagingCannotBuild", Detail: keptOut);
        }
        approvals.Prepare(entry, entry.Validation.By);
        // The staging of the test bed is declared, and its baseline is the snapshot of the lab VMs (a reset brings them back to it)
        var result = await conductor.StartAsync(entry, StagingDeclaration.DeclaredStaging, StagingRequirement.Dependencies, StagingState.BaselineProven, cancellationToken, priority);
        if (result.Ok)
        {
            // The same row is the same problem: what a run of it made (a repair, the pull request that carried it) is not the business of the run that starts now
            services.GetService<RepairRegistry>()?.Forget(entry.ProblemId);
        }
        if (result.Ok && result.Mission is { } mission && entry.Plan is { } plan)
        {
            // What the lead decided and why is shown with the first mission of the problem
            progress.Add(mission.Id, $"the lead planned: {plan.Summary} ({string.Join(" | ", plan.Reasons)})");
            if (plan.Complex)
            {
                progress.Add(mission.Id, $"the lead marked the problem complex: {plan.ComplexReason ?? "no reason given"}");
            }
        }
        // A plain secret that the repository's CI gives to the branches the agent pushes is accepted, and said once, so that the maintainer knows which one to revoke if it ever leaked (ADR 0063)
        if (result.Ok && result.Mission is { } started)
        {
            foreach (var notice in result.FrameNotices)
            {
                progress.Add(started.Id, $"noted: {notice}");
                // The progress of a mission is kept in memory: the trail keeps which secret to revoke
                _ = await audit.RecordAsync(MissionAuditEvents.ProblemStarted, entry.ProblemId, $"noted: {notice}", CancellationToken.None);
            }
        }
        return result.Ok
            ? new ValidatedProblem(id, entry.ProblemId, result.Mission?.Id, result.Mission?.World.ToString(), null)
            : NotStarted(id, entry, result);
    }

    // Why the description of one of the repositories of a problem is set aside (ADR 0129), or null
    private string? SetAside(PlanEntry entry) =>
        services.GetService<IApplicationCatalog>() is { } applications ? entry.Repositories.Select(applications.RefusalOf).FirstOrDefault(reason => reason is not null) : null;

    // Why one of the repositories of a problem is kept out of staging by the option (ADR 0126), or null
    private async Task<string?> KeptOutAsync(PlanEntry entry, CancellationToken cancellationToken)
    {
        if (services.GetService<StagingBuildGuard>() is not { } guard)
        {
            return null;
        }
        foreach (var repository in entry.Repositories)
        {
            if (await guard.WhyRefusedAsync(repository, cancellationToken) is { } why)
            {
                return why;
            }
        }
        return null;
    }

    // A repository that is not admitted (ADR 0063) is told by its code, with what the forge showed of it (which workflow, which setting, what its description lacks), so that the maintainer knows what to change
    private static ValidatedProblem NotStarted(string rowId, PlanEntry entry, ConductResult result)
    {
        var refusal = result.Refusal ?? "refused";
        if (!result.Failures.Any(ProblemConductor.IsFrameFailure))
        {
            return new ValidatedProblem(rowId, entry.ProblemId, null, null, refusal);
        }
        return new ValidatedProblem(rowId, entry.ProblemId, null, null, "notAdmitted", Detail: result.FrameReasons.Count == 0 ? refusal : string.Join("; ", result.FrameReasons));
    }

    /// <summary>A bot's pull request that the runner refused goes back in the line (see <see cref="BotPullRequests"/>).</summary>
    public Task RequeueAfterRefusalAsync(string problemId, CancellationToken cancellationToken) => bots.RequeueAfterRefusalAsync(problemId, cancellationToken);

    // The gate is the repository's, in the same registry as the locks of the problems (their keys are problem identifiers, which never start with this prefix)
    internal static string GateKey(string repository) => $"repository:{repository}";
}
