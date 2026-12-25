using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions.Acts;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// **The act gateway** (ADR 0043, ARCHITECTURE section 5): the only place where a pull request is merged and where a deployment is allowed. A runner asks; the control plane reads the facts itself from the forge, has the conductor
/// authorise the act **on this exact commit, with the power read now**, and only then performs the merge with its own credential (a runner never holds one) or tells the runner that it may deploy what the controller accepted.
/// Each route is the runner's own: the mission must be its own, started, and its mandate must list the act.
/// <para>This file only names the routes. Each act is a class of <c>Missions/Acts</c> that holds what it reads and what it writes, so that a route has one parameter for the act and not one for each service it uses.</para>
/// </summary>
internal static class MissionActEndpoints
{
    public static void MapMissionActRoutes(this RouteGroupBuilder group, Func<HttpContext, string> runnerName)
    {
        group.MapPost("/missions/{id}/acts/merge", (string id, HttpContext context, MergeAct act, CancellationToken ct) => act.RunAsync(id, runnerName(context), ct));
        // The pull requests of a bot that a released lot carried and that their bot left open (ADR 0123)
        group.MapPost("/missions/{id}/acts/close-carried", (string id, HttpContext context, MergeAct act, CancellationToken ct) => act.CloseCarriedAsync(id, runnerName(context), ct));

        group.MapPost("/missions/{id}/branch-check", (string id, BranchCheckRequest request, HttpContext context, MissionReadings readings, CancellationToken ct) =>
            readings.BranchCheckAsync(id, runnerName(context), request, entry => MissionRunnerEndpoints.RegistriesOf(context, entry), ct));

        group.MapPost("/missions/{id}/acts/push-credential", (string id, HttpContext context, PushCredentialAct act, CancellationToken ct) => act.IssueAsync(id, runnerName(context), ct));

        group.MapPost("/missions/{id}/acts/push-credential/release", (string id, bool? keepLatest, HttpContext context, PushCredentialAct act, CancellationToken ct) => act.ReleaseAsync(id, runnerName(context), keepLatest, ct));

        group.MapPost("/missions/{id}/acts/open-pull-request", (string id, HttpContext context, OpenPullRequestAct act, CancellationToken ct) => act.RunAsync(id, runnerName(context), ct));

        group.MapPost("/missions/{id}/acts/deploy", (string id, HttpContext context, DeployAct act, CancellationToken ct) => act.RunAsync(id, runnerName(context), ct));

        group.MapPost("/missions/{id}/acts/release", (string id, HttpContext context, ReleaseAct act, CancellationToken ct) => act.RunAsync(id, runnerName(context), ct));

        group.MapGet("/missions/{id}/release", (string id, HttpContext context, ReleaseState state, CancellationToken ct) => state.ReadAsync(id, runnerName(context), ct));

        group.MapGet("/missions/{id}/source", (string id, HttpContext context, SourceReading reading, CancellationToken ct) => reading.ReadAsync(id, runnerName(context), ct));

        group.MapGet("/missions/{id}/pipeline", (string id, HttpContext context, MissionReadings readings, CancellationToken ct) => readings.PipelineAsync(id, runnerName(context), ct));
    }
}
