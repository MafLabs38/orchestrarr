using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

/// <summary>The policy judges what the forge says a branch holds, never what a machine says of it.</summary>
public sealed class ChangePolicyTests
{
    private const string Base = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static BranchFile File(string path, string status = "modified", int changes = 2, string? patch = "@@ -1 +1 @@\n-a\n+b") => new(path, status, changes, patch);

    private static BranchChange Change(params BranchFile[] files) => new(Base, 0, 1, files, true);

    private const string NewWorkflow = ".github/workflows/ci.yml";

    [Theory]
    [InlineData(".github/workflows/ci.yml")]
    [InlineData(".github/workflows/ci.yaml")]
    [InlineData(".eslintrc.json")]
    [InlineData("ruff.toml")]
    public void Creating_a_pipeline_may_carry_a_new_workflow_and_the_configuration_of_a_linter(string path)
    {
        var workflow = "@@ -0,0 +1,9 @@\n+name: ci\n+on:\n+  pull_request:\n+  push:\n+    branches: [develop]\n+permissions:\n+  contents: read\n+jobs:\n+  check:\n+    runs-on: ubuntu-24.04";

        var text = "name: ci\non:\n  pull_request:\npermissions:\n  contents: read\njobs:\n  check:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: npm test\n";
        var after = new Dictionary<string, string?> { [path] = text };

        ChangePolicy.Refusal(Change(File(path, "added", patch: workflow)), before: new Dictionary<string, string?>(), after: after, newFilesOnly: PipelineChanges.NewPipelinePaths).Should().BeNull();
    }

    [Theory]
    [InlineData("src/server.js", "added")]
    [InlineData("package.json", "modified")]
    [InlineData("eslint.config.js", "added")]
    [InlineData(".eslintrc.js", "added")]
    [InlineData(".github/workflows/ci.yml", "modified")]
    [InlineData(".github/dependabot.yml", "added")]
    [InlineData("scripts/deploy.sh", "added")]
    public void Creating_a_pipeline_carries_nothing_else_and_changes_nothing_that_exists(string path, string status)
    {
        // CASE-17: new files only, where a pipeline lives; the code, a test, a dependency, an existing file are never touched by it
        ChangePolicy.Refusal(Change(File(path, status)), newFilesOnly: PipelineChanges.NewPipelinePaths).Should().Contain("creating a pipeline carries new files only");
    }

    [Fact]
    public void A_new_workflow_that_carries_one_more_file_is_refused_for_that_file()
    {
        var workflow = "@@ -0,0 +1,3 @@\n+name: ci\n+permissions:\n+  contents: read";

        var text = "name: ci\non:\n  pull_request:\npermissions:\n  contents: read\njobs:\n  check:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: npm test\n";
        var after = new Dictionary<string, string?> { [NewWorkflow] = text };

        ChangePolicy.Refusal(Change(File(NewWorkflow, "added", patch: workflow), File("greeting.js")), before: new Dictionary<string, string?>(), after: after, newFilesOnly: PipelineChanges.NewPipelinePaths).Should().Contain("greeting.js");
    }

    [Fact]
    public void A_pipeline_that_is_created_and_was_not_read_after_the_change_is_refused_at_once()
    {
        ChangePolicy.Refusal(Change(File(NewWorkflow, "added", patch: "@@ -0,0 +1 @@\n+name: ci")), before: new Dictionary<string, string?>(), after: new Dictionary<string, string?>(), newFilesOnly: PipelineChanges.NewPipelinePaths).Should().Contain("was not read");
    }

