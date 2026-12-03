namespace Orchestrarr.Core.Tasks;

/// <summary>What became of one task of an ended batch, on one commit of one pull request.</summary>
public sealed record TaskResultRow(string Repository, int PullRequest, string HeadSha, TaskKind Kind, TaskResult Result, string? Reason, DateTimeOffset At);

public sealed record TaskOptions
{
    /// <summary>Whether an approval needs the code of the second factor. Off only for a sandbox.</summary>
    public bool RequireSecondFactor { get; init; } = true;
}
