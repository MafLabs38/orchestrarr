using System.Net.Http.Json;
using System.Text.Json;
using Orchestrarr.Core.Forge;

namespace Orchestrarr.Providers.GitHub;

/// <summary>
/// The review decision of a pull request, as GitHub computes it from the rules of the branch and the reviews given (`reviewDecision`, GraphQL): null when the rules require no review, `REVIEW_REQUIRED`, `CHANGES_REQUESTED` or
/// `APPROVED`. The merge state of the REST answer mixes every cause of a blocked merge, so it cannot tell a review given from a check that waits (CASE-15).
/// </summary>
public sealed partial class GitHubPullRequestFacts : IReviewDecisions
{
    public async Task<ReviewDecision> ReadReviewAsync(string repositoryFullName, int number, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repositoryFullName) || number < 1)
        {
            return ReviewDecision.Unknown;
        }
        var parts = repositoryFullName.Split('/');
        var query = $"query($o: String!, $n: String!) {{ repository(owner: $o, name: $n) {{ pullRequest(number: {number.ToString(System.Globalization.CultureInfo.InvariantCulture)}) {{ reviewDecision }} }} }}";
        try
        {
            using var response = await _http.PostAsJsonAsync(ReviewsAddress, new { query, variables = new Dictionary<string, string> { ["o"] = parts[0], ["n"] = parts[1] } }, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return ReviewDecision.Unknown;
            }
            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            if (!body.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("repository", out var repository) || repository.ValueKind != JsonValueKind.Object
                || !repository.TryGetProperty("pullRequest", out var pull) || pull.ValueKind != JsonValueKind.Object
                || !pull.TryGetProperty("reviewDecision", out var decision))
            {
                return ReviewDecision.Unknown;
            }
            return Decision(decision.ValueKind == JsonValueKind.String ? decision.GetString() : null);
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException or JsonException)
        {
            return ReviewDecision.Unknown;
        }
    }

    // GitHub.com answers GraphQL at /graphql beside the REST root; a GitHub Enterprise Server at /api/graphql beside /api/v3
    private Uri ReviewsAddress
    {
        get
        {
            var root = _http.BaseAddress ?? throw new InvalidOperationException("The client of the forge has no address.");
            return root.AbsolutePath.EndsWith("/api/v3/", StringComparison.OrdinalIgnoreCase) ? new Uri(root, "../graphql") : new Uri(root, "graphql");
        }
    }

    internal static ReviewDecision Decision(string? value) => value switch
    {
        null => ReviewDecision.NotRequired,
        "APPROVED" => ReviewDecision.Approved,
        "REVIEW_REQUIRED" => ReviewDecision.Required,
        "CHANGES_REQUESTED" => ReviewDecision.ChangesRequested,
        _ => ReviewDecision.Unknown,
    };
}
