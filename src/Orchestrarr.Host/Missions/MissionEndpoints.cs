using Orchestrarr.Core.Accounts;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Machines;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Approvals;
using Orchestrarr.Host.Tasks;

namespace Orchestrarr.Host.Missions;

/// <summary>A mandate as a person sees it: who issued it, for which runner, which acts, until when. The signature is not shown.</summary>
public sealed record MandateView(string Id, string RunnerId, string Source, IReadOnlyList<string> Acts, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, bool Revoked);

public sealed record DossierView(string Claim, string WhatChangedAndWhy, IReadOnlyList<string> OpenPoints, bool Complex, string? ComplexReason, IReadOnlyList<string>? EvidenceDigests = null);

/// <summary>A mission with its mandate, its dossier and the state of its problem.</summary>
public sealed record MissionView(
    string Id, string ProblemId, string ApplicationId, string World, string Objective, string State, string? End, string? EndReason, int SendBacks, string? ProblemState, MandateView? Mandate, DossierView? Dossier, IReadOnlyList<string>? Progress = null, int? ProblemPriority = null);

/// <summary>What a person sees of the missions (FUNCTIONAL 5.12): the list and one mission. Nothing here changes anything.</summary>
internal static class MissionEndpoints
{
    private const int DefaultPageSize = 50;
    internal const int MaxPageSize = 200;

    // The flow of the problems, as the Missions and Flow screens read it: the recent missions, the line, the machines, the runners, the last news of each mission and the bots that are waited for
    internal static IReadOnlyList<FlowProblem> FlowOf(IServiceProvider services, IReadOnlyList<Mission> recent, IMandateLedger mandates, IProblemStore problems, MissionProgress progress, RunnerRegistry runners) =>
        FlowView.Build(WithEscalated(recent, services.GetService<IMissionStore>(), problems), problems, services.GetService<ProblemQueue>()?.Waiting() ?? [], services.GetService<MachinePool>()?.All() ?? [], runners.Snapshot().Any(runner => runner.Connected), progress.LastNews,
            mission => mission.MandateId is { } id && mandates.Get(id) is { } signed ? signed.Mandate.IssuedAt : null, mission => mission.State == MissionState.Running && mission.SendBacks > 0 && !progress.WasOffered(mission.Id, mission.SendBacks),
            runners.LanesOf, id => services.GetService<ProblemParking>()?.Get(id)?.Reason, id => services.GetService<ProblemHolds>()?.Get(id), services.GetService<ProblemPlanning>()?.All(), services.GetService<ProblemPlanning>()?.Refused((services.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow) - Decisions.ProblemsEndpoints.TakenAfterFailure));

    // A problem that waits for the maintainer is always shown, however long ago its missions ran: its decision is taken and waits for a person, and it is validated again from there (the maintainer, 2026-12-01). So is a problem
    // that is in progress: its mission was made when it started and may be older than the newest ones, a long wait for a machine behind it
    private static IReadOnlyList<Mission> WithEscalated(IReadOnlyList<Mission> recent, IMissionStore? missions, IProblemStore problems)
    {
        if (missions is null)
        {
            return recent;
        }
        var shown = recent.Select(mission => mission.ProblemId).ToHashSet(StringComparer.Ordinal);
        var older = problems.Escalated().Concat(problems.InProgress()).Where(run => shown.Add(run.ProblemId)).SelectMany(run => missions.ForProblem(run.ProblemId)).ToList();
        return older.Count == 0 ? recent : [.. recent, .. older];
    }