    [Theory]
    [InlineData("name: ci\non:\n  pull_request:\njobs:\n  check:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: npm test\n", "does not say what its token may do")]
    [InlineData("name: ci\non:\n  pull_request:\npermissions:\n  contents: write\njobs:\n  check:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: npm test\n", "more than reading")]
    [InlineData("name: ci\non:\n  pull_request:\npermissions:\n  contents: read\njobs:\n  check:\n    runs-on: ubuntu-24.04\n    permissions:\n      id-token: write\n    steps:\n      - run: npm test\n", "more than reading")]
    [InlineData("name: ci\non:\n  issues:\npermissions:\n  contents: read\njobs:\n  check:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: npm test\n", "pull requests and pushes only")]
    [InlineData("name: ci\non:\n  schedule:\n    - cron: '0 3 * * *'\npermissions:\n  contents: read\njobs:\n  check:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: npm test\n", "pull requests and pushes only")]
    [InlineData("name: ci\non:\n  pull_request:\npermissions: write-all\njobs:\n  check:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: npm test\n", "more than reading")]
    [InlineData("name: ci\non:\n  pull_request:\npermissions: write\njobs:\n  check:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: npm test\n", "more than reading")]
    [InlineData("name: ci\non:\n  pull_request_target:\npermissions:\n  contents: read\njobs:\n  check:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: npm test\n", "pull requests and pushes only")]
    [InlineData("name: ci\non:\n  workflow_run:\n    workflows: [other]\npermissions:\n  contents: read\njobs:\n  check:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: npm test\n", "pull requests and pushes only")]
    public void A_pipeline_that_is_created_says_that_its_token_reads_only_and_runs_on_pull_requests_and_pushes_only(string text, string reason)
    {
        var after = new Dictionary<string, string?> { [NewWorkflow] = text };

        ChangePolicy.Refusal(Change(File(NewWorkflow, "added", patch: "@@ -0,0 +1 @@\n+name: ci")), before: new Dictionary<string, string?>(), after: after, newFilesOnly: PipelineChanges.NewPipelinePaths).Should().Contain(reason);
    }

    [Fact]
    public void A_workflow_written_in_another_case_is_not_one_the_forge_reads_and_is_refused()
    {
        ChangePolicy.Refusal(Change(File(".github/workflows/ci.YML", "added")), newFilesOnly: PipelineChanges.NewPipelinePaths).Should().NotBeNull();
    }

    [Fact]
    public void Any_other_operation_reads_its_change_as_before()
    {
        ChangePolicy.Refusal(Change(File("package.json"))).Should().BeNull();
    }

    [Fact]
    public void A_pipeline_that_is_created_is_read_like_any_other_and_never_weakens_what_a_workflow_may_do()
    {
        // A workflow that is new has no text before (RepairBase.WorkflowsAsync puts no key for it)
        var before = new Dictionary<string, string?>();
        var patch = "@@ -0,0 +1 @@\n+name: ci";
        var risky = new Dictionary<string, string?> { [NewWorkflow] = "name: ci\non:\n  pull_request_target:\npermissions:\n  contents: read\njobs:\n  check:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: echo hi\n" };
        var plain = new Dictionary<string, string?> { [NewWorkflow] = "name: ci\non:\n  pull_request:\npermissions:\n  contents: read\njobs:\n  check:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: npm test\n" };

        ChangePolicy.Refusal(Change(File(NewWorkflow, "added", patch: patch)), before: before, after: risky, newFilesOnly: PipelineChanges.NewPipelinePaths).Should().Contain("pull_request_target", "a trigger that runs with the base's credentials is refused in a new workflow as in a changed one");
        ChangePolicy.Refusal(Change(File(NewWorkflow, "added", patch: patch)), before: before, after: plain, newFilesOnly: PipelineChanges.NewPipelinePaths).Should().BeNull("a plain workflow passes");
    }

    [Theory]
    [InlineData("package.json")]
    [InlineData("package-lock.json")]
    [InlineData("requirements.txt")]
    [InlineData("src/server.js")]
    [InlineData("test/server.test.js")]
    [InlineData("tests/new_test.py")]
    public void What_a_developer_would_change_to_solve_a_problem_may_be_integrated_the_dependencies_the_tests_and_the_build_included(string path)
    {
        ChangePolicy.Refusal(Change(File(path))).Should().BeNull();
    }

    [Theory]
    [InlineData("deploy/.env")]
    [InlineData("secrets/db.txt")]
    [InlineData("config/server.key")]
    [InlineData("CLAUDE.md")]
    [InlineData(".claude/settings.json")]
    [InlineData(".git/config")]
    [InlineData(".npmrc")]
    [InlineData("nuget.config")]
    [InlineData("web/.pnpmfile.cjs")]
    [InlineData(".cargo/config.toml")]
    [InlineData("frontend/.yarnrc.yml")]
    [InlineData("pip.conf")]
    [InlineData(".gitattributes")]
    [InlineData(".pypirc")]
    [InlineData(".netrc")]
    [InlineData(".yarnrc")]
    [InlineData(".mcp.json")]
    [InlineData("AGENTS.md")]
    [InlineData(".cursorrules")]
    [InlineData(".cursor/rules.md")]
    [InlineData("CLAUDE.local.md")]
    [InlineData("keys/server.pem")]
    [InlineData("keys/store.p12")]
    [InlineData("keys/store.pfx")]
    [InlineData("home/id_rsa")]
    [InlineData("home/id_ed25519.pub")]
    [InlineData("config/app.enc.yaml")]
    [InlineData("config/credentials.json")]
    [InlineData(".gitmodules")]
    public void Never_the_files_that_hold_a_secret_the_metadata_of_the_repository_or_the_files_that_instruct_an_agent(string path)
    {
        ChangePolicy.Refusal(Change(File(path))).Should().Contain("protected");
    }

