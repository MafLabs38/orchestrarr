namespace Orchestrarr.Core.Forge;

/// <summary>What the forge says of the reviews of a pull request (CASE-15): no review is required, one is required and missing, changes were requested, or it is approved. Unknown: the forge could not say.</summary>
public enum ReviewDecision
{
    Unknown,
    NotRequired,
    Required,
    ChangesRequested,
    Approved,
}

/// <summary>The forge's own verdict on the reviews of a pull request: what a merge paused for a review waits for (CASE-15).</summary>
public interface IReviewDecisions
{
    Task<ReviewDecision> ReadReviewAsync(string repositoryFullName, int number, CancellationToken cancellationToken);
}

/// <summary>Used when no forge is connected: nothing is known, so a paused merge stays paused.</summary>
public sealed class NoReviewDecisions : IReviewDecisions
{
    public Task<ReviewDecision> ReadReviewAsync(string repositoryFullName, int number, CancellationToken cancellationToken) => Task.FromResult(ReviewDecision.Unknown);
}
