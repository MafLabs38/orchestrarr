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
    /// <summary>The newest pull request from <paramref name="integrationBranch"/> into <paramref name="releaseBranch"/>, open, merged or closed, or null when there is none.</summary>
    Task<ReleasePullRequest?> LatestPullRequestAsync(string repositoryFullName, string releaseBranch, string integrationBranch, CancellationToken cancellationToken);

    /// <summary>The release of the repository that was published last, or null when there is none.</summary>
    Task<PublishedRelease?> LatestReleaseAsync(string repositoryFullName, CancellationToken cancellationToken);
}

/// <summary>Used when no forge is connected.</summary>
public sealed class NoReleaseSource : IReleaseSource
{
    public Task<ReleasePullRequest?> LatestPullRequestAsync(string repositoryFullName, string releaseBranch, string integrationBranch, CancellationToken cancellationToken) => Task.FromResult<ReleasePullRequest?>(null);

    public Task<PublishedRelease?> LatestReleaseAsync(string repositoryFullName, CancellationToken cancellationToken) => Task.FromResult<PublishedRelease?>(null);
}