    [Theory]
    [InlineData(".github/workflows/ci.yml")]
    [InlineData(".gitlab-ci.yml")]
    [InlineData("Jenkinsfile")]
    public void A_pipeline_is_maintenance_like_any_other_file_and_may_be_changed(string path)
    {
        ChangePolicy.IsProtected(path).Should().BeFalse("changing a pipeline is maintenance (the maintainer, 2026-11-26, ADR 0055)");
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("a b.txt")]
    [InlineData("quote'.txt")]
    public void A_path_that_is_not_plain_is_refused_not_escaped(string path)
    {
        ChangePolicy.Refusal(Change(File(path))).Should().Contain("not one that a change may carry");
    }

    [Fact]
    public void A_file_that_is_copied_is_not_a_change_that_is_carried()
    {
        ChangePolicy.Refusal(Change(File("src/a.js", "copied"))).Should().Contain("added, modified, removed or renamed");
    }

    [Fact]
    public void A_deletion_is_carried_even_when_the_forge_shows_no_patch_for_it()
    {
        ChangePolicy.Refusal(Change(File("src/wrapper.js", "removed", changes: 40, patch: "@@ -1,2 +0,0 @@\n-a\n-b"))).Should().BeNull();
        ChangePolicy.Refusal(Change(File("src/big.js", "removed", changes: 40_000, patch: null))).Should().BeNull("what is taken away adds nothing that has to be read");
    }

    [Theory]
    [InlineData(".env")]
    [InlineData("CLAUDE.md")]
    [InlineData(".npmrc")]
    public void The_deletion_of_a_protected_file_is_still_refused(string path)
    {
        ChangePolicy.Refusal(Change(File(path, "removed"))).Should().Contain("protected");
    }

    [Fact]
    public void A_deleted_pipeline_is_a_weakened_one_and_is_refused()
    {
        ChangePolicy.Refusal(Change(File(".github/workflows/ci.yml", "removed"))).Should().Contain("could not be read at the commit");
    }

    [Fact]
    public void A_pipeline_is_not_taken_away_by_moving_it()
    {
        var moved = new BranchFile("ci.yml.old", "renamed", 0, null, ".github/workflows/ci.yml");
        ChangePolicy.Refusal(Change(moved)).Should().Contain("is moved to").And.Contain("never taken away");
        ChangePolicy.Refusal(Change(moved with { Path = "docs/ci.yml", PreviousPath = ".circleci/config.yml" })).Should().Contain("is moved to");
    }

    [Fact]
    public void The_lines_of_a_deletion_are_not_counted_in_what_the_controller_reads_and_not_shown()
    {
        var big = string.Join('\n', Enumerable.Range(0, 2_000).Select(index => $"-line {index} of a module that goes away"));
        var change = Change(File("src/old-module.js", "removed", 2_000, $"@@ -1,2000 +0,0 @@\n{big}"), File("src/a.js"));

        ChangePolicy.Refusal(change).Should().BeNull("a module that is deleted does not have to be read in full");
        ChangePolicy.Reading(change).Should().Contain("src/old-module.js (removed, 2000 lines)").And.NotContain("line 7 of a module").And.Contain("+b");
    }

    [Fact]
    public void A_deletion_counts_in_the_files_the_controller_must_list()
    {
        var many = Enumerable.Range(0, ChangePolicy.MaxFiles).Select(index => File($"test/{new string('d', 120)}/t{index}.js", "removed", 3, "@@ -1 +0,0 @@\n-a")).ToArray();

        ChangePolicy.Refusal(Change(many)).Should().Contain("too large for the controller to read", "it could not see which tests went");
    }

