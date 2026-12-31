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
    MissionsOff,

    /// <summary>An exposed secret is taken out of the code and merged, never deployed by Orchestrarr: the new credential is the maintainer's to place in the configuration before the release (ADR 0061).</summary>
    NewCredentialToPlace,

    /// <summary>The image is written in no repository of the description: add the repository that deploys it to the description, or leave it out of the scope.</summary>
    NotInScope,

    /// <summary>A repository of the description could not be read: the image may be written there, so it is not said to be written nowhere.</summary>
    CodeNotFullyRead,

    /// <summary>The description of the repository does not declare that a merge into it does not deploy: a GitOps controller may watch the branch, so nothing of it is merged (ADR 0063).</summary>
    MergeMayDeploy,

    /// <summary>The repository has no pipeline: no check can be known green on a commit, so nothing is merged there until a pipeline exists (the maintainer, 2026-12-02, CASE-17). The row that creates it is the one offered.</summary>
    NothingVerifies,

    /// <summary>A pipeline that is created is merged and not released: there is nothing to deploy in a workflow.</summary>
    NothingToRelease,

    /// <summary>The image is made by somebody else and the row is a problem of the repository where its version is written: the new version is proved in staging and goes no further, because merging and releasing such a repository is not built (ADR 0117).</summary>
    ImageMadeElsewhere,

    /// <summary>The option that keeps Android and Gradle applications out of staging is on, and this repository is one (ADR 0126).</summary>
    StagingCannotBuild,

    /// <summary>An application of the description that speaks of this repository is written wrong and was set aside (ADR 0129).</summary>
    DescriptionRefused,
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

    /// <summary>The backup of the application does not work: the cause is found in the repository (its script, its configuration) and repaired in staging, and a backup is shown to succeed after the deployment (CASE-18).</summary>
    BackupFailing,
}

