using Orchestrarr.Core.Fleet;

namespace Orchestrarr.Core.WorkItems;

/// <summary>
/// Turns what a source says about the fleet into work items: findings grouped per repository or per image, with a plan. The unit is the
/// repository, not the application (SPEC D-21): a fix, a merge and a build happen at the level of a repository.
/// </summary>
public static class WorkItemBuilder
{
    public static IReadOnlyList<WorkItem> Build(FleetSnapshot fleet)
    {
        ArgumentNullException.ThrowIfNull(fleet);

        var items = new List<WorkItem>();
        var imagesOfRepositories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var imagesByReference = fleet.Images.ToLookup(i => i.Reference, StringComparer.OrdinalIgnoreCase);
        var imagesByRepository = fleet.Images.Where(i => i.RepositoryFullName is not null).ToLookup(i => i.RepositoryFullName!, StringComparer.OrdinalIgnoreCase);

        // A fork or an archived repository is not the operator's to maintain (SPEC Q-10 will make this an allow-list)
        foreach (var repository in fleet.Repositories.Where(r => r is { Archived: false, Fork: false }))
        {
            var images = imagesByRepository[repository.FullName]
                .Concat(repository.ImageReferences.SelectMany(reference => imagesByReference[reference]))
                .DistinctBy(i => i.Reference, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var image in images)
            {
                imagesOfRepositories.Add(image.Reference);
            }

            var findings = RepositoryFindings(repository);
            findings.AddRange(images.Select(OutdatedImageFinding).OfType<Finding>());
            if (findings.Count == 0)
            {
                continue;
            }

            var placements = DistinctPlacements(images.SelectMany(i => i.Placements));
            items.Add(new WorkItem(
                Id: $"repository:{repository.FullName}",
                Title: repository.FullName,
                RepositoryFullName: repository.FullName,
                AppIds: repository.AppIds,
                Severity: findings.Max(f => f.Severity),
                Findings: findings,
                Placements: placements,
                PullRequests: PullRequestsRead.NotNeeded,
                LastPushAt: repository.LastPushAt));
        }

        // Images that are not built from a repository of the fleet (third-party): only an update is possible. It is deployed and
        // smoke tested like any deployment (SPEC D-07), with nothing to validate beforehand.
        foreach (var image in fleet.Images.Where(i => !imagesOfRepositories.Contains(i.Reference)))
        {
            if (OutdatedImageFinding(image) is not { } finding)
            {
                continue;
            }

            var placements = DistinctPlacements(image.Placements);
            items.Add(new WorkItem(
                Id: $"image:{image.Reference}",
                Title: image.Reference,
                RepositoryFullName: null,
                AppIds: image.AppIds ?? [],
                Severity: finding.Severity,
                Findings: [finding],
                Placements: placements,
                PullRequests: PullRequestsRead.NotNeeded));
        }

        return [.. items.OrderByDescending(i => i.Severity).ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase)];
    }

    private static List<Finding> RepositoryFindings(RepositoryState repository)
    {
        var findings = new List<Finding>();

        AddAlerts(findings, FindingKind.DependencyAlerts, repository.DependencyAlerts);
        if (repository.DependencyAlerts.State != AlertScanState.On)
        {
            findings.Add(new Finding(FindingKind.DependencyScanUnavailable, Severity.Info, 1));
        }

        AddAlerts(findings, FindingKind.CodeScanningAlerts, repository.CodeScanningAlerts);

        if (repository.SecretScanningAlerts > 0)
        {
            findings.Add(new Finding(FindingKind.SecretScanningAlerts, Severity.Danger, repository.SecretScanningAlerts));
        }

        if (repository.OpenDependencyPullRequests > 0)
        {
            findings.Add(new Finding(FindingKind.OpenDependencyPullRequests, Severity.Info, repository.OpenDependencyPullRequests));
        }

        if (repository.Ci == CiState.Failing)
        {
            findings.Add(new Finding(FindingKind.FailingCi, Severity.Warning, 1));
        }

        // A source that says the repository has no pipeline (and not one that does not know: null) makes a problem of it: nothing verifies a change to it
        if (repository.HasPipeline == false)
        {
            findings.Add(new Finding(FindingKind.NoPipeline, Severity.Warning, 1));
        }

        // A source that says the backup of the application does not work (and not one that does not know: null): the data is not protected
        if (repository.BackupFailing == true)
        {
            findings.Add(new Finding(FindingKind.BackupFailing, Severity.Warning, 1));
        }

        return findings;
    }

    private static void AddAlerts(List<Finding> findings, FindingKind kind, AlertScan scan)
    {
        if (scan.State == AlertScanState.On && scan.Counts.Total > 0)
        {
            findings.Add(new Finding(kind, AlertSeverity(scan.Counts), scan.Counts.Total, scan.Counts));
        }
    }

    private static Finding? OutdatedImageFinding(ImageState image)
    {
        if (image.Status == ImageStatus.Floating)
        {
            return new Finding(FindingKind.FloatingImage, Severity.Info, 1, Image: new ImageUpdate(image.Reference, image.Current, null, ImageChange.None, image.Placements));
        }
        if (image.Status is not (ImageStatus.Behind or ImageStatus.NewerBuild))
        {
            return null;
        }

        var severity = image.Change == ImageChange.Major ? Severity.Warning : Severity.Info;
        return new Finding(FindingKind.OutdatedImage, severity, 1, Image: new ImageUpdate(image.Reference, image.Current, image.Latest, image.Change, image.Placements));
    }

    private static List<Placement> DistinctPlacements(IEnumerable<Placement> placements)
    {
        return [.. placements
            .GroupBy(p => p.EnvironmentId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(p => p.EnvironmentName, StringComparer.OrdinalIgnoreCase)];
    }

    private static Severity AlertSeverity(AlertCounts counts)
    {
        if (counts.Critical > 0 || counts.High > 0)
        {
            return Severity.Danger;
        }

        return counts.Medium > 0 ? Severity.Warning : Severity.Info;
    }
}
