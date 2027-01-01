using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions.Acts;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// What the source of findings lists as open on the repository of a problem, read at the moment it is needed (ADR 0130). The words of a task are written when the problem is validated: a later try (a release after which
/// the source still reports) is otherwise told how many findings are left and not which ones. The worker is given it as its try starts, and the controller as it judges that try.
/// </summary>
internal static class OpenFlaws
{
    /// <summary>One line per flaw, for the staging world of a problem (or a lot) that holds dependency flaws; null otherwise, and when the source says nothing: nothing is added then.</summary>
    public static async Task<IReadOnlyList<string>?> ReadAsync(PlanEntry? entry, World world, IDependencyFindings findings, CancellationToken cancellationToken)
    {
        if (world != World.Staging || entry is not { Repositories.Count: 1 } || !SourceReading.KindsOf(entry).Contains(nameof(ProblemKind.DependencyAlert)))
        {
            return null;
        }
        var open = await findings.ReadAsync(entry.Repositories[0], cancellationToken);
        return open.Count == 0 ? null : [.. open.Select(finding => finding.Line)];
    }
}
