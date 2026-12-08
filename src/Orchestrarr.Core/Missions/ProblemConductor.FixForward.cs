namespace Orchestrarr.Core.Missions;

/// <summary>
/// A merge that turned the integration branch red (ADR 0055): the change is in, so going back cannot un-merge it, and ending the problem would leave a red branch that holds every other operation of the lot. The problem is fixed
/// forward, as a developer does: it goes back to the staging world as a problem with no pull request, where a free agent (ADR 0048) works on the integration branch as it is now and brings its pipeline back to green; the gateway
/// carries that change into a pull request, and the Git world merges it with every pipeline green. Same approval, same budgets and bounds of the loop, no other validation; the problem goes ahead of the normal ones (a hot lot,
/// ADR 0050), and its lot waits because the problem is still in progress on it. **It is fixed forward as many times as it is worth it** (the maintainer, 2026-11-27): the problem counts its fixes forward, the controller that judges
/// each one is told how many did not hold and escalates a fix that repeats one or does not say why the last one did not hold, and the bound of the loop (<see cref="LoopPolicy.MaxFixesForwardPerProblem"/>) is the block above it.
/// </summary>
public sealed partial class ProblemConductor
{
    private const string FixForwardReason = "the merge turned the integration branch red: the problem goes back to staging to fix it forward";

    private async Task<ConductResult> FixForwardAsync(Mission mission, ProblemRun run, IReadOnlyList<PreconditionFailure> failures, bool afterRelease = false)
    {
        var cause = afterRelease ? "the release failed after the merge" : "the merge turned the integration branch red";
        // A fix needs a world where an agent can work: an application with no staging has none, and the work stops with the reason
        if (!run.UsesStaging)
        {
            return Moved(await EndAsync(run, mission, MissionEvent.EndedByController, "the merge turned the integration branch red and the application has no staging world to fix it in"), "the integration branch is red: the work stops", failures);
        }
        // The power is read again here, as at every crossing
        if (HighestNow(run.Entry, run.Approval) is not { } highest || highest < World.Git)
        {
            return await EndAsync(run, mission, MissionEvent.EndedByController, "the powers of the problem no longer reach the Git world, or the grant was withdrawn");
        }
        // The block above the controller's judgement: a branch that stays red after so many fixes forward is a person's to look at
        if (run.FixesForward >= options.Loop.MaxFixesForwardPerProblem)
        {
            var why = Text($"{cause} again after {run.FixesForward} fix(es) forward, the most the loop allows");
            return Moved(await EscalateAsync(run, mission, why), $"{why}: a person decides", failures);
        }
        var merged = dossiers.Get(mission.Id)?.Commit;
        var (ended, refusal) = await EndToReturnToStagingAsync(mission, run, afterRelease ? "the release did not verify: the problem is fixed forward in staging" : FixForwardReason, MissionAuditEvents.MissionEnded,
            Text($"{cause}{(merged is null ? "" : $" ({merged})")}{(failures.Count > 0 ? $" ({string.Join(", ", failures)})" : "")}: back to staging to fix it forward"));
        if (ended is null)
        {
            return ConductResult.Fail(refusal ?? "refused");
        }
        // What the agent is told of a failed release: the step its runner said failed, the red pipeline when that is what the facts say, else that the controller judged it; never the output of the build or of the application
        var releaseFailure = afterRelease ? ReleaseFailureFor(dossiers.Get(mission.Id), failures) : null;
        // The check that the repository declares for its deployment is the maintainer's text, and it is what failed: the agent is told it, to run it itself (it is not told the output)
        var declaredCheck = releaseFailure?.StartsWith(MissionEvidence.DataCheckStep + ":", StringComparison.Ordinal) == true ? DeclaredAround(run.Entry)?.Verify : null;
        var entry = FixForwardEntry(run.Entry, merged, highest, run.FixesForward + 1, releaseFailure, declaredCheck);
        var priority = FlowPriority.Raised(run.Priority);
        var opened = await OpenAsync(run with { Entry = entry, CurrentWorld = World.Staging, Priority = priority, FixesForward = run.FixesForward + 1 }, World.Staging, MandateSource.Controller);
        await BestEffortAsync(MissionAuditEvents.PriorityRaised, run.ProblemId, Text($"{cause}: priority {run.Priority} to {priority}"));
        return opened.Ok ? Moved(opened, $"{cause}: the problem goes back to staging to fix it forward", failures) : new ConductResult(false, opened.Refusal, opened.Failures, ended, null);
    }

    private static string? ReleaseFailureFor(Dossier? released, IReadOnlyList<PreconditionFailure> failures)
    {
        if (MissionEvidence.ReleaseFailureOf(released?.EvidenceDigests) is { } step)
        {
            return step;
        }
        // A red pipeline on the released commit is fixed forward as a red pipeline
        return failures.Contains(PreconditionFailure.CiNotGreenOnExactCommit) ? null : JudgedNotToVerify;
    }

    // A release that failed with no word of its runner nor a red pipeline: the controller judged, from the facts and the dossier, that it does not verify
    private const string JudgedNotToVerify = "judged";

    // What the description of the repository declares to be run around its deployment (CASE-18, CASE-12): then a release is verified only with the runner's word that it was done
    private Applications.DeclaredCommands? DeclaredAround(PlanEntry entry) =>
        entry.Repositories.Count > 0 ? services.Applications.Find($"repository:{entry.Repositories[0]}")?.Declared : null;

