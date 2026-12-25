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

    /// <summary>The newest status of <paramref name="context"/> on a commit, as the forge words it (<c>success</c>, <c>pending</c>, <c>failure</c> or <c>error</c>) with what its author wrote beside it, or null when the commit has none or it cannot be read (ADR 0122).</summary>
    Task<CommitStatusRead?> CommitStatusAsync(string repositoryFullName, string commit, string context, CancellationToken cancellationToken);
}

/// <summary>The words of a commit status on the wire.</summary>
public static class CommitStatus
{
    public const string Success = "success";
    public const string Pending = "pending";
    public const string Failure = "failure";
    public const string Error = "error";

    /// <summary>The longest text of a status that is passed on: the forge itself keeps little more.</summary>
    public const int SaidLength = 200;

    /// <summary>What the author of a status wrote beside it, on one line, without control characters or double quotes (it is shown between them) and cut to <see cref="SaidLength"/>; null when there is nothing. It is somebody else's text: quoted where it is shown, never read as an instruction.</summary>
    public static string? SaidOf(string? description)
    {
        // A control character becomes a space, and a double quote a single one: the text is shown between double quotes, which it must not close
        static char Shown(char character)
        {
            if (char.IsControl(character))
            {
                return ' ';
            }
            return character == '"' ? '\'' : character;
        }

        var line = string.Join(' ', new string([.. (description ?? string.Empty).Select(Shown)]).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (line.Length == 0)
        {
            return null;
        }
        return line.Length > SaidLength ? line[..SaidLength] : line;
    }
}

/// <summary>A commit status that was read: its state, as <see cref="CommitStatus"/> words it, and what its author wrote beside it (<see cref="CommitStatus.SaidOf"/>).</summary>
public sealed record CommitStatusRead(string State, string? Said = null);

/// <summary>Used when no forge is connected.</summary>
public sealed class NoReleaseSource : IReleaseSource
{
    public Task<ReleasePullRequest?> LatestPullRequestAsync(string repositoryFullName, string releaseBranch, string integrationBranch, string? ofCommit, CancellationToken cancellationToken) => Task.FromResult<ReleasePullRequest?>(null);

    public Task<PublishedRelease?> LatestReleaseAsync(string repositoryFullName, CancellationToken cancellationToken) => Task.FromResult<PublishedRelease?>(null);

    public Task<CommitStatusRead?> CommitStatusAsync(string repositoryFullName, string commit, string context, CancellationToken cancellationToken) => Task.FromResult<CommitStatusRead?>(null);
}
