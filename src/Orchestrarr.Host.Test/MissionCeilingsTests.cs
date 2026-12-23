using Microsoft.Extensions.DependencyInjection;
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

    // A row as the table gives it before the missions say how far it goes: a proof only
    private static ProblemRow Row(string repository, ProblemKind kind = ProblemKind.DependencyUpdate, Ceiling ceiling = Ceiling.Qualification, CeilingReason why = CeilingReason.MissionsOff) =>
        new($"pr:{repository}#1", $"repository:{repository}", repository, kind, "express 4 → 5", Severity.Info, 1, null, null, null, null, null, ceiling, why, false);

    [Fact]
    public void A_row_reads_how_far_the_missions_take_it_within_the_grant_of_its_application()
    {
        // The screen never says that nothing is merged when a merge and a release follow
        MissionCeilings.Of(Row("o/shop"), Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.Production && row.Why == CeilingReason.None && row.CanStopBeforeProduction);
        MissionCeilings.Of(Row("o/stack"), Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.MergeIntoDevelop && row.Why == CeilingReason.NotGranted && !row.CanStopBeforeProduction);
        MissionCeilings.Of(Row("o/staged"), Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.Qualification && row.Why == CeilingReason.NotGranted && !row.CanStopBeforeProduction, "an application granted only to staging is not offered a merge");
        // CASE-17: a pipeline that is created is merged, never released
        MissionCeilings.Of(Row("o/shop", ProblemKind.NoPipeline), Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.MergeIntoDevelop && row.Why == CeilingReason.NothingToRelease && !row.CanStopBeforeProduction);
        MissionCeilings.Of(Row("o/shop", ProblemKind.ExposedSecret), Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.MergeIntoDevelop && row.Why == CeilingReason.NewCredentialToPlace);
    }

    [Theory]
    [InlineData(ProblemKind.ExposedSecret)]
    [InlineData(ProblemKind.NoPipeline)]
    public void A_secret_or_a_pipeline_to_create_reaches_the_plan_as_a_merge_even_for_an_application_granted_to_production(ProblemKind kind)
    {
        // The cap is written once, here, and the plan follows what the row showed: this is the whole link, and the person ticked nothing
        var row = MissionCeilings.Of(Row("o/shop", kind), Granted, Declared);

        PlanEndpoints.CeilingOf(new ValidatedRow(row.Id, null), row.GoesUpTo).Should().Be(World.Git);
    }

    [Fact]
    public void A_row_the_conductor_would_refuse_is_not_offered_and_one_with_no_action_keeps_its_reason()
    {
        // ADR 0063: a merge that may deploy is not made, and every plan reaches the merge
        MissionCeilings.Of(Row("o/other"), Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.NoAction && row.Why == CeilingReason.NotGranted);
        MissionCeilings.Of(Row("o/shop", ProblemKind.ImageUpdate, Ceiling.NoAction, CeilingReason.NotInScope), Granted, Declared).Why.Should().Be(CeilingReason.NotInScope);
    }

    [Fact]
    public void Where_the_missions_are_off_every_row_that_could_be_acted_on_says_that_nothing_can_and_keeps_the_reason_of_the_others()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var rows = new[] { Row("o/shop", ceiling: Ceiling.Production, why: CeilingReason.None), Row("o/shop", ProblemKind.ImageUpdate, Ceiling.NoAction, CeilingReason.NotInScope) };

        var answer = MissionCeilings.Apply(rows, services, Declared);

        answer[0].Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.NoAction && row.Why == CeilingReason.MissionsOff && !row.CanStopBeforeProduction);
        answer[1].Why.Should().Be(CeilingReason.NotInScope);
    }

    [Theory]
    [InlineData(ProblemKind.NoPipeline)]
    [InlineData(ProblemKind.ExposedSecret)]
    public void A_pipeline_to_create_or_a_secret_to_take_out_is_not_offered_where_a_merge_may_deploy(ProblemKind kind)
    {
        // A merge is the whole point of these two rows: proved and not merged, they change nothing
        MissionCeilings.Of(Row("o/watched", kind), Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.NoAction && row.Why == CeilingReason.MergeMayDeploy);
    }

    [Fact]
    public void A_repository_whose_merge_may_deploy_is_proved_in_staging_and_nothing_is_merged_there()
    {
        // The maintainer, 2026-12-11 (rows 24 and 25 of the plan): a change that cannot be merged is still worth proving, and the person decides what follows
        var proved = MissionCeilings.Of(Row("o/watched", ceiling: Ceiling.Production, why: CeilingReason.None), Granted, Declared);

        proved.Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.Qualification && row.Why == CeilingReason.MergeMayDeploy && !row.CanStopBeforeProduction);
        PlanEndpoints.CeilingOf(new ValidatedRow(proved.Id, null), proved.GoesUpTo).Should().Be(World.Staging);
    }

    [Fact]
    public void A_row_of_a_repository_that_nothing_verifies_stays_a_proof_whatever_the_grant()
    {
        var table = Row("o/shop", ceiling: Ceiling.Qualification, why: CeilingReason.NothingVerifies);

        MissionCeilings.Of(table, Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.Qualification && row.Why == CeilingReason.NothingVerifies);
        MissionCeilings.Of(Row("o/other", ceiling: Ceiling.Qualification, why: CeilingReason.NothingVerifies), Granted, Declared).GoesUpTo.Should().Be(Ceiling.NoAction, "the grant can only lower it");
        MissionCeilings.Of(Row("o/watched", ceiling: Ceiling.Qualification, why: CeilingReason.NothingVerifies), Granted, Declared).Why.Should().Be(CeilingReason.NothingVerifies, "the reason the table gave is the one said");
        MissionCeilings.Of(Row("o/shop", ceiling: Ceiling.Qualification, why: CeilingReason.ImageMadeElsewhere), Granted, Declared).Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.Qualification && row.Why == CeilingReason.ImageMadeElsewhere, "an image that somebody else makes is proved in staging and no grant raises it (ADR 0117)");
    }
}
