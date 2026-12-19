using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>Reads what the earlier tries of a problem came to (ADR 0106) from the audit trail, for the claim of a free agent and for the controller. No trail, or one that cannot be read now, is no earlier try: the work goes on without them.</summary>
internal static class EarlierTriesReader
{
    public static IReadOnlyList<string> Of(IAuditLog? audit, IMissionStore missions, string problemId)
    {
        if (audit is null)
        {
            return [];
        }
        try
        {
            var ofProblem = missions.ForProblem(problemId);
            var worldOf = ofProblem.ToDictionary(mission => mission.Id, mission => mission.World.ToString(), StringComparer.Ordinal);
            var rows = audit.About([problemId, .. ofProblem.Select(mission => mission.Id)], EarlierTries.MaxEntriesRead);
            return EarlierTries.Of(rows.Select(row => row.Entry), worldOf);
        }
        catch (StorageUnavailableException)
        {
            return [];
        }
    }
}
