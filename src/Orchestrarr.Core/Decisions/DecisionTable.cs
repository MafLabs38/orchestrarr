using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Fleet;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.WorkItems;

namespace Orchestrarr.Core.Decisions;

/// <summary>How far a problem can go (ADR 0019). The table says only whether a row can be acted on at all; how far the missions take it is said by what reads their grants (<c>MissionCeilings</c>).</summary>
public enum Ceiling
{
    /// <summary>Nothing is defined for this problem: it is shown, and cannot be selected.</summary>
    NoAction,

    /// <summary>Built and tested in the workshop; nothing is merged.</summary>
    Qualification,
    MergeIntoDevelop,
    Production,
}

/// <summary>Why a problem stops where it does. The interface words each one.</summary>
public enum CeilingReason
{
    /// <summary>It goes as far as the chain goes: nothing stops it.</summary>
    None,
    NoDescription,
    NoActionDefined,
    PullRequestsNotCurrent,
    NotGranted,
    NoRunner,






    /// <summary>A version of Node that is not a long-term release: it is not proposed.</summary>
    NotLongTermSupport,

    /// <summary>The image comes with the platform (K3s): it is updated with it, not on its own.</summary>
    ManagedByPlatform,

    /// <summary>A new major version of an image: not a tag to bump, a change to read about and to plan.</summary>
    MajorNeedsPlan,

    /// <summary>An exposed secret is taken out of the code and merged, never deployed by Orchestrarr: the new credential is the maintainer's to place in the configuration before the release (ADR 0061).</summary>
    NewCredentialToPlace,

    /// <summary>The image is written in no repository of the description: add the repository that deploys it to the description, or leave it out of the scope.</summary>
    NotInScope,

    /// <summary>The line that writes the version is rewritten by an automation (Flux): it is not ours to change.</summary>
    ManagedByAutomation,

    /// <summary>The code says one version and another one runs: the next deployment would change something nobody decided.</summary>
    CodeDiffersFromRunning,

    /// <summary>The reference is pinned by a digest: the pin is a decision, and a tag would put a moving reference in its place. The place is shown, no change is proposed.</summary>
    PinnedByDigest,

    /// <summary>A repository of the description could not be read: the image may be written there, so it is not said to be written nowhere.</summary>
    CodeNotFullyRead,

    /// <summary>The image runs in several environments: a change is made for one at a time, qualified and then promoted, so none is proposed for all at once.</summary>
    SeveralEnvironments,

    /// <summary>The description of the repository does not declare that a merge into it does not deploy: a GitOps controller may watch the branch, so nothing of it is merged (ADR 0063).</summary>
    MergeMayDeploy,

    /// <summary>The repository has no pipeline: no check can be known green on a commit, so nothing is merged there until a pipeline exists (the maintainer, 2026-12-02, CASE-17). The row that creates it is the one offered.</summary>
    NothingVerifies,

    /// <summary>A pipeline that is created is merged and not released: there is nothing to deploy in a workflow.</summary>
    NothingToRelease,
}

/// <summary>The kinds of problem the table shows (one row each).</summary>
public enum ProblemKind
{
    DependencyUpdate,
    DependencyAlert,
    CodeScanningAlert,
    ExposedSecret,
    FailingCi,
    ImageUpdate,
    DependencyScanUnavailable,
    PullRequestsNotRead,

    /// <summary>The image is run under a tag that moves: pin a version.</summary>
    FloatingImage,

    /// <summary>No push for a long time and the CI is red: the repository is probably dead, and its pull requests cannot pass. Archive it or fix it.</summary>
    DormantRepository,

    /// <summary>The repository has no pipeline at all: nothing verifies a change to it. A minimal pipeline is created, as new files only, and merged (CASE-17).</summary>
    NoPipeline,
}

