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

    public static void MapForgeEvents(this WebApplication app)
    {
        if (app.Services.GetService<ForgeEvents>() is not { } events)
        {
            return;
        }
        // The table reads a changed repository again; the missions that wait are asked about again
        events.RepositoryChanged += app.Services.GetRequiredService<WorkItemCatalog>().RepositoryChanged;
        if (app.Services.GetService<MissionDriver>() is { } driver)
        {
            events.RepositoryChanged += _ => driver.Nudge();
        }
        app.MapPost(Route, async (HttpContext context, CancellationToken cancellationToken) =>
        {
            if (await BodyAsync(context.Request, cancellationToken) is not { } body)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }
            var outcome = events.Receive(context.Request.Headers["X-GitHub-Event"].FirstOrDefault(), context.Request.Headers["X-GitHub-Delivery"].FirstOrDefault(), context.Request.Headers["X-Hub-Signature-256"].FirstOrDefault(), body);
            return outcome == ForgeEventOutcome.Refused ? Results.Unauthorized() : Results.Accepted();
        }).AllowAnonymous();
    }

    // The body, or null when it is bigger than an event that says where to read again
    private static async Task<byte[]?> BodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength > ForgeEvents.MaxBodyBytes)
        {
            return null;
        }
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > ForgeEvents.MaxBodyBytes)
            {
                return null;
            }
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
        return buffer.ToArray();
    }
}