    [Fact]
    public void A_rename_is_read_at_both_paths()
    {
        var moved = new BranchFile("src/new.js", "renamed", 0, null, "src/old.js");
        ChangePolicy.Refusal(Change(moved)).Should().BeNull("a rename that changes no line has no patch");
        ChangePolicy.Refusal(Change(moved with { Changes = 3, Patch = "@@ -1 +1 @@\n-a\n+b" })).Should().BeNull();
        ChangePolicy.Refusal(Change(moved with { PreviousPath = ".env" })).Should().Contain("not one that a change may carry", "a secret is not moved to a plain name");
        ChangePolicy.Refusal(Change(moved with { PreviousPath = null })).Should().Contain("did not say from where");
        ChangePolicy.Refusal(Change(moved with { Path = ".env" })).Should().Contain("protected", "a plain file is not moved onto a protected name");
        ChangePolicy.Refusal(Change(moved), ["src/old*"]).Should().Contain("not one that a change may carry", "the frame of the mission reads the old path too");
        ChangePolicy.Refusal(Change(moved with { Changes = 3, Patch = null })).Should().Contain("too big, or is not text", "a rename that changes lines needs its patch");
    }

    [Fact]
    public void The_controller_reads_where_a_file_came_from()
    {
        ChangePolicy.Reading(Change(new BranchFile("src/new.js", "renamed", 0, null, "src/old.js"), File("src/gone.js", "removed", 5, "@@ -1 +0,0 @@\n-a")))
            .Should().Contain("src/new.js (renamed from src/old.js, 0 lines)").And.Contain("src/gone.js (removed, 5 lines)");
    }

    [Fact]
    public void The_frame_of_the_mission_adds_to_the_policy()
    {
        ChangePolicy.Refusal(Change(File("infra/prod.tf")), ["infra/**"]).Should().Contain("forbidden by the frame");
    }

    [Fact]
    public void The_count_and_the_completeness_of_the_list_are_bounded()
    {
        ChangePolicy.Refusal(Change()).Should().Contain("between 1 and");
        ChangePolicy.Refusal(Change([.. Enumerable.Range(0, ChangePolicy.MaxFiles + 1).Select(index => File($"f{index}.txt"))])).Should().Contain("between 1 and");
        ChangePolicy.Refusal(Change(File("a.txt")) with { FilesComplete = false }).Should().Contain("between 1 and");
    }

    [Fact]
    public void A_branch_that_does_not_contain_the_default_branch_is_not_integrated_the_agent_rebases_it()
    {
        ChangePolicy.Refusal(Change(File("a.txt")) with { BehindBy = 3 }).Should().Contain("moved").And.Contain("rebase", "the refusal tells the agent what to do: what is proved is the tree that will be merged (ADR 0080)");
    }

    [Fact]
    public void A_file_that_the_forge_could_not_show_is_not_integrated_a_lock_file_included()
    {
        ChangePolicy.Refusal(Change(File("logo.png", "added", 0, null))).Should().Contain("too big, or is not text");
        ChangePolicy.Refusal(Change(File("empty.txt", "added", 0, null))).Should().Contain("too big, or is not text");
        ChangePolicy.Refusal(Change(File("data.bin", "added", 40, null))).Should().Contain("too big, or is not text");
        ChangePolicy.Refusal(Change(File("package-lock.json", "modified", 5000, null))).Should().Contain("too big, or is not text", "nobody could read it");
        ChangePolicy.Refusal(Change(File("big.txt", "modified", 1, new string('x', ChangePolicy.MaxFilePatch + 1)))).Should().Contain("too big");
    }

    [Theory]
    [InlineData("package-lock.json")]
    [InlineData("frontend/yarn.lock")]
    [InlineData("pnpm-lock.yaml")]
    public void A_lock_file_may_only_name_registries_where_it_says_that_a_package_comes_from(string lockFile)
    {
        const string good = "@@\n+      \"resolved\": \"https://registry.npmjs.org/lodash/-/lodash-4.18.1.tgz\",\n+      \"funding\": { \"url\": \"https://github.com/sponsors/x\" }";
        ChangePolicy.Refusal(Change(File(lockFile, "modified", 3, good))).Should().BeNull("a funding link is not where a package is fetched from");
        ChangePolicy.Refusal(Change(File(lockFile, "modified", 3, "@@\n+      \"resolved\": \"https://evil.example/lodash.tgz\","))).Should().Contain("evil.example");
        ChangePolicy.Refusal(Change(File(lockFile, "modified", 3, "@@\n+      \"resolved\": \"git+ssh://git@github.com/someone/lodash.git#abc\","))).Should().Contain("github.com");
        ChangePolicy.Refusal(Change(File(lockFile, "modified", 3, "@@\n-      \"resolved\": \"https://evil.example/old.tgz\",\n+      \"resolved\": \"https://registry.npmjs.org/a/-/a-1.tgz\","))).Should().BeNull("a line that is removed is not where anything comes from now");
    }

