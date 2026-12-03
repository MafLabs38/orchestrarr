using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// How far a row goes when the missions validate it, said on the table that the screen shows and that the validation reads again. The table says only whether a row can be acted on at all:
/// with the missions on, a row reads what the missions will do, so that the screen never says that nothing is merged when a merge and a release follow, and never offers a row that the conductor would refuse.
/// </summary>
/// <remarks>
/// A row goes up to the release world, or to the merge when the person stops it before production (<see cref="PlanEndpoints.CeilingOf"/>), within the grant of its application read now (the conductor reads it again at every
/// crossing). An exposed secret stops at the merge (ADR 0061). A repository whose description does not declare that a merge does not deploy is not admitted to the Git world, which every plan reaches (ADR 0063 point 4): its rows
/// have no action, with why, and the bell lists them. What the forge shows of the frame (the workflows, the settings) is read at admission only: a row it refuses is put aside with what the forge showed.
/// </remarks>
internal static class MissionCeilings
{
    public static IReadOnlyList<ProblemRow> Apply(IReadOnlyList<ProblemRow> rows, IServiceProvider services, IApplicationCatalog applications)
    {
        // Where the missions are not turned on (a deployment: they are for a test bed only), nothing can act on a row, and it says so
        if (services.GetService<ProblemStarter>() is null || services.GetService<IGrantSource>() is not { } grants)
        {
            return [.. rows.Select(row => row.GoesUpTo == Ceiling.NoAction ? row : Ceilinged(row, Ceiling.NoAction, CeilingReason.MissionsOff, false))];
        }
        return [.. rows.Select(row => Of(row, grants, applications))];
    }

    internal static ProblemRow Of(ProblemRow row, IGrantSource grants, IApplicationCatalog applications)
    {
        // A row that has no action keeps its own reason: what the table found there (a major to plan, a release that is not long-term, an image not written here) does not depend on who does the work
        if (row.GoesUpTo == Ceiling.NoAction)
        {
            return row;
        }
        var repository = row.Source ?? row.Application;
        var application = row.ApplicationId ?? repository[(repository.IndexOf('/', StringComparison.Ordinal) + 1)..];
        if (grants.MaxWorldFor(application) is not { } granted)
        {
            return Ceilinged(row, Ceiling.NoAction, CeilingReason.NotGranted, false);
        }
        if (applications.Find($"repository:{repository}")?.MergeDoesNotDeploy != true)
        {
            return Ceilinged(row, Ceiling.NoAction, CeilingReason.MergeMayDeploy, false);
        }
        if (granted < World.Git)
        {
            return Ceilinged(row, Ceiling.Qualification, CeilingReason.NotGranted, false);
        }
        if (row.Kind == ProblemKind.ExposedSecret)
        {
            return Ceilinged(row, Ceiling.MergeIntoDevelop, CeilingReason.NewCredentialToPlace, false);
        }
        // A pipeline that is created is merged, never released: there is nothing to deploy in a workflow (CASE-17)
        if (row.Kind == ProblemKind.NoPipeline)
        {
            return Ceilinged(row, Ceiling.MergeIntoDevelop, CeilingReason.NothingToRelease, false);
        }
        return granted >= World.Release ? Ceilinged(row, Ceiling.Production, CeilingReason.None, true) : Ceilinged(row, Ceiling.MergeIntoDevelop, CeilingReason.NotGranted, false);
    }

    private static ProblemRow Ceilinged(ProblemRow row, Ceiling ceiling, CeilingReason why, bool canStop) => row with { GoesUpTo = ceiling, Why = why, CanStopBeforeProduction = canStop };
}
