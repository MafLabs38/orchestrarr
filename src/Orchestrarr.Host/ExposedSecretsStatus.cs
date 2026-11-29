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
