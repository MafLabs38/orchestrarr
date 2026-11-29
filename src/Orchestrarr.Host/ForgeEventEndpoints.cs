using Orchestrarr.Core.Forge;
using Orchestrarr.Core.WorkItems;
using Orchestrarr.Host.Missions;
using Orchestrarr.Providers.GitHub;

namespace Orchestrarr.Host;

/// <summary>What the forge was asked and what its events did (ADR 0060).</summary>
public sealed record ForgeCallsStatus(ForgeUsage Usage, ForgeEventsState? Events);

/// <summary>
/// Where the forge sends its events (webhooks, ADR 0060): mapped only when a secret is set (<c>GitHub:WebhookSecret</c>). The route needs no session, as a webhook has none: an event is taken only when its body is
/// signed with the secret, and all it does is to tell the readers of a repository to read it again on the forge. Its body is bounded.
/// </summary>
internal static class ForgeEventEndpoints
{
    public const string Route = "/api/v1/forge/events";

    /// <summary>The rate limit of the route: a few requests at once from one address, the others wait in a short line or are refused.</summary>
    public const string Policy = "forge-events";

    public static void MapForgeEvents(this WebApplication app)
    {
        if (app.Services.GetService<IForgeEvents>() is not { } events)
        {
            return;
        }
        // The table reads a changed repository again; the missions that wait are asked about again
        events.RepositoryChanged += app.Services.GetRequiredService<WorkItemCatalog>().RepositoryChanged;
        if (app.Services.GetService<MissionDriver>() is { } driver)
        {
            events.RepositoryWorked += driver.Nudge;
        }
        app.MapPost(Route, async (HttpContext context, CancellationToken cancellationToken) =>
        {
            string? Header(string name) => context.Request.Headers[name].FirstOrDefault();
            // A request that has not the form of an event is refused before its body is read or hashed
            if (!events.Plausible(Header))
            {
                return Results.Unauthorized();
            }
            if (await BodyAsync(context.Request, events.MaxBodyBytes, cancellationToken) is not { } body)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }
            // The headers are passed as they came: what they mean is the provider's of the forge
            var outcome = events.Receive(Header, body);
            return outcome == ForgeEventOutcome.Refused ? Results.Unauthorized() : Results.Accepted();
        }).AllowAnonymous()
            // No session is asked: the requests at once from one address are bounded, and the server refuses a body over the bound before it is read
            .RequireRateLimiting(Policy)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(events.MaxBodyBytes));
    }

    // The body, or null when it is bigger than an event that says where to read again
    private static async Task<byte[]?> BodyAsync(HttpRequest request, int maxBytes, CancellationToken cancellationToken)
    {
        if (request.ContentLength > maxBytes)
        {
            return null;
        }
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
        return buffer.ToArray();
    }
}