/// <summary>
/// One problem, one row (ADR 0019). A repository is only an attribute. <c>PullRequest</c> and <c>HeadSha</c> bind a dependency update to the commit that
/// was read; <c>Severity</c> is known for an alert and not for an update.
/// </summary>
public sealed record ProblemRow(
    string Id,
    string WorkItemId,
    string Application,
    ProblemKind Kind,
    string Description,
    Severity? Severity,
    int? Count,
    UpdateKind? UpdateClass,
    ChecksState? Checks,
    Uri? Url,
    int? PullRequest,
    string? HeadSha,
    Ceiling GoesUpTo,
    CeilingReason Why,
    bool CanStopBeforeProduction,
    bool InProgress = false,
    string? ApplicationId = null,
    string? Icon = null,
    string? Source = null,
    IReadOnlyList<CodeLocation>? Locations = null,
    IReadOnlyList<RepositoryProblem>? Warnings = null,
    string? ParsedChange = null,
    ProblemNature Nature = ProblemNature.Other,
    bool RecentlyDone = false)
{
    /// <summary>The problem this row is once it is validated: the screens join a row and what became of it by it.</summary>
    public string ProblemId => Missions.PlanEntryFactory.ProblemIdOf(Id);
}

/// <summary>Builds the rows of the table from the work items and the descriptions. A pure function: the same input gives the same table.</summary>
public static class DecisionTable
{
    public static IReadOnlyList<ProblemRow> Build(
        IReadOnlyList<WorkItem> items, IApplicationCatalog applications,
        IReadOnlyList<ApplicationInfo>? applicationNames = null, DateTimeOffset? now = null, RelevancePolicy? policy = null, InfrastructureIndex? infrastructure = null)
    {
        policy ??= RelevancePolicy.Default;
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(applications);
        var rows = new List<ProblemRow>();
        foreach (var item in items)
        {
            var before = rows.Count;
            if (DormantDays(item, now, policy) is { } days && item.LastPushAt is { } lastPush)
            {
                // One row instead of the pull requests and the red build of a repository that nobody works on: the decision is about the repository. The text names the day
                // of the last push, not the number of days (that one changes every day, and a skip lasts as long as the text stays the same). What is a risk stays as its own
                // row (an exposed secret, an alert, a scan that cannot be read): a dead repository can still leak.
                rows.Add(Of(item, $"dormant:{item.Id}", ProblemKind.DormantRepository, $"last push {lastPush.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}", Severity.Info, days, Ceiling.NoAction, CeilingReason.NoActionDefined, item.RepositoryFullName));
                AddOtherProblems(rows, item, policy, infrastructure, dormant: true);
                NameApplication(rows, before, item, applicationNames ?? []);
                Warn(rows, before, infrastructure);
                NameNature(rows, before);
                continue;
            }
            AddDependencyUpdates(rows, item, applications, policy);
            AddOtherProblems(rows, item, policy, infrastructure);
            if (policy.ActOnProblems)
            {
                ActOnProblemsWithNoPullRequest(rows, before, item, applications);
            }
            MarkNothingVerifies(rows, before, item);
            NameApplication(rows, before, item, applicationNames ?? []);
            Warn(rows, before, infrastructure);
            NameNature(rows, before);
        }
        return rows;
    }

    /// <summary>The start of the identifier of a row about a pull request: such a row exists only while the pull requests of its repository were read, all of them.</summary>
    public const string PullRequestRowPrefix = "pr:";

    // No push for longer than the policy says, with a red build: the repository is taken for dead
    private static int? DormantDays(WorkItem item, DateTimeOffset? now, RelevancePolicy policy)
    {
        if (now is not { } at || item.LastPushAt is not { } lastPush || !item.Findings.Any(finding => finding.Kind == FindingKind.FailingCi))
        {
            return null;
        }
        var days = (int)(at - lastPush).TotalDays;
        return days > policy.DormantAfterDays ? days : null;
    }

    // A repository with no pipeline has no check that can be known green on a commit, and a merge needs it: nothing is merged there until a pipeline exists (the maintainer, 2026-12-02, CASE-17: it is not deployed, and the answer
    // is to create the pipeline). The other rows of it have no action, with the reason, so that the table offers nothing that the conductor would refuse; the row that creates the pipeline is the one offered
    private static void MarkNothingVerifies(List<ProblemRow> rows, int from, WorkItem item)
    {
        if (!item.Findings.Any(finding => finding.Kind == FindingKind.NoPipeline))
        {
            return;
        }
        for (var index = from; index < rows.Count; index++)
        {
            if (rows[index].Kind != ProblemKind.NoPipeline && rows[index].GoesUpTo != Ceiling.NoAction)
            {
                rows[index] = rows[index] with { GoesUpTo = Ceiling.NoAction, Why = CeilingReason.NothingVerifies, CanStopBeforeProduction = false };
            }
        }
    }

