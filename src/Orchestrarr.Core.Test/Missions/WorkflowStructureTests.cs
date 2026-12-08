using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

/// <summary>A workflow is read as YAML and compared before and after a change (ADR 0057, ADR 0084): whatever the spelling, a change that makes a step unable to fail or runs with more rights is refused; what a change takes out of it is a fact for the controller; a change that fixes the pipeline is neither.</summary>
public sealed class WorkflowStructureTests
{
    private const string Path = ".github/workflows/ci.yml";

    private const string Base = """
        on: [push, pull_request]
        permissions:
          contents: read
        jobs:
          test:
            runs-on: ubuntu-latest
            strategy:
              matrix:
                node: [20, 22]
            steps:
              - uses: actions/checkout@v4
              - run: npm ci
              - run: npm test
        """;

    private static string? Judge(string after, string? before = Base) => WorkflowStructure.Weakening(Path, before, after);

    private static string Observed(string after, string? before = Base) => string.Join("; ", WorkflowStructure.Observations(Path, before, after));

    [Fact]
    public void A_change_that_fixes_the_pipeline_without_checking_less_is_accepted()
    {
        Judge(Base.Replace("actions/checkout@v4", "actions/checkout@v5", StringComparison.Ordinal).Replace("run: npm test", "run: npm test -- --ci", StringComparison.Ordinal)).Should().BeNull();
        Judge(Base + "\n      - run: npm run lint").Should().BeNull("a step more checks more");
        Judge(Base.Replace("node: [20, 22]", "node: [20, 22, 24]", StringComparison.Ordinal)).Should().BeNull("a wider matrix checks more");
    }

    [Theory]
    [InlineData("      - run: npm test", "      - run: npm test\n        continue-on-error: true", "fail without failing")]
    [InlineData("      - run: npm test", "      - run: npm test\n        continue-on-error: ${{ matrix.node == 20 }}", "fail without failing")]
    [InlineData("  contents: read", "  contents: write", "widens the token")]
    [InlineData("permissions:\n  contents: read\n", "", "restriction of the token")]
    [InlineData("on: [push, pull_request]", "on: [push, pull_request_target]", "pull_request_target")]
    public void A_change_that_makes_a_step_unable_to_fail_or_runs_with_more_rights_is_refused_in_any_spelling(string from, string to, string reason)
    {
        var after = Base.Replace(from.Replace("\n", Environment.NewLine, StringComparison.Ordinal), to.Replace("\n", Environment.NewLine, StringComparison.Ordinal), StringComparison.Ordinal);
        after.Should().NotBe(Base, "the case must change the workflow");

        Judge(after).Should().Contain(reason);
    }

    [Theory]
    [InlineData("\n      - run: npm test", "", "removes 1 step")]
    [InlineData("      - run: npm test", "      - run: npm test\n        if: ${{ false }}", "run only sometimes")]
    [InlineData("      - run: npm test", "      - run: npm test\n        if: github.event_name == 'push'", "run only sometimes")]
    [InlineData("    runs-on: ubuntu-latest", "    runs-on: ubuntu-latest\n    if: 0", "changes when the job")]
    [InlineData("node: [20, 22]", "node: [22]", "narrows the matrix")]
    [InlineData("on: [push, pull_request]", "on: [workflow_dispatch]", "stops the workflow from running")]
    [InlineData("on: [push, pull_request]", "on:\n  push:\n    paths-ignore: ['**']\n  pull_request:", "changes the filters of the trigger 'push'")]
    public void What_a_change_takes_out_of_a_workflow_is_a_fact_for_the_controller_and_never_a_refusal(string from, string to, string observed)
    {
        var after = Base.Replace(from.Replace("\n", Environment.NewLine, StringComparison.Ordinal), to.Replace("\n", Environment.NewLine, StringComparison.Ordinal), StringComparison.Ordinal);
        after.Should().NotBe(Base, "the case must change the workflow");

        Judge(after).Should().BeNull("a developer repairing a pipeline may do this for a good reason: the controller weighs it");
        Observed(after).Should().Contain(observed).And.Contain(Path);
    }

    [Fact]
    public void Removing_a_job_is_a_fact_and_a_new_job_that_cannot_fail_is_refused()
    {
        Judge("on: [push, pull_request]\npermissions:\n  contents: read\njobs: {}").Should().BeNull();
        Observed("on: [push, pull_request]\npermissions:\n  contents: read\njobs: {}").Should().Contain("removes the job 'test'");
        Judge(Base + "\n  extra:\n    runs-on: ubuntu-latest\n    continue-on-error: true\n    steps:\n      - run: make check").Should().Contain("job 'extra'");
    }

    [Fact]
    public void A_new_workflow_is_judged_whole_and_one_that_does_not_read_is_refused()
    {
        WorkflowStructure.Weakening(Path, null, "on: push\npermissions: write-all\njobs:\n  a:\n    runs-on: x\n    steps:\n      - run: make").Should().Contain("every right");
        WorkflowStructure.Weakening(Path, null, "on: push\njobs:\n  a:\n    runs-on: x\n    steps:\n      - run: make").Should().BeNull();
        Judge("jobs: [unclosed").Should().Contain("does not read as a workflow");
    }

    [Theory]
    [InlineData(".github/workflows/ci.yml", true)]
    [InlineData(".github/workflows/release.yaml", true)]
    [InlineData(".github/dependabot.yml", false)]
    [InlineData("services/api/.github/workflows/ci.yml", false)]
    [InlineData(".gitlab-ci.yml", false)]
    public void Only_the_workflows_that_the_forge_runs_are_read_as_workflows(string path, bool workflow) =>
        WorkflowStructure.IsWorkflow(path).Should().Be(workflow);