    [Theory]
    [InlineData("@@\n+source = \"registry+https://github.com/rust-lang/crates.io-index\"")]
    [InlineData("@@\n+ \"serde 1.0.0 (registry+https://github.com/rust-lang/crates.io-index)\",")]
    public void The_address_under_which_cargo_names_crates_io_is_the_registry(string patch)
    {
        ChangePolicy.Refusal(Change(File("Cargo.lock", "modified", 1, patch))).Should().BeNull();
    }

    [Theory]
    [InlineData("Cargo.lock", "@@\n+source = \"registry+https://github.com/rust-lang/crates.io-index-mirror\"")]
    [InlineData("Cargo.lock", "@@\n+source = \"git+https://github.com/rust-lang/crates.io-index\"")]
    [InlineData("poetry.lock", "@@\n+url = \"registry+https://github.com/rust-lang/crates.io-index\"")]
    public void No_other_address_of_github_passes_for_crates_io(string path, string patch)
    {
        ChangePolicy.Refusal(Change(File(path, "modified", 1, patch))).Should().Contain("github.com");
    }

    [Theory]
    [InlineData("Cargo.lock", "@@\n+source = \"git+https://evil.example/crate#abc\"")]
    [InlineData("poetry.lock", "@@\n+url = \"https://evil.example/pkg.whl\"")]
    [InlineData("package-lock.json", "@@\n+      \"resolved\": \"https://registry.npmjs.org.evil.example/a.tgz\",")]
    [InlineData("pnpm-lock.yaml", "@@\n+      tarball: https://evil.example/a.tgz")]
    [InlineData("yarn.lock", "@@\n+  resolution: \"lodash@https://evil.example/lodash.tgz\"")]
    [InlineData("package-lock.json", "@@\n+      \"resolved\": \"https://user@evil.example:8443/a.tgz\",")]
    public void A_lock_file_of_any_ecosystem_that_adds_an_address_that_is_not_a_registry_is_refused(string lockFile, string patch)
    {
        ChangePolicy.Refusal(Change(File(lockFile, "added", 3, patch))).Should().Contain("not a registry");
    }

    [Fact]
    public void The_largest_change_that_the_policy_accepts_is_read_in_full_within_the_bound_of_the_controller()
    {
        // A list of files just under its bound (long paths, a lock file or two) and changed lines just under theirs
        var files = Enumerable.Range(0, 200).Select(index => File($"src/{new string('p', 100)}/f{index}.js", "modified", 1, "@@\n+" + new string('x', 290))).ToList();
        files.Add(File("package-lock.json", "modified", 1, "@@\n+\"resolved\": \"https://registry.npmjs.org/a/-/a-1.0.0.tgz\""));
        var change = Change([.. files]);

        ChangePolicy.Refusal(change).Should().BeNull();
        var reading = ChangePolicy.Reading(change);
        reading.Length.Should().BeLessThanOrEqualTo(ChangePolicy.MaxReadingCharacters);
        reading.Should().NotContain("[CUT");
    }

    [Fact]
    public void The_observations_of_the_largest_change_are_counted_in_the_bound_of_the_controllers_reading()
    {
        // The same change, and the most that the control plane may say of it: twenty facts of two hundred characters and the line that counts the rest
        var files = Enumerable.Range(0, 200).Select(index => File($"src/{new string('p', 100)}/f{index}.js", "modified", 1, "@@\n+" + new string('x', 290))).ToList();
        var change = Change([.. files]);
        var observations = Enumerable.Range(0, 20).Select(_ => new string('o', 200)).Append("and 5 more").ToList();

        var reading = ChangePolicy.Reading(change, observations: observations);

        reading.Length.Should().BeLessThanOrEqualTo(ChangePolicy.MaxReadingCharacters);
        reading.Should().Contain("Observed by the control plane");
    }