/// <summary>
/// One problem, one row (ADR 0019). A repository is only an attribute. <c>PullRequest</c> and <c>HeadSha</c> bind a dependency update to the commit that
/// was read; <c>AgainWith</c> names the lot (ADR 0109) that waits for the maintainer and that this row is sent with when that lot is validated again; <c>Severity</c> is known for an alert and not for an update. <c>Environments</c> names them when an image runs in more than one: a fact for the agents, never a reason to stop (ADR 0091).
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
    bool RecentlyDone = false,
    IReadOnlyList<string>? Environments = null,
    bool Proven = false,
    int? RepairPullRequest = null,
    string? RepairUrl = null,
    string? AgainWith = null)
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
                AddOtherProblems(rows, item, infrastructure, dormant: true);
                NameApplication(rows, before, item, applicationNames ?? []);
                Warn(rows, before, infrastructure);
                NameNature(rows, before);
                continue;
            }
            AddDependencyUpdates(rows, item, applications);
            AddOtherProblems(rows, item, infrastructure);
            if (policy.ActOnProblems)
            {
                ActOnProblemsWithNoPullRequest(rows, before, item, applications);
            }
            MarkNothingVerifies(rows, before, item);
            NameApplication(rows, before, item, applicationNames ?? []);
            if (policy.ActOnProblems)
            {
                TieImagesToTheirRepository(rows, before, item, applications);
            }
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
    // is to create the pipeline). The other rows of it go up to the staging only, with the reason (the maintainer, 2026-12-11: the staging proves a change with the files of the repository, pipeline or not, and a proof is worth having
    // even where nothing is merged): the table offers nothing that the conductor would refuse, and the row that creates the pipeline is the one that goes up to the merge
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
                // A secret taken out of the code is worth something only once merged (ADR 0061): where nothing can be merged, it is not offered
                rows[index] = rows[index] with { GoesUpTo = rows[index].Kind == ProblemKind.ExposedSecret ? Ceiling.NoAction : Ceiling.Qualification, Why = CeilingReason.NothingVerifies, CanStopBeforeProduction = false };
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

    private static void AddDependencyUpdates(List<ProblemRow> rows, WorkItem item, IApplicationCatalog applications)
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
            var change = pullRequest.Changes.Count == 1 ? pullRequest.Changes[0] : null;
            // What the control plane read from the title (package, from, to), apart from the title itself: only this is a statement of its own
            var parsedChange = change is { From: not null, To: not null } ? $"{change.Package} {change.From} → {change.To}" : null;
            var description = parsedChange ?? pullRequest.Title;
            rows.Add(new ProblemRow(
                $"{PullRequestRowPrefix}{item.RepositoryFullName}#{pullRequest.Number}", item.Id, item.RepositoryFullName, ProblemKind.DependencyUpdate, description,
                null, null, change?.Kind ?? UpdateKind.Unknown, pullRequest.Checks, pullRequest.Url, pullRequest.Number, pullRequest.HeadSha, ceiling, why, canStop, ParsedChange: parsedChange, Nature: ProblemNatures.OfPullRequest(pullRequest)));
        }
    }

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
    // the code (removed from the code; its rotation stays the maintainer's). An image that is written nowhere in the
    // code that was read has nothing to change: it stays without action, with its own reason.
    private static readonly ProblemKind[] SolvedInStaging = [ProblemKind.DependencyAlert, ProblemKind.ImageUpdate, ProblemKind.FloatingImage, ProblemKind.FailingCi, ProblemKind.ExposedSecret, ProblemKind.NoPipeline, ProblemKind.BackupFailing];

    // Such a row is acted on or not by the same gates as a pull request's (described, the place where it is written), without what only
    // a pull request has (its checks and its merge state); how far it goes is said by the missions. Other kinds still have no action defined.
    private static void ActOnProblemsWithNoPullRequest(List<ProblemRow> rows, int from, WorkItem item, IApplicationCatalog applications)
    {
        for (var index = from; index < rows.Count; index++)
        {
            if (!SolvedInStaging.Contains(rows[index].Kind) || rows[index].GoesUpTo != Ceiling.NoAction || rows[index].Why != CeilingReason.NoActionDefined || string.IsNullOrEmpty(item.RepositoryFullName))
            {
                continue;
            }
            // An image is solved where it is written: in the repository of the problem, in code that was read. No place read in this repository (no code perimeter, a place
            // in another repository, a reference that is not one) is no problem that an agent can work on
            if (rows[index].Kind is ProblemKind.ImageUpdate or ProblemKind.FloatingImage && !WrittenHere(rows[index], item.RepositoryFullName))
            {
                continue;
            }
            var (ceiling, why, canStop) = CeilingOf(item, null, applications);
            rows[index] = rows[index] with { GoesUpTo = ceiling, Why = why, CanStopBeforeProduction = canStop, UpdateClass = null };
        }
    }

    // An image that no repository of the fleet builds (an application that somebody else makes) is solved where its version is written (ADR 0117): when every place that was read is in one repository of the scope, and that
    // repository is described, the row is a problem of that repository, as a row of its own would be. The application stays the one the image is; the repository is what the agent clones. An image written in
    // several repositories, or in none that is described, stays without action: nothing says which one to change
    private static void TieImagesToTheirRepository(List<ProblemRow> rows, int from, WorkItem item, IApplicationCatalog applications)
    {
        if (!string.IsNullOrEmpty(item.RepositoryFullName))
        {
            return;
        }
        for (var index = from; index < rows.Count; index++)
        {
            var row = rows[index];
            if (row.Kind is not (ProblemKind.ImageUpdate or ProblemKind.FloatingImage) || row.GoesUpTo != Ceiling.NoAction || row.Why != CeilingReason.NoActionDefined || row.Locations is not { Count: > 0 } places)
            {
                continue;
            }
            var repository = places[0].Repository;
            if (places.Any(place => !string.Equals(place.Repository, repository, StringComparison.Ordinal)) || applications.Find($"repository:{repository}") is null)
            {
                continue;
            }
            // Proved in staging and no further: what merges such a repository and what verifies the application afterwards read the repository, not the image (ADR 0117 point 4)
            rows[index] = row with { Source = repository, GoesUpTo = Ceiling.Qualification, Why = CeilingReason.ImageMadeElsewhere, CanStopBeforeProduction = false, UpdateClass = null };
        }
    }

    private static bool WrittenHere(ProblemRow row, string repository) =>
        row.Locations is { } places && places.Any(place => string.Equals(place.Repository, repository, StringComparison.OrdinalIgnoreCase));

    // What has no action yet (an alert, a secret, a failing build, an image): shown, with "no action defined" (SPEC Q-30); the kinds that a free agent solves are then given their chain on the test bed (ActOnProblemsWithNoPullRequest)
    private static void AddOtherProblems(List<ProblemRow> rows, WorkItem item, InfrastructureIndex? infrastructure, bool dormant = false)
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
                FindingKind.BackupFailing => ProblemKind.BackupFailing,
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
            var verdict = ImageCode.Of(item, finding, infrastructure);
            // A repository that builds several images has a finding for each: the row of each has its own places and its own change
            var id = finding.Image is { } update && imageFindings[finding.Kind] > 1 ? $"finding:{item.Id}:{finding.Kind}:{update.Reference}" : $"finding:{item.Id}:{finding.Kind}";
            rows.Add(Of(item, id, kind.Value, description, finding.Severity, finding.Count, Ceiling.NoAction, verdict.Why, application) with { Locations = verdict.Locations, Environments = verdict.Environments });
        }
    }

    private static ProblemRow Of(WorkItem item, string id, ProblemKind kind, string description, Severity severity, int count, Ceiling ceiling, CeilingReason why, string? application = null) =>
        new(id, item.Id, application ?? item.RepositoryFullName ?? item.Title, kind, description, severity, count, null, null, null, null, null, ceiling, why, false);
}