    // A row that is not a bot's pull request is what its kind says it is
    private static void NameNature(List<ProblemRow> rows, int from)
    {
        for (var index = from; index < rows.Count; index++)
        {
            if (rows[index].Nature == ProblemNature.Other)
            {
                rows[index] = rows[index] with { Nature = ProblemNatures.OfRow(rows[index]) };
            }
        }
    }

    // What the bell says about a repository that cannot be read is also said on the rows it concerns: the rows about that very repository, and the rows that stopped
    // because the code was not fully read (the version may be written in any of them, so all are named)
    private static void Warn(List<ProblemRow> rows, int from, InfrastructureIndex? infrastructure)
    {
        if (infrastructure is not { Problems.Count: > 0 })
        {
            return;
        }
        for (var i = from; i < rows.Count; i++)
        {
            var row = rows[i];
            var concerned = row.Why == CeilingReason.CodeNotFullyRead
                ? infrastructure.Problems
                : [.. infrastructure.Problems.Where(problem => string.Equals(problem.Repository, row.Source, StringComparison.Ordinal))];
            if (concerned.Count > 0)
            {
                rows[i] = row with { Warnings = concerned };
            }
        }
    }

    // The application a person knows: when the source says that the repository or the image is one application, its name and its icon; otherwise the repository
    // or the image itself. The repository or the image stays in <c>Source</c>.
    private static void NameApplication(List<ProblemRow> rows, int from, WorkItem item, IReadOnlyList<ApplicationInfo> names)
    {
        var known = item.AppIds.Distinct(StringComparer.Ordinal).Select(id => names.FirstOrDefault(name => name.Id == id)).OfType<ApplicationInfo>().ToList();
        for (var i = from; i < rows.Count; i++)
        {
            var source = rows[i].Application;
            rows[i] = known.Count == 1
                ? rows[i] with { Application = known[0].Name, ApplicationId = known[0].Id, Icon = known[0].Icon, Source = source }
                : rows[i] with { Source = source };
        }
    }

