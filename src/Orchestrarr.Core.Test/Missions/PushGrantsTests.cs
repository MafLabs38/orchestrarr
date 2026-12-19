using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

/// <summary>The permission to change a pipeline (ADR 0057, revised 2026-12-19): every operation has it, unless the frame of its mission forbids the pipeline files.</summary>
public sealed class PushGrantsTests
{
    private static PlanEntry Entry(string kind, string? nature = null, int? pullRequest = null) =>
        new("p", "app", "x", "x", ["o/r"], World.Git, new MissionBudget(30, 3, 50), new Validation("alice"), DateTimeOffset.UnixEpoch, pullRequest,
            Brief: new ProblemBrief(kind, "o/r", "d", true, Nature: nature));

    private static readonly MissionFrame Floored = new(["o/r"], [.. ForbiddenPathsDefaults.Floor], "here");

    [Theory]
    [InlineData("FailingCi", null)]
    [InlineData("NoPipeline", null)]
    [InlineData("DependencyUpdate", "PipelineToolUpdate")]
    [InlineData("ImageUpdate", "BaseImageUpdate")]
    [InlineData("DependencyAlert", "SecurityAlert")]
    [InlineData("DependencyUpdate", "LibraryUpdate")]
    public void The_credential_may_change_a_workflow_whatever_the_operation_since_a_change_touches_its_pipeline_when_it_needs_to(string kind, string? nature)
    {
        var entry = Entry(kind, nature);

        var grant = PushGrants.For(entry, Floored);

        grant.Pipelines.Should().BeTrue("a library that needs a newer runtime raises it in the pipeline too, as a developer would");
        grant.Justification.Should().Contain("when it needs to");
    }

    [Fact]
    public void A_frame_that_forbids_the_pipelines_wins_over_what_the_row_says()
    {
        var entry = Entry("FailingCi");

        var grant = PushGrants.For(entry, new MissionFrame(["o/r"], [".github/**"], "here"));

        grant.Pipelines.Should().BeFalse("the frame is what the maintainer's approval covers: the control plane cannot give more");
        grant.Justification.Should().Contain("frame");
    }

    [Theory]
    [InlineData(".github/workflows/release.yml")]
    [InlineData("**/.github/workflows/**")]
    [InlineData(".github/workflows/*.yaml")]
    [InlineData(".github/workflows/build-*.yml")]
    [InlineData(".github/*/ci.yml")]
    [InlineData(".github/work*/**")]
    [InlineData("**/*.yml")]
    [InlineData("**/release.yml")]
    [InlineData(".GITHUB/*/release.yml")]
    [InlineData(".github/workflow?/release.yml")]
    public void A_frame_that_forbids_any_workflow_gets_no_permission_on_the_workflows_since_the_forge_grants_them_all(string forbidden) =>
        PushGrants.For(Entry("FailingCi"), new MissionFrame(["o/r"], [.. ForbiddenPathsDefaults.Floor, forbidden], "here")).Pipelines.Should().BeFalse();

    [Fact]
    public void The_floor_of_every_frame_does_not_by_itself_take_the_workflows_away() =>
        PushGrants.For(Entry("FailingCi"), Floored).Pipelines.Should().BeTrue("the floor names other files of the forge's folder, not its workflows");

    [Fact]
    public void Only_the_staging_lists_the_push_of_a_branch()
    {
        WorldActs.Of(World.Staging).Should().Equal(GatedAct.PushBranch);
        WorldActs.Of(World.Git).Should().NotContain(GatedAct.PushBranch);
        WorldActs.Of(World.Release).Should().NotContain(GatedAct.PushBranch);
    }
}
