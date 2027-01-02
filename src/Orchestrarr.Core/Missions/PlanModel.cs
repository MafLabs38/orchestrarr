namespace Orchestrarr.Core.Missions;

/// <summary>Where a problem is in its life (ARCHITECTURE section 4).</summary>
public enum ProblemState
{
    InPlan,
    InProgress,

    /// <summary>The controller escalated: a decision that belongs to the maintainer, who is told. It waits; it is not a failure.</summary>
    Escalated,
    Closed,
    Failed,
    SetAside,
}

/// <summary>Who validated a plan entry: the person who was signed in (ADR 0072).</summary>
public sealed record Validation(string By);

/// <summary>
/// One row of a lot (ADR 0109, ADR 0111): something that makes the application evolve, validated by the maintainer together with others on the same repository. A pull request of a dependency bot is named by its number, at
/// the commit he saw; a problem that has no pull request (an alert on a dependency, an image that is behind or under a moving tag) is named by its place among those of the lot
/// (<paramref name="Item"/>, from 1). <paramref name="Description"/> is what the control plane read of the row, never the text of the forge.
/// </summary>
public sealed record LotMember(string RowId, int? PullRequest, string? HeadSha, string Description, string? Kind = null, int? Item = null, string? ApplicationId = null)
{
    public const string ItemPrefix = "item-";

    /// <summary>How the member is named to the agent and in its answer: <c>#12</c> for a pull request, <c>item-2</c> for a problem that has none.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Label => PullRequest is { } number ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"#{number}") : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{ItemPrefix}{Item ?? 0}");
}

/// <summary>
/// A problem in the plan with the limits it may be solved within (FR-PLAN-2): how far it may go, the budget, the repository (**exactly one**: a problem is on one codebase, and a problem on several repositories is as many problems, ADR 0041). The plan entry is the first source of power; the
/// grant of the application and the approval are the others (see <see cref="EffectivePower"/>).
/// </summary>
// Brief: the problem as the control plane read it (only the control plane and its lead agent see it). Plan: what the lead proposed and the conductor accepted; it can only stop the work earlier than the powers allow (ADR 0046).
public sealed record PlanEntry(
    string ProblemId,
    string ApplicationId,
    string ProblemClass,
    string Objective,
    IReadOnlyList<string> Repositories,
    World MaxWorld,
    MissionBudget Budget,
    Validation Validation,
    DateTimeOffset ValidatedAt,
    int? PullRequest = null,
    string? HeadSha = null,
    ProblemBrief? Brief = null,
    LeadPlan? Plan = null,
    IReadOnlyList<LotMember>? Members = null)
{
    /// <summary>The problem is a lot (ADR 0109): several pull requests of one repository done as one change. It has no pull request of its own, so it follows the path of a problem with none: a free agent in staging, one branch, one pull request opened from it.</summary>
    [System.Diagnostics.CodeAnalysis.MemberNotNullWhen(true, nameof(Members))]
    public bool IsLot => Members is { Count: > 0 };

    /// <summary>The applications that the problem is about: for a lot, those of the members it still has (the images that one repository writes may be several applications, ADR 0119; a member that staging
    /// dropped no longer counts); its own when no member names one.</summary>
    public IReadOnlyList<string> Applications()
    {
        var named = (Members ?? []).Select(member => member.ApplicationId).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        return named.Count > 0 ? named : [ApplicationId];
    }
}

/// <summary>What the control plane keeps about one problem while it is worked on: its plan entry, the approval, the priority of the flow (<see cref="FlowPriority"/>: it changes while the problem runs, so it is not part of the entry that the approval covers), the highest world its powers reached when it started (a display: the power is read again at each crossing), whether its application has a staging, and how many times a merge of it turned the integration branch red and it was fixed forward (ADR 0055), and when it ended, however it ended (ADR 0056).</summary>
public sealed record ProblemRun(string ProblemId, string ApplicationId, ProblemState State, DateTimeOffset StartedAt, PlanEntry Entry, World HighestAllowed, bool UsesStaging, Approval Approval, World? CurrentWorld = null, string? Note = null, int Priority = FlowPriority.Normal, int FixesForward = 0, DateTimeOffset? EndedAt = null,
    DateTimeOffset? WaitingForReviewSince = null, TimeSpan PausedFor = default)
{
    /// <summary>The time the problem has worked: since it started, without the time its merge waited for a review (which the bounds of time do not count). The start time itself stays what it was, for the screens and the order.</summary>
    public TimeSpan WorkedFor(DateTimeOffset now) => now - StartedAt - PausedFor;

    /// <summary>The merge of the problem waits for a person's review that the repository requires (CASE-15): nothing runs, no machine or lane is held, the lot of its repository waits, and the work goes on by itself once the forge lets the pull request be merged.</summary>
    public bool WaitsForReview => WaitingForReviewSince is not null;
}

