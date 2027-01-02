namespace Orchestrarr.Core.Missions;

/// <summary>
/// The facts the control plane **fetched itself**, never taken from the runner or from the dossier (FR-MAN-7): the diff and the CI status from the forge on the exact
/// commit, the health from Portarr. A mismatch between the worker's claim and these facts fails a check before the controller runs.
/// </summary>
public sealed record PreconditionFacts(
    World World,
    bool PlanCovers,
    bool BudgetAvailable,
    bool KillSwitchEngaged,
    StagingVerdict Staging,
    bool PreviousDossierExists,
    bool? DiffIsClean,
    bool? CiGreenOnExactCommit,
    bool? ArtifactIsTheOneProvedInStaging,
    bool WorkerClaimMatchesFacts,
    LoopVerdict Loop,
    bool? MergeMayDeploy = null,
    bool MergeLeftToTheRelease = false);

public enum PreconditionFailure
{
    PlanDoesNotCover,
    BudgetUnavailable,
    KillSwitchEngaged,
    StagingNotUsable,
    NoPreviousDossier,
    DiffTouchesForbiddenPath,
    CiNotGreenOnExactCommit,
    ArtifactNotProvedInStaging,
    ClaimDoesNotMatchFacts,
    LoopLimitReached,

    /// <summary>The merge of the Git world may deploy (or is not known not to): a merge that deploys is a release-world act, never performed under a Git-world mandate whatever the approval reaches. Not raised for a repository that declares that its merge is its release (ADR 0119): the Git world merges nothing there, and the release world merges.</summary>
    MergeMayDeployUnderGitMandate,

    /// <summary>The pipeline's result for the exact commit is not known (still running, or the source could not read it): added to <see cref="CiNotGreenOnExactCommit"/>, so that a result that is not there is told apart from a pipeline that failed.</summary>
    CiResultNotKnown,

    /// <summary>In the release world: the commit that the release names is not the one that the controller accepted at the crossing into it. Added by the conductor, which holds both, not by the source of the facts.</summary>
    ReleaseCommitIsNotTheAcceptedOne,

    /// <summary>
    /// In the Git world: the change is merged and the pipeline of the integration branch **failed** on the commit of the merge (not pending, not unknown). Added by the conductor from what the source read (ADR 0055): the problem goes
    /// back to the staging world to bring the branch back to green, as a developer fixes forward, instead of ending with a red branch that holds every other operation of its lot.
    /// </summary>
    IntegrationBranchRedAfterMerge,

    /// <summary>
    /// In the Git world: the change is merged, the pipeline of the merge commit failed, and it had failed on the commit before the merge too (ADR 0055): the merge did not turn the branch red. Nothing a mission of this problem can do
    /// changes that, so it goes to a person, and the red pipeline is a row of its own.
    /// </summary>
    IntegrationBranchRedBeforeMerge,

    /// <summary>
    /// The forge could not be read when the facts were asked (its request quota used up, no answer): nothing was observed, so nothing is judged and nothing is granted. Added by the conductor alone, in place of the checks that would
    /// all fail for want of an answer; the grant or the act waits and reads again, as for a pipeline that is not over (ADR 0103).
    /// </summary>
    ForgeNotRead,
}

/// <summary>What the code checks and never leaves to a judgement (FR-MAN-7). The controller judges the rest. <c>DiffTouchesForbiddenPath</c> also covers a diff that is not known: unknown counts as failing.</summary>
public static class MandatePreconditions
{
    /// <summary>The preconditions that these facts fail; none when the act may be judged.</summary>
    /// <param name="facts">The facts.</param>
    /// <param name="requiresStagingProof">Whether the application has a staging: a release then needs the artifact that was proved there (FR-WLD-14).</param>
    public static IReadOnlyList<PreconditionFailure> Check(PreconditionFacts facts, bool requiresStagingProof)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var failures = new List<PreconditionFailure>();
        Add(failures, !facts.PlanCovers, PreconditionFailure.PlanDoesNotCover);
        Add(failures, !facts.BudgetAvailable, PreconditionFailure.BudgetUnavailable);
        Add(failures, facts.KillSwitchEngaged, PreconditionFailure.KillSwitchEngaged);
        // The staging is a condition to start the job and to work in the staging world, where the problem holds it: it is released when the change leaves for the Git world (the pull request is
        // opened), so the later worlds do not ask for it (they ask for the proof that was made there, below)
        Add(failures, facts.World == World.Staging && facts.Staging is not (StagingVerdict.Usable or StagingVerdict.UsableWithNoNet), PreconditionFailure.StagingNotUsable);
        Add(failures, facts.Loop != LoopVerdict.Allowed, PreconditionFailure.LoopLimitReached);
        // The first mission of a problem has no dossier before it; the next worlds do
        Add(failures, facts.World != World.Staging && !facts.PreviousDossierExists, PreconditionFailure.NoPreviousDossier);
        // A diff that is not known to be clean is not clean: unknown counts as failing
        Add(failures, facts.DiffIsClean != true, PreconditionFailure.DiffTouchesForbiddenPath);
        Add(failures, facts.World != World.Staging && facts.CiGreenOnExactCommit != true, PreconditionFailure.CiNotGreenOnExactCommit);
        Add(failures, facts.World != World.Staging && facts.CiGreenOnExactCommit is null, PreconditionFailure.CiResultNotKnown);
        Add(failures, facts.World == World.Release && requiresStagingProof && facts.ArtifactIsTheOneProvedInStaging != true, PreconditionFailure.ArtifactNotProvedInStaging);
        Add(failures, !facts.WorkerClaimMatchesFacts, PreconditionFailure.ClaimDoesNotMatchFacts);
        // A merge that may deploy is a release act (ADR 0035 point 7): refused under a Git-world mandate, unknown counts as deploying. Where the merge is declared to be the release, the Git world does not merge (ADR 0119)
        var mayDeploy = facts.MergeMayDeploy != false;
        Add(failures, facts.World == World.Git && mayDeploy && !facts.MergeLeftToTheRelease, PreconditionFailure.MergeMayDeployUnderGitMandate);
        return failures;
    }

    /// <summary>Whether the only thing that fails is the pipeline of the change (it is red, or its result is not known yet): the one family of failures that time can mend. The act gateway and the conductor both read it here.</summary>
    public static bool OnlyThePipeline(IReadOnlyList<PreconditionFailure> failures) =>
        failures.Count > 0 && failures.All(failure => failure is PreconditionFailure.CiNotGreenOnExactCommit or PreconditionFailure.CiResultNotKnown);

    /// <summary>The forge gave no answer, and nothing else stands in the way: worth asking again.</summary>
    public static bool OnlyTheForgeNotRead(IReadOnlyList<PreconditionFailure> failures) => failures is [PreconditionFailure.ForgeNotRead];

    private static void Add(List<PreconditionFailure> failures, bool failed, PreconditionFailure failure)
    {
        if (failed)
        {
            failures.Add(failure);
        }
    }
}
