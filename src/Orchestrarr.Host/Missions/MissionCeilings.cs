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
/// go up to the staging only, with why (the rows of a pipeline to create and of a secret to take out, whose point is the merge, have no action), and the row says why. What the forge shows of the frame (the workflows, the settings) is read at admission only: a row it refuses is put aside with what the forge showed.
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
        return Apply(rows, grants, applications, services.GetService<StagingBuildGuard>());
    }

    // The rows where missions run: what the option keeps out of staging first (ADR 0126), then how far each of the others goes
    internal static IReadOnlyList<ProblemRow> Apply(IReadOnlyList<ProblemRow> rows, IGrantSource grants, IApplicationCatalog applications, StagingBuildGuard? guard) =>
        [.. rows.Select(row => Held(row, applications, guard) is { } why ? Ceilinged(row, Ceiling.NoAction, why, false) : Of(row, grants, applications))];

    // Why nothing is offered for this row whatever the grants say: its repository is described wrong (ADR 0129), or staging cannot compile it (ADR 0126)
    private static CeilingReason? Held(ProblemRow row, IApplicationCatalog applications, StagingBuildGuard? guard)
    {
        if (applications.RefusalOf(row.Source ?? row.Application) is not null)
        {
            return CeilingReason.DescriptionRefused;
        }
        return KeptOut(row, guard) ? CeilingReason.StagingCannotBuild : null;
    }

    // The option that keeps out of staging what it cannot compile (ADR 0126): a row that had an action loses it, and says why
    private static bool KeptOut(ProblemRow row, StagingBuildGuard? guard) => row.GoesUpTo != Ceiling.NoAction && guard?.Refuses(row.Source ?? row.Application) == true;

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
        // A repository that nothing verifies, an image that somebody else makes (ADR 0117): the table already said that the change is proved in staging and goes no further; the grant can only lower that
        if (row.Why == CeilingReason.NothingVerifies)
        {
            return row;
        }
        if (WhereTheMergeIsTheRelease(row, granted, applications.Find($"repository:{repository}")) is { } released)
        {
            return released;
        }
        if (applications.Find($"repository:{repository}")?.MergeDoesNotDeploy != true)
        {
            // What a merge would deploy is not merged, but the staging proves the change all the same (the maintainer, 2026-12-11). The rows whose point is the merge itself have nothing to prove there
            return row.Kind is ProblemKind.NoPipeline or ProblemKind.ExposedSecret
                ? Ceilinged(row, Ceiling.NoAction, CeilingReason.MergeMayDeploy, false)
                : Ceilinged(row, Ceiling.Qualification, CeilingReason.MergeMayDeploy, false);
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

    // The rows that a repository whose merge is its release decides by itself (ADR 0119, ADR 0120); null for the others.
    //
    // An image that somebody else makes stops at staging, unless the repository that writes it says that its merge is its release: the release world then merges the change and reads the application in production, so
    // the row goes as far as the grant of its application does. The application must be known: it is what is read there.
    //
    // A pull request of such a repository (a bot's change of a version) takes the same way (the maintainer, 2026-12-24): staging starts the images it writes, the release world merges it only if it reads it as the
    // change of versions of images that applications of the fleet run, with the power of each read then, and a pull request that is anything else is left to a person there.
    //
    // There is no stop before production in either case: the merge is the release
    //
    // Where the repository releases by a branch that a deployer applies and says so (promote.deployStatus, ADR 0122), an image that somebody else makes goes the way of any change of that repository: merged, released by
    // the release branch, and read in production for its application. The person may stop it before production, as any release by a branch
    private static ProblemRow? WhereTheMergeIsTheRelease(ProblemRow row, World granted, ApplicationDescription? description)
    {
        var mergeIsTheRelease = description?.MergeIsTheRelease == true;
        if (row.Why == CeilingReason.ImageMadeElsewhere)
        {
            if (row.ApplicationId is null || granted < World.Release)
            {
                return row;
            }
            if (mergeIsTheRelease)
            {
                return row with { GoesUpTo = Ceiling.Production };
            }
            return description?.DeployStatus is not null ? row with { GoesUpTo = Ceiling.Production, CanStopBeforeProduction = true } : row;
        }
        if (row.PullRequest is null || !mergeIsTheRelease)
        {
            return null;
        }
        return granted >= World.Release ? Ceilinged(row, Ceiling.Production, CeilingReason.None, false) : Ceilinged(row, Ceiling.Qualification, CeilingReason.NotGranted, false);
    }

    private static ProblemRow Ceilinged(ProblemRow row, Ceiling ceiling, CeilingReason why, bool canStop) => row with { GoesUpTo = ceiling, Why = why, CanStopBeforeProduction = canStop };
}