/// <summary>The four stores of the missions, together: the missions, the mandates, the problems and the dossiers.</summary>
public sealed record MissionStores(IMissionStore Missions, IMandateLedger Mandates, IProblemStore Problems, IDossierStore Dossiers, IMissionUnit Unit);

/// <summary>
/// A unit of work over the four stores: what is written inside it is written **all or not at all** (a crash or a storage failure between two writes leaves none of them). The work is synchronous and short
/// (the stores are), and it never awaits: the audit trail is written before or after it, never inside.
/// </summary>
public interface IMissionUnit
{
    /// <summary>Runs the work as one unit. **The work is synchronous**: an asynchronous lambda would be an <c>async void</c> that the unit commits at its first await, so it is refused (see <see cref="MissionUnitWork"/>).</summary>
    void Atomically(Action work);
}

/// <summary>The one rule of the work of a unit, said once for every implementation: it does not await.</summary>
public static class MissionUnitWork
{
    public static void RequireSynchronous(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (work.Method.GetCustomAttributes(typeof(System.Runtime.CompilerServices.AsyncStateMachineAttribute), inherit: false).Length > 0)
        {
            throw new InvalidOperationException("The work of a unit of work is synchronous: it never awaits (the audit trail is written before or after it).");
        }
    }
}

/// <summary>What the power of a problem is read from, at every crossing and every act: the approval source, the grants and the global stop.</summary>
public sealed record PowerSources(IApprovalSource Approvals, IGrantSource Grants, IStopSignal Stop);

/// <summary>The stores of the control plane, behind interfaces so that SQLite and memory give the same answers.</summary>
public interface IMissionStore
{
    Mission? Get(string id);

    void Save(Mission mission);

    IReadOnlyList<Mission> ForProblem(string problemId);

    /// <summary>The newest missions first, for the screens.</summary>
    IReadOnlyList<Mission> Recent(int limit);

    /// <summary>
    /// The missions that are not over (proposed, mandated, running or handing over), however old they are: what the control plane works on. A mission is created when its problem starts and may wait hours for a machine, so it is
    /// never looked for among the newest ones: the controller is asked about the ones that handed over, and a runner is offered the ones that wait for it, whatever the length of the list.
    /// </summary>
    IReadOnlyList<Mission> Open();
}

public interface IMandateLedger
{
    void Record(Mandate mandate);

    Mandate? Get(string id);

    /// <summary>Several mandates in one read, by identifier (the list of the missions reads a page at a time): the ones that exist, keyed by identifier.</summary>
    IReadOnlyDictionary<string, Mandate> GetMany(IReadOnlyCollection<string> ids);

    /// <summary>Which of these mandates were revoked, in one read.</summary>
    IReadOnlySet<string> RevokedAmong(IReadOnlyCollection<string> ids);

    int CountForProblem(string problemId);

    /// <summary>How many mandates one run of a problem was given: the mandates of the problem under the approval of that run (a problem started again on a new approval starts a new count).</summary>
    int CountForRun(string problemId, string approvalId);

    /// <summary>How many mandates were issued under one approval.</summary>
    int CountForApproval(string approvalId);

    void Revoke(string id);

    bool IsRevoked(string id);

    /// <summary>Moves the end of a mandate later (never earlier): a mission that is sent back starts another attempt, with its own time. The mandate is otherwise unchanged.</summary>
    void Extend(string id, DateTimeOffset expiresAt);
}

public interface IProblemStore
{
    ProblemRun? Get(string problemId);

    /// <summary>Several problems in one read, by identifier: the ones that exist, keyed by identifier.</summary>
    IReadOnlyDictionary<string, ProblemRun> GetMany(IReadOnlyCollection<string> problemIds);

    void Save(ProblemRun run);

    IReadOnlyList<ProblemRun> InProgress();

