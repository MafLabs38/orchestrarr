namespace Orchestrarr.Core.Missions;

/// <summary>
/// What happens to a mission that failed a check of the code, or that the controller judged to have failed: **one table, one place** (the order of the cases is the precedence).
/// A release that does not verify is a failed push (D-93, ADR 0040): its mission ends, the problem stays in progress and the loop starts again in the first world, through the same worlds and the same
/// checks, under the same approval, with the same budgets and without another validation.
/// </summary>
public sealed partial class ProblemConductor
{
    private enum Route
    {
        /// <summary>The mission goes back to its worker where it is (the number of send-backs is bounded).</summary>
        SendBackInPlace,

        /// <summary>A person decides.</summary>
        Escalate,

        /// <summary>The work stops: nothing that going back could change.</summary>
        Stop,

        /// <summary>A bound of the loop or a budget is reached: the work stops cleanly and the problem waits for the maintainer with what was tried (CASE-14), never as a failure.</summary>
        OutOfBudget,

        /// <summary>The release did not verify: the problem is fixed forward in staging, or goes to a person with no staging (ADR 0058).</summary>
        BackToFirstWorld,

        /// <summary>The merge turned the integration branch red: the problem goes back to the staging world to bring it back to green (ADR 0055).</summary>
        FixForward,
    }

    // The rules, in the order of their precedence: the first that holds decides (what a person must decide first, then what stops the work, then what a restart repairs in the release world). A pipeline result that is not
    // known yet is no rule of its own: it only keeps a release from being repaired by a restart, so that the mission goes back where it is. An artifact or a commit that is not the one proved and accepted is an anomaly of the
    // pipeline or of the supply chain that code does not repair (D-90): a person's, before a used-up budget so that it leaves its trace. A release that failed under a standing rule is a person's too (nobody approved that
    // problem), and comes before the stops of the loop and of the budget so that the maintainer is told what failed; only the global stop comes before it. A merge on a branch that was red before it cannot be mended by any
    // mission of this problem (ADR 0055); one that turned the branch red is fixed forward in staging as a developer does (ADR 0055); a release that did not verify never stays in the release world (D-93, ADR 0040, 0058).
    private static (Route Route, string Why) RouteOf(World world, IReadOnlyList<PreconditionFailure> failures, bool controllerJudgedFailed = false, bool underStandingRule = false)
    {
        bool Has(PreconditionFailure failure) => failures.Contains(failure);
        var release = world == World.Release;
        var git = world == World.Git;
        var repairsByRestart = release && !Has(PreconditionFailure.CiResultNotKnown)
            && (controllerJudgedFailed || (failures.Count > 0 && failures.All(failure => failure is PreconditionFailure.CiNotGreenOnExactCommit)));
        (bool Holds, Route Route, string Why)[] rules =
        [
            (release && Has(PreconditionFailure.ArtifactNotProvedInStaging), Route.Escalate, "the artifact that runs is not the one proved in staging: a person decides"),
            (Has(PreconditionFailure.KillSwitchEngaged), Route.Stop, "the global stop is engaged"),
            // The frame of the repository fails since the problem was admitted: the agent cannot change it, so a person decides (ADR 0063), never a send-back that would only use up the loop
            (failures.Any(IsFrameFailure), Route.Escalate, "the frame of the repository does not admit the merge, or could not be read (the merge may deploy, a branch the product pushes could reach a write credential, tags, the agent's identity): a person decides"),
            (underStandingRule && repairsByRestart, Route.Escalate, "a release that was approved by a standing rule did not verify: nobody approved this problem, a person decides"),
            (release && Has(PreconditionFailure.ReleaseCommitIsNotTheAcceptedOne), Route.Escalate, "the commit that is released is not the one that was accepted: a person decides"),
            (Has(PreconditionFailure.LoopLimitReached), Route.OutOfBudget, "the loop reached its limit"),
            (Has(PreconditionFailure.BudgetUnavailable), Route.OutOfBudget, "the budget is used up"),
            (git && Has(PreconditionFailure.IntegrationBranchRedBeforeMerge), Route.Escalate, "the change is merged, and the integration branch was already red before the merge: a person decides (the red pipeline is a row of its own)"),
            (git && Has(PreconditionFailure.IntegrationBranchRedAfterMerge), Route.FixForward, "the merge turned the integration branch red: the problem goes back to the staging world to bring it back to green"),
            (repairsByRestart, Route.BackToFirstWorld, "the release did not verify: the problem goes back to the first world"),
        ];
        foreach (var (holds, route, why) in rules)
        {
            if (holds)
            {
                return (route, why);
            }
        }
        return (Route.SendBackInPlace, "a check of the code failed: the mission is sent back");
    }

    private async Task<ConductResult> RouteFailuresAsync(Mission mission, ProblemRun run, IReadOnlyList<PreconditionFailure> failures, bool controllerJudgedFailed = false)
    {
        var (route, why) = RouteOf(mission.World, failures, controllerJudgedFailed, run.Approval.Certificate.Kind == CertificateKind.Rule);
        return route switch
        {
            Route.Escalate => Moved(await EscalateAsync(run, mission, why), "escalated to the maintainer", failures),
            Route.Stop => Moved(await EndAsync(run, mission, MissionEvent.EndedByController, why), $"{why}: the work stops", failures),
            Route.OutOfBudget => Moved(await EscalateAsync(run, mission, why == BudgetUsedUp ? why : $"{BudgetUsedUp}: {why}"), $"{why}: the work stops and waits for the maintainer", failures),
            Route.BackToFirstWorld => await BackToFirstWorldAsync(mission, run, failures),
            Route.FixForward => await FixForwardAsync(mission, run, failures),
            _ => Moved(await SendBackAsync(mission, run), why, failures),
        };
    }

    // An answer where a check failed and the mission moved: not Ok, the mission that came out of it, the failures that decided
    private static ConductResult Moved(ConductResult inner, string refusal, IReadOnlyList<PreconditionFailure> failures) =>
        inner.Ok ? new ConductResult(false, refusal, failures, inner.Mission, inner.Mandate) : inner;

    // The controller judged that the release does not verify (a send-back in the release world): the facts of the control plane are read all the same and the one table routes them with that judgement
    private async Task<ConductResult> ReleaseJudgedFailedAsync(Mission mission, ProblemRun run, CancellationToken cancellationToken) =>
        await RouteFailuresAsync(mission, run, await ClosingChecksAsync(run, mission, dossiers.Get(mission.Id), cancellationToken), controllerJudgedFailed: true);

    // The release did not verify, said by the facts of the control plane (a pipeline that failed), by its runner (the deployment or the verification failed) or by the controller's judgement of the dossier. The change is merged,
    // so going back to the first world with the problem as it was approved would prove a pull request that the merge closed: the problem is fixed forward in staging (ADR 0058), or goes to a person when it has no staging
    private async Task<ConductResult> BackToFirstWorldAsync(Mission mission, ProblemRun run, IReadOnlyList<PreconditionFailure> failures)
    {
        if (!run.UsesStaging)
        {
            return Moved(await EscalateAsync(run, mission, "the release failed after the merge and the application has no staging to fix it forward in: a person decides"), "the release did not verify: a person decides", failures);
        }
        return await FixForwardAsync(mission, run, failures, afterRelease: true);
    }
}
