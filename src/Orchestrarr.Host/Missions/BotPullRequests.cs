using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// The pull requests of bots in the line (ADR 0055), one place for what a bot did or must do: the forge is read when the turn comes (<see cref="PullRequestFreshness"/>), and the verdict is applied the same way whether the problem was
/// just validated or waits in the line: followed on the bot's new head, parked while its bot is asked to rebase it, done by another operation when its bot closed it, or put aside with the reason. The starter of problems decides when;
/// this decides what.
/// </summary>
internal sealed class BotPullRequests(IServiceProvider services, MissionsOptions options, ProblemParking parking, IProblemStore problems, ProblemQueue line, ProblemLocks locks, IMissionAudit audit, TimeProvider time)
{
    // How many times a merge state that the forge has not worked out yet is read again
    private const int UnknownReads = 3;

    // What the forge says of the pull request now, against what was ticked. A problem with no pull request, or a forge that does not answer, is ready as it was
    // waitForMergeState: at validation, an unknown merge state is asked again after a short wait; in the passes over the line it is not (a pass holds the repository's gate, and the next pass reads it again)
    // unreadIsLeft: what cannot be read is not ready (a pull request that a lot is about to carry: unknown counts as failing, ADR 0035)
    internal async Task<FreshnessVerdict> JudgeAsync(PlanEntry entry, CancellationToken cancellationToken, bool waitForMergeState = true, bool unreadIsLeft = false)
    {
        if (entry.PullRequest is not { } number || entry.Repositories.Count != 1 || services.GetService<IPullRequestFacts>() is not { } facts)
        {
            return unreadIsLeft ? new FreshnessVerdict(Freshness.Left, null, "the pull request cannot be read on the forge") : new FreshnessVerdict(Freshness.Ready, null, null);
        }
        var read = await facts.ReadAsync(entry.Repositories[0], number, cancellationToken);
        // The forge works out whether a pull request still merges when it is asked, a moment after a merge moved the base: an unknown state is asked again before it is taken for a clean one
        for (var attempt = 0; waitForMergeState && attempt < UnknownReads && read is { Merged: false, Merge: MergeState.Unknown }; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, options.BotRebaseUnknownWaitSeconds)), time, cancellationToken);
            read = await facts.ReadAsync(entry.Repositories[0], number, cancellationToken);
        }
        return unreadIsLeft && read is null ? new FreshnessVerdict(Freshness.Left, null, "the pull request cannot be read on the forge") : PullRequestFreshness.Of(entry, read, IsBot);
    }

    private bool IsBot(string? login) => login is not null && options.BotAuthorsInEffect.Contains(login, StringComparer.OrdinalIgnoreCase);

    /// <summary>What becomes of a problem that waits in the line, from the verdict on its pull request. True when it is ready to start (nothing else of the lot is read in this pass).</summary>
    internal async Task<bool> ApplyInLineAsync(PlanEntry entry, FreshnessVerdict verdict, CancellationToken cancellationToken)
    {
        var id = entry.ProblemId;
        switch (verdict.Kind)
        {
            case Freshness.Left:
                _ = line.Remove(id);
                _ = parking.Release(id);
                _ = await audit.RecordAsync(MissionAuditEvents.QueuedProblemRefused, id, $"left the line without starting: {verdict.Reason}", CancellationToken.None);
                await PutAsideAsync(entry, verdict.Reason ?? "the pull request moved", cancellationToken);
                return false;
            case Freshness.Superseded:
                _ = line.Remove(id);
                _ = parking.Release(id);
                await DoneByAnotherAsync(entry, verdict, cancellationToken);
                return false;
            case Freshness.NeedsRebase:
                // A new head is the bot answering: the wait starts again from it (a bot that keeps up with a base that keeps moving is not put aside for it), and the requests it answered no longer count against it:
                // BotRebaseRequestsInAll bounds the requests left unanswered, never the place of a pull request in its lot (each merge before it puts it behind again; the maintainer, 2026-12-01: what is validated goes)
                // What a developer does with a pull request that is behind its base when its turn comes: brings the base into it, and goes on (ADR 0102); the bot is asked only when that cannot be done. Not before its
                // turn: an operation ahead of it in the lot would put it behind again
                var update = IsItsTurn(entry) ? await TryUpdateBranchAsync(entry, verdict, cancellationToken) : null;
                if (update is { Updated: true, HeadSha: { } updated })
                {
                    _ = line.Replace(id, entry with { HeadSha = updated });
                    _ = parking.Release(id);
                    return true;
                }
                var before = parking.Get(id);
                if (verdict.Head is { } newer)
                {
                    _ = line.Replace(id, entry with { HeadSha = newer });
                    before = before is null ? null : before with { Since = time.GetUtcNow(), Requests = 0, LastRequested = null, LotWasBusy = false, AllRequests = 0 };
                }
                _ = await ParkAsync(entry, verdict, before, update is not null, cancellationToken);
                return false;
            case Freshness.Followed:
                _ = line.Replace(id, entry with { HeadSha = verdict.Head });
                _ = parking.Release(id);
                await FollowedAsync(id, verdict.Head, cancellationToken);
                return true;
            default:
                _ = parking.Release(id);
                return true;
        }
    }

    /// <summary>The bot made the pull request again on a new head: the work follows it, and the trail says so.</summary>
    internal async Task FollowedAsync(string problemId, string? head, CancellationToken cancellationToken) =>
        _ = await audit.RecordAsync(MissionAuditEvents.ProblemFollowedBot, problemId, $"the bot made the pull request again: the work follows its new head {Short(head)}", cancellationToken);

    /// <summary>The bot closed its pull request because another change brought what it carried: nothing is left to do, and the problem is done by another operation.</summary>
    internal async Task DoneByAnotherAsync(PlanEntry entry, FreshnessVerdict verdict, CancellationToken cancellationToken)
    {
        _ = await audit.RecordAsync(MissionAuditEvents.ProblemClosed, entry.ProblemId, $"nothing left to do: {verdict.Reason}", CancellationToken.None);
        await SettleBeforeStartAsync(entry, ProblemState.Closed, $"done by another operation: {verdict.Reason}", cancellationToken);
    }

    /// <summary>
    /// Whether it is the problem's turn on its lot, as <see cref="ProblemQueue.TakeReady"/> decides it: nothing that could start waits before it (a problem that a person held, or that waits for its bot, is not ahead of anyone). The one
    /// definition, at validation (the problem is not in the line yet) and in the line; whether the lot is busy is the caller's (the line is read only when the lot is free).
    /// </summary>
    internal bool IsItsTurn(PlanEntry entry) =>
        ProblemQueue.InOrder(line.Waiting().Where(waiting => waiting.Entry.Repositories.Count == 1 && waiting.Entry.Repositories[0] == entry.Repositories[0] && waiting.Held is null
            && (waiting.Entry.ProblemId == entry.ProblemId || !parking.IsParked(waiting.Entry.ProblemId)))).FirstOrDefault() is not { } first || first.Entry.ProblemId == entry.ProblemId;

    /// <summary>
    /// A bot's pull request that is behind its base, when it is about to start, is brought up to it by the gateway itself (GitHub's "update branch"), from the head that is ticked or followed (ADR 0102). The head it is at afterwards, or null
    /// when nothing was done (a conflict, which the forge refuses, or any other refusal): then the bot is asked, as before. Bounded by the turns of the problem: it is asked only when the problem starts, and a problem comes back to its turn
    /// only through <see cref="RequeueAfterRefusalAsync"/>, which is bounded.
    /// </summary>
    internal async Task<BranchUpdate?> TryUpdateBranchAsync(PlanEntry entry, FreshnessVerdict verdict, CancellationToken cancellationToken)
    {
        var expected = verdict.Head ?? entry.HeadSha;
        if (entry.PullRequest is not { } number || entry.Repositories.Count != 1 || string.IsNullOrEmpty(expected) || services.GetService<IForgeActs>() is not { } acts)
        {
            return null;
        }
        // The act is written before it is made: a shutdown in the middle must not leave a commit on the branch that the trail does not name
        _ = await audit.RecordAsync(MissionAuditEvents.BranchUpdated, entry.ProblemId, $"asks the forge to bring the branch of the pull request up to its base, from {Short(expected)}", CancellationToken.None);
        var update = await acts.UpdateBranchAsync(entry.Repositories[0], number, expected, cancellationToken);
        _ = await audit.RecordAsync(MissionAuditEvents.BranchUpdated, entry.ProblemId,
            update.Updated ? $"brought the branch of the pull request up to its base itself: {Short(expected)} → {Short(update.HeadSha)}" : $"could not bring the branch of the pull request up to its base ({update.Error ?? "no reason given"})", CancellationToken.None);
        return update;
    }

    // The command that asks the bot: to make the pull request again when another account pushed to it and the gateway's update was refused (only if the gateway's own push is what would be replaced), to rebase it when nobody else pushed; none otherwise
    private async Task<string?> CommandForAsync(FreshnessVerdict verdict, bool recreate, CancellationToken cancellationToken)
    {
        if (recreate)
        {
            return await GatewayPushedAsync(verdict, cancellationToken) ? CommandOf(options.BotRecreateCommands, verdict.Author) : null;
        }
        return verdict.OthersPushed ? null : CommandOf(options.BotRebaseCommands, verdict.Author);
    }

    // The pull request is behind its base or in conflict: the bot is asked to rebase it with its own command (Missions:BotRebaseCommands), at most BotRebaseRequests times in one wait and BotRebaseRequestsInAll in the life of the
    // problem, and after BotRebaseWaitMinutes without a new head the problem is put aside with the reason. A bot that has no command is not waited for. True when it is parked, false when it was put aside
    // A bot does not rebase a branch that someone else pushed to (the gateway's update, ADR 0102), but it makes the pull request again from scratch when asked (Missions:BotRecreateCommands, ADR 0107): once its own turn came and the forge
    // refused the update too, it is asked that, under the same bounds; a bot that has no such command is put aside. Before its turn it only waits for it (updateTried: the gateway asked the forge in this pass)
    // Only the gateway's own push is replaced: a person who pushed a fix to the bot's branch, or whose commit is on it, would lose it in a recreate, so that pull request is put aside as before
    internal async Task<bool> ParkAsync(PlanEntry entry, FreshnessVerdict verdict, ParkedProblem? before, bool updateTried, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var id = entry.ProblemId;
        var reason = verdict.Reason ?? "it is behind its base branch";
        var author = verdict.Author;
        var recreate = verdict.OthersPushed && updateTried;
        var command = await CommandForAsync(verdict, recreate, cancellationToken);
        var asks = recreate ? "make the pull request again" : "rebase the pull request";
        var why = recreate ? ", since another account pushed to its branch" : string.Empty;
        if (recreate && command is null)
        {
            await PutAsideBeforeStartAsync(entry, $"its bot no longer rebases the pull request, since another account pushed to its branch, the forge did not update it, and the bot is not asked to make it again (it has no command for that, or the push was not the gateway's) ({reason})", cancellationToken);
            return false;
        }
        if (!verdict.OthersPushed && command is null)
        {
            await PutAsideBeforeStartAsync(entry, $"its bot ({author ?? "unknown"}) has no command to ask it to rebase the pull request ({reason})", cancellationToken);
            return false;
        }
        // While another operation of its lot held the lot, the clock of the bot did not run and the base moved (that operation was merged): the wait starts again from now (ADR 0055)
        if (before is { LotWasBusy: true })
        {
            before = before with { Since = now, Requests = 0, LastRequested = null, LotWasBusy = false };
        }
        var since = before?.Since ?? now;
        if (now - since >= TimeSpan.FromMinutes(Math.Max(1, options.BotRebaseWaitMinutes)))
        {
            await PutAsideBeforeStartAsync(entry, $"the bot did not rebase the pull request within {options.BotRebaseWaitMinutes} minutes ({reason})", cancellationToken);
            return false;
        }
        var requests = before?.Requests ?? 0;
        var all = before?.AllRequests ?? 0;
        var lastRequested = before?.LastRequested;
        var due = lastRequested is null || now - lastRequested >= TimeSpan.FromMinutes(Math.Max(1, options.BotRebaseWaitMinutes) / (double)Math.Max(1, options.BotRebaseRequests));
        if (command is not null && requests < options.BotRebaseRequests && all < options.BotRebaseRequestsInAll && due && entry.PullRequest is { } number && services.GetService<IForgeActs>() is { } acts)
        {
            var asked = await acts.RequestBotRebaseAsync(entry.Repositories[0], number, command, cancellationToken);
            _ = await audit.RecordAsync(MissionAuditEvents.BotRebaseRequested, id, asked ? $"asked the bot to {asks}{why} ({reason})" : $"the forge did not take the request to {asks} ({reason})", CancellationToken.None);
            requests++;
            all++;
            lastRequested = now;
        }
        if (before is null)
        {
            _ = await audit.RecordAsync(MissionAuditEvents.ProblemParked, id, $"waits for its bot to {asks}, the lot goes on: {reason}", CancellationToken.None);
        }
        parking.Set(id, new ParkedProblem(since, requests, now, lastRequested, reason, all));
        return true;
    }

    private async Task<bool> GatewayPushedAsync(FreshnessVerdict verdict, CancellationToken cancellationToken) =>
        !verdict.OthersCommitted && verdict.PushedBy is { Length: > 0 } pusher && services.GetService<IForgeActs>() is { } acts && await acts.AccountAsync(cancellationToken) is { Length: > 0 } account
            && string.Equals(pusher, account, StringComparison.OrdinalIgnoreCase);

    private static string? CommandOf(Dictionary<string, string> commands, string? author) =>
        author is not null && commands.TryGetValue(author, out var written) && !string.IsNullOrWhiteSpace(written) ? written : null;

    internal async Task PutAsideBeforeStartAsync(PlanEntry entry, string why, CancellationToken cancellationToken)
    {
        _ = line.Remove(entry.ProblemId);
        _ = parking.Release(entry.ProblemId);
        _ = await audit.RecordAsync(MissionAuditEvents.QueuedProblemRefused, entry.ProblemId, $"put aside: {why}", CancellationToken.None);
        await PutAsideAsync(entry, why, cancellationToken);
    }

    /// <summary>
    /// The runner refused a pull request before building (it conflicts with its base, or it moved: its bot made it again while it was being proved). A **bot's** pull request is put back in the line on the head it is at now, a bounded number
    /// of times (<see cref="MissionsOptions.BotRebaseRequests"/>), and goes through the same turn (parked, rebased, followed); anyone else's is ended, as ADR 0049 said (ADR 0055).
    /// </summary>
    public async Task RequeueAfterRefusalAsync(string problemId, CancellationToken cancellationToken)
    {
        if (problems.Get(problemId) is not { Entry: { PullRequest: { } number, Repositories.Count: 1 } entry } || parking.Requeues(problemId) >= options.BotRebaseRequests
            || services.GetService<IPullRequestFacts>() is not { } facts)
        {
            return;
        }
        var read = await facts.ReadAsync(entry.Repositories[0], number, cancellationToken);
        if (read is null || read.Merged || read.Closed || !IsBot(read.Author) || !PullRequestFreshness.IsTheBotsOwn(read))
        {
            return;
        }
        var gate = locks.Of(ProblemStarter.GateKey(entry.Repositories[0]));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (line.Contains(problemId))
            {
                return;
            }
            _ = parking.AddRequeue(problemId);
            _ = line.Enqueue(new QueuedProblem($"{DecisionTable.PullRequestRowPrefix}{entry.Repositories[0]}#{number}", entry with { HeadSha = read.HeadSha }, time.GetUtcNow()));
            _ = await audit.RecordAsync(MissionAuditEvents.ProblemQueued, problemId, "the bot made the pull request again while it was proved: it goes back in the line on its new head", CancellationToken.None);
        }
        finally
        {
            _ = gate.Release();
        }
    }

    // A problem that leaves the line without having started is **settled in the flow, with its reason**, so that the maintainer sees it where he follows the work (a failed problem put aside, or one that another operation did), not only in the audit trail
    internal Task PutAsideAsync(PlanEntry entry, string reason, CancellationToken cancellationToken) =>
        SettleBeforeStartAsync(entry, ProblemState.Failed, $"put aside before it started: {reason}", cancellationToken);

    internal async Task SettleBeforeStartAsync(PlanEntry entry, ProblemState state, string note, CancellationToken cancellationToken)
    {
        if (services.GetService<PreparedApprovals>() is { } approvals)
        {
            var approval = approvals.Prepare(entry, entry.Validation.By);
            var now = time.GetUtcNow();
            problems.Save(new ProblemRun(entry.ProblemId, entry.ApplicationId, state, now, entry, entry.MaxWorld, true, approval, Note: note, EndedAt: now));
        }
    }

    private static string Short(string? sha) => sha is { Length: > 8 } ? sha[..8] : sha ?? string.Empty;
}