    /// <summary>The problems that wait for the maintainer (escalated), however old: what the bell says of them holds until the maintainer deals with them.</summary>
    IReadOnlyList<ProblemRun> Escalated();

    /// <summary>The problems that are over (done, failed or put aside), the latest first, at most <paramref name="limit"/>: what the screens show of what became of a decision, a problem that never had a mission (done by another operation, put aside before it started) included.</summary>
    IReadOnlyList<ProblemRun> Finished(int limit);
}

/// <summary>Where the locks of the problems live: one semaphore per problem, shared by every conductor that works on the same stores (the sweep and the demo included). An operation waits for its turn without holding a thread.</summary>
public sealed class ProblemLocks : IDisposable
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public SemaphoreSlim Of(string problemId) => _locks.GetOrAdd(problemId, _ => new SemaphoreSlim(1, 1));

    public void Dispose()
    {
        foreach (var gate in _locks.Values)
        {
            gate.Dispose();
        }
    }
}

public interface IDossierStore
{
    void Save(Dossier dossier);

    Dossier? Get(string missionId);

    /// <summary>Several dossiers in one read, by mission identifier: the ones that exist, keyed by mission identifier.</summary>
    IReadOnlyDictionary<string, Dossier> GetMany(IReadOnlyCollection<string> missionIds);
}

/// <summary>What the control plane fetched itself (FR-MAN-7; <c>ChangedPaths</c> are **the whole change from the merge base with the target branch to the head commit the source read, with both sides of a rename or a copy and every deleted path**, or null when they are not known: the conductor matches them against the frame of the mission, which holds the certificate's floor, so a source never decides what is forbidden): the diff and the CI status from the forge on the exact commit, the health from Portarr. A fact that is not known is null, and counts as failing. <c>MergeLeftToTheRelease</c>: the repository declares that its merge is its release (ADR 0119), so the Git world merges nothing and the commit that every world is about stays the head that was proved.</summary>
public sealed record ObservedFacts(
    bool BudgetAvailable, bool? DiffIsClean, bool? CiGreenOnExactCommit, bool? ArtifactIsTheOneProvedInStaging, bool WorkerClaimMatchesFacts,
    bool? MergeMayDeploy = null, string? HeadCommit = null, IReadOnlyList<string>? ChangedPaths = null, string? Repository = null, string? BaseCommit = null,
    string? Health = null, string? ChangeReading = null, bool? Merged = null, bool? BaseWasRedBeforeMerge = null, IReadOnlyList<string>? FrameReasons = null,
    IReadOnlyList<string>? FrameNotices = null, string? PullRequestReading = null, bool MergeLeftToTheRelease = false, bool ForgeNotRead = false);

/// <summary>
/// The source of the facts. It says only what it observed: the plan, the stop, the loop and the staging are the conductor's own. **The commit it is given is the worker's claim, not the commit to look at**: the source reads
/// the head of the mission's branch from the forge itself and says it in <c>HeadCommit</c> (**in the release world, the commit that the release carries or is to carry, whether it is asked at the crossing into the release world or when it closes: the one the deployment, or the merge that deploys, names, read from the forge or the delivery itself, never the worker's pointer**); a claim that differs, or a head it cannot read, fails the check.
/// **It is called while the lock of the problem is held**: it is asynchronous and takes a token, and it answers within a time limit of its own, never from a call that can hang (a slow forge must not hold the stop and the sweep).
/// </summary>
public interface IFactsSource
{
    ValueTask<ObservedFacts> FactsAsync(FactsQuery query, CancellationToken cancellationToken);
}

/// <summary>
/// What a source of facts is asked (for an act: **the repository, the commit and the base it is about**, which the source reads and reports back): the problem and the mission (none yet at the start of a problem), the world, the **frame of the mission** (its repositories, so that the source reads the right one), the dossier and the commit the worker claims.
/// <c>ChangeHead</c>: at the admission of a problem, the head of the pull request that its plan entry names (the conductor's, never a worker's claim), the change whose own workflows are judged with the base's (ADR 0063).
/// </summary>
public sealed record FactsQuery(string ProblemId, string? MissionId, World World, MissionFrame Frame, Dossier? Dossier, string? Commit, string? Repository = null, string? BaseCommit = null, string? ChangeHead = null);

/// <summary>Which runner serves a world for an application (a runner profile on a host).</summary>
public interface IRunnerDirectory
{
    string RunnerFor(World world, string applicationId);
}
