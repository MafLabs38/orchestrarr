using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Missions;
using Orchestrarr.MissionRunner;

namespace Orchestrarr.MissionRunner.Test;

public sealed class GitAndReleaseWorldTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly string Merge = new('b', 40);

    private static MissionRunnerOptions Options() => new()
    {
        StagingMachine = "staging-1",
        LabTool = "/lab/lab.sh",
        DeployMachine = "prod-1",
        DeployHost = "10.0.0.20",
        Repositories = ["example/*"],
        PipelineAskSeconds = 0,
        PipelineWaitMinutes = 1,
    };

    private static ClaimedMission Mission(string world) => new("m1", "p1", "shop", world, "Prove it", "example/shop", 7, new string('a', 40), DateTimeOffset.UtcNow.AddHours(1), [], Merge);

    private static MissionActResponse Merged(string? commit = null) => new(true, null, [], Retry: false, commit ?? Merge);

    private static MissionActResponse Waiting() => new(false, "a check of the code failed", ["CiNotGreenOnExactCommit"], Retry: true, null);

    private static MissionPipelineResponse Pipeline(string state) => new(state, Merge);

    // A control plane with nothing to open: a change that was not repaired is carried by its own pull request
    private static IMissionControlPlane Plane()
    {
        var plane = Substitute.For<IMissionControlPlane>();
        plane.OpenPullRequestAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new MissionPullRequestResponse(false, 0, null, null));
        return plane;
    }

    private static Func<string, Task> Quiet => _ => Task.CompletedTask;

    // --- the Git world

    [Fact]
    public async Task The_merge_is_asked_again_while_only_the_pipeline_stands_in_the_way_then_the_pipeline_of_the_integration_branch_is_waited_for()
    {
        var plane = Plane();
        plane.MergeAsync("m1", Arg.Any<CancellationToken>()).Returns(Waiting(), Waiting(), Merged());
        plane.PipelineAsync("m1", Arg.Any<CancellationToken>()).Returns(Pipeline("pending"), Pipeline("passing"));
        var lines = new List<string>();

        var dossier = await new GitWorld(plane, Options()).RunAsync(Mission("Git"), line => { lines.Add(line); return Task.CompletedTask; }, Ct);

        dossier.Claim.Should().Contain("merged").And.Contain("green");
        dossier.Commit.Should().Be(Merge);
        dossier.OpenPoints.Should().BeEmpty();
        dossier.EvidenceDigests.Should().Contain($"merge:commit={Merge}").And.Contain("pipeline:passing");
        await plane.Received(3).MergeAsync("m1", Arg.Any<CancellationToken>());
        lines.Should().Contain(line => line.Contains("Waiting for the pipeline of the pull request", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Failed_jobs_that_run_again_give_the_wait_for_the_pipeline_of_the_merge_its_time_once_more()
    {
        var options = Options();
        // A wait that is already over, which lets a test see the one that starts over
        options.PipelineWaitMinutes = 0;
        var plane = Plane();
        plane.MergeAsync("m1", Arg.Any<CancellationToken>()).Returns(Merged());
        plane.PipelineAsync("m1", Arg.Any<CancellationToken>()).Returns(
            _ => { options.PipelineWaitMinutes = 1; return Pipeline("pending") with { RunsAgain = true }; },
            _ => Pipeline("passing"));

        var dossier = await new GitWorld(plane, options).RunAsync(Mission("Git"), Quiet, Ct);

        dossier.OpenPoints.Should().BeEmpty();
        dossier.EvidenceDigests.Should().Contain("pipeline:passing");
    }

    [Fact]
    public async Task The_two_waits_for_a_pipeline_are_told_as_steps_and_end_as_done_when_the_merge_is_allowed_and_the_pipeline_passes()
    {
        var plane = Plane();
        plane.MergeAsync("m1", Arg.Any<CancellationToken>()).Returns(Waiting(), Merged());
        plane.PipelineAsync("m1", Arg.Any<CancellationToken>()).Returns(Pipeline("passing"));
        var told = new List<string>();
        using var scope = StepReport.Use((step, state, outcome) => { told.Add(state == "end" ? $"{step}:end:{outcome}" : $"{step}:{state}"); return Task.CompletedTask; });

        _ = await new GitWorld(plane, Options()).RunAsync(Mission("Git"), Quiet, Ct);

        told.Should().Equal("pipeline-wait:begin", "pipeline-wait:end:done", "pipeline-wait:begin", "pipeline-wait:end:done");
    }

    [Fact]
    public async Task A_pipeline_wait_that_ends_in_a_refusal_or_a_red_pipeline_is_told_as_failed()
    {
        var refused = Plane();
        refused.MergeAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionActResponse(false, "refused", ["why"], Retry: false, null));
        var red = Plane();
        red.MergeAsync("m1", Arg.Any<CancellationToken>()).Returns(Merged());
        red.PipelineAsync("m1", Arg.Any<CancellationToken>()).Returns(Pipeline("failing"));
        var told = new List<string>();
        using var scope = StepReport.Use((step, state, outcome) => { told.Add(state == "end" ? $"{step}:end:{outcome}" : $"{step}:{state}"); return Task.CompletedTask; });

        _ = await new GitWorld(refused, Options()).RunAsync(Mission("Git"), Quiet, Ct);
        _ = await new GitWorld(red, Options()).RunAsync(Mission("Git"), Quiet, Ct);

        told.Should().Equal("pipeline-wait:begin", "pipeline-wait:end:failed", "pipeline-wait:begin", "pipeline-wait:end:done", "pipeline-wait:begin", "pipeline-wait:end:failed");
    }

    [Fact]
    public async Task A_repair_is_carried_by_a_pull_request_that_the_gateway_opens_before_the_merge_and_the_dossier_says_that_it_replaces_the_original()
    {
        var plane = Plane();
        plane.OpenPullRequestAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionPullRequestResponse(true, 17, new string('c', 40), null));
        plane.MergeAsync("m1", Arg.Any<CancellationToken>()).Returns(Merged());
        plane.PipelineAsync("m1", Arg.Any<CancellationToken>()).Returns(Pipeline("passing"));
        var lines = new List<string>();

        var dossier = await new GitWorld(plane, Options()).RunAsync(Mission("Git"), line => { lines.Add(line); return Task.CompletedTask; }, Ct);

        dossier.Claim.Should().Contain("#17").And.Contain("carries the repair of #7").And.Contain("replaces it");
        lines.Should().Contain(line => line.Contains("Opened pull request #17", StringComparison.Ordinal));
        Received.InOrder(() =>
        {
            plane.OpenPullRequestAsync("m1", Arg.Any<CancellationToken>());
            plane.MergeAsync("m1", Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task A_pull_request_that_the_gateway_would_not_open_is_handed_over_as_a_refusal_and_nothing_is_merged()
    {
        var plane = Plane();
        plane.OpenPullRequestAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionPullRequestResponse(false, 0, null, "the pull request moved since the repair was made"));

        var dossier = await new GitWorld(plane, Options()).RunAsync(Mission("Git"), Quiet, Ct);

        dossier.Claim.Should().Contain("was not opened").And.Contain("moved");
        dossier.Commit.Should().BeNull();
        await plane.DidNotReceive().MergeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_pull_request_on_which_no_pipeline_starts_is_not_waited_for_as_long_as_a_pipeline_that_runs()
    {
        // ADR 0123: no check at all on the head for the time a pipeline is given to start
        var plane = Plane();
        var nothing = new MissionActResponse(false, "a check of the code failed", ["CiNotGreenOnExactCommit", "CiResultNotKnown"], Retry: true, null, NoPipeline: true);
        plane.MergeAsync("m1", Arg.Any<CancellationToken>()).Returns(nothing);
        var options = Options();
        options.PipelineStartMinutes = 0;

        var dossier = await new GitWorld(plane, options).RunAsync(Mission("Git"), Quiet, Ct);

        dossier.EvidenceDigests.Should().Contain(MissionEvidence.PipelineNeverStarted);
        dossier.Commit.Should().BeNull("nothing was merged");
        dossier.Claim.Should().Contain("No pipeline started").And.Contain("Nothing was merged");
        await plane.Received(1).MergeAsync("m1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_pipeline_that_shows_a_check_after_a_moment_with_none_is_waited_for_like_any_other()
    {
        var plane = Plane();
        var nothing = new MissionActResponse(false, "a check of the code failed", ["CiResultNotKnown"], Retry: true, null, NoPipeline: true);
        plane.MergeAsync("m1", Arg.Any<CancellationToken>()).Returns(nothing, Waiting(), Merged());
        plane.PipelineAsync("m1", Arg.Any<CancellationToken>()).Returns(Pipeline("passing"));

        var dossier = await new GitWorld(plane, Options()).RunAsync(Mission("Git"), Quiet, Ct);

        dossier.EvidenceDigests.Should().NotContain(MissionEvidence.PipelineNeverStarted);
        dossier.Commit.Should().Be(Merge);
    }

    [Fact]
    public async Task A_conflict_that_the_gateway_read_is_handed_over_with_the_marker_that_sends_the_problem_back_to_staging_and_nothing_is_waited_for()
    {
        var plane = Plane();
        plane.MergeAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionActResponse(false, "the pull request conflicts with its base branch", [], Retry: false, null, Conflict: true));

        var dossier = await new GitWorld(plane, Options()).RunAsync(Mission("Git"), Quiet, Ct);

        dossier.EvidenceDigests.Should().Contain(MissionEvidence.RefusedConflict);
        dossier.Commit.Should().BeNull();
        await plane.DidNotReceive().PipelineAsync("m1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_merge_that_the_gateway_refuses_for_good_is_handed_over_as_a_refusal_with_no_commit()
    {
        var plane = Plane();
        plane.MergeAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionActResponse(false, "a check of the code failed", ["DiffTouchesForbiddenPath"], Retry: false, null));

        var dossier = await new GitWorld(plane, Options()).RunAsync(Mission("Git"), Quiet, Ct);

        dossier.Claim.Should().Contain("was not merged").And.Contain("DiffTouchesForbiddenPath");
        dossier.Commit.Should().BeNull();
        await plane.DidNotReceive().PipelineAsync("m1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_pipeline_that_fails_on_the_integration_branch_is_said_with_the_merge_commit()
    {
        var plane = Plane();
        plane.MergeAsync("m1", Arg.Any<CancellationToken>()).Returns(Merged());
        plane.PipelineAsync("m1", Arg.Any<CancellationToken>()).Returns(Pipeline("failing"));

        var dossier = await new GitWorld(plane, Options()).RunAsync(Mission("Git"), Quiet, Ct);

        dossier.Claim.Should().Contain("is failing");
        dossier.Commit.Should().Be(Merge);
        dossier.OpenPoints.Should().ContainSingle();
    }

    [Fact]
    public async Task A_pipeline_that_never_ends_is_not_waited_for_without_end()
    {
        var plane = Plane();
        plane.MergeAsync("m1", Arg.Any<CancellationToken>()).Returns(Merged());
        plane.PipelineAsync("m1", Arg.Any<CancellationToken>()).Returns(Pipeline("pending"));
        var options = Options();
        options.PipelineWaitMinutes = 0;

        var dossier = await new GitWorld(plane, options).RunAsync(Mission("Git"), Quiet, Ct);

        dossier.Claim.Should().Contain("pending");
        dossier.OpenPoints.Should().ContainSingle();
    }

    // --- the release world

    private sealed class ScriptedShell(Func<string, ShellResult> answer) : IShell
    {
        public List<string> Scripts { get; } = [];

        public Task<ShellResult> RunAsync(string file, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Scripts.Add(string.Join(' ', arguments));
            return Task.FromResult(answer(arguments[^1]));
        }
    }

    private static ShellResult Ok(string output) => new(0, output, TimedOut: false);

    private static IMissionControlPlane Allowing()
    {
        var plane = Plane();
        plane.DeployAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionActResponse(true, null, [], Retry: false, Merge));
        return plane;
    }

    [Fact]
    public async Task A_release_is_deployed_on_the_machine_of_its_lane_and_a_mission_with_none_on_the_one_of_the_runner()
    {
        var shell = new ScriptedShell(script => script.Contains("git clone", StringComparison.Ordinal) ? Ok("PREVIOUS none") : Ok("GET /health answers 200"));

        await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release") with { Machine = "prod-2" }, Quiet, Ct);
        await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release"), Quiet, Ct);

        shell.Scripts.Should().HaveCount(4);
        shell.Scripts.Take(2).Should().OnlyContain(script => script.Contains("prod-2", StringComparison.Ordinal));
        shell.Scripts.Skip(2).Should().OnlyContain(script => script.Contains("prod-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_release_that_the_gateway_allows_is_built_on_the_deployment_machine_verified_and_handed_over_with_its_commit_and_the_previous_version()
    {
        var shell = new ScriptedShell(script => script.Contains("git clone", StringComparison.Ordinal) ? Ok("PREVIOUS orch-shop:11111111") : Ok("GET /health answers 200"));
        var lines = new List<string>();

        var dossier = await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release"), line => { lines.Add(line); return Task.CompletedTask; }, Ct);

        dossier.Claim.Should().Contain("deployed on prod-1").And.Contain("10.0.0.20:").And.Contain("answers 200");
        dossier.Commit.Should().Be(Merge);
        dossier.OpenPoints.Should().BeEmpty();
        dossier.EvidenceDigests.Should().Contain("previous:orch-shop:11111111");
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests).Should().BeTrue("the control plane grants a release only on this word of its runner");
        shell.Scripts.Should().HaveCount(2).And.OnlyContain(script => script.Contains("prod-1", StringComparison.Ordinal));
        shell.Scripts[0].Should().Contain($"git checkout --quiet -f {Merge}").And.Contain("docker build").And.Contain("orch-example-shop");
        shell.Scripts[0].Should().NotContain("docker compose", "a compose file is not deployed here");
        shell.Scripts[0].Should().Contain("is used by", "a port that another application holds stops the deployment");
        lines.Should().Contain(line => line.Contains("Verifying", StringComparison.Ordinal)).And.Contain(line => line.Contains("answers on 10.0.0.20:", StringComparison.Ordinal));
    }

    private static readonly DeclaredCommands Check = new("sh /app/backup.sh", null, null, false);

    // The deployment, the health check and the declared check each answer as the release of a repository that declares one would see them
    private static ShellResult ReleaseWithCheck(string script, ShellResult declared)
    {
        if (script.Contains("git clone", StringComparison.Ordinal))
        {
            return Ok("PREVIOUS none");
        }
        return script.Contains("ORCH_CONTAINER", StringComparison.Ordinal) ? declared : Ok("GET /health answers 200");
    }

    [Fact]
    public async Task A_release_whose_repository_declares_a_check_runs_it_after_the_health_check_and_says_its_word()
    {
        // CASE-18: the command is the maintainer's, carried by the claim; it runs on the deployment machine with the name of the container and the port, and a grant needs its word
        var shell = new ScriptedShell(script => ReleaseWithCheck(script, Ok("backup ok: /backups/a.tgz")));

        var dossier = await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release") with { Declared = Check }, Quiet, Ct);

        shell.Scripts.Should().HaveCount(3);
        shell.Scripts[2].Should().Contain("export ORCH_CONTAINER=orch-example-shop ORCH_PORT=").And.Contain("sh /app/backup.sh").And.NotContain("docker run");
        dossier.EvidenceDigests.Should().Contain(entry => entry.StartsWith("datacheck:exit=0:", StringComparison.Ordinal));
        dossier.WhatChangedAndWhy.Should().Contain("check that its repository declares passed").And.Contain("backup ok");
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests, Check).Should().BeTrue();
    }

    [Fact]
    public async Task A_release_whose_declared_check_fails_is_not_verified_and_names_that_step()
    {
        var shell = new ScriptedShell(script => ReleaseWithCheck(script, new ShellResult(1, "no such directory: /backups", TimedOut: false)));

        var dossier = await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release") with { Declared = Check }, Quiet, Ct);

        dossier.Claim.Should().Contain("check its repository declares failed").And.Contain("/backups");
        MissionEvidence.ReleaseFailureOf(dossier.EvidenceDigests).Should().Be("datacheck:exit=1");
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests).Should().BeFalse();
    }

    [Fact]
    public async Task A_declared_check_that_runs_out_of_time_failed_whatever_its_exit_code_says()
    {
        var shell = new ScriptedShell(script => ReleaseWithCheck(script, new ShellResult(0, "killed", TimedOut: true)));

        var dossier = await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release") with { Declared = Check }, Quiet, Ct);

        MissionEvidence.ReleaseFailureOf(dossier.EvidenceDigests).Should().Be("datacheck:exit=timeout", "a command that was killed proves nothing");
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests, Check).Should().BeFalse();
    }

    // --- a deployment that carries data (CASE-12, ADR 0074)

    private const string BackupFile = "/home/lab/orch-backups/example-shop/20261205T100000Z-aaaaaaaa.bak";

    private static readonly DeclaredCommands Database = new("count-rows", "dump > \"$ORCH_BACKUP\"", "load < \"$ORCH_BACKUP\"", CheckByPort: true);

    // What each script of the release says, told apart by what it does: the backup, the deployment, the loading of the data, the port, the declared check, the end of the wait of the backup
    private static ScriptedShell DatabaseShell(string backupSays, ShellResult? restore = null, ShellResult? check = null) => new(script =>
    {
        if (script.Contains("ORCH_BACKUP=\"$dir", StringComparison.Ordinal))
        {
            return backupSays.StartsWith("fail", StringComparison.Ordinal) ? new ShellResult(5, "the backup is empty or missing", TimedOut: false) : Ok(backupSays);
        }
        if (script.Contains("git clone", StringComparison.Ordinal))
        {
            return Ok("PREVIOUS postgres:15");
        }
        if (script.Contains("ORCH_BACKUP='", StringComparison.Ordinal))
        {
            return restore ?? Ok(string.Empty);
        }
        if (script.Contains("accepts a connection", StringComparison.Ordinal))
        {
            return Ok("port accepts a connection");
        }
        return script.Contains("count-rows", StringComparison.Ordinal) ? check ?? Ok("4 rows") : Ok(string.Empty);
    });

    [Fact]
    public async Task A_release_that_carries_data_saves_it_before_the_deployment_loads_it_after_and_is_known_alive_by_its_port()
    {
        var shell = DatabaseShell($"BACKUP taken {BackupFile}");

        var dossier = await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release") with { Declared = Database }, Quiet, Ct);

        shell.Scripts.Should().HaveCount(6, "backup, deployment, loading, port, declared check, end of the wait of the backup");
        shell.Scripts[0].Should().Contain("dump > \"$ORCH_BACKUP\"").And.Contain("count-rows", "the running deployment is looked at before it is saved").And.NotContain("git clone");
        shell.Scripts[1].Should().Contain("git clone").And.Contain("docker build");
        shell.Scripts[2].Should().Contain($"ORCH_BACKUP='{BackupFile}'", "the data loaded is the data that was saved").And.Contain("load < \"$ORCH_BACKUP\"");
        shell.Scripts[3].Should().Contain("/dev/tcp/127.0.0.1/").And.NotContain("/health");
        shell.Scripts[4].Should().Contain("count-rows");
        shell.Scripts[5].Should().Contain("rm -f").And.Contain("PENDING").And.NotContain("rm -rf", "a backup is never deleted by the runner");
        dossier.EvidenceDigests!.Select(entry => entry.Split(':')[0]).Should().ContainInOrder("backup", "deploy", "previous", "restore", "verify", "datacheck");
        dossier.WhatChangedAndWhy.Should().Contain("saved first").And.Contain(BackupFile).And.Contain("by its port");
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests, Database).Should().BeTrue();
    }

    [Fact]
    public async Task A_backup_that_cannot_be_taken_stops_the_release_before_anything_is_replaced()
    {
        var shell = DatabaseShell("fail");

        var dossier = await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release") with { Declared = Database }, Quiet, Ct);

        shell.Scripts.Should().ContainSingle("nothing is deployed, loaded or checked after a backup that failed");
        dossier.Claim.Should().Contain("backup that example/shop declares failed").And.Contain("nothing was deployed");
        MissionEvidence.ReleaseFailureOf(dossier.EvidenceDigests).Should().Be("backup:exit=5");
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests, Database).Should().BeFalse();
    }

    [Fact]
    public async Task A_first_deployment_has_nothing_to_save_and_nothing_to_load_and_says_so()
    {
        var shell = DatabaseShell("BACKUP none");

        var dossier = await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release") with { Declared = Database }, Quiet, Ct);

        shell.Scripts.Should().NotContain(script => script.Contains("ORCH_BACKUP='", StringComparison.Ordinal));
        shell.Scripts.Should().NotContain(script => script.Contains("PENDING", StringComparison.Ordinal) && script.Contains("rm -f", StringComparison.Ordinal), "no backup waits for this release");
        dossier.EvidenceDigests.Should().Contain(MissionEvidence.RestoreNone).And.NotContain(entry => entry.StartsWith("restore:exit", StringComparison.Ordinal));
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests, Database).Should().BeTrue();
    }

    [Fact]
    public async Task Data_that_cannot_be_loaded_again_fails_the_release_keeps_the_backup_and_is_not_asked_whether_it_is_alive()
    {
        var shell = DatabaseShell($"BACKUP taken {BackupFile}", restore: new ShellResult(3, "relation \"entries\" does not exist", TimedOut: false));

        var dossier = await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release") with { Declared = Database }, Quiet, Ct);

        shell.Scripts.Should().HaveCount(3, "backup, deployment, loading: nothing is asked of a deployment that has no data");
        dossier.Claim.Should().Contain("data could not be loaded").And.Contain(BackupFile);
        dossier.WhatChangedAndWhy.Should().Contain("the next release loads it again").And.Contain("Nothing was rolled back");
        MissionEvidence.ReleaseFailureOf(dossier.EvidenceDigests).Should().Be("restore:exit=3");
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests, Database).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_deployment_or_a_port_check_that_fails_after_the_backup_keeps_it_waiting_and_names_it(bool deploymentFails)
    {
        var shell = new ScriptedShell(script =>
        {
            if (script.Contains("ORCH_BACKUP=\"$dir", StringComparison.Ordinal))
            {
                return Ok($"BACKUP taken {BackupFile}");
            }
            if (script.Contains("git clone", StringComparison.Ordinal))
            {
                return deploymentFails ? new ShellResult(1, "port is used", TimedOut: false) : Ok("PREVIOUS postgres:15");
            }
            return script.Contains("accepts a connection", StringComparison.Ordinal) ? new ShellResult(1, "no connection after a minute", TimedOut: false) : Ok(string.Empty);
        });

        var dossier = await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release") with { Declared = Database }, Quiet, Ct);

        dossier.OpenPoints.Should().ContainSingle();
        dossier.WhatChangedAndWhy.Should().Contain(BackupFile).And.Contain("the next release loads it again");
        shell.Scripts.Should().NotContain(script => script.Contains("rm -f", StringComparison.Ordinal) && script.Contains("PENDING", StringComparison.Ordinal), "the backup keeps waiting until a release is whole");
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests, Database).Should().BeFalse();
    }

    [Fact]
    public async Task A_check_of_the_data_that_fails_after_the_data_was_loaded_keeps_the_wait_of_the_backup()
    {
        var shell = DatabaseShell($"BACKUP resumed {BackupFile}", check: new ShellResult(1, "3 rows", TimedOut: false));

        var dossier = await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release") with { Declared = Database }, Quiet, Ct);

        shell.Scripts.Should().NotContain(script => script.Contains("rm -f", StringComparison.Ordinal) && script.Contains("PENDING", StringComparison.Ordinal), "the backup keeps waiting until a release is whole");
        MissionEvidence.ReleaseFailureOf(dossier.EvidenceDigests).Should().Be("datacheck:exit=1");
    }

    [Theory]
    [InlineData("BACKUP taken /home/lab/a b.bak")]
    [InlineData("BACKUP taken /home/lab/$(rm -rf).bak")]
    [InlineData("BACKUP taken relative/path.bak")]
    [InlineData("BACKUP taken /home/lab/a;b.bak")]
    public async Task A_path_that_the_backup_says_and_that_is_not_a_plain_path_stops_the_release_and_is_never_put_in_a_script(string said)
    {
        var shell = DatabaseShell(said);

        var dossier = await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release") with { Declared = Database }, Quiet, Ct);

        shell.Scripts.Should().ContainSingle("a backup at a path that cannot be trusted stops the release before anything is replaced");
        dossier.Claim.Should().Contain("not a plain path").And.Contain("nothing was deployed");
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests, Database).Should().BeFalse();
    }

    [Fact]
    public async Task A_release_with_no_declared_check_runs_none_and_a_declared_one_that_was_not_run_is_not_verified()
    {
        var shell = new ScriptedShell(script => script.Contains("git clone", StringComparison.Ordinal) ? Ok("PREVIOUS none") : Ok("GET /health answers 200"));

        var dossier = await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release"), Quiet, Ct);

        shell.Scripts.Should().HaveCount(2);
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests).Should().BeTrue();
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests, Check).Should().BeFalse("a repository that declares a check needs the runner's word that it passed");
    }

    [Fact]
    public async Task The_dossier_of_a_release_says_that_the_pull_request_replaces_the_one_the_problem_started_from()
    {
        var shell = new ScriptedShell(script => script.Contains("git clone", StringComparison.Ordinal) ? Ok("PREVIOUS none") : Ok("GET /health answers 200"));

        var dossier = await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release") with { PullRequest = 17, Replaces = 6 }, Quiet, Ct);

        dossier.Claim.Should().Contain("pull request #17").And.Contain("replaces #6");
    }

    [Fact]
    public async Task A_deployment_that_is_not_allowed_touches_no_machine()
    {
        var plane = Plane();
        plane.DeployAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionActResponse(false, "a check of the code failed", ["ArtifactNotProvedInStaging"], Retry: false, null));
        var shell = new ScriptedShell(_ => Ok(string.Empty));

        var dossier = await new ReleaseWorld(plane, shell, Options()).RunAsync(Mission("Release"), Quiet, Ct);

        dossier.Claim.Should().Contain("was not allowed").And.Contain("ArtifactNotProvedInStaging");
        dossier.Commit.Should().BeNull();
        shell.Scripts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_release_that_does_not_verify_says_so_names_the_previous_version_and_rolls_nothing_back()
    {
        var shell = new ScriptedShell(script => script.Contains("git clone", StringComparison.Ordinal) ? Ok("PREVIOUS orch-shop:11111111") : new ShellResult(1, "no healthy answer after a minute; last status: exited", TimedOut: false));

        var dossier = await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release"), Quiet, Ct);

        dossier.Claim.Should().Contain("verification failed");
        MissionEvidence.ReleaseFailureOf(dossier.EvidenceDigests).Should().Be("verify:exit=1", "the control plane reads which step failed");
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests).Should().BeFalse();
        dossier.WhatChangedAndWhy.Should().Contain("Nothing was rolled back").And.Contain("11111111");
        dossier.Commit.Should().Be(Merge);
        shell.Scripts.Should().HaveCount(2);
        shell.Scripts[1].Should().NotContain("docker run").And.NotContain("docker rm", "the verification only looks");
    }

    [Fact]
    public async Task A_deployment_that_does_not_complete_is_not_verified()
    {
        var shell = new ScriptedShell(_ => new ShellResult(3, "nothing to deploy: no Dockerfile and no compose file", TimedOut: false));

        var dossier = await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release"), Quiet, Ct);

        dossier.Claim.Should().Contain("did not complete");
        MissionEvidence.ReleaseFailureOf(dossier.EvidenceDigests).Should().Be("deploy:exit=3");
        shell.Scripts.Should().ContainSingle("the verification is for what was deployed");
    }

    [Fact]
    public async Task A_step_that_runs_out_of_time_failed_whatever_its_exit_code_says()
    {
        var shell = new ScriptedShell(script => script.Contains("git clone", StringComparison.Ordinal) ? Ok("PREVIOUS orch-shop:11111111") : new ShellResult(0, "killed", TimedOut: true));

        var dossier = await new ReleaseWorld(Allowing(), shell, Options()).RunAsync(Mission("Release"), Quiet, Ct);

        MissionEvidence.ReleaseFailureOf(dossier.EvidenceDigests).Should().Be("verify:exit=timeout", "a grant needs the runner's word that the step passed");
        MissionEvidence.ReleaseVerified(dossier.EvidenceDigests).Should().BeFalse();
    }

    [Theory]
    [InlineData("example")]
    [InlineData("example/shop; rm -rf ~")]
    [InlineData("other/shop")]
    public async Task A_repository_that_is_unreadable_or_not_accepted_is_refused_before_anything_is_asked_or_run(string repository)
    {
        var plane = Plane();
        var shell = new ScriptedShell(_ => Ok(string.Empty));

        var dossier = await new ReleaseWorld(plane, shell, Options()).RunAsync(Mission("Release") with { Repository = repository }, Quiet, Ct);

        dossier.Claim.Should().StartWith("Nothing was deployed");
        shell.Scripts.Should().BeEmpty();
        await plane.DidNotReceive().DeployAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void A_repository_always_lands_on_the_same_port_and_the_same_container_name()
    {
        var world = new ReleaseWorld(Substitute.For<IMissionControlPlane>(), new ScriptedShell(_ => Ok(string.Empty)), Options());

        world.PortOf("example/shop").Should().Be(world.PortOf("example/shop")).And.BeInRange(8100, 8199);
        ReleaseWorld.AppName("example/Shop API").Should().Be("example-shop-api");
        ReleaseWorld.AppName("other/shop").Should().NotBe(ReleaseWorld.AppName("example/shop"), "two owners with one repository name do not share a container");
    }

    [Fact]
    public void The_options_ask_for_a_deployment_machine_of_its_own_to_serve_the_release_world()
    {
        var ready = new MissionRunnerOptions { ControlPlaneUrl = new Uri("http://127.0.0.1:5180"), Token = "t", StagingMachine = "staging-1", LabTool = "/lab/lab.sh", Worlds = ["Staging", "Git", "Release"], DeployMachine = "prod-1" };
        ready.Validate();

        var same = () => { ready.DeployMachine = "staging-1"; ready.Validate(); };
        same.Should().Throw<InvalidOperationException>().WithMessage("*DeployMachine*");
        var none = () => { ready.DeployMachine = null; ready.Validate(); };
        none.Should().Throw<InvalidOperationException>().WithMessage("*DeployMachine*");
    }


    [Fact]
    public async Task Where_the_merge_is_the_release_the_git_world_hands_over_the_head_that_is_ready_and_waits_for_no_pipeline_of_a_merge()
    {
        // ADR 0119: the gateway merged nothing and says the pull request is ready at its head; the release world asks for the merge
        var head = new string('c', 40);
        var plane = Plane();
        plane.MergeAsync("m1", Arg.Any<CancellationToken>()).Returns(new MissionActResponse(false, "the pipeline of the pull request is not over", [], Retry: true, null), new MissionActResponse(false, null, [], Retry: false, head, Held: true));

        var dossier = await new GitWorld(plane, Options()).RunAsync(Mission("Git"), Quiet, Ct);

        dossier.Commit.Should().Be(head, "the commit that the next world is about is the head that was proved, not a merge");
        dossier.Claim.Should().Contain("the merge is the release").And.Contain("nothing was merged");
        dossier.EvidenceDigests.Should().Equal("pipeline:passing");
        dossier.OpenPoints.Should().BeEmpty();
        await plane.DidNotReceive().PipelineAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