    public static void MapMissionEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/missions", (IMissionStore missions, IMandateLedger mandates, IProblemStore problems, IDossierStore dossiers, MissionProgress progress, int? limit) =>
            WhenReadable(() => Results.Ok(Views(missions.Recent(Math.Clamp(limit ?? DefaultPageSize, 1, MaxPageSize)), mandates, problems, dossiers, progress)))).RequireAuthorization(Permissions.FleetRead);
        // What the Missions screen follows: one entry per problem, with where it stands in each world, what it does now and what it waits for
        api.MapGet("/flow", (IServiceProvider services, IMissionStore missions, IMandateLedger mandates, IProblemStore problems, MissionProgress progress, RunnerRegistry runners) =>
            WhenReadable(() => Results.Ok(FlowOf(services, missions.Recent(MaxPageSize), mandates, problems, progress, runners))))
            .RequireAuthorization(Permissions.FleetRead);
        // What the Flow screen draws: the same flow, arranged as a fab's factory view (workshops, equipment, lots, ADR 0056)
        api.MapGet("/flow/board", (IServiceProvider services, IMissionStore missions, IMandateLedger mandates, IProblemStore problems, MissionProgress progress, RunnerRegistry runners) =>
            WhenReadable(() =>
            {
                // The machine of a running mission is found among the missions: the ones that are not over too, however old (a long wait for a machine put them behind the newest)
                var newest = missions.Recent(MaxPageSize);
                var known = newest.Select(mission => mission.Id).ToHashSet(StringComparer.Ordinal);
                IReadOnlyList<Mission> recent = [.. newest, .. missions.Open().Where(mission => !known.Contains(mission.Id))];
                var machines = services.GetService<MachinePool>()?.All() ?? [];
                return Results.Ok(FlowBoard.Build(FlowOf(services, recent, mandates, problems, progress, runners), machines, recent, runners.LanesOf));
            }))
            .RequireAuthorization(Permissions.FleetRead);
        api.MapGet("/missions/{id}", (string id, IMissionStore missions, IMandateLedger mandates, IProblemStore problems, IDossierStore dossiers, MissionProgress progress) =>
            WhenReadable(() => missions.Get(id) is { } mission ? Results.Ok(View(mission, mandates, problems, dossiers, progress)) : Results.NotFound())).RequireAuthorization(Permissions.FleetRead);
    }

    internal static MissionView View(Mission mission, IMandateLedger mandates, IProblemStore problems, IDossierStore dossiers, MissionProgress? progress = null) => Views([mission], mandates, problems, dossiers, progress)[0];

    // A page of missions is read with one read of each store, not one read of each store per mission
    internal static IReadOnlyList<MissionView> Views(IReadOnlyList<Mission> list, IMandateLedger mandates, IProblemStore problems, IDossierStore dossiers, MissionProgress? progress = null)
    {
        var mandateIds = list.Select(mission => mission.MandateId).OfType<string>().ToList();
        var signedById = mandates.GetMany(mandateIds);
        var revoked = mandates.RevokedAmong(mandateIds);
        var problemById = problems.GetMany([.. list.Select(mission => mission.ProblemId)]);
        var dossierById = dossiers.GetMany([.. list.Select(mission => mission.Id)]);
        return [.. list.Select(mission =>
        {
            var mandate = mission.MandateId is { } id && signedById.TryGetValue(id, out var signed)
                ? new MandateView(signed.Mandate.Id, signed.Mandate.RunnerId, signed.Mandate.Source.ToString(), [.. signed.Mandate.Acts.Select(act => act.ToString())], signed.Mandate.IssuedAt, signed.Mandate.ExpiresAt, revoked.Contains(id))
                : null;
            var dossier = dossierById.TryGetValue(mission.Id, out var found) ? new DossierView(found.Claim, found.WhatChangedAndWhy, found.OpenPoints, found.Complex, found.ComplexReason, found.EvidenceDigests) : null;
            return new MissionView(mission.Id, mission.ProblemId, mission.ApplicationId, mission.World.ToString(), mission.Objective, mission.State.ToString(), mission.End?.ToString(), mission.EndReason, mission.SendBacks,
                problemById.TryGetValue(mission.ProblemId, out var run) ? run.State.ToString() : null, mandate, dossier, progress?.Lines(mission.Id), run?.Priority);
        })];
    }

    internal static IResult WhenReadable(Func<IResult> read)
    {
        try
        {
            return read();
        }
        catch (StorageUnavailableException)
        {
            return Results.Json(new ErrorResponse(ApiErrors.StorageUnavailable), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