    [Fact]
    public void A_change_that_the_controller_could_not_read_in_full_is_refused_so_that_it_is_made_smaller()
    {
        var wide = Enumerable.Range(0, ChangePolicy.MaxFiles).Select(index => File($"src/{new string('w', 120)}/f{index}.js")).ToArray();
        var long_ = File("src/big.js", "modified", 1, "@@\n" + string.Join('\n', Enumerable.Range(0, 2000).Select(line => $"+{new string('x', 40)}{line}")));

        ChangePolicy.Refusal(Change(wide)).Should().Contain("too large for the controller");
        ChangePolicy.Refusal(Change(long_)).Should().Contain("too large for the controller");
        ChangePolicy.Refusal(Change([.. Enumerable.Range(0, ChangePolicy.MaxFiles).Select(index => File($"src/f{index}.js"))])).Should().BeNull("files up to the ceiling are read in full");
    }

    [Fact]
    public void A_generated_file_is_one_that_a_tool_writes_by_its_name_not_by_the_end_of_it()
    {
        ChangePolicy.IsGenerated("package-lock.json").Should().BeTrue();
        ChangePolicy.IsGenerated("a/b/poetry.lock").Should().BeTrue();
        ChangePolicy.IsGenerated("notapackage-lock.json").Should().BeFalse();
        ChangePolicy.IsGenerated("src/unlock.json").Should().BeFalse();
    }

    [Fact]
    public void The_total_size_of_the_patches_is_bounded()
    {
        var files = Enumerable.Range(0, 8).Select(index => File($"f{index}.txt", "modified", 1, new string('x', 600_000))).ToArray();

        ChangePolicy.Refusal(Change(files)).Should().Contain("too big");
    }

    [Fact]
    public void The_controller_reads_the_size_of_every_file_and_the_lines_of_those_that_a_tool_did_not_write_and_a_cut_is_said()
    {
        var reading = ChangePolicy.Reading(Change(
            File("package.json", patch: "@@ -1 +1 @@\n-\"lodash\": \"4.17.4\"\n+\"lodash\": \"4.18.1\""),
            File("package-lock.json", "modified", 900, "@@\n-x\n+y")));

        reading.Should().Contain("package.json (modified, 2 lines)").And.Contain("package-lock.json").And.Contain("\"lodash\": \"4.18.1\"").And.Contain("Generated files changed too (their lines are not shown, the control plane checked that every address in them is a registry): package-lock.json");
        reading.Should().NotContain("[CUT");
        ChangePolicy.Reading(Change([.. Enumerable.Range(0, ChangePolicy.MaxFiles + 1).Select(index => File($"f{index}.txt"))])).Should().Contain("[CUT: the rest is not shown]");
    }

    [Fact]
    public void A_floor_path_of_the_frame_that_this_policy_does_not_name_is_refused_too()
    {
        ChangePolicy.IsProtected("CODEOWNERS").Should().BeTrue();
        ChangePolicy.IsProtected("src/server.js").Should().BeFalse();
    }
}

public sealed class AgentBranchTests
{
    [Theory]
    [InlineData("p-4afd49f588f8", "agent/p-4afd49f588f8-")]
    [InlineData("P_X/../y", "agent/p-x-y-")]
    [InlineData("-lead", "agent/lead-")]
    [InlineData("!!!", "agent/p-")]
    public void A_branch_is_named_after_its_problem_made_plain(string problemId, string prefix)
    {
        AgentBranch.PrefixOf(problemId).Should().Be(prefix);
        AgentBranch.IsName(AgentBranch.Create(problemId, "1a2b3c")).Should().BeTrue();
    }

    [Fact]
    public void Even_a_very_long_problem_gives_a_name_that_the_gateway_accepts_and_a_branch_belongs_to_one_problem_only()
    {
        var name = AgentBranch.Create(new string('x', 200), "1a2b3c");

        AgentBranch.IsName(name).Should().BeTrue();
        AgentBranch.Belongs(name, new string('x', 200)).Should().BeTrue();
        AgentBranch.Belongs(AgentBranch.Create("p-1", "aaaaaa"), "p-2").Should().BeFalse("another problem's branch is not audited for this one");
        AgentBranch.IsName("main").Should().BeFalse();
        AgentBranch.IsName("agent/../x").Should().BeFalse();
        AgentBranch.IsName(null).Should().BeFalse();
    }
}
