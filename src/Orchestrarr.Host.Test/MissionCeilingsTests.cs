using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.WorkItems;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

public sealed class MissionCeilingsTests
{
    private static readonly ApplicationCatalog Declared = ApplicationCatalog.Parse("""
        { "applications": [
          { "id": "repository:o/shop", "kind": "own", "source": "o/shop", "promote": { "mergeDeploys": false } },
          { "id": "repository:o/stack", "kind": "own", "source": "o/stack", "promote": { "mergeDeploys": false } },
          { "id": "repository:o/watched", "kind": "own", "source": "o/watched" },
          { "id": "repository:o/staged", "kind": "own", "source": "o/staged", "promote": { "mergeDeploys": false } } ] }
        """);

    private sealed class Grants(IReadOnlyDictionary<string, World> worlds) : IGrantSource
    {
        public World? MaxWorldFor(string applicationId) => worlds.TryGetValue(applicationId, out var world) ? world : null;
    }

    private static readonly Grants Granted = new(new Dictionary<string, World>(StringComparer.Ordinal) { ["shop"] = World.Release, ["stack"] = World.Git, ["watched"] = World.Release, ["staged"] = World.Staging });

    // As the table of the first design gives it with no runner of typed tasks: a proof only
    private static ProblemRow Row(string repository, ProblemKind kind = ProblemKind.DependencyUpdate, Ceiling ceiling = Ceiling.Qualification, CeilingReason why = CeilingReason.NoRunner) =>
        new($"pr:{repository}#1", $"repository:{repository}", repository, kind, "express 4 → 5", Severity.Info, 1, null, null, null, null, null, ceiling, why, false);

    [Fact]
    public void A_row_reads_how_far_the_missions_take_it_within_the_grant_of_its_application()
    {
        // The screen never says that nothing is merged when a merge and a release follow
        MissionCeilings.Of(Row("o/shop"), Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.Production && row.Why == CeilingReason.None && row.CanStopBeforeProduction);
        MissionCeilings.Of(Row("o/stack"), Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.MergeIntoDevelop && row.Why == CeilingReason.NotGranted && !row.CanStopBeforeProduction);
        MissionCeilings.Of(Row("o/staged"), Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.Qualification && row.Why == CeilingReason.NotGranted && !row.CanStopBeforeProduction, "an application granted only to staging is not offered a merge");
        // CASE-17: a pipeline that is created is merged, never released; a repository that has none is merged and never deployed
        MissionCeilings.Of(Row("o/shop", ProblemKind.NoPipeline), Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.MergeIntoDevelop && row.Why == CeilingReason.NothingToRelease && !row.CanStopBeforeProduction);
        MissionCeilings.Of(Row("o/shop") with { NothingVerifies = true }, Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.MergeIntoDevelop && row.Why == CeilingReason.NothingVerifies && !row.CanStopBeforeProduction);
        MissionCeilings.Of(Row("o/shop", ProblemKind.ExposedSecret), Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.MergeIntoDevelop && row.Why == CeilingReason.NewCredentialToPlace);
    }

    [Fact]
    public void A_row_the_conductor_would_refuse_is_not_offered_and_one_with_no_action_keeps_its_reason()
    {
        // ADR 0063: a merge that may deploy is not made, and every plan reaches the merge
        MissionCeilings.Of(Row("o/watched"), Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.NoAction && row.Why == CeilingReason.MergeMayDeploy);
        MissionCeilings.Of(Row("o/other"), Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.NoAction && row.Why == CeilingReason.NotGranted);
        MissionCeilings.Of(Row("o/shop", ProblemKind.ImageUpdate, Ceiling.NoAction, CeilingReason.MajorNeedsPlan), Granted, Declared).Why.Should().Be(CeilingReason.MajorNeedsPlan);
    }
}
