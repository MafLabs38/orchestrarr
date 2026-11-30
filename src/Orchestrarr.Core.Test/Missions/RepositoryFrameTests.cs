using AwesomeAssertions;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

public sealed class RepositoryFrameTests
{
    private static readonly ActionsSettings Safe = new(DefaultTokenReadOnly: true, ActionsMayApprovePullRequests: false);

    private const string Ci = """
        name: CI
        on: [push, pull_request]
        jobs:
          build:
            runs-on: ubuntu-latest
            steps:
              - uses: actions/checkout@v4
              - run: npm test
        """;

    private static RepositoryFrame Judge(string? workflow = null, ActionsSettings? settings = null, bool declared = true, string path = ".github/workflows/x.yml") =>
        RepositoryFrame.Judge("main", settings ?? Safe, workflow is null ? [] : [new WorkflowFile(path, workflow)], declared);

    [Fact]
    public void A_declared_repository_whose_pipeline_only_tests_is_admitted()
    {
        var frame = Judge(Ci);

        frame.MergeMayDeploy.Should().BeFalse();
        frame.BranchCanReachWriteCredential.Should().BeFalse();
        frame.Reasons.Should().BeEmpty();
    }

    [Fact]
    public void A_merge_is_known_not_to_deploy_only_on_the_declaration()
    {
        var frame = Judge(Ci, declared: false);

        frame.MergeMayDeploy.Should().BeTrue("a GitOps controller may watch the branch: nothing read on the forge can lower the answer");
        frame.Reasons.Should().ContainSingle().Which.Should().Contain("does not declare");
    }

    [Theory]
    [InlineData("permissions:\n  packages: write\n", "write permission")]
    [InlineData("permissions: write-all\n", "write permission")]
    [InlineData("", "reads a secret", "      - run: deploy --token ${{ secrets.DEPLOY_TOKEN }}\n")]
    [InlineData("", "publishes", "      - run: docker push example/app\n")]
    [InlineData("", "publishes", "      - uses: docker/build-push-action@v6\n")]
    public void A_workflow_that_runs_on_a_merge_with_a_power_that_deploys_raises_the_answer_even_when_declared(string permissions, string said, string step = "")
    {
        var workflow = $"on:\n  push:\n    branches: [main]\n{permissions}jobs:\n  release:\n    runs-on: x\n    steps:\n      - run: make\n{step}";

        var frame = Judge(workflow, path: ".github/workflows/release.yml");

        frame.MergeMayDeploy.Should().BeTrue();
        frame.Reasons.Should().Contain(reason => reason.Contains("release.yml") && reason.Contains("push to main") && reason.Contains(said));
    }

    [Fact]
    public void A_job_that_deploys_to_an_environment_on_a_merge_raises_the_answer()
    {
        var frame = Judge("on: push\njobs:\n  deploy:\n    runs-on: x\n    environment: production\n    steps:\n      - run: make\n");

        frame.MergeMayDeploy.Should().BeTrue();
        frame.Reasons.Should().Contain(reason => reason.Contains("environment"));
    }

    [Fact]
    public void A_workflow_that_publishes_on_tags_only_does_not_run_on_a_merge()
    {
        var frame = Judge("on:\n  push:\n    tags: ['v*']\njobs:\n  release:\n    runs-on: x\n    steps:\n      - run: npm publish\n");

        frame.MergeMayDeploy.Should().BeFalse("a tag is bounded by the rulesets of the tags, not by the merge");
    }

    [Fact]
    public void A_workflow_filtered_on_another_branch_does_not_run_on_a_merge_into_the_default_branch()
    {
        var frame = Judge("on:\n  push:\n    branches: ['release/**']\njobs:\n  release:\n    runs-on: x\n    steps:\n      - run: npm publish\n");

        frame.MergeMayDeploy.Should().BeFalse();
    }

