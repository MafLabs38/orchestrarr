namespace Orchestrarr.Core.Decisions;

/// <summary>What became of a line of the history, in one word (ADR 0027). Only the lines of the first design carry the others; today a set-aside problem is <see cref="Skipped"/> and the rest <see cref="Ended"/>.</summary>
public enum HistoryOutcome
{
    /// <summary>The problem was set aside by a person.</summary>
    Skipped,

    /// <summary>Approved, and the Runner has not finished.</summary>
    InProgress,

    /// <summary>The run ended and the checks pass.</summary>
    Passed,

    /// <summary>The run ended and a check failed, or the agent did not repair.</summary>
    Failed,

    /// <summary>An agent repaired it: the patch is in the trace of the run.</summary>
    Repaired,

    /// <summary>The Runner refused the batch (the code, the rights, the commit that moved).</summary>
    Refused,

    /// <summary>No Runner took it in time.</summary>
    Expired,

    /// <summary>The run ended and said nothing about the code (a dry run).</summary>
    Ended,
}