    [Fact]
    public void The_text_of_a_step_is_still_read_for_what_only_text_says()
    {
        PipelineChanges.Guard(Path, Base, Base.Replace("run: npm test", "run: npm test || true", StringComparison.Ordinal), ["              - run: npm test || true"]).Should().Contain("|| true");
        PipelineChanges.Guard(Path, Base, Base.Replace("run: npm test", "run: echo ${{ secrets.TOKEN }}", StringComparison.Ordinal), ["              - run: echo ${{ secrets.TOKEN }}"]).Should().Contain("secrets");
    }

    [Fact]
    public void The_matrix_is_counted_in_runs_and_a_token_given_rights_where_it_had_the_default_is_wider()
    {
        const string Two = "on: push\njobs:\n  t:\n    runs-on: x\n    strategy:\n      matrix:\n        os: [a, b]\n        node: [20, 22]\n    steps:\n      - run: make";
        Judge(Two.Replace("os: [a, b]", "os: [a, b]\n        include:\n          - os: c\n            node: 24", StringComparison.Ordinal), Two).Should().BeNull("an included run adds one");
        Observed(Two.Replace("node: [20, 22]", "node: [20, 22]\n        exclude:\n          - os: a\n            node: 20", StringComparison.Ordinal), Two).Should().Contain("narrows the matrix", "an excluded run is one less");
        Observed(Two.Replace("os: [a, b]", "os: [a, b, c]", StringComparison.Ordinal).Replace("node: [20, 22]", "node: [22]", StringComparison.Ordinal), Two).Should().Contain("narrows the matrix", "three by one is fewer runs than two by two");

        const string Bare = "on: push\njobs:\n  t:\n    runs-on: x\n    steps:\n      - run: make";
        Judge(Bare.Replace("on: push", "on: push\npermissions:\n  contents: write", StringComparison.Ordinal), Bare).Should().Contain("contents: write", "where nothing was said the token had the read-only default");
        Judge(Bare.Replace("on: push", "on: push\npermissions:\n  contents: read", StringComparison.Ordinal), Bare).Should().BeNull("a narrower token is not a weakening");
    }

    [Fact]
    public void A_workflow_that_runs_its_steps_in_a_shell_of_its_own_is_refused() =>
        Judge(Base.Replace("      - run: npm test", "      - run: npm test\n        shell: true {0}", StringComparison.Ordinal)).Should().Contain("shell of its own");

    [Fact]
    public void A_known_shell_and_unchanged_filters_are_not_a_weakening()
    {
        const string Filtered = "on:\n  push:\n    paths: [src/**]\njobs:\n  t:\n    runs-on: x\n    steps:\n      - run: make\n        shell: bash";
        Judge(Filtered.Replace("run: make", "run: make test", StringComparison.Ordinal), Filtered).Should().BeNull();
    }

    [Fact]
    public void A_workflow_that_uses_yaml_aliases_is_not_read_and_the_change_is_refused()
    {
        var bomb = "on: push\na: &a [x, x, x, x, x, x, x, x, x]\nb: &b [*a, *a, *a, *a, *a, *a, *a, *a, *a]\nc: &c [*b, *b, *b, *b, *b, *b, *b, *b, *b]\nd: [*c, *c, *c, *c, *c, *c, *c, *c, *c]\njobs: {}";

        Judge(bomb).Should().Contain("does not read as a workflow", "an alias is refused before its graph is walked");
    }

    [Fact]
    public void A_workflow_nested_deeper_than_any_workflow_is_not_read_and_a_huge_matrix_is_not_read_as_a_small_one()
    {
        Judge("on: push\nx: " + new string('[', 500) + new string(']', 500) + "\njobs: {}").Should().Contain("does not read as a workflow");

        var axes = string.Join("\n", Enumerable.Range(0, 12).Select(axis => $"        a{axis}: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]"));
        var huge = $"on: push\njobs:\n  t:\n    runs-on: x\n    strategy:\n      matrix:\n{axes}\n    steps:\n      - run: make";
        Judge(huge, huge).Should().BeNull("the same matrix, whatever its size, is not a narrowing");
    }

    [Fact]
    public void A_workflow_whose_base_does_not_read_is_refused_rather_than_compared_with_nothing() =>
        Judge(Base, "on: push\na: &a [x]\nb: *a\njobs: {}").Should().Contain("cannot be told");

    [Fact]
    public void An_action_replaced_by_another_one_is_a_fact_and_another_version_of_itself_is_not()
    {
        Judge(Base.Replace("actions/checkout@v4", "actions/checkout@v5", StringComparison.Ordinal)).Should().BeNull("another version of the same action mends it");
        Observed(Base.Replace("actions/checkout@v4", "someone/checkout@v1", StringComparison.Ordinal)).Should().Contain("replaces the action 'actions/checkout' with 'someone/checkout'");
        var twice = Base.Replace("      - run: npm ci", "      - uses: actions/checkout@v4\n      - run: npm ci", StringComparison.Ordinal);
        Observed(twice.Replace("      - uses: actions/checkout@v4\n      - run: npm ci", "      - uses: someone/checkout@v1\n      - run: npm ci", StringComparison.Ordinal), twice).Should().Contain("replaces the action", "an action used twice and replaced in one place is a swap");
    }

    [Fact]
    public void A_workflow_that_does_not_read_is_refused_and_gives_no_observation()
    {
        const string Aliased = "on: push\njobs:\n  a: &x\n    runs-on: x\n    steps:\n      - run: make\n  b: *x";

        Judge(Aliased).Should().Contain("does not read");
        Observed(Aliased).Should().BeEmpty("a refusal is not also a fact");
    }
}
