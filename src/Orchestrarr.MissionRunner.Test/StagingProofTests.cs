using Orchestrarr.Core.Missions;
using Orchestrarr.MissionRunner;

namespace Orchestrarr.MissionRunner.Test;

public sealed class StagingProofTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly string Head = new('a', 40);
    private static readonly string Tree = new('7', 40);
    private static readonly string BaseSha = new('b', 40);

    private sealed class ScriptedShell(Func<string, IReadOnlyList<string>, ShellResult> answer) : IShell
    {
        public List<string> Calls { get; } = [];

        public Task<ShellResult> RunAsync(string file, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add($"{file} {string.Join(' ', arguments)}");
            return Task.FromResult(answer(file, arguments));
        }

        // Left to the default of the interface (a shell that takes no input) unless a test needs the input: the answer is the same
        public Task<ShellResult> RunAsync(string file, IReadOnlyList<string> arguments, string input, TimeSpan timeout, CancellationToken cancellationToken) => RunAsync(file, arguments, timeout, cancellationToken);
    }

    private static MissionRunnerOptions Options(string? lab = "/lab/lab.sh") => new() { StagingMachine = "staging-1", LabTool = lab, Repositories = ["example/*"] };

    private static ClaimedMission Mission(string repository = "example/shop", int? pullRequest = 7, string? head = "") =>
        new("m1", "p1", "example/shop", "Staging", "Prove it", repository, pullRequest, head == "" ? Head : head, DateTimeOffset.UtcNow.AddHours(1), []);

    private static ShellResult Ok(string output = "") => new(0, output, TimedOut: false);

    // What the staging machine answers to each step, with the build left to the caller
    private static ShellResult Step(string script, string files, Func<ShellResult> build, bool cloneFails = false)
    {
        if (script.Contains("clone --quiet repo base", StringComparison.Ordinal))
        {
            return Ok($"BASE {BaseSha}\n{files}");
        }
        if (script.Contains("git clone", StringComparison.Ordinal) || script.Contains("git checkout --quiet pr", StringComparison.Ordinal))
        {
            return cloneFails ? new ShellResult(1, "fatal: CONFLICT (content): Merge conflict in package-lock.json", TimedOut: false) : Ok($"HEAD {Head}\nTREE {Tree}\n");
        }
        if (script.Contains("ls -1", StringComparison.Ordinal))
        {
            return Ok(files);
        }
        if (script.Contains("~/work/base", StringComparison.Ordinal))
        {
            return Ok("4 passing");
        }
        return build();
    }

    // A staging machine that has the pull request at <Head>, the given files, and a build that ends with the given code
    private static ScriptedShell Machine(string files, int buildExit = 0, string head = "", int baseExit = 0, string? baseFiles = null)
    {
        var sha = head.Length > 0 ? head : Head;
        return new ScriptedShell((file, arguments) =>
        {
            if (file != "ssh")
            {
                return Ok();
            }
            var script = arguments[^1];
            if (script.Contains("clone --quiet repo base", StringComparison.Ordinal))
            {
                return Ok($"BASE {BaseSha}\n{baseFiles ?? files}");
            }
            if (script.Contains("git clone", StringComparison.Ordinal) || script.Contains("git checkout --quiet pr", StringComparison.Ordinal))
            {
                return Ok($"HEAD {sha}\nTREE {Tree}\n package.json | 2 +-\n 1 file changed\n");
            }
            if (script.Contains("ls -1", StringComparison.Ordinal))
            {
                return Ok(files);
            }
            if (script.Contains("~/work/base", StringComparison.Ordinal))
            {
                return new ShellResult(baseExit, baseExit == 0 ? "4 passing" : "ConnectionRefusedError: localhost:6379", TimedOut: false);
            }
            return new ShellResult(buildExit, buildExit == 0 ? "4 passing" : "1 failing", TimedOut: false);
        });
    }

    [Fact]
    public async Task A_pull_request_whose_start_proves_nothing_is_handed_over_with_that_said()
    {
        var shell = new ScriptedShell((file, arguments) => file != "ssh" ? Ok() : Step(arguments[^1], "Dockerfile\n", () => Ok(StagingProof.StartProvesNothing)));

        var dossier = await new StagingProof(shell, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.OpenPoints.Should().Equal(StagingProof.StartProvesNothing);
    }

    [Fact]
    public async Task A_pull_request_that_builds_and_passes_is_handed_over_with_its_commit_and_the_proof_does_not_restore_the_machine_itself()
    {
        var shell = Machine("package.json\npackage-lock.json\n");

        var dossier = await new StagingProof(shell, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().Contain("builds and its tests pass");
        dossier.Commit.Should().Be(Head);
        dossier.Complex.Should().BeFalse();
        dossier.OpenPoints.Should().BeEmpty();
        dossier.EvidenceDigests.Should().NotBeNull().And.Contain(digest => digest.StartsWith("node:exit=0:sha256=", StringComparison.Ordinal));
        dossier.EvidenceDigests.Should().Contain($"artifact:tree={Tree}", "the release has to be the tree that was proved here");
        shell.Calls.Should().Contain(call => call.Contains("merge --quiet --no-edit --no-ff pr", StringComparison.Ordinal), "what is built is the result of the merge on the base as it is now");
        shell.Calls.Should().NotContain(call => call.StartsWith("/lab/lab.sh", StringComparison.Ordinal), "the machine is restored and qualified by the platform step, between two jobs (ADR 0047)");
        shell.Calls.Should().Contain(call => call.Contains("npm ci", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_proof_is_made_on_the_machine_of_the_lane_that_took_the_mission_and_never_on_another()
    {
        var shell = Machine("package.json\npackage-lock.json\n");
        var options = Options();
        options.StagingMachines = ["staging-1", "staging-2"];

        await new StagingProof(shell, options).RunAsync(Mission() with { Machine = "staging-2" }, _ => Task.CompletedTask, Ct);

        var ssh = shell.Calls.Where(call => call.StartsWith("ssh ", StringComparison.Ordinal)).ToList();
        ssh.Should().NotBeEmpty().And.OnlyContain(call => call.Contains(" staging-2 ", StringComparison.Ordinal) && !call.Contains("staging-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_mission_with_no_machine_is_proved_on_the_one_machine_of_the_runner()
    {
        var shell = Machine("package.json\npackage-lock.json\n");

        await new StagingProof(shell, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        shell.Calls.Where(call => call.StartsWith("ssh ", StringComparison.Ordinal)).Should().NotBeEmpty().And.OnlyContain(call => call.Contains(" staging-1 ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_pull_request_with_no_merge_result_is_refused_before_anything_is_built()
    {
        var shell = new ScriptedShell((file, arguments) => file != "ssh" ? Ok() : Step(arguments[^1], "package.json\n", () => Ok(string.Empty), cloneFails: true));

        var dossier = await new StagingProof(shell, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().StartWith("Nothing was proven");
        dossier.EvidenceDigests.Should().Contain(MissionEvidence.RefusedConflict, "a conflict is said by a marker, so that the control plane ends the problem without a send-back");
        shell.Calls.Should().NotContain(call => call.Contains("docker run", StringComparison.Ordinal));
    }

    private static readonly string Pushed = new('b', 40);

    // A staging machine on which the pull request conflicts with its base; the agent, when it runs, exits with the given code and pushes a branch or not, and the steps of the repository pass on what it pushed
    private static ScriptedShell ConflictMachine(string headAtCheckout, bool agentPushes = false, int agentExit = 0) => new((file, arguments) =>
    {
        var script = arguments[^1];
        if (file != "ssh")
        {
            return Ok();
        }
        if (script.Contains("git clone", StringComparison.Ordinal))
        {
            return new ShellResult(1, $"HEAD {headAtCheckout}\nCONFLICT (content): Merge conflict in package.json", TimedOut: false);
        }
        if (script.Contains("--name orchestrarr-agent", StringComparison.Ordinal))
        {
            return new ShellResult(agentExit, "I resolved the conflict and pushed.", TimedOut: false);
        }
        if (script.Contains("git ls-remote", StringComparison.Ordinal))
        {
            return Ok(agentPushes ? $"{Pushed}\trefs/heads/{script[(script.IndexOf("refs/heads/", StringComparison.Ordinal) + 11)..].Trim()}\n" : string.Empty);
        }
        if (script.Contains("git reset -q --hard", StringComparison.Ordinal))
        {
            return Ok($"TREE {Tree}\nFILES 2\n");
        }
        if (script.Contains("ls -1", StringComparison.Ordinal))
        {
            return Ok("package.json\npackage-lock.json\n");
        }
        return script.Contains("npm run test", StringComparison.Ordinal) ? Ok("4 passing") : Ok();
    });

    [Fact]
    public async Task A_pull_request_of_a_private_repository_is_fetched_with_a_credential_that_the_merge_never_sees()
    {
        var shell = new ScriptedShell((file, arguments) =>
        {
            var script = arguments[^1];
            if (file != "ssh")
            {
                return Ok();
            }
            if (script.Contains("git clone --quiet https", StringComparison.Ordinal) && !script.Contains("ORCHESTRARR_GIT_TOKEN", StringComparison.Ordinal))
            {
                return new ShellResult(128, "fatal: could not read Username for 'https://github.com': No such device or address", TimedOut: false);
            }
            return script.Contains("git checkout --quiet pr", StringComparison.Ordinal) ? Ok($"HEAD {Head}\nTREE {Tree}\n") : Step(script, "package.json\n", () => Ok("4 passing"));
        });

        var (dossier, _) = await ConflictRun(shell);

        dossier.Claim.Should().Contain("builds and its tests pass");
        shell.Calls.Should().Contain(call => call.Contains("ORCHESTRARR_GIT_TOKEN", StringComparison.Ordinal) && call.Contains("git fetch --quiet origin pull/", StringComparison.Ordinal));
        shell.Calls.Should().NotContain(call => call.Contains("ORCHESTRARR_GIT_TOKEN", StringComparison.Ordinal) && call.Contains("merge --quiet", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_runner_with_no_free_agent_reads_a_pull_request_with_no_credential()
    {
        var (dossier, shell) = await ConflictRun(Machine("package.json\n"), agent: false, forge: "https://forge.example/{0}.git");

        dossier.Claim.Should().Contain("builds and its tests pass");
        shell.Calls.Should().NotContain(call => call.Contains("ORCHESTRARR_GIT_TOKEN", StringComparison.Ordinal));
        shell.Calls.Should().Contain(call => call.Contains("git clone --quiet https://forge.example/example/shop.git", StringComparison.Ordinal), "the clone follows the forge of the setting");
    }

    private static async Task<(MissionHandOver Dossier, ScriptedShell Shell)> ConflictRun(ScriptedShell shell, bool agent = true, string? forge = null)
    {
        var folder = Path.Join(Path.GetTempPath(), $"orch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var dockerfile = Path.Join(folder, "Dockerfile");
            var token = Path.Join(folder, "token");
            await File.WriteAllTextAsync(dockerfile, "FROM node", Ct);
            await File.WriteAllTextAsync(token, "t", Ct);
            var options = Options();
            options.Repair = new RepairSettings { FreeDockerfileFile = dockerfile, TokenFile = token };
            options.Repair.FreeRepositoryUrl = forge ?? options.Repair.FreeRepositoryUrl;
            var proof = agent ? new StagingProof(shell, options, new ChangeProof(shell, options, new Credential())) : new StagingProof(shell, options);
            return (await proof.RunAsync(Mission(), _ => Task.CompletedTask, Ct), shell);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_pull_request_in_conflict_is_given_to_the_free_agent_and_the_branch_it_pushes_is_handed_over()
    {
        var (dossier, shell) = await ConflictRun(ConflictMachine(Head, agentPushes: true));

        shell.Calls.Should().Contain(call => call.Contains("--name orchestrarr-agent", StringComparison.Ordinal));
        dossier.Branch.Should().StartWith("agent/p1-");
        dossier.Commit.Should().Be(Pushed);
        dossier.EvidenceDigests.Should().NotContain(MissionEvidence.RefusedConflict);
    }

    [Fact]
    public async Task A_pull_request_in_conflict_is_refused_as_before_when_the_agent_pushes_nothing()
    {
        var (dossier, shell) = await ConflictRun(ConflictMachine(Head));

        shell.Calls.Should().Contain(call => call.Contains("--name orchestrarr-agent", StringComparison.Ordinal), "the conflict is given to the agent");
        dossier.Branch.Should().BeNull();
        dossier.EvidenceDigests.Should().Contain(MissionEvidence.RefusedConflict, "an agent that resolves nothing leaves the refusal as it was: the problem ends and the line goes on");
    }

    [Fact]
    public async Task A_pull_request_in_conflict_whose_agent_did_not_finish_goes_to_the_controller_with_what_it_did_and_not_as_a_refusal()
    {
        var (dossier, _) = await ConflictRun(ConflictMachine(Head, agentExit: 1));

        dossier.Branch.Should().BeNull();
        dossier.EvidenceDigests.Should().NotContain(MissionEvidence.RefusedConflict).And.Contain("agent:exit=1");
    }

    [Fact]
    public async Task A_pull_request_in_conflict_with_no_free_agent_configured_is_refused_as_before()
    {
        var (dossier, shell) = await ConflictRun(ConflictMachine(Head), agent: false);

        shell.Calls.Should().NotContain(call => call.Contains("--name orchestrarr-agent", StringComparison.Ordinal));
        dossier.EvidenceDigests.Should().Contain(MissionEvidence.RefusedConflict);
    }

    [Fact]
    public async Task A_pull_request_in_conflict_that_moved_since_it_was_approved_is_refused_as_moved_and_no_agent_works_on_it()
    {
        var (dossier, shell) = await ConflictRun(ConflictMachine("ffffffffffffffffffffffffffffffffffffffff"));

        shell.Calls.Should().NotContain(call => call.Contains("--name orchestrarr-agent", StringComparison.Ordinal), "the commit that was approved is a hard line");
        dossier.EvidenceDigests.Should().Contain(MissionEvidence.RefusedMoved).And.NotContain(MissionEvidence.RefusedConflict);
    }

    [Fact]
    public async Task A_checkout_that_fetched_nothing_is_a_fault_of_the_infrastructure_and_never_a_refusal_that_ends_the_problem()
    {
        // ADR 0110: the forge or the network did not answer. It was the controller's to judge, which sent the work back to a runner that could only fail the same way
        var shell = new ScriptedShell((file, arguments) => file == "ssh" && arguments[^1].Contains("git clone", StringComparison.Ordinal) ? new ShellResult(128, "fatal: unable to access the repository", TimedOut: false) : Ok());

        var dossier = await new StagingProof(shell, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().StartWith("Nothing was proven");
        dossier.WhatChangedAndWhy.Should().Contain("the checkout failed");
        MissionEvidence.InfrastructureOf(dossier.EvidenceDigests).Should().Be("fetch");
        MissionEvidence.RefusalOf(dossier.EvidenceDigests!).Should().BeNull("only a conflict or a pull request that moved is ended at once");
    }

    [Fact]
    public async Task A_checkout_that_fails_once_the_head_was_fetched_is_not_a_fault_of_the_infrastructure()
    {
        // The fetch answered (the head is read): what fails after it is in the pull request, and the controller judges it
        var shell = new ScriptedShell((file, arguments) => file == "ssh" && arguments[^1].Contains("git clone", StringComparison.Ordinal) ? new ShellResult(1, "HEAD 0123456789abcdef0123456789abcdef01234567\nerror: invalid path", TimedOut: false) : Ok());

        var dossier = await new StagingProof(shell, Options()).RunAsync(Mission() with { HeadSha = "0123456789abcdef0123456789abcdef01234567" }, _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().StartWith("Nothing was proven");
        MissionEvidence.InfrastructureOf(dossier.EvidenceDigests).Should().BeNull();
    }

    [Fact]
    public async Task The_messages_of_git_are_read_in_the_c_locale()
    {
        var shell = Machine("package.json\n");

        _ = await new StagingProof(shell, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        shell.Calls.Should().Contain(call => call.Contains("LC_ALL=C", StringComparison.Ordinal) && call.Contains("git clone", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_build_that_fails_says_so_and_keeps_the_end_of_the_output()
    {
        var shell = Machine("requirements.txt\n", buildExit: 1);

        var dossier = await new StagingProof(shell, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().Contain("does NOT pass").And.Contain("python");
        dossier.OpenPoints.Should().ContainSingle().Which.Should().Contain("1 failing");
        dossier.Complex.Should().BeFalse("a red build is a result, not a limit of the worker");
        shell.Calls.Should().NotContain(call => call.StartsWith("/lab/lab.sh", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_build_that_times_out_is_not_a_pass()
    {
        var shell = new ScriptedShell((file, arguments) => file != "ssh" ? Ok() : Step(arguments[^1], "package.json\n", () => new ShellResult(-1, "still running", TimedOut: true)));

        var dossier = await new StagingProof(shell, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().Contain("does NOT pass").And.Contain("timed out");
    }

    [Fact]
    public async Task A_stop_during_the_build_ends_the_work()
    {
        var shell = new ScriptedShell((file, arguments) => file != "ssh" ? Ok() : Step(arguments[^1], "package.json\n", () => throw new OperationCanceledException()));

        var work = () => new StagingProof(shell, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        await work.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_pull_request_that_moved_since_the_approval_is_not_built()
    {
        var shell = Machine("package.json\n", head: new string('b', 40));

        var dossier = await new StagingProof(shell, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().StartWith("Nothing was proven");
        dossier.Complex.Should().BeTrue();
        dossier.Commit.Should().BeNull("a refusal names no commit: nothing was proven at any");
        dossier.EvidenceDigests.Should().Contain(MissionEvidence.RefusedMoved);
        shell.Calls.Should().NotContain(call => call.Contains("docker run", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("example/shop; rm -rf ~", 7)]
    [InlineData("example", 7)]
    [InlineData("example/..", 7)]
    [InlineData("-bad/shop", 7)]
    [InlineData("example/shop", null)]
    public async Task A_mission_that_names_no_pull_request_or_an_unreadable_repository_is_refused_without_touching_the_machine(string repository, int? number)
    {
        var shell = Machine("package.json\n");

        var dossier = await new StagingProof(shell, Options()).RunAsync(Mission(repository, number), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().StartWith("Nothing was proven");
        shell.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_repository_that_the_runner_does_not_accept_is_refused_whatever_the_control_plane_says()
    {
        var shell = Machine("package.json\n");

        var dossier = await new StagingProof(shell, Options()).RunAsync(Mission("another/shop"), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().StartWith("Nothing was proven");
        dossier.OpenPoints.Should().ContainSingle().Which.Should().Contain("does not accept");
        shell.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_mission_that_names_no_commit_is_refused_without_touching_the_machine()
    {
        var shell = Machine("package.json\n");
        var mission = Mission() with { HeadSha = null };

        var dossier = await new StagingProof(shell, Options()).RunAsync(mission, _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().StartWith("Nothing was proven");
        shell.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_runner_that_is_not_told_which_machine_to_use_does_not_guess()
    {
        var shell = Machine("package.json\n");

        var dossier = await new StagingProof(shell, new MissionRunnerOptions { LabTool = "/lab/lab.sh" }).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().StartWith("Nothing was proven");
        shell.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task The_build_runs_with_no_capability_and_bounded_resources()
    {
        var shell = Machine("package.json\n");

        await new StagingProof(shell, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        shell.Calls.Should().Contain(call => call.Contains("--cap-drop ALL", StringComparison.Ordinal) && call.Contains("--network host", StringComparison.Ordinal) && call.Contains("no-new-privileges", StringComparison.Ordinal) && call.Contains("--pids-limit", StringComparison.Ordinal) && call.Contains("--memory", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_repository_with_nothing_to_build_is_proved_by_its_pipeline_and_says_so()
    {
        var dossier = await new StagingProof(Machine("README.md\n"), Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Complex.Should().BeFalse();
        dossier.EvidenceDigests.Should().Contain("build:none");
        dossier.Claim.Should().Contain("proved by its pipeline");
    }

    [Fact]
    public void A_repository_with_both_kinds_of_files_is_built_as_node()
    {
        var recipe = StagingProof.Recipe(new HashSet<string> { "requirements.txt", "package.json", "package-lock.json" });

        recipe.Kind.Should().Be("node");
        recipe.Command.Should().Contain("npm ci");
    }

    [Theory]
    [InlineData("package-lock.json", null, "npm ci --no-audit --no-fund && npm run build")]
    [InlineData("yarn.lock", null, "corepack enable && yarn install --frozen-lockfile && npm run build")]
    [InlineData("yarn.lock", ".yarnrc.yml", "corepack enable && yarn install --immutable && npm run build")]
    [InlineData("pnpm-lock.yaml", null, "corepack enable && pnpm install --frozen-lockfile && npm run build")]
    public void A_node_repository_is_installed_with_the_package_manager_of_its_lock_file(string lockFile, string? settings, string expected)
    {
        // npm refuses dependency trees that yarn and pnpm accept: a repository installed with another manager than its own would fail whatever is changed in it
        var files = new HashSet<string> { "package.json", lockFile };
        if (settings is not null)
        {
            _ = files.Add(settings);
        }

        StagingProof.Recipe(files).Command.Should().Contain(expected);
    }

    [Fact]
    public void An_application_declared_as_needing_its_whole_stack_is_brought_up_after_its_tests_and_always_brought_down()
    {
        // CASE-19, ADR 0066: a break that shows only when the services run together fails in staging, not after the release
        var recipe = StagingProof.Recipe(new HashSet<string> { "package.json", "package-lock.json", "docker-compose.yml" }, wholeStack: true, stackWaitSeconds: 240);

        recipe.Kind.Should().Be("node+compose");
        recipe.Command.Should().StartWith("{ node=").And.Contain("npm run test --if-present").And.Contain("true; }\"; } && (", "the tests run first, and the stack only when they pass");
        recipe.Command.Should().Contain("-f docker-compose.yml up -d --build --wait --wait-timeout 240").And.Contain("staging-$(basename", "the base and the change each run under a project of their own");
        recipe.Command.Should().Contain("config --format json | jq").And.Contain("exit 1; fi;", "a stack that asks for what the staging does not give is not started");
        recipe.Command.Should().Contain("down -v --remove-orphans").And.EndWith("exit $rc)", "the stack is brought down whatever happened, and the step says how it went");
        var command = recipe.Command;
        command.IndexOf(StagingProof.OutsideLinks, StringComparison.Ordinal).Should().BeGreaterThan(command.IndexOf("npm run test", StringComparison.Ordinal), "the links are looked for after the tests, which may write in the clone");
        command.IndexOf("config --format json", StringComparison.Ordinal).Should().BeGreaterThan(command.IndexOf(StagingProof.OutsideLinks, StringComparison.Ordinal));
        command.IndexOf("up -d --build", StringComparison.Ordinal).Should().BeGreaterThan(command.IndexOf("config --format json", StringComparison.Ordinal), "nothing starts before both checks");
        command.LastIndexOf(" ps -a", StringComparison.Ordinal).Should().BeGreaterThan(command.IndexOf(" logs --no-color", StringComparison.Ordinal), "the state of the services comes last: the dossier keeps the end of the output, and it says which service stopped (CASE-20)");
        command.LastIndexOf("stopped on an error", StringComparison.Ordinal).Should().BeGreaterThan(command.LastIndexOf(" ps -a", StringComparison.Ordinal), "the services that stopped on an error, when the stack came up, are said last, where the dossier keeps the end of the output");

        var stackOnly = StagingProof.Recipe(new HashSet<string> { "compose.yaml" }, wholeStack: true);
        stackOnly.Kind.Should().Be("compose");
        stackOnly.Command.Should().Contain("-f compose.yaml up -d --build --wait").And.NotContain("config -q");
    }

    [Fact]
    public void A_compose_file_that_the_description_does_not_declare_is_only_read_as_before()
    {
        StagingProof.Recipe(new HashSet<string> { "compose.yaml" }).Command.Should().Be("docker compose -f compose.yaml config -q");
        var withTests = StagingProof.Recipe(new HashSet<string> { "package.json", "docker-compose.yml" });
        withTests.Kind.Should().Be("node");
        withTests.Command.Should().NotContain("docker compose");
    }

    [Fact]
    public void A_project_is_built_and_tested_with_the_scripts_that_it_has_and_one_without_a_test_script_does_not_fail()
    {
        StagingProof.Recipe(new HashSet<string> { "package.json" }).Command.Should().Contain("npm run build --if-present && npm run test --if-present");
    }

    [Fact]
    public void The_image_of_the_repository_is_built_before_the_tests_and_an_image_with_a_health_check_must_become_healthy()
    {
        var recipe = StagingProof.Recipe(new HashSet<string> { "package.json", "package-lock.json", "Dockerfile" }, stackWaitSeconds: 120);

        recipe.Kind.Should().Be("node+image");
        var command = recipe.Command!;
        command.IndexOf("docker build", StringComparison.Ordinal).Should().BeLessThan(command.IndexOf("npm ci", StringComparison.Ordinal), "the tests write into the clone, which a build would copy in");
        command.Should().Contain("--health-interval 5s --health-retries 24").And.Contain("for look in $(seq 1 24)").And.Contain("{{.State.Health.Status}} running={{.State.Running}}");
        command.Should().Contain("{{if .Config.Healthcheck}}declared{{end}}").And.Contain("it is built, not started", "an image that declares nothing is not guessed about");

        var whole = StagingProof.Recipe(new HashSet<string> { "compose.yaml", "Dockerfile" }, wholeStack: true);
        whole.Kind.Should().Be("compose", "a whole stack builds its own images");
        StagingProof.Recipe(new HashSet<string> { "compose.yaml", "Dockerfile" }).Kind.Should().Be("compose+image");
    }

    [Theory]
    [InlineData("""{"services":{"web":{"image":"nginx","volumes":[{"type":"bind","source":"/w/repo/nginx","target":"/etc/nginx","read_only":true}]}}}""", "")]
    [InlineData("""{"services":{"a":{"image":"x","volumes":[{"type":"bind","source":"/w/repo/data","target":"/data"}]},"b":{"image":"x","volumes":[{"type":"bind","source":"/w/repo/data/s","target":"/s","read_only":true}]}}}""", "a mounts /w/repo/data writable")]
    [InlineData("""{"services":{"app":{"image":"x","privileged":true,"volumes":[{"type":"volume","source":"data","target":"/data"}]}},"volumes":{"data":{}}}""", "")]
    [InlineData("""{"services":{"spy":{"image":"x","volumes":[{"type":"bind","source":"/run/user/1000/docker.sock","target":"/var/run/docker.sock"}]}}}""", "spy mounts /run/user/1000/docker.sock")]
    [InlineData("""{"services":{"spy":{"image":"x","volumes":[{"type":"bind","source":"/w/repo-other","target":"/h","read_only":true}]}}}""", "spy mounts /w/repo-other")]
    [InlineData("""{"services":{"spy":{"image":"x","network_mode":"host"}}}""", "spy shares a namespace of the host")]
    [InlineData("""{"services":{"spy":{"image":"x","pid":"host"}}}""", "spy shares a namespace of the host")]
    [InlineData("""{"services":{"spy":{"image":"x","devices":[{"source":"/dev/sda","target":"/dev/sda"}]}}}""", "spy asks for devices of the host")]
    [InlineData("""{"services":{"spy":{"build":{"context":"/home/u"}}}}""", "spy builds from /home/u")]
    [InlineData("""{"services":{"spy":{"image":"x","env_file":[{"path":"/home/u/.env","required":true}]}}}""", "spy reads /home/u/.env")]
    [InlineData("""{"services":{},"volumes":{"all":{"driver_opts":{"type":"none","o":"bind","device":"/"}}}}""", "the volume all has driver options")]
    [InlineData("""{"services":{},"secrets":{"key":{"file":"/home/u/.ssh/id_ed25519"}}}""", "key reads /home/u/.ssh/id_ed25519")]
    [InlineData("""{"services":{"spy":{"image":"x","ipc":"host"}}}""", "spy shares a namespace of the host")]
    [InlineData("""{"services":{"spy":{"image":"x","userns_mode":"host"}}}""", "spy shares a namespace of the host")]
    [InlineData("""{"services":{"spy":{"image":"x","uts":"host"}}}""", "spy shares a namespace of the host")]
    [InlineData("""{"services":{"spy":{"image":"x","cgroup":"host"}}}""", "spy shares a namespace of the host")]
    [InlineData("""{"services":{"spy":{"build":{"context":"/w/repo","additional_contexts":{"h":"/home/u"}}}}}""", "spy builds from /home/u")]
    [InlineData("""{"services":{"spy":{"build":{"context":"/w/repo","ssh":["default"]}}}}""", "spy asks for an ssh agent of the host")]
    public void A_stack_that_reaches_outside_its_clone_is_refused_and_one_that_stays_in_it_is_not(string config, string refused)
    {
        // The real jq runs the policy that the staging machine runs, on what `docker compose config --format json` gives for a clone at /w/repo
        Run("jq", ["-r", "--arg", "pwd", "/w/repo", StagingProof.StackPolicy], config).Should().Be(refused);
    }

    [Theory]
    [InlineData("api exited 1", true)]
    [InlineData("web restarting 0", true)]
    [InlineData("db dead 137", true)]
    [InlineData("migrate exited 0", false)]
    [InlineData("web running 0", false)]
    public void A_service_that_stopped_on_an_error_fails_the_stack_and_one_that_ended_cleanly_does_not(string line, bool stopped)
    {
        Run("awk", [StagingProof.StoppedFilter], line + "\n").Should().Be(stopped ? line : string.Empty);
    }

    [Fact]
    public void A_link_of_the_clone_that_leads_outside_it_is_found_and_one_inside_it_is_not()
    {
        // The policy reads paths as text and the engine follows a link when it mounts: a link that a change or a script of its tests made must not mount what it points to
        var clone = Directory.CreateTempSubdirectory("orchestrarr-clone-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Join(clone, "nginx"));
            File.CreateSymbolicLink(Path.Join(clone, "conf"), Path.Join(clone, "nginx"));
            Run("bash", ["-c", $"cd \"{clone}\" && {StagingProof.OutsideLinks}"], string.Empty).Should().BeEmpty("a link inside the clone is part of it");

            File.CreateSymbolicLink(Path.Join(clone, "nginx", "r"), "/run/user");
            Run("bash", ["-c", $"cd \"{clone}\" && {StagingProof.OutsideLinks}"], string.Empty).Should().Be("./nginx/r -> /run/user");
        }
        finally
        {
            Directory.Delete(clone, recursive: true);
        }
    }

    [Fact]
    public void A_whole_stack_declared_without_a_compose_file_fails_the_step_instead_of_passing_on_the_tests_alone()
    {
        var recipe = StagingProof.Recipe(new HashSet<string> { "package.json" }, wholeStack: true);

        recipe.Kind.Should().Be("node+compose");
        recipe.Command.Should().EndWith("no compose file is at the root of the repository\"; exit 1)");
    }

    [Fact]
    public async Task The_declaration_of_the_whole_stack_reaches_the_run_of_the_base_and_the_run_of_the_change()
    {
        var shell = Machine("docker-compose.yml\n");

        _ = await new StagingProof(shell, Options()).RunAsync(Mission() with { WholeStack = true }, _ => Task.CompletedTask, Ct);

        shell.Calls.Should().Contain(call => call.Contains("cd ~/work/base && (set -o pipefail", StringComparison.Ordinal) && call.Contains("up -d --build --wait", StringComparison.Ordinal), "the base runs the same stack first");
        shell.Calls.Should().Contain(call => call.Contains("cd ~/work/repo && (set -o pipefail", StringComparison.Ordinal) && call.Contains("up -d --build --wait", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    [InlineData(899, true)]
    [InlineData(900, false)]
    public void The_wait_of_a_stack_is_at_least_ten_seconds_and_below_the_timeout_of_its_step(int seconds, bool valid)
    {
        var check = () => new MissionRunnerOptions { ControlPlaneUrl = new Uri("http://127.0.0.1:5180"), Token = "t", StagingMachine = "staging-1", LabTool = "/lab/lab.sh", StepTimeoutMinutes = 15, StackWaitSeconds = seconds }.Validate();

        if (valid)
        {
            check.Should().NotThrow();
        }
        else
        {
            check.Should().Throw<InvalidOperationException>().WithMessage("*StackWaitSeconds*");
        }
    }

    private static string Run(string program, IReadOnlyList<string> arguments, string input)
    {
        var start = new System.Diagnostics.ProcessStartInfo(program) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        using var process = System.Diagnostics.Process.Start(start)!;
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, error);
        return output.Trim();
    }

    // The image step is shell that decides: run for real, against a `docker` that answers what each case says, and a `sleep` that does not wait
    [Theory]
    [InlineData(1, "declared", "healthy running=true", 1, "tag:staging-proof-repo")]
    [InlineData(0, "", "healthy running=true", 0, "it is built, not started")]
    [InlineData(0, "declared", "healthy running=true", 0, "image health check: healthy running=true")]
    [InlineData(0, "declared", "unhealthy running=true", 1, "image health check: unhealthy")]
    [InlineData(0, "declared", "starting running=false", 1, "image health check: starting running=false")]
    [InlineData(0, "declared", "starting running=true", 1, "image health check: starting running=true")]
    public void An_image_passes_when_it_is_healthy_or_declares_no_health_check(int buildExit, string declared, string state, int exit, string said)
    {
        var folder = Directory.CreateTempSubdirectory("image-proof-").FullName;
        try
        {
            var repository = Directory.CreateDirectory(Path.Join(folder, "repo")).FullName;
            // The default branch starts: a change that does not is its own failure
            var stubs = $"docker() {{ case \"$1\" in build) echo \"tag:$3\"; return {buildExit};; image) echo '{declared}';; inspect) case \"$4\" in *-default) echo 'healthy running=true';; *) echo '{state}';; esac;; esac; }}; sleep() {{ :; }}; git() {{ :; }}; ";

            var output = Run("bash", [], $"cd '{repository}'; {stubs}{StagingProof.Recipe(new HashSet<string> { "Dockerfile" }).Command}\necho \"exit=$?\"\n");

            output.Should().Contain(said).And.EndWith($"exit={exit}");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("repo", "declared", "unhealthy running=true", 0, 0)]
    [InlineData("repo", "declared", "healthy running=true", 0, 1)]
    [InlineData("repo", "", "unhealthy running=true", 0, 1)]
    [InlineData("repo", "declared", "unhealthy running=true", 1, 1)]
    [InlineData("base", "declared", "healthy running=true", 0, 0)]
    public void A_start_that_the_default_branch_does_not_manage_either_is_not_held_against_the_change(string clone, string defaultDeclares, string defaultState, int defaultBuildExit, int exit)
    {
        var folder = Directory.CreateTempSubdirectory("image-proof-").FullName;
        try
        {
            var repository = Directory.CreateDirectory(Path.Join(folder, clone)).FullName;
            var stubs = $"docker() {{ case \"$1\" in build) case \"$3\" in *-default) return {defaultBuildExit};; esac;; image) case \"$5\" in *-default) echo '{defaultDeclares}';; *) echo declared;; esac;; "
                + $"inspect) case \"$4\" in *-default) echo '{defaultState}';; *) echo 'unhealthy running=true';; esac;; esac; }}; sleep() {{ :; }}; git() {{ :; }}; ";

            var output = Run("bash", [], $"cd '{repository}'; {stubs}{StagingProof.Recipe(new HashSet<string> { "Dockerfile" }).Command}\necho \"exit=$?\"\n");

            output.Should().EndWith($"exit={exit}");
            output.Contains(StagingProof.StartProvesNothing, StringComparison.Ordinal).Should().Be(exit == 0, "a pass without a healthy start is said");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // The version of node, read for real from the files of a repository: the proof must run on the node that the change asks for, or an update that needs a newer one could never pass
    [Theory]
    [InlineData(null, null, "{\"name\":\"a\"}", "22")]
    [InlineData(null, null, "{\"engines\": {\"node\": \">=26.13\"}, \"devDependencies\": {\"@types/node\": \"^24\"}}", "26")]
    [InlineData(null, null, "{\n  \"engines\": {\n    \"node\": \"^20 || ^22\"\n  }\n}", "22")]
    [InlineData(null, null, "{\"engines\": {\"node\": \">=18\"}}", "22")]
    [InlineData(null, null, "{\"volta\": {\"node\": \"24.1.0\"}}", "24")]
    [InlineData("20\n", null, "{\"engines\": {\"node\": \">=18\"}}", "20")]
    [InlineData("lts/*\n", null, "{}", "22")]
    [InlineData("v24.1.0\n", null, "{\"engines\": {\"node\": \">=26\"}}", "24")]
    [InlineData(null, "25", "{}", "25")]
    [InlineData("lts/*\n", null, "{\"engines\": {\"node\": \">=26\"}}", "26")]
    public void The_proof_runs_on_the_version_of_node_that_the_repository_asks_for(string? nvmrc, string? nodeVersion, string package, string expected)
    {
        var repository = Directory.CreateTempSubdirectory("node-major").FullName;
        try
        {
            File.WriteAllText(Path.Combine(repository, "package.json"), package);
            if (nvmrc is not null)
            {
                File.WriteAllText(Path.Combine(repository, ".nvmrc"), nvmrc);
            }
            if (nodeVersion is not null)
            {
                File.WriteAllText(Path.Combine(repository, ".node-version"), nodeVersion);
            }
            var stubs = "docker() { for a in \"$@\"; do case \"$a\" in node:*|npm_config_*) echo \"$a\";; esac; done; }; ";

            var output = Run("bash", [], $"cd '{repository}'; {stubs}{StagingProof.Recipe(new HashSet<string> { "package.json" }).Command}\n");

            output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().Equal(
                ["npm_config_nodedir=/usr/local", $"node:{expected}"], "the full image has the compiler a native module needs, and its own headers, which the confined container could not unpack");
        }
        finally
        {
            Directory.Delete(repository, recursive: true);
        }
    }

    // Node 25 and later no longer ship corepack: a repository with yarn or pnpm installs it first, or nothing could be installed on a recent node
    [Theory]
    [InlineData("yarn.lock")]
    [InlineData("pnpm-lock.yaml")]
    public void Corepack_is_installed_when_the_image_has_none(string lockFile)
    {
        StagingProof.Recipe(new HashSet<string> { "package.json", lockFile }).Command.Should().Contain("{ command -v corepack >/dev/null || npm install -g --no-audit --no-fund corepack; } && corepack enable && ");
    }

    // The tail that says nothing was tested, run for real: a `docker` that runs the script given to the container, and an `npm` that says what the package declares
    [Theory]
    [InlineData("{}", true)]
    [InlineData("\"vitest run\"", false)]
    public void A_package_with_no_test_script_is_said_to_have_tested_nothing(string declared, bool said)
    {
        var stubs = $"docker() {{ eval \"${{@: -1}}\"; }}; npm() {{ if [ \"$1\" = pkg ]; then echo '{declared}'; fi; }}; ";

        var output = Run("bash", [], $"{stubs}{StagingProof.Recipe(new HashSet<string> { "package.json" }).Command}\necho \"exit=$?\"\n");

        output.Should().EndWith("exit=0");
        output.Contains("nothing was tested", StringComparison.Ordinal).Should().Be(said);
    }

    [Theory]
    [InlineData("package.json", "node")]
    [InlineData("requirements.txt", "python")]
    [InlineData("compose.yaml", "compose")]
    [InlineData("Dockerfile", "image")]
    [InlineData("README.md", "none")]
    public void The_recipe_follows_the_files_of_the_repository(string file, string kind) =>
        StagingProof.Recipe(new HashSet<string> { file }).Kind.Should().Be(kind);

    [Fact]
    public async Task The_checks_run_first_on_the_unchanged_base_in_a_tree_of_their_own_and_their_result_is_kept()
    {
        var shell = Machine("package.json\n");

        var dossier = await new StagingProof(shell, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        var steps = shell.Calls.Where(call => call.Contains("npm run test", StringComparison.Ordinal)).ToList();
        steps.Should().HaveCount(2);
        steps[0].Should().Contain("cd ~/work/base &&", "the base runs first, apart from the merge result");
        shell.Calls.Should().Contain(call => call.Contains("git clone --quiet repo base", StringComparison.Ordinal) && call.Contains("rev-parse origin/HEAD", StringComparison.Ordinal), "the base is a clone of its own, so git works in it as in the change");
        MissionEvidence.BaselineHeld(dossier.EvidenceDigests).Should().BeTrue();
        dossier.EvidenceDigests.Should().Contain($"baseline:commit={BaseSha}");
        dossier.Claim.Should().Contain("as its unchanged base does");
    }

    // ADR 0105: each try of a problem proved the same unchanged base again, 7 to 14 minutes each time; a base that passed is a fact of its commit, a base that failed may have been the network of a moment
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    public async Task A_base_that_passed_is_not_run_again_for_the_same_commit_and_one_that_failed_is(int baseExit, int baseRuns)
    {
        var shell = Machine("package.json\n", baseExit: baseExit);
        var proof = new StagingProof(shell, Options());

        _ = await proof.RunAsync(Mission(), _ => Task.CompletedTask, Ct);
        var again = await proof.RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        shell.Calls.Count(call => call.Contains("cd ~/work/base &&", StringComparison.Ordinal)).Should().Be(baseRuns);
        again.EvidenceDigests.Should().Contain($"baseline:commit={BaseSha}");
        MissionEvidence.BaselineHeld(again.EvidenceDigests).Should().Be(baseExit == 0, "what the base did is told the same way whether it ran in this try or an earlier one");
    }

    [Fact]
    public async Task A_base_that_passed_for_one_problem_is_run_again_for_another()
    {
        var shell = Machine("package.json\n");
        var proof = new StagingProof(shell, Options());

        _ = await proof.RunAsync(Mission(), _ => Task.CompletedTask, Ct);
        _ = await proof.RunAsync(Mission() with { ProblemId = "p2" }, _ => Task.CompletedTask, Ct);

        shell.Calls.Count(call => call.Contains("cd ~/work/base &&", StringComparison.Ordinal)).Should().Be(2, "another problem runs on a machine restored from a reference that may have changed");
    }

    [Fact]
    public async Task A_change_that_passes_where_its_base_failed_is_said_so_and_a_base_that_timed_out_failed()
    {
        var dossier = await new StagingProof(Machine("package.json\n", baseExit: 1), Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        dossier.Claim.Should().Contain("its unchanged base did not pass there and the change does");
        dossier.OpenPoints.Should().BeEmpty();
        MissionEvidence.BaselineHeld(["baseline:exit=timeout:sha256=00"]).Should().BeFalse();
        MissionEvidence.BaselineHeld(["node:exit=0:sha256=00"]).Should().BeNull("a proof that did not run the base says nothing of it");
    }

    [Theory]
    [InlineData(128, "fatal: not a git repository")]
    [InlineData(0, "no base line")]
    [InlineData(0, "BASE abc123")]
    public async Task A_base_that_cannot_be_prepared_is_refused_and_the_change_is_not_built(int exit, string output)
    {
        static bool IsPrepare(string script) => script.Contains("clone --quiet repo base", StringComparison.Ordinal);
        var machine = Machine("package.json\n");
        ShellResult Answer(string file, IReadOnlyList<string> arguments)
        {
            if (file == "ssh" && IsPrepare(arguments[^1]))
            {
                return new ShellResult(exit, output, TimedOut: false);
            }
            return machine.RunAsync(file, arguments, TimeSpan.Zero, Ct).Result;
        }
        var shell = new ScriptedShell(Answer);

        var refused = await new StagingProof(shell, Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        refused.Claim.Should().Contain("could not be prepared");
        refused.Complex.Should().BeTrue();
        MissionEvidence.BaselineHeld(refused.EvidenceDigests).Should().BeNull("a setup failure is not a base that fails");
        shell.Calls.Should().NotContain(call => call.Contains("cd ~/work/repo && docker run", StringComparison.Ordinal), "nothing is built when the base could not be prepared");
    }

    [Fact]
    public async Task A_base_with_nothing_to_build_is_not_run_and_the_change_goes_on_as_before()
    {
        var newProject = await new StagingProof(Machine("package.json\n", buildExit: 1, baseFiles: "README.md\n"), Options()).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

        MissionEvidence.BaselineHeld(newProject.EvidenceDigests).Should().BeNull("the base has nothing to build: its recipe is its own");
        newProject.Claim.Should().Contain("does NOT pass");
    }

    private sealed class Credential : IPushCredentialSource
    {
        public Task<PushCredentialResponse> PushCredentialAsync(string missionId, CancellationToken cancellationToken) =>
            Task.FromResult(new PushCredentialResponse(true, null, "the-token", DateTimeOffset.UtcNow.AddHours(1), ["contents:write"]));

        public Task ReleasePushCredentialAsync(string missionId, bool keepLatest, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_pull_request_that_does_not_pass_is_given_to_the_free_agent_and_one_that_changes_nothing_is_proved_again_on_the_machine_as_it_was_left(bool proofPassesAgain)
    {
        var folder = Path.Join(Path.GetTempPath(), $"orch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var dockerfile = Path.Join(folder, "Dockerfile");
            var token = Path.Join(folder, "token");
            await File.WriteAllTextAsync(dockerfile, "FROM node", Ct);
            await File.WriteAllTextAsync(token, "t", Ct);
            var options = Options();
            options.Repair = new RepairSettings { FreeDockerfileFile = dockerfile, TokenFile = token };
            var machine = Machine("package.json\n", buildExit: 1);
            // The machine answers the proof as before; what the agent's own scripts do (build its image, write its task, run it, ask the forge for its branch) succeeds and says nothing; the proof run again
            // after the agent (a clean tree of the same merge result) passes or not, as the test says
            var shell = new ScriptedShell((file, arguments) =>
            {
                var script = arguments[^1];
                if (file != "ssh")
                {
                    return Ok();
                }
                if (script.Contains("git reset -q --hard", StringComparison.Ordinal))
                {
                    return proofPassesAgain ? Ok("4 passing") : new ShellResult(1, "1 failing", TimedOut: false);
                }
                return new[] { "npm run test", "clone --quiet repo base", "git clone", "ls -1", "~/work/base", "git rev-parse HEAD" }.Any(mark => script.Contains(mark, StringComparison.Ordinal)) ? machine.RunAsync(file, arguments, TimeSpan.Zero, Ct).Result : Ok();
            });

            var dossier = await new StagingProof(shell, options, new ChangeProof(shell, options, new Credential())).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

            dossier.Branch.Should().BeNull("the agent pushed nothing: the pull request is proved again as it is");
            dossier.EvidenceDigests.Should().Contain("agent:changed-nothing;machine-kept").And.Contain(digest => digest.StartsWith("machine:running=", StringComparison.Ordinal), "what the agent left running is a fact for the controller");
            dossier.Claim.Should().Contain(proofPassesAgain ? "builds and its tests pass" : "does NOT pass");
            if (proofPassesAgain)
            {
                dossier.Claim.Should().Contain("left its services up");
            }
            shell.Calls.Count(call => call.Contains("npm run test", StringComparison.Ordinal)).Should().Be(3, "the base, the pull request, and the pull request again after the agent");
            var started = shell.Calls.FindIndex(call => call.Contains("--name orchestrarr-agent", StringComparison.Ordinal));
            started.Should().BeGreaterThan(-1, "the agent was started");
            shell.Calls.Skip(started).Should().NotContain(call => call.Contains("docker ps -aq | xargs -r docker rm -f", StringComparison.Ordinal), "the services that the agent started stay up for the proof");
            shell.Calls.FindIndex(call => call.Contains("git reset -q --hard", StringComparison.Ordinal)).Should().BeLessThan(started, "the agent starts from the merge result as git has it, not from what the failing build left");
            var again = shell.Calls.FindLastIndex(call => call.Contains("git reset -q --hard", StringComparison.Ordinal));
            again.Should().BeGreaterThan(started, "the proof again is made after the agent");
            shell.Calls[again].Should().Contain("git clean -fdxq", "in a tree cleaned of what the agent left there");
            dossier.EvidenceDigests.Should().Contain(digest => digest.StartsWith("initial-node:exit=1", StringComparison.Ordinal), "the first run stays in the audit");
            dossier.EvidenceDigests.Should().Contain("before:kind=node", "the recipe of the unchanged base is written before the agent works").And.Contain("agent:exit=0").And.Contain("change:none");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_pull_request_that_passes_and_was_sent_back_is_given_to_the_free_agent_with_the_remark()
    {
        var folder = Path.Join(Path.GetTempPath(), $"orch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var dockerfile = Path.Join(folder, "Dockerfile");
            var token = Path.Join(folder, "token");
            await File.WriteAllTextAsync(dockerfile, "FROM node", Ct);
            await File.WriteAllTextAsync(token, "t", Ct);
            var options = Options();
            options.Repair = new RepairSettings { FreeDockerfileFile = dockerfile, TokenFile = token };
            var machine = Machine("package.json\n");
            var written = new List<string>();
            var shell = new ScriptedShell((file, arguments) =>
            {
                var script = arguments[^1];
                if (file != "ssh")
                {
                    return Ok();
                }
                written.Add(script);
                return new[] { "npm run test", "clone --quiet repo base", "git clone", "ls -1", "~/work/base", "git rev-parse HEAD", "git reset -q --hard" }.Any(mark => script.Contains(mark, StringComparison.Ordinal)) ? machine.RunAsync(file, arguments, TimeSpan.Zero, Ct).Result : Ok();
            });
            var lines = new List<string>();

            var dossier = await new StagingProof(shell, options, new ChangeProof(shell, options, new Credential())).RunAsync(
                Mission() with { Rework = true, Remarks = "take the long-term release" }, line => { lines.Add(line); return Task.CompletedTask; }, Ct);

            written.Should().Contain(script => script.Contains("--name orchestrarr-agent", StringComparison.Ordinal), "a change that was sent back is worked, although its steps pass");
            lines.Should().Contain("The controller sent the change back: a free agent works on the staging machine");
            dossier.Claim.Should().Contain("builds and its tests pass", "the agent pushed nothing: what the controller reads is the pull request as it is, and what the agent said");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class RefusingCredential : IPushCredentialSource
    {
        public Task<PushCredentialResponse> PushCredentialAsync(string missionId, CancellationToken cancellationToken) =>
            Task.FromResult(new PushCredentialResponse(false, "the mission was stopped", null, null, []));

        public Task ReleasePushCredentialAsync(string missionId, bool keepLatest, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task A_pull_request_whose_agent_cannot_work_is_handed_over_failing_with_its_evidence_and_the_reason()
    {
        var folder = Path.Join(Path.GetTempPath(), $"orch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var dockerfile = Path.Join(folder, "Dockerfile");
            var token = Path.Join(folder, "token");
            await File.WriteAllTextAsync(dockerfile, "FROM node", Ct);
            await File.WriteAllTextAsync(token, "t", Ct);
            var options = Options();
            options.Repair = new RepairSettings { FreeDockerfileFile = dockerfile, TokenFile = token };
            var machine = Machine("package.json\n", buildExit: 1);
            var shell = new ScriptedShell((file, arguments) =>
                file == "ssh" && new[] { "npm run test", "clone --quiet repo base", "git clone", "ls -1", "~/work/base", "git rev-parse HEAD" }.Any(mark => arguments[^1].Contains(mark, StringComparison.Ordinal))
                    ? machine.RunAsync(file, arguments, TimeSpan.Zero, Ct).Result
                    : Ok());

            var dossier = await new StagingProof(shell, options, new ChangeProof(shell, options, new RefusingCredential())).RunAsync(Mission(), _ => Task.CompletedTask, Ct);

            dossier.Claim.Should().Contain("does NOT pass", "the failure of the checks is not lost behind the refusal of the agent's side");
            dossier.EvidenceDigests.Should().Contain("before:kind=node").And.Contain(digest => digest.StartsWith("node:exit=1", StringComparison.Ordinal));
            dossier.OpenPoints.Should().Contain(point => point.Contains("the mission was stopped", StringComparison.Ordinal), "the reason the agent did not work is an open point");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ADR 0119: a pull request (a bot's) that writes the version of an image of others is proved as an agent's change is
    [Theory]
    [InlineData("README.md\n")]
    [InlineData("package.json\n")]
    public async Task The_images_that_a_pull_request_writes_are_started_by_the_runner_and_only_one_seen_running_is_evidence(string files)
    {
        const string diff = "--- a/apps/a.yaml\n+++ b/apps/a.yaml\n@@ -3 +3 @@\n-  - image: example/browser:v1\n+  - image: example/browser:v2\n@@ -9 +9 @@\n-  - image: example/player:1.4\n+  - image: example/player:1.5\n";
        var shell = new ScriptedShell((_, arguments) =>
        {
            var script = arguments[^1];
            if (script.Contains("git diff -U0 \"$(git merge-base origin/HEAD pr)\" \"pr\"", StringComparison.Ordinal))
            {
                return Ok(diff);
            }
            if (script.Contains("docker run -d", StringComparison.Ordinal))
            {
                return script.Contains("example/browser:v2", StringComparison.Ordinal) ? Ok("IMAGE-STARTED\n") : new ShellResult(1, "exec format error", TimedOut: false);
            }
            return Step(script, files, () => Ok("4 passing"));
        });
        var lines = new List<string>();

        var dossier = await new StagingProof(shell, Options(lab: null)).RunAsync(Mission(), line => { lines.Add(line); return Task.CompletedTask; }, Ct);

        dossier.Commit.Should().Be(Head);
        dossier.EvidenceDigests.Should().Contain("image:started=example/browser:v2", "the runner saw it running");
        dossier.EvidenceDigests.Should().NotContain(digest => digest.Contains("example/player", StringComparison.Ordinal), "an image that does not stay up is not proved");
        lines.Should().Contain(line => line.Contains("example/player:1.5 did not start", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_images_that_a_change_writes_are_started_within_the_time_of_one_step_and_the_rest_is_said_untried()
    {
        const string diff = "+++ b/apps/a.yaml\n@@ -3 +3,2 @@\n+  - image: example/browser:v2\n+  - image: example/player:1.5\n";
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var evidence = new List<string>();
        var lines = new List<string>();
        Task<ShellResult> OnMachine(string script, TimeSpan _)
        {
            if (script.Contains("docker run -d", StringComparison.Ordinal))
            {
                // The first image takes the whole time of the step
                clock.Advance(TimeSpan.FromMinutes(15));
                return Task.FromResult(Ok("IMAGE-STARTED\n"));
            }
            return Task.FromResult(Ok(diff));
        }

        var said = await WrittenImages.StartAsync(OnMachine, "a", "b", TimeSpan.FromMinutes(15), evidence, line => { lines.Add(line); return Task.CompletedTask; }, clock);

        evidence.Should().Equal("image:started=example/browser:v2");
        lines.Should().Contain(line => line.Contains("example/player:1.5 and the images after it were not tried", StringComparison.Ordinal));
        said.Should().Contain("of the 2 image(s) it writes, the runner tried 1");
    }

    // What `git grep` prints for the Terraform files of a commit: each line with the commit and its path
    private static string TerraformOf(string commit, string browser, string folder = "terraform") =>
        string.Join('\n', new[]
        {
            $"{folder}/main.tf:module \"browser\" {{", $"{folder}/main.tf:  image = \"example/browser\"", $"{folder}/main.tf:  tag   = var.image_tags.browser", $"{folder}/main.tf:}}",
            $"{folder}/main.tf:module \"player\" {{", $"{folder}/main.tf:  image = \"example/player\"", $"{folder}/main.tf:  tag   = var.image_tags.player", $"{folder}/main.tf:}}",
            $"{folder}/variables.tf:variable \"image_tags\" {{", $"{folder}/variables.tf:  default = {{", $"{folder}/variables.tf:    browser = \"{browser}\"", $"{folder}/variables.tf:    player  = \"1.5\"", $"{folder}/variables.tf:  }}", $"{folder}/variables.tf:}}",
        }.Select(line => $"{commit}:{line}")) + "\n";

    private const string TerraformDiff = "+++ b/terraform/variables.tf\n@@ -3 +3 @@\n+    browser = \"v2\"\n";

    private static async Task<(List<string> Evidence, List<string> Scripts, string Said)> StartTerraformAsync(Func<string, ShellResult?> grep, string diff = TerraformDiff)
    {
        var evidence = new List<string>();
        var scripts = new List<string>();
        Task<ShellResult> OnMachine(string script, TimeSpan _)
        {
            scripts.Add(script);
            if (script.Contains("docker run -d", StringComparison.Ordinal))
            {
                return Task.FromResult(Ok("IMAGE-STARTED\n"));
            }
            return Task.FromResult(script.Contains("git grep", StringComparison.Ordinal) ? grep(script) ?? Ok(string.Empty) : Ok(diff));
        }

        var said = await WrittenImages.StartAsync(OnMachine, "before", "after", TimeSpan.FromMinutes(15), evidence, _ => Task.CompletedTask);
        return (evidence, scripts, said);
    }

    [Fact]
    public async Task The_images_whose_version_a_Terraform_variable_holds_are_started_when_the_change_writes_them()
    {
        var (evidence, scripts, said) = await StartTerraformAsync(script => Ok(script.Contains("before", StringComparison.Ordinal) ? TerraformOf("c1", "v1") : TerraformOf("c2", "v2")));

        evidence.Should().Equal(["image:started=example/browser:v2"], "the image that the change does not touch is not started again");
        scripts.Where(script => script.Contains("docker run -d", StringComparison.Ordinal)).Should().ContainSingle().Which.Should().Contain("'example/browser:v2'");
        said.Should().Contain("of the 1 image(s) it writes");
    }

    [Fact]
    public async Task A_change_that_touches_no_Terraform_file_reads_none()
    {
        var (evidence, scripts, _) = await StartTerraformAsync(_ => Ok(TerraformOf("c2", "v2")), "+++ b/apps/a.yaml\n@@ -3 +3 @@\n+  - image: example/browser:v2\n");

        scripts.Should().NotContain(script => script.Contains("git grep", StringComparison.Ordinal));
        evidence.Should().Equal("image:started=example/browser:v2");
    }

    [Fact]
    public async Task An_end_that_cannot_be_read_starts_no_image_of_Terraform_and_it_is_said()
    {
        // With no "before", every image of "after" would look written by the change
        var (evidence, scripts, said) = await StartTerraformAsync(script => script.Contains("before", StringComparison.Ordinal) ? new ShellResult(128, "fatal: bad revision", false) : Ok(TerraformOf("c2", "v2")));

        scripts.Should().NotContain(script => script.Contains("docker run -d", StringComparison.Ordinal));
        evidence.Should().BeEmpty();
        said.Should().Contain("could not be read whole");
    }

    [Fact]
    public async Task A_variable_is_read_with_the_files_of_its_own_folder_only()
    {
        // Another module names its variable alike with another default: it does not change what the first folder writes
        var (evidence, _, _) = await StartTerraformAsync(script => Ok(script.Contains("before", StringComparison.Ordinal)
            ? TerraformOf("c1", "v1")
            : TerraformOf("c2", "v2") + "c2:zz/modules/other/variables.tf:variable \"image_tags\" {\nc2:zz/modules/other/variables.tf:  default = {\nc2:zz/modules/other/variables.tf:    browser = \"v9\"\nc2:zz/modules/other/variables.tf:  }\nc2:zz/modules/other/variables.tf:}\n"));

        evidence.Should().Equal("image:started=example/browser:v2");
    }
}