    // The declared check (one line of at most 500 characters, the description keeps it so) with how it is run: the container's name and the published port are given to it as the release gives them
    private static string TheCheck(string? command) => string.IsNullOrWhiteSpace(command)
        ? string.Empty
        : Text($" That check is the repository's own, declared by its maintainer, and it is the one that failed: `{command}`. Run it here against your own container, started the way production starts it, with ORCH_CONTAINER set to the container's name and ORCH_PORT to its published port; the change is good when it passes.");

    private static string ReleaseStep(string failure) => failure switch
    {
        _ when failure.StartsWith(MissionEvidence.VerifyStep + ":", StringComparison.Ordinal) => "of its verification (the application did not answer its health route)",
        _ when failure.StartsWith(MissionEvidence.DeployStep + ":", StringComparison.Ordinal) => "of its deployment (the image did not build or the container did not start)",
        _ when failure.StartsWith(MissionEvidence.BackupStep + ":", StringComparison.Ordinal) => "of the backup that is taken before the deployment (nothing was deployed, the data was not touched)",
        _ when failure.StartsWith(MissionEvidence.RestoreStep + ":", StringComparison.Ordinal) => "of loading the data again after the deployment (the backup is kept and is loaded again by the next release)",
        _ when failure.StartsWith(MissionEvidence.DataCheckStep + ":", StringComparison.Ordinal) => "of the check that the repository declares for its deployment (the application answered, but what it must do did not work)",
        _ => "that the controller judged, from the facts and the dossier, not to verify",
    };

    // The problem as it is worked now: no pull request (the change is merged), the objective and the instruction of the staging world say what to fix, and the later worlds of the plan stay what the lead planned
    /// <param name="entry">The problem as it was approved.</param>
    /// <param name="merged">The commit the merge made, when it is known.</param>
    /// <param name="highest">The highest world the powers reach now.</param>
    /// <param name="attempt">Which fix forward of the problem this is, from 1.</param>
    /// <param name="releaseFailure">The step of a release that failed after the merge (<c>deploy:exit=1</c>, <c>verify:exit=1</c>; CASE-06): the problem is then fixed forward for the release, not for a red pipeline. Only the step, never the
    /// output of the build or of the application (the repository's text): the agent reproduces it.</param>
    /// <param name="declaredCheck">The command that the description declares for the deployment, when it is the step that failed (CASE-18): the agent runs it against its own container.</param>
    internal static PlanEntry FixForwardEntry(PlanEntry entry, string? merged, World highest, int attempt = 1, string? releaseFailure = null, string? declaredCheck = null)
    {
        // A fix forward that did not hold is the change that was merged last: its objective is already a fix forward's, and is not quoted again
        var change = entry.PullRequest is { } number && entry.Repositories.Count == 1 ? Text($"pull request #{number} of {entry.Repositories[0]}") : Text($"the change for \"{entry.Objective}\"");
        if (attempt > 1)
        {
            change = "the previous fix forward of this problem";
        }
        var again = attempt > 1 ? Text($" This is fix forward {attempt} of this problem: the {attempt - 1} before it did not hold. Find out why the last one did not, and do not repeat it.") : "";
        var at = merged is { Length: >= 8 } commit ? Text($" at commit {commit[..8]}") : "";
        var objective = releaseFailure is null
            ? Text($"The integration branch of {string.Join(", ", entry.Repositories)} is green again: the merge of {change}{at} turned its pipeline red.{again}")
            : Text($"The integration branch of {string.Join(", ", entry.Repositories)} deploys and answers its health check again: the release of {change}{at} failed in production.{again}");
        var instruction = releaseFailure is null
            ? Text($"The merge of {change} into the integration branch{at} turned the pipeline of the integration branch red.{again} Find out why (run the steps of its pipeline here, on the branch as it is now) and make the change that brings it back to green. {PipelineChanges.RepairRules} Keep what was merged unless it cannot be made to work; if it must be undone, say so and why.")
            : Text($"{change} is merged into the integration branch{at}, and its release failed on the deployment machine at the step {ReleaseStep(releaseFailure)}.{again} Reproduce it here the way production builds and runs it (the Dockerfile of the repository: build the image, start the container, call its health route), find why, and make the change that makes it build, start and answer. A base image is raised to the smallest newer version of the same image that the change needs, never replaced by another image. {PipelineChanges.RepairRules} Keep what was merged unless it cannot be made to work; if it must be undone, say so and why.{TheCheck(declaredCheck)}");
        var later = entry.Plan is { Steps.Count: > 0 } plan
            ? plan.Steps.Where(step => step.World > World.Staging).ToList()
            : [.. Enum.GetValues<World>().Where(world => world > World.Staging && world <= highest).Select(world => new PlannedStep(world, null))];
        if (later.Count == 0)
        {
            later.Add(new PlannedStep(World.Git, null));
        }
        var steps = new List<PlannedStep> { new(World.Staging, instruction) };
        steps.AddRange(later);
        var reasons = entry.Plan?.Reasons ?? [];
        return entry with
        {
            Objective = objective,
            PullRequest = null,
            HeadSha = null,
            Plan = new LeadPlan(steps, Complex: false, ComplexReason: null, [.. reasons, releaseFailure is null ? "the merge turned the integration branch red: fixed forward in staging" : "the release failed after the merge: fixed forward in staging"]),
        };
    }
}
