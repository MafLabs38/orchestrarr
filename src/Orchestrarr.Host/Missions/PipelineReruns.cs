using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// A grant that the pipeline of the change keeps from crossing, as a developer meets it (ADR 0103): a red pipeline is run again **once** for that commit (its failed jobs only), and the grant waits for the result without the proof
/// being made again; if it is still red, the mission goes back to its worker with the names of the jobs that failed and the lines of their logs that say why, so that the work is mended instead of proved again as it was.
/// The re-run is an act of the gateway on the forge with the control plane's own token: it writes nothing to a branch and merges nothing, and it is written to the audit trail before and after.
/// </summary>
internal sealed class PipelineReruns(IServiceProvider services, IMissionAudit audit, MissionProgress progress)
{
    private const int RemarkChars = 1000;

    // The commits whose failed jobs were run again (memory: a restart of the control plane may run them once more, which costs one pipeline)
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _rerun = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Runs the failed jobs of the commit again, once for that commit. True when they started: the grant then waits for the pipeline as for one that is not over.</summary>
    public async Task<bool> TryAsync(Mission mission, string repository, string head, CancellationToken cancellationToken)
    {
        if (services.GetService<IForgeActs>() is not { } acts || !_rerun.TryAdd($"{repository}@{head}", 0))
        {
            return false;
        }
        _ = await audit.RecordAsync(MissionAuditEvents.PipelineRerun, mission.ProblemId, $"the pipeline of {Short(head)} is red: asks the forge to run its failed jobs again, once", CancellationToken.None);
        var rerun = await acts.RerunFailedJobsAsync(repository, head, cancellationToken);
        var jobs = rerun.Before is { } before ? string.Join(", ", before.Jobs) : "jobs that could not be read";
        var said = rerun.Started ? $"the failed jobs ({jobs}) run again: the grant waits for their result" : $"the failed jobs were not run again: {rerun.Error}";
        _ = await audit.RecordAsync(MissionAuditEvents.PipelineRerun, mission.ProblemId, said, CancellationToken.None);
        progress.Add(mission.Id, $"the pipeline of the change is red on {Short(head)}: {said}");
        return rerun.Started;
    }

    /// <summary>The mission goes back because the pipeline is red: its worker is told what failed, as a developer reads it, so that the next try mends it.</summary>
    public async Task RemarkAsync(Mission mission, string repository, string head, CancellationToken cancellationToken)
    {
        if (services.GetService<IForgeActs>() is not { } acts || await acts.ReadPipelineFailureAsync(repository, head, cancellationToken) is not { } failure)
        {
            return;
        }
        var rerunToo = _rerun.ContainsKey($"{repository}@{head}") ? ", and again after its failed jobs were run a second time" : string.Empty;
        var remark = $"The pipeline of the pull request is red on {Short(head)}{rerunToo}. Failed jobs: {string.Join(", ", failure.Jobs)}. What their log says: {failure.Excerpt.ReplaceLineEndings(" | ")}. "
            + "Make it pass for good: find the cause (a test that fails only sometimes is made reliable), never skip, weaken or remove a test or a check.";
        progress.Remark(mission.Id, remark.Length > RemarkChars ? remark[..RemarkChars] : remark);
        progress.Add(mission.Id, $"sent back with what the pipeline says: {string.Join(", ", failure.Jobs)}");
    }

    private static string Short(string sha) => sha.Length > 8 ? sha[..8] : sha;
}
