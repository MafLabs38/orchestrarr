using Orchestrarr.Core.Missions;
using Orchestrarr.MissionRunner;

namespace Orchestrarr.MissionRunner.Test;

public sealed class ForgeReleaseWorldTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly string Accepted = new('b', 40);
    private static readonly string ReleaseMerge = new('c', 40);

    private static MissionRunnerOptions Options() => new() { Repositories = ["example/*"], ReleaseBy = "Forge", PipelineAskSeconds = 0, PipelineWaitMinutes = 1, ReleaseWaitMinutes = 1 };

    private static ClaimedMission Mission(string repository = "example/shop") => new("m1", "p1", "shop", "Release", "Release it", repository, 7, new string('a', 40), DateTimeOffset.UtcNow.AddHours(1), [], Accepted);

    private static MissionActResponse Released() => new(true, null, [], Retry: false, ReleaseMerge);

    private static MissionReleaseResponse State(string state, string detail = "where it stands", string? version = null) => new(state, detail, version);

    [Fact]
    public async Task A_release_that_reaches_production_healthy_is_handed_over_with_the_two_steps_that_a_grant_reads()
    {
        var plane = Substitute.For<IMissionControlPlane>();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(State(MissionReleaseState.Waiting, "published, production still runs the old one"), State(MissionReleaseState.Verified, "runs 1.2.3 and Portarr says Healthy", "1.2.3"));
        var lines = new List<string>();

        var dossier = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), line => { lines.Add(line); return Task.CompletedTask; }, Ct);

        dossier.Claim.Should().Contain("released").And.Contain("verified in production");
        dossier.Commit.Should().Be(Accepted, "the dossier is about the commit that the controller accepted, which is what the gateway deployed");
        dossier.OpenPoints.Should().BeEmpty();
        // The same two steps as any release: a grant of the release world reads them
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests).Should().BeTrue();
        lines.Should().Contain(line => line.Contains("published, production still runs the old one", StringComparison.Ordinal));
        await plane.DidNotReceive().DeployAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_wait_for_production_is_told_as_a_step_that_ends_done_when_it_is_verified_and_failed_when_it_is_not()
    {
        var plane = Substitute.For<IMissionControlPlane>();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(State(MissionReleaseState.Verified, "runs 1.2.3", "1.2.3"), State(MissionReleaseState.Failed, "the pipeline failed"));
        var told = new List<string>();
        using var scope = StepReport.Use((step, state, outcome) => { told.Add(state == "end" ? $"{step}:end:{outcome}" : $"{step}:{state}"); return Task.CompletedTask; });

        _ = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);
        _ = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        told.Should().Equal("release-wait:begin", "release-wait:end:done", "release-wait:begin", "release-wait:end:failed");
    }

    [Fact]
    public async Task A_change_that_ships_nothing_is_handed_over_without_saying_that_a_release_was_made()
    {
        var plane = Substitute.For<IMissionControlPlane>();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(State(MissionReleaseState.Verified, "no release was due; production runs 1.2.3 and Portarr says Healthy"));

        var dossier = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().Contain("ships nothing").And.NotContain("is released");
        dossier.OpenPoints.Should().BeEmpty();
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests).Should().BeTrue();
    }

    [Fact]
    public async Task A_release_that_does_not_come_to_pass_says_so_and_is_never_taken_for_a_verified_one()
    {
        var plane = Substitute.For<IMissionControlPlane>();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(State(MissionReleaseState.Failed, "the pipeline of the release branch failed"));

        var dossier = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().Contain("did not come to pass").And.Contain("the pipeline of the release branch failed");
        dossier.OpenPoints.Should().NotBeEmpty();
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests).Should().BeFalse();
        MissionEvidence.ReleaseFailureOf(dossier.EvidenceDigests).Should().StartWith("verify:exit=1");
    }

    [Fact]
    public async Task A_release_that_is_still_waiting_when_the_time_is_up_is_not_verified_and_nothing_is_rolled_back()
    {
        var plane = Substitute.For<IMissionControlPlane>();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(State(MissionReleaseState.Waiting, "production still runs the old one"));
        var options = Options();
        // No time at all: the settings never allow it (validation), which is what lets a test see the end of the wait at once
        options.ReleaseWaitMinutes = 0;
        var lines = new List<string>();

        var dossier = await new ForgeReleaseWorld(plane, options).RunAsync(Mission(), line => { lines.Add(line); return Task.CompletedTask; }, Ct);

        dossier.Claim.Should().Contain("was not verified in production").And.Contain("production still runs the old one");
        dossier.OpenPoints.Should().NotBeEmpty();
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests).Should().BeFalse();
        dossier.WhatChangedAndWhy.Should().Contain("Nothing was rolled back");
        lines.Should().Contain(line => line.StartsWith("Time is up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_release_is_asked_again_while_only_the_pipeline_of_its_pull_request_stands_in_the_way()
    {
        var plane = Substitute.For<IMissionControlPlane>();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionActResponse(false, "a check of the code failed", ["CiResultNotKnown"], Retry: true, null), Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(State(MissionReleaseState.Verified, "ok", "1.0.0"));

        var dossier = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().Contain("verified in production");
        await plane.Received(2).ReleaseAsync("m1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_refusal_of_the_gateway_is_handed_over_as_it_is_and_no_state_is_waited_for()
    {
        var plane = Substitute.For<IMissionControlPlane>();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionActResponse(false, "the integration branch is not at the commit that the controller accepted", [], Retry: false, null));

        var dossier = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().Contain("was not made").And.Contain("not at the commit");
        dossier.EvidenceDigests.Should().Equal("release:refused");
        await plane.DidNotReceive().ReleaseStateAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_repository_that_the_runner_does_not_accept_is_refused_before_anything_is_asked()
    {
        var plane = Substitute.For<IMissionControlPlane>();

        var dossier = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission("other/shop"), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().Contain("Nothing was released");
        dossier.Complex.Should().BeTrue();
        await plane.DidNotReceive().ReleaseAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("Forge", true)]
    [InlineData("forge", true)]
    [InlineData("Lab", false)]
    public void A_runner_releases_by_the_forge_only_when_it_is_told_so_and_that_needs_no_deployment_machine(string releaseBy, bool byForge)
    {
        var options = new MissionRunnerOptions { ControlPlaneUrl = new Uri("http://127.0.0.1:5000"), Token = "x", StagingMachine = "staging-1", LabTool = "/lab/lab.sh", Worlds = ["Release"], ReleaseBy = releaseBy, DeployMachine = byForge ? null : "prod-1" };

        options.ReleasesByForge.Should().Be(byForge);
        var validate = () => options.Validate();
        validate.Should().NotThrow();
    }

    [Fact]
    public void A_runner_that_releases_in_the_lab_without_a_deployment_machine_or_by_an_unknown_way_is_refused_at_the_start()
    {
        var noMachine = new MissionRunnerOptions { ControlPlaneUrl = new Uri("http://127.0.0.1:5000"), Token = "x", StagingMachine = "staging-1", LabTool = "/lab/lab.sh", Worlds = ["Release"] };
        var unknown = new MissionRunnerOptions { ControlPlaneUrl = new Uri("http://127.0.0.1:5000"), Token = "x", StagingMachine = "staging-1", LabTool = "/lab/lab.sh", Worlds = ["Release"], ReleaseBy = "Magic" };

        var withNoMachine = () => noMachine.Validate();
        var withUnknown = () => unknown.Validate();
        withNoMachine.Should().Throw<InvalidOperationException>().WithMessage("*DeployMachine*");
        withUnknown.Should().Throw<InvalidOperationException>().WithMessage("*Lab or Forge*");
    }
}
