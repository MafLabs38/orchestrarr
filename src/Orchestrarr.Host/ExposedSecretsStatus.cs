using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.WorkItems;

namespace Orchestrarr.Host;

/// <summary>
/// The repositories whose last reading counted an exposed secret (ADR 0061, FR-NOT-3): names only, never where it is or what it is. The bell tells them at once and for as long as the scanner reports them; the status is told to the
/// screens when this list changes, not on every change of the table.
/// </summary>
internal sealed class ExposedSecretsStatus
{
    private readonly Lock _gate = new();
    private IReadOnlyList<string> _told = [];

    public static IReadOnlyList<string> Of(WorkItemReport? report) =>
        report is null
            ? []
            : [.. report.Items
                .Where(item => item.RepositoryFullName is not null && item.Findings.Any(finding => finding.Kind == FindingKind.SecretScanningAlerts && finding.Count > 0))
                .Select(item => item.RepositoryFullName!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.Ordinal)];

    /// <summary>Whether the list of the last reading differs from the one told before; it is then the one told.</summary>
    public bool Changed(WorkItemReport? report)
    {
        var now = Of(report);
        lock (_gate)
        {
            if (now.SequenceEqual(_told, StringComparer.Ordinal))
            {
                return false;
            }
            _told = now;
            return true;
        }
    }
}

/// <summary>A problem stopped because the change the agent pushed may have sent out a secret that the CI gives to its branch (ADR 0065): the repository, and the reason that names the secret to revoke.</summary>
public sealed record SuspectedExposure(string Repository, string Reason);

/// <summary>
/// What the bell says of the suspected exposures (ADR 0065): every recent problem that waits, escalated, on one. It holds as long as the problem waits for the maintainer; it is read from the problems kept, so it
/// survives a restart.
/// </summary>
internal static class SuspectedExposures
{
    private const int Recent = 200;

    public static IReadOnlyList<SuspectedExposure> Of(IMissionStore? missions, IProblemStore? problems)
    {
        if (missions is null || problems is null)
        {
            return [];
        }
        try
        {
            var ids = missions.Recent(Recent).Select(mission => mission.ProblemId).Distinct(StringComparer.Ordinal).ToList();
            return [.. problems.GetMany(ids).Values
                .Where(run => run.State == ProblemState.Escalated && run.Note is { } note && note.StartsWith(ExposureSign.NotePrefix, StringComparison.Ordinal))
                .OrderBy(run => run.ProblemId, StringComparer.Ordinal)
                .Select(run => new SuspectedExposure(run.Entry.Repositories.Count > 0 ? run.Entry.Repositories[0] : run.ApplicationId, run.Note!))];
        }
        catch (StorageUnavailableException)
        {
            // The status still answers when the storage cannot be read (the stop is then said engaged): the problems are told again once it can
            return [];
        }
    }
}
