using Orchestrarr.Core.Fleet;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// **Test bed only**: the fake source of findings goes as far as the rows (ADR 0055). The lab writes advisories that no real scanner reports (for example a flaw in an image for which no fixed version exists, the grain of sand of
/// the demo) in the same file as the details of the alerts (<see cref="FileDependencyFindings"/>); a repository that the file names is counted as having at least that many dependency alerts, and as many secret-scanning alerts as it plants credentials (<see cref="FileExposedSecrets"/>), so that its rows exist. The
/// real source is read first and nothing it says is lowered. The icons are the real source's.
/// </summary>
internal sealed class SandboxFleetFindings(IFleetSource inner, string path) : IFleetSource, IIconSource
{
    public string Kind => inner.Kind;

    public bool Configured => inner.Configured;

    public Task<IconImage?> GetAsync(string name, CancellationToken cancellationToken) =>
        inner is IIconSource icons ? icons.GetAsync(name, cancellationToken) : Task.FromResult<IconImage?>(null);

    public async Task<FleetSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var snapshot = await inner.ReadAsync(cancellationToken);
        var planted = await PlantedFindings.ReadAsync(path, cancellationToken);
        if (planted.Count == 0)
        {
            return snapshot;
        }
        return snapshot with { Repositories = [.. snapshot.Repositories.Select(repository => planted.TryGetValue(repository.FullName, out var entries) ? Raised(repository, entries) : repository)] };
    }

    // A repository is counted as having at least as many alerts as the lab planted: the dependency findings in its dependency alerts, the credentials (CASE-13) in its secret-scanning alerts. Nothing the real source says is lowered
    private static RepositoryState Raised(RepositoryState repository, List<PlantedFinding> entries)
    {
        var secrets = entries.Count(PlantedFindings.IsSecret);
        var backups = entries.Count(PlantedFindings.IsBackup);
        return repository with
        {
            DependencyAlerts = AtLeast(repository.DependencyAlerts, entries.Count - secrets - backups),
            SecretScanningAlerts = Math.Max(repository.SecretScanningAlerts, secrets),
            BackupFailing = repository.BackupFailing == true || backups > 0 ? true : repository.BackupFailing,
        };
    }

    private static AlertScan AtLeast(AlertScan scan, int count) =>
        scan.Counts.Total < count ? AlertScan.Of(scan.Counts with { Critical = scan.Counts.Critical + count - scan.Counts.Total }) : scan;
}