    private static void AddDependencyUpdates(List<ProblemRow> rows, WorkItem item, IApplicationCatalog applications, RelevancePolicy policy)
    {
        if (item.RepositoryFullName is null)
        {
            return;
        }
        var reads = item.PullRequests;
        var waiting = item.Findings.FirstOrDefault(finding => finding.Kind == FindingKind.OpenDependencyPullRequests);
        if (waiting is not null && reads.Items.Count == 0 && reads.Status is PullRequestsStatus.Pending or PullRequestsStatus.Failed or PullRequestsStatus.NotConnected)
        {
            // The portal says pull requests wait, and the forge did not say which: the rows cannot be made, and the table says so
            rows.Add(Of(item, $"pullrequests:{item.Id}", ProblemKind.PullRequestsNotRead, waiting.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), Severity.Info, waiting.Count, Ceiling.NoAction, CeilingReason.PullRequestsNotCurrent));
        }
        foreach (var pullRequest in reads.Items.Where(pullRequest => !pullRequest.Draft))
        {
            var (ceiling, why, canStop) = CeilingOf(item, pullRequest, applications);
            if (IsNotLongTerm(pullRequest, policy))
            {
                (ceiling, why, canStop) = (Ceiling.NoAction, CeilingReason.NotLongTermSupport, false);
            }
            var change = pullRequest.Changes.Count == 1 ? pullRequest.Changes[0] : null;
            // What the control plane read from the title (package, from, to), apart from the title itself: only this is a statement of its own
            var parsedChange = change is { From: not null, To: not null } ? $"{change.Package} {change.From} → {change.To}" : null;
            var description = parsedChange ?? pullRequest.Title;
            rows.Add(new ProblemRow(
                $"{PullRequestRowPrefix}{item.RepositoryFullName}#{pullRequest.Number}", item.Id, item.RepositoryFullName, ProblemKind.DependencyUpdate, description,
                null, null, change?.Kind ?? UpdateKind.Unknown, pullRequest.Checks, pullRequest.Url, pullRequest.Number, pullRequest.HeadSha, ceiling, why, canStop, ParsedChange: parsedChange, Nature: ProblemNatures.OfPullRequest(pullRequest)));
        }
    }

    // A package that is moved only to an even major version (Node: the odd ones are never long-term releases, 23, 25…) is not moved to an odd one
    private static bool IsNotLongTerm(PullRequestInfo pullRequest, RelevancePolicy policy) =>
        pullRequest.Changes is [{ To: { } to } change] && policy.EvenMajorOnlyPackages.Contains(change.Package, StringComparer.OrdinalIgnoreCase)
        && int.TryParse(to.TrimStart('v', 'V').Split('-')[0].Split('.')[0], System.Globalization.CultureInfo.InvariantCulture, out var major) && major % 2 == 1;

    // What the table can tell of a row: whether it can be acted on at all (the pull requests are read and current, the application is described). How far the missions take it is said by what reads their
    // grants (MissionCeilings), the same for a pull request and for a problem with no pull request (a dependency alert, ADR 0048): so the table says "as far as there is" and the missions narrow it
    private static (Ceiling Ceiling, CeilingReason Why, bool CanStop) CeilingOf(WorkItem item, PullRequestInfo? pullRequest, IApplicationCatalog applications)
    {
        if (pullRequest is not null && (item.PullRequests.Stale || item.PullRequests.Status != PullRequestsStatus.Read || string.IsNullOrEmpty(pullRequest.HeadSha)))
        {
            return (Ceiling.NoAction, CeilingReason.PullRequestsNotCurrent, false);
        }
        return applications.Find(item.Id) is null ? (Ceiling.NoAction, CeilingReason.NoDescription, false) : (Ceiling.Production, CeilingReason.None, true);
    }

    // The problems that have no pull request and that a worker agent solves in staging (ADR 0048, ADR 0051, ADR 0055, ADR 0061): a dependency alert, an image that has a newer version, an image run under a tag that moves, a pipeline that is red on the main branch, a credential committed in
    // the code (removed from the code; its rotation stays the maintainer's). An image that the platform or
    // an automation keeps, that is not written in the code that was read, or that differs from what runs, stays without action, with its own reason: only the reasons below leave a row that an agent can work on.
    private static readonly ProblemKind[] SolvedInStaging = [ProblemKind.DependencyAlert, ProblemKind.ImageUpdate, ProblemKind.FloatingImage, ProblemKind.FailingCi, ProblemKind.ExposedSecret, ProblemKind.NoPipeline];

    private static readonly CeilingReason[] LeavesAnAgentWork = [CeilingReason.NoActionDefined, CeilingReason.MajorNeedsPlan];

    // Such a row goes as far as the chain of the application goes, by the same gates as a pull request's (granted, described, a runner that accepts the repository, a way back, a check after the deploy), without what only
    // a pull request has (its checks and its merge state). Other kinds still have no action defined.
    private static void ActOnProblemsWithNoPullRequest(List<ProblemRow> rows, int from, WorkItem item, IApplicationCatalog applications)
    {
        for (var index = from; index < rows.Count; index++)
        {
            if (!SolvedInStaging.Contains(rows[index].Kind) || rows[index].GoesUpTo != Ceiling.NoAction || !LeavesAnAgentWork.Contains(rows[index].Why) || string.IsNullOrEmpty(item.RepositoryFullName))
            {
                continue;
            }
            // An image is solved where it is written: in the repository of the problem, in code that was read, and not on a line that an automation rewrites. No place read in this repository (no code perimeter, a place
            // in another repository, a reference that is not one) is no problem that an agent can work on
            if (rows[index].Kind is ProblemKind.ImageUpdate or ProblemKind.FloatingImage && !WrittenHere(rows[index], item.RepositoryFullName))
            {
                continue;
            }
            var (ceiling, why, canStop) = CeilingOf(item, null, applications);
            // An exposed secret stops at the merge: the code then reads a credential that only the maintainer can rotate and place (ADR 0061)
            if (rows[index].Kind == ProblemKind.ExposedSecret && ceiling > Ceiling.MergeIntoDevelop)
            {
                (ceiling, why, canStop) = (Ceiling.MergeIntoDevelop, CeilingReason.NewCredentialToPlace, false);
            }
            // A pipeline that is created is merged, never released: there is nothing to deploy in a workflow (CASE-17)
            if (rows[index].Kind == ProblemKind.NoPipeline && ceiling > Ceiling.MergeIntoDevelop)
            {
                (ceiling, why, canStop) = (Ceiling.MergeIntoDevelop, CeilingReason.NothingToRelease, false);
            }
            rows[index] = rows[index] with { GoesUpTo = ceiling, Why = why, CanStopBeforeProduction = canStop, UpdateClass = null };
        }
    }

    private static bool WrittenHere(ProblemRow row, string repository) =>
        row.Locations is { } places && places.Any(place => string.Equals(place.Repository, repository, StringComparison.OrdinalIgnoreCase) && place.Managed is null);

    // What has no action yet (an alert, a secret, a failing build, an image): shown, with "no action defined" (SPEC Q-30); the kinds that a free agent solves are then given their chain on the test bed (ActOnProblemsWithNoPullRequest)
    private static void AddOtherProblems(List<ProblemRow> rows, WorkItem item, RelevancePolicy policy, InfrastructureIndex? infrastructure, bool dormant = false)
    {
        var application = item.RepositoryFullName ?? item.Title;
        var imageFindings = item.Findings.Where(finding => finding.Image is not null).GroupBy(finding => finding.Kind).ToDictionary(group => group.Key, group => group.Count());
        foreach (var finding in item.Findings)
        {
            ProblemKind? kind = finding.Kind switch
            {
                FindingKind.DependencyAlerts => ProblemKind.DependencyAlert,
                FindingKind.CodeScanningAlerts => ProblemKind.CodeScanningAlert,
                FindingKind.SecretScanningAlerts => ProblemKind.ExposedSecret,
                FindingKind.FailingCi => ProblemKind.FailingCi,
                FindingKind.NoPipeline => ProblemKind.NoPipeline,
                FindingKind.OutdatedImage => ProblemKind.ImageUpdate,
                FindingKind.FloatingImage => ProblemKind.FloatingImage,
                FindingKind.DependencyScanUnavailable => ProblemKind.DependencyScanUnavailable,
                _ => null,
            };
            // The red build of a dormant repository is part of its own row
            if (kind is null || (dormant && kind == ProblemKind.FailingCi))
            {
                continue;
            }
            var description = finding.Image switch
            {
                { Latest: null } floating => floating.Reference,
                { } image => $"{image.Reference} → {image.Latest}",
                _ => finding.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            var verdict = ImageCode.Of(item, finding, WhyNoAction(item, finding, policy), infrastructure);
            // A repository that builds several images has a finding for each: the row of each has its own places and its own change
            var id = finding.Image is { } update && imageFindings[finding.Kind] > 1 ? $"finding:{item.Id}:{finding.Kind}:{update.Reference}" : $"finding:{item.Id}:{finding.Kind}";
            rows.Add(Of(item, id, kind.Value, description, finding.Severity, finding.Count, Ceiling.NoAction, verdict.Why, application) with { Locations = verdict.Locations });
        }
    }

    // Why nothing is defined for a finding: for an image, what makes it a matter of the platform or of planning rather than a tag to change
    private static CeilingReason WhyNoAction(WorkItem item, Finding finding, RelevancePolicy policy)
    {
        if (finding.Kind is not (FindingKind.OutdatedImage or FindingKind.FloatingImage))
        {
            return CeilingReason.NoActionDefined;
        }
        if (item.Placements.Count > 0 && item.Placements.All(placement => placement.Namespace is { } space && policy.PlatformNamespaces.Contains(space, StringComparer.Ordinal)))
        {
            return CeilingReason.ManagedByPlatform;
        }
        return finding.Kind == FindingKind.OutdatedImage && finding.Image?.Change == Orchestrarr.Core.Fleet.ImageChange.Major ? CeilingReason.MajorNeedsPlan : CeilingReason.NoActionDefined;
    }

    private static ProblemRow Of(WorkItem item, string id, ProblemKind kind, string description, Severity severity, int count, Ceiling ceiling, CeilingReason why, string? application = null) =>
        new(id, item.Id, application ?? item.RepositoryFullName ?? item.Title, kind, description, severity, count, null, null, null, null, null, ceiling, why, false);
}
