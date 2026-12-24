namespace Orchestrarr.Core.Forge;

/// <summary>
/// A pull request that carries a release: the default branch into the release branch. <c>State</c> is <c>open</c>, <c>merged</c> or <c>closed</c> (closed without a merge); <c>MergedAt</c> and <c>MergeCommit</c> are known once it is merged.
/// </summary>
public sealed record ReleasePullRequest(int Number, string State, string HeadSha, DateTimeOffset? MergedAt, string? MergeCommit)
{
    public const string Open = "open";
    public const string Merged = "merged";
    public const string Closed = "closed";
}

/// <summary>A release that the forge lists as published: its tag and when it was published. What a release pipeline makes after a merge into the release branch (ADR 0098).</summary>
public sealed record PublishedRelease(string Tag, DateTimeOffset PublishedAt);

/// <summary>
/// What the control plane reads of the forge to follow a release by the release branch (ADR 0098): the pull request that carries it, and the release that its pipeline published. Read-only. Null: it cannot be read now, which
/// the checks count as unknown.
/// </summary>
public interface IReleaseSource
{
    /// <summary>The pull request from <paramref name="integrationBranch"/> into <paramref name="releaseBranch"/>, open, merged or closed, or null when there is none: the newest one whose head is
    /// <paramref name="ofCommit"/> when one of the recent ones is, else the newest. A later release of the same pair of branches (another problem's, or a person's) does not hide the one of a commit.</summary>
    Task<ReleasePullRequest?> LatestPullRequestAsync(string repositoryFullName, string releaseBranch, string integrationBranch, string? ofCommit, CancellationToken cancellationToken);

    /// <summary>The release of the repository that was published last, or null when there is none.</summary>
    Task<PublishedRelease?> LatestReleaseAsync(string repositoryFullName, CancellationToken cancellationToken);

    /// <summary>The newest status of <paramref name="context"/> on a commit, as the forge words it (<c>success</c>, <c>pending</c>, <c>failure</c> or <c>error</c>), or null when the commit has none or it cannot be read (ADR 0122).</summary>
    Task<string?> CommitStatusAsync(string repositoryFullName, string commit, string context, CancellationToken cancellationToken);
}

/// <summary>The words of a commit status on the wire.</summary>
public static class CommitStatus
{
    public const string Success = "success";
    public const string Pending = "pending";
    public const string Failure = "failure";
    public const string Error = "error";
}

/// <summary>Used when no forge is connected.</summary>
public sealed class NoReleaseSource : IReleaseSource
{
    public Task<ReleasePullRequest?> LatestPullRequestAsync(string repositoryFullName, string releaseBranch, string integrationBranch, string? ofCommit, CancellationToken cancellationToken) => Task.FromResult<ReleasePullRequest?>(null);

    public Task<PublishedRelease?> LatestReleaseAsync(string repositoryFullName, CancellationToken cancellationToken) => Task.FromResult<PublishedRelease?>(null);

    public Task<string?> CommitStatusAsync(string repositoryFullName, string commit, string context, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
}
