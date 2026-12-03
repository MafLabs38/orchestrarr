using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

/// <summary>Only an operation about the pipeline may touch it, and nothing ever weakens it (ADR 0055): read by the frame of the missions, by the policy of the free agent's changes and by the policy of the repairs.</summary>
public sealed class PipelineChangesTests
{
    private static PlanEntry Entry(string kind, string? nature = null) =>
        new("p", "app", "x", "x", ["o/r"], World.Release, new MissionBudget(30, 3, 50), new Validation("alice", null), DateTimeOffset.UnixEpoch,
            Brief: new ProblemBrief(kind, "o/r", "d", true, Nature: nature));

    [Theory]
    [InlineData("FailingCi", null, true)]
    [InlineData("NoPipeline", "MissingPipeline", true)]
    [InlineData("DependencyUpdate", "PipelineToolUpdate", true)]
    [InlineData("ImageUpdate", "BaseImageUpdate", true)]
    [InlineData("DependencyUpdate", "LibraryUpdate", false)]
    [InlineData("DependencyAlert", "SecurityAlert", false)]
    [InlineData("ImageUpdate", "ImageBehind", false)]
    public void Only_an_operation_about_the_pipeline_has_the_pipelines_out_of_its_frame(string kind, string? nature, bool may)
    {
        PipelineChanges.MayChange(Entry(kind, nature)).Should().Be(may);
        PipelineChanges.ForbiddenFor(Entry(kind, nature)).Should().HaveCount(may ? 0 : PipelineChanges.Paths.Count);
    }

    [Fact]
    public void An_operation_with_no_brief_may_not_touch_the_pipelines() =>
        PipelineChanges.MayChange(Entry("FailingCi") with { Brief = null }).Should().BeFalse();

    [Theory]
    [InlineData(".github/workflows/ci.yml")]
    [InlineData("services/api/.github/workflows/ci.yml")]
    [InlineData(".gitlab-ci.yml")]
    [InlineData(".forgejo/workflows/build.yaml")]
    [InlineData(".woodpecker/test.yml")]
    [InlineData("Jenkinsfile")]
    [InlineData("azure-pipelines.yml")]
    public void The_pipeline_files_of_every_forge_are_known(string path) =>
        PipelineChanges.IsPipeline(path).Should().BeTrue();

    private const string Workflow = "on: push\njobs:\n  test:\n    runs-on: ubuntu-latest\n    steps:\n      - run: npm test\n";

    private const string WorkflowPath = ".github/workflows/ci.yml";

    // The one text net: what only the text of a step says. The structure (a step that cannot fail, a job switched off, a wider token, a trigger with the base's credentials, a step taken out) is the YAML comparison's, tested in WorkflowStructureTests
    [Theory]
    [InlineData("      - run: npm test || true")]
    [InlineData("      - run: exit 0")]
    [InlineData("          TOKEN: ${{ secrets.DEPLOY_TOKEN }}")]
    [InlineData("    secrets: inherit")]
    [InlineData("          ALL: ${{ toJSON(secrets) }}")]
    [InlineData("          X: ${{ secrets['DEPLOY'] }}")]
    [InlineData("          set +e")]
    public void A_line_that_only_the_text_of_a_step_says_weakens_a_pipeline_and_is_refused(string line) =>
        PipelineChanges.Guard(WorkflowPath, Workflow, Workflow, [line]).Should().NotBeNull().And.Contain("weakens the pipeline");

    [Theory]
    [InlineData("        node-version: 22")]
    [InlineData("      - uses: actions/setup-node@v5")]
    [InlineData("      - run: npm ci && npm test")]
    public void A_line_that_maintains_a_pipeline_passes(string line) =>
        PipelineChanges.Guard(WorkflowPath, Workflow, Workflow, [line]).Should().BeNull();

    [Theory]
    [InlineData(".gitlab-ci.yml")]
    [InlineData("Jenkinsfile")]
    [InlineData(".circleci/config.yml")]
    [InlineData("services/api/.github/workflows/ci.yml")]
    public void A_pipeline_file_that_is_not_a_github_workflow_is_never_changed_by_either_policy(string path)
    {
        var change = new BranchChange("c0ffee", 0, 1, [new BranchFile(path, "modified", 2, "@@ -1,1 +1,1 @@\n-a\n+b")], FilesComplete: true);

        ChangePolicy.Refusal(change).Should().Contain("not a GitHub workflow");
        RepairPolicy.Refusal([new PatchedFile(path, "b\n")], before: new Dictionary<string, string?> { [path] = "a\n" }).Should().Contain("not a GitHub workflow");
    }