    [Theory]
    [InlineData("pull_request_target")]
    [InlineData("workflow_run")]
    [InlineData("issue_comment")]
    public void A_workflow_of_the_base_branchs_context_hands_a_write_credential_to_the_agents_branch(string trigger)
    {
        var frame = Judge($"on: {trigger}\njobs:\n  a:\n    runs-on: x\n    steps:\n      - run: make\n", path: ".github/workflows/target.yml");

        frame.BranchCanReachWriteCredential.Should().BeTrue();
        frame.Reasons.Should().Contain(reason => reason.Contains("target.yml") && reason.Contains(trigger));
    }

    [Fact]
    public void An_id_token_on_a_workflow_that_the_agents_branch_triggers_reaches_a_write_credential()
    {
        var frame = Judge("on: push\njobs:\n  a:\n    runs-on: x\n    permissions:\n      id-token: write\n    steps:\n      - run: make\n");

        frame.BranchCanReachWriteCredential.Should().BeTrue();
        frame.Reasons.Should().Contain(reason => reason.Contains("agent's branch") && reason.Contains("write permission"));
    }

    [Fact]
    public void A_secret_read_on_a_pull_request_reaches_the_agents_branch_but_the_token_of_the_run_does_not()
    {
        Judge("on: pull_request\njobs:\n  a:\n    runs-on: x\n    steps:\n      - run: make ${{ secrets.NPM_TOKEN }}\n").BranchCanReachWriteCredential.Should().BeTrue();
        Judge("on: pull_request\njobs:\n  a:\n    runs-on: x\n    steps:\n      - run: gh pr view --token ${{ secrets.GITHUB_TOKEN }}\n").BranchCanReachWriteCredential.Should().BeFalse("the default token is read-only");
        Judge("on: pull_request\njobs:\n  a:\n    uses: ./.github/workflows/b.yml\n    secrets: inherit\n").BranchCanReachWriteCredential.Should().BeTrue();
    }

    [Fact]
    public void A_push_workflow_filtered_on_the_default_branch_does_not_run_on_the_agents_branch()
    {
        var frame = Judge("on:\n  push:\n    branches: [main]\npermissions:\n  contents: write\njobs:\n  a:\n    runs-on: x\n    steps:\n      - run: make\n");

        frame.BranchCanReachWriteCredential.Should().BeFalse();
        frame.MergeMayDeploy.Should().BeTrue("it writes on a merge");
    }

    [Theory]
    [InlineData(false, false, "can write")]
    [InlineData(true, true, "approve pull requests")]
    public void The_settings_of_the_workflows_bound_the_agents_branch(bool readOnly, bool mayApprove, string said)
    {
        var frame = Judge(Ci, new ActionsSettings(readOnly, mayApprove));

        frame.BranchCanReachWriteCredential.Should().BeTrue();
        frame.Reasons.Should().Contain(reason => reason.Contains(said));
    }

    [Fact]
    public void What_cannot_be_read_is_unknown_and_never_lowers_a_raised_answer()
    {
        RepositoryFrame.Judge("main", null, [], mergeDeclaredNotToDeploy: true).BranchCanReachWriteCredential.Should().BeNull();
        var unread = RepositoryFrame.Judge("main", Safe, null, mergeDeclaredNotToDeploy: true);
        unread.MergeMayDeploy.Should().BeNull();
        unread.BranchCanReachWriteCredential.Should().BeNull();
        var broken = Judge("on: [push\njobs: {");
        broken.MergeMayDeploy.Should().BeNull();
        broken.Reasons.Should().Contain(reason => reason.Contains("does not read"));
        RepositoryFrame.Judge("main", Safe, [new WorkflowFile("a.yml", "on: [push"), new WorkflowFile("b.yml", "on: pull_request_target\njobs: {}")], true)
            .BranchCanReachWriteCredential.Should().BeTrue("what was read raised it");
        var unknown = RepositoryFrame.Unknown("the forge did not answer");
        (unknown.MergeMayDeploy, unknown.BranchCanReachWriteCredential).Should().Be((null, null));
        unknown.Reasons.Should().Equal("the forge did not answer");
    }

    [Fact]
    public void A_workflow_with_an_alias_is_not_read()
    {
        var frame = Judge("x: &a [push]\non: *a\njobs: {}\n");

        frame.MergeMayDeploy.Should().BeNull();
    }
}
