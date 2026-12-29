using Orchestrarr.Core.Missions;
using Orchestrarr.MissionRunner;

namespace Orchestrarr.MissionRunner.Test;

public sealed class ForgeReleaseWorldTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly string Accepted = new('b', 40);
    private static readonly string ReleaseMerge = new('c', 40);

    private static MissionRunnerOptions Options() => new() { Repositories = ["example/*"], ReleaseBy = "Forge", PipelineAskSeconds = 0, PipelineWaitMinutes = 1, ReleaseWaitMinutes = 1, SmokeWaitMinutes = 1, SourceWaitMinutes = 1 };

    private static ClaimedMission Mission(string repository = "example/shop") => new("m1", "p1", "shop", "Release", "Release it", repository, 7, new string('a', 40), DateTimeOffset.UtcNow.AddHours(1), [], Accepted);

    private static MissionActResponse Released() => new(true, null, [], Retry: false, ReleaseMerge);

    // A control plane whose source says that the problem is gone, unless a test says otherwise
    private static IMissionControlPlane Plane()
    {
        var plane = Substitute.For<IMissionControlPlane>();
        plane.SourceAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionSourceResponse(MissionSourceState.Cleared, "The source no longer reports the problem."));
        return plane;
    }

    private static MissionReleaseResponse State(string state, string detail = "where it stands", string? version = null) => new(state, detail, version);

    [Fact]
    public async Task A_release_that_reaches_production_healthy_is_handed_over_with_the_two_steps_that_a_grant_reads()
    {
        var plane = Plane();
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
        var plane = Plane();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(State(MissionReleaseState.Verified, "runs 1.2.3", "1.2.3"), State(MissionReleaseState.Failed, "the pipeline failed"));
        var told = new List<string>();
        using var scope = StepReport.Use((step, state, outcome) => { told.Add(state == "end" ? $"{step}:end:{outcome}" : $"{step}:{state}"); return Task.CompletedTask; });

        _ = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);
        _ = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        told.Should().Equal("release-wait:begin", "release-wait:end:done", "source-wait:begin", "source-wait:end:done", "release-wait:begin", "release-wait:end:failed");
    }

    [Fact]
    public async Task A_change_that_ships_nothing_is_handed_over_without_saying_that_a_release_was_made()
    {
        var plane = Plane();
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
        var plane = Plane();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(State(MissionReleaseState.Failed, "the pipeline of the release branch failed"));

        var dossier = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().Contain("did not come to pass").And.Contain("the pipeline of the release branch failed");
        dossier.OpenPoints.Should().NotBeEmpty();
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests).Should().BeFalse();
        MissionEvidence.ReleaseFailureOf(dossier.EvidenceDigests).Should().StartWith("release-pipeline:exit=1", "what failed is the pipeline that makes the release, not the application (ADR 0116)");
        dossier.EvidenceDigests.Should().Contain(entry => entry.StartsWith("verify:exit=1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_release_that_is_still_waiting_when_the_time_is_up_is_not_verified_and_nothing_is_rolled_back()
    {
        var plane = Plane();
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
    public async Task Failed_jobs_that_run_again_give_the_wait_for_production_its_time_once_more()
    {
        var options = Options();
        // A wait that is already over, which lets a test see the one that starts over
        options.ReleaseWaitMinutes = 0;
        var plane = Plane();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(
            _ => { options.ReleaseWaitMinutes = 1; return State(MissionReleaseState.Waiting, "the failed jobs run again") with { RunsAgain = true }; },
            _ => State(MissionReleaseState.Verified, "ok", "1.0.0"));

        var dossier = await new ForgeReleaseWorld(plane, options).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().Contain("verified in production");
    }

    [Fact]
    public async Task The_release_is_asked_again_while_only_the_pipeline_of_its_pull_request_stands_in_the_way()
    {
        var plane = Plane();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionActResponse(false, "a check of the code failed", ["CiResultNotKnown"], Retry: true, null), Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(State(MissionReleaseState.Verified, "ok", "1.0.0"));

        var dossier = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().Contain("verified in production");
        await plane.Received(2).ReleaseAsync("m1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_refusal_of_the_gateway_is_handed_over_as_it_is_and_no_state_is_waited_for()
    {
        var plane = Plane();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionActResponse(false, "the integration branch is not at the commit that the controller accepted", [], Retry: false, null));

        var dossier = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().Contain("was not made").And.Contain("not at the commit");
        dossier.EvidenceDigests.Should().Equal("release:refused");
        await plane.DidNotReceive().ReleaseStateAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_repository_that_the_runner_does_not_accept_is_refused_before_anything_is_asked()
    {
        var plane = Plane();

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

    [Theory]
    [InlineData(300, false)]
    [InlineData(301, true)]
    public void A_runner_that_would_ask_so_rarely_that_it_looks_gone_is_refused_at_the_start(int seconds, bool refused)
    {
        var options = new MissionRunnerOptions { ControlPlaneUrl = new Uri("http://127.0.0.1:5000"), Token = "x", StagingMachine = "staging-1", LabTool = "/lab/lab.sh", Worlds = ["Release"], ReleaseBy = "Forge", PipelineAskSeconds = seconds };

        var validate = () => options.Validate();

        if (refused)
        {
            validate.Should().Throw<InvalidOperationException>().WithMessage("*PipelineAskSeconds*");
        }
        else
        {
            validate.Should().NotThrow();
        }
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

    private static readonly DateTimeOffset Noon = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static MissionReleaseResponse Verified(DateTimeOffset checkedAt) => State(MissionReleaseState.Verified, "runs 1.2.3 and Portarr says Healthy", "1.2.3") with { CheckedAt = checkedAt };

    [Fact]
    public async Task A_healthy_production_is_not_verified_until_the_http_check_of_Portarr_has_run_again_on_the_new_version()
    {
        var plane = Plane();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        // The first sight of the new version carries a check that ran before it; the next read has a check that ran after
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(Verified(Noon.AddMinutes(-1)), Verified(Noon.AddMinutes(1)));
        var told = new List<string>();
        using var scope = StepReport.Use((step, state, outcome) => { told.Add(state == "end" ? $"{step}:end:{outcome}" : $"{step}:{state}"); return Task.CompletedTask; });
        var lines = new List<string>();

        var dossier = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), line => { lines.Add(line); return Task.CompletedTask; }, Ct);

        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests).Should().BeTrue();
        await plane.Received(2).ReleaseStateAsync("m1", Arg.Any<CancellationToken>());
        lines.Should().Contain(line => line.Contains("HTTP check", StringComparison.Ordinal));
        told.Should().ContainInOrder("release-wait:end:done", "smoke-wait:begin", "smoke-wait:end:done");
    }

    [Fact]
    public async Task A_check_of_Portarr_that_never_runs_again_leaves_the_release_not_verified_when_the_time_is_up()
    {
        var plane = Plane();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(Verified(Noon.AddMinutes(-1)));
        var options = Options();
        options.SmokeWaitMinutes = 0;
        var told = new List<string>();
        using var scope = StepReport.Use((step, state, outcome) => { told.Add(state == "end" ? $"{step}:end:{outcome}" : $"{step}:{state}"); return Task.CompletedTask; });

        var dossier = await new ForgeReleaseWorld(plane, options).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests).Should().BeFalse();
        dossier.Claim.Should().Contain("has not run again");
        told.Should().Contain("smoke-wait:end:failed");
        await plane.DidNotReceive().SourceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_production_with_no_http_check_is_verified_as_before_and_waits_for_nothing()
    {
        var plane = Plane();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(State(MissionReleaseState.Verified, "runs 1.2.3", "1.2.3"));

        var dossier = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests).Should().BeTrue();
        await plane.Received(1).ReleaseStateAsync("m1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_source_that_is_settled_is_not_waited_for_and_the_dossier_keeps_the_point_open()
    {
        var plane = Plane();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(State(MissionReleaseState.Verified, "runs 1.2.3", "1.2.3"));
        plane.SourceAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionSourceResponse(MissionSourceState.Reported, "still one alert", Settled: true));

        var dossier = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.EvidenceDigests.Should().Contain("source:reported");
        dossier.OpenPoints.Should().ContainSingle().Which.Should().Be("still one alert");
        dossier.Claim.Should().Contain("staging said what it left open");
        await plane.Received(1).SourceAsync("m1", Arg.Any<CancellationToken>());
        await plane.DidNotReceive().CloseCarriedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_source_is_read_again_until_it_no_longer_reports_the_problem_and_the_dossier_says_so()
    {
        var plane = Plane();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(State(MissionReleaseState.Verified, "runs 1.2.3", "1.2.3"));
        plane.SourceAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionSourceResponse(MissionSourceState.Reported, "still"), new MissionSourceResponse(MissionSourceState.Reported, "still"), new MissionSourceResponse(MissionSourceState.Cleared, "gone"));

        var dossier = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.EvidenceDigests.Should().Contain("source:cleared");
        dossier.OpenPoints.Should().BeEmpty();
        await plane.Received(3).SourceAsync("m1", Arg.Any<CancellationToken>());
        await plane.Received(1).CloseCarriedAsync("m1", Arg.Any<CancellationToken>());
        // Asked once, at the first reading that still reports the problem (ADR 0123), not at each of them
    }

    [Fact]
    public async Task A_source_that_cannot_be_read_is_asked_three_times_then_said_as_unknown_without_waiting_out_the_twenty_minutes()
    {
        var plane = Plane();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(State(MissionReleaseState.Verified, "runs 1.2.3", "1.2.3"));
        plane.SourceAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionSourceResponse(MissionSourceState.Unknown, "The source cannot be read whole now."));

        var dossier = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests).Should().BeTrue();
        dossier.EvidenceDigests.Should().Contain("source:unknown");
        dossier.OpenPoints.Should().BeEmpty();
        await plane.Received(3).SourceAsync("m1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_source_that_fails_to_be_read_once_and_then_answers_is_judged_on_its_answer()
    {
        var plane = Plane();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(State(MissionReleaseState.Verified, "runs 1.2.3", "1.2.3"));
        plane.SourceAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionSourceResponse(MissionSourceState.Unknown, "pull requests are being read"), new MissionSourceResponse(MissionSourceState.Cleared, "gone"));

        var dossier = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.EvidenceDigests.Should().Contain("source:cleared");
        await plane.Received(2).SourceAsync("m1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_problem_that_the_source_still_reports_when_the_time_is_up_is_said_in_the_dossier_and_left_to_the_controller()
    {
        var plane = Plane();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(State(MissionReleaseState.Verified, "runs 1.2.3", "1.2.3"));
        plane.SourceAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionSourceResponse(MissionSourceState.Reported, "The source still reports the problem: 3 alerts."));
        var options = Options();
        options.SourceWaitMinutes = 0;

        var dossier = await new ForgeReleaseWorld(plane, options).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests).Should().BeTrue("the release itself is verified: what the source says is for the controller to judge");
        dossier.EvidenceDigests.Should().Contain("source:reported");
        dossier.OpenPoints.Should().ContainSingle().Which.Should().Contain("3 alerts");
        dossier.Claim.Should().Contain("still reports");
    }

    [Fact]
    public async Task A_release_that_is_not_verified_does_not_read_the_source()
    {
        var plane = Plane();
        plane.ReleaseAsync("m1", Arg.Any<CancellationToken>()).Returns(Released());
        plane.ReleaseStateAsync("m1", Arg.Any<CancellationToken>()).Returns(State(MissionReleaseState.Failed, "the pipeline failed"));

        _ = await new ForgeReleaseWorld(plane, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        await plane.DidNotReceive().SourceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