    [Fact]
    public void A_change_of_the_free_agent_is_read_as_a_workflow_before_and_after_and_one_that_was_not_read_is_refused()
    {
        static BranchChange Change(string now) => new("c0ffee", 0, 1, [new BranchFile(WorkflowPath, "modified", 2, $"@@ -5,1 +5,1 @@\n-      - run: npm test\n+      - run: {now}")], FilesComplete: true);
        static Dictionary<string, string?> Text(string now) => new() { [WorkflowPath] = Workflow.Replace("npm test", now, StringComparison.Ordinal) };
        var before = new Dictionary<string, string?> { [WorkflowPath] = Workflow };

        ChangePolicy.Refusal(Change("npm test || true"), before: before, after: Text("npm test || true")).Should().Contain("weakens the pipeline");
        ChangePolicy.Refusal(Change("npm test -- --seed 1"), before: before, after: Text("npm test -- --seed 1")).Should().BeNull();
        ChangePolicy.Refusal(Change("npm test -- --seed 1"), before: before).Should().Contain("could not be read at the commit");
        ChangePolicy.Refusal(Change("npm test -- --seed 1"), before: before, after: new Dictionary<string, string?> { [WorkflowPath] = null }).Should().Contain("could not be read at the commit");
    }

    [Fact]
    public void A_change_that_touches_a_pipeline_outside_its_frame_is_refused_even_when_it_does_not_weaken_it()
    {
        var change = new BranchChange("c0ffee", 0, 1, [new BranchFile(WorkflowPath, "modified", 2, "@@ -5,1 +5,1 @@\n-        node-version: 20\n+        node-version: 22")], FilesComplete: true);
        var texts = new Dictionary<string, string?> { [WorkflowPath] = Workflow };

        ChangePolicy.Refusal(change, PipelineChanges.ForbiddenFor(Entry("DependencyUpdate", "LibraryUpdate")), texts, texts).Should().Contain("forbidden by the frame");
        ChangePolicy.Refusal(change, PipelineChanges.ForbiddenFor(Entry("FailingCi")), texts, texts).Should().BeNull();
    }

    [Fact]
    public void A_repair_is_read_on_the_whole_pipeline_file_it_carries() =>
        RepairPolicy.Refusal([new PatchedFile(WorkflowPath, "on: push\njobs:\n  test:\n    runs-on: ubuntu-latest\n    continue-on-error: true\n    steps:\n      - run: npm test\n")]).Should().Contain("job 'test'");

    [Fact]
    public void A_repair_is_judged_against_the_pipeline_file_of_the_repaired_head()
    {
        const string Head = "on: push\njobs:\n  test:\n    runs-on: ubuntu-latest\n    steps:\n      - run: npm test\n        env:\n          TOKEN: ${{ secrets.GITHUB_TOKEN }}\n";
        var before = new Dictionary<string, string?> { [WorkflowPath] = Head };

        RepairPolicy.Refusal([new PatchedFile(WorkflowPath, Head.Replace("npm test", "npm test -- --seed 1", StringComparison.Ordinal))], before: before).Should().BeNull("the secret was already read by the pull request that is repaired");
        RepairPolicy.Refusal([new PatchedFile(WorkflowPath, Head.Replace("      - run: npm test\n        env:\n          TOKEN: ${{ secrets.GITHUB_TOKEN }}\n", string.Empty, StringComparison.Ordinal))], before: before).Should().Contain("removes 1 step");
        RepairPolicy.Refusal([new PatchedFile(WorkflowPath, Head + "      - run: npm audit || true\n")], before: before).Should().Contain("weakens the pipeline");
    }

    [Fact]
    public void A_repair_of_a_pipeline_that_the_forge_could_not_read_at_the_repaired_head_is_not_passed() =>
        RepairPolicy.Refusal([new PatchedFile(".github/workflows/ci.yml", "on: push\n")], before: new Dictionary<string, string?> { [".github/workflows/ci.yml"] = null }).Should().Contain("could not be read");

    [Theory]
    [InlineData("NoPipeline", true)]
    [InlineData("FailingCi", false)]
    [InlineData("DependencyUpdate", false)]
    public void Only_the_problem_of_a_missing_pipeline_creates_one(string kind, bool creates) => PipelineChanges.CreatesPipeline(Entry(kind)).Should().Be(creates);
}
