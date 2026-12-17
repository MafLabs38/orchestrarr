using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Metrics;

/// <summary>
/// One measured step of the work (ADR 0100): what it is, which problem and mission it belongs to, in which world, when it began and when it ended. A step that has not ended is running: <see cref="EndedAt"/> is null and
/// its duration so far is told against the clock of the reader. The control plane's own steps (waiting, planning, the work of a world, the controller's judgement, an act, the whole cycle) are read from the audit trail,
/// which holds the time of each; the steps of a runner (fetching, the run before, the agent, the proof, the waits for a pipeline and for a release) are reported by the runner as they begin and end.
/// </summary>
public sealed record StepSpan(string ProblemId, string? MissionId, string World, string? Kind, string? Repository, string Step, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, string Outcome)
{
    public bool IsRunning => EndedAt is null;

    /// <summary>The kind a step is grouped under: the one the problem carries. One place, so that the steps of the control plane and those of a runner of the same problem always land together.</summary>
    public static string? KindOf(ProblemRun? problem) => problem?.Entry.Brief?.Kind ?? problem?.Entry.ProblemClass;

    /// <summary>The repository a step is shown with: the first one of the problem.</summary>
    public static string? RepositoryOf(ProblemRun? problem) => problem?.Entry.Repositories.FirstOrDefault();

    /// <summary>How long it took, or how long it has been running at <paramref name="now"/>.</summary>
    public TimeSpan DurationAt(DateTimeOffset now) => (EndedAt ?? now) - StartedAt;
}

/// <summary>The names of the steps, once: a name is what a dashboard groups by, so it is never made up at the place that measures it.</summary>
public static class StepNames
{
    /// <summary>The whole life of a problem, from its start to the end it ended with (closed, failed or escalated). The outcome is that end.</summary>
    public const string Cycle = "cycle";

    /// <summary>The problem waited for its turn on the repository before it started.</summary>
    public const string Waiting = "waiting";

    /// <summary>The lead planned the problem.</summary>
    public const string Planning = "planning";

    /// <summary>The work of a world: from the mandate to the hand-over, or from a send-back to the next hand-over.</summary>
    public const string Work = "work";

    /// <summary>The controller read the dossier and decided; the outcome is its decision.</summary>
    public const string Judgement = "judgement";

    /// <summary>The control plane made an act (a merge, a release) on the forge: from the authorisation to the act.</summary>
    public const string Act = "act";

    /// <summary>Between two worlds: from the end of one mission to the mandate of the next.</summary>
    public const string Handoff = "handoff";

    // The steps of a runner, inside the work of a world
    public const string Fetch = "fetch";
    public const string BaseRun = "base-run";
    public const string PrepareAgent = "prepare-agent";
    public const string Agent = "agent";
    public const string Proof = "proof";
    public const string PipelineWait = "pipeline-wait";
    public const string ReleaseWait = "release-wait";
    public const string SmokeWait = "smoke-wait";
    public const string SourceWait = "source-wait";

    /// <summary>The steps that a runner reports, and so the only names that the control plane accepts from one.</summary>
    public static readonly IReadOnlyList<string> Runner = [Fetch, BaseRun, PrepareAgent, Agent, Proof, PipelineWait, ReleaseWait, SmokeWait, SourceWait];

    public static bool IsRunnerStep(string name) => Runner.Contains(name);
}

/// <summary>How a measured step ended.</summary>
public static class StepOutcomes
{
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Running = "running";

    /// <summary>A step of a mission that ended with no hand-over: stopped, refused or lost.</summary>
    public const string Ended = "ended";
}
