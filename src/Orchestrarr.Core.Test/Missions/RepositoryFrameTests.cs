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

    // A workflow with one job that runs on the forge's runner, with the trigger, the permissions and the step given
    private static string Workflow(string on, string step = "      - run: make\n", string permissions = "", string job = "") =>
        $"on:\n{on}{permissions}jobs:\n  a:\n    runs-on: ubuntu-latest\n{job}    steps:\n{step}";

    [Fact]
    public void What_reaches_the_branch_is_noted_apart_from_what_decides_of_the_merge()
    {
        var frame = Judge(Workflow("  push:\n", permissions: "permissions:\n  contents: write\n"), declared: false);

        frame.Reasons.Should().HaveCount(2, "the missing declaration and the scheduled or pushed run decide of the merge");
        frame.Notices.Should().ContainSingle().Which.Should().Contain("agent's branch").And.EndWith("accepted, it refuses nothing");
    }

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
    [InlineData("permissions:\n  packages: write\n", "", "write permission")]
    [InlineData("permissions: write-all\n", "", "write permission")]
    [InlineData("", "      - run: docker push example/app\n", "publishes")]
    [InlineData("", "      - run: docker buildx build --platform linux/amd64 --push -t example/app .\n", "publishes")]
    [InlineData("", "      - run: skopeo copy docker-archive:app.tar docker://example/app\n", "publishes")]
    [InlineData("", "      - uses: docker/build-push-action@v6\n", "publishes")]
    [InlineData("", "      - run: kubectl apply -f k8s/\n", "publishes")]
    [InlineData("", "      - run: helm upgrade --install app ./chart\n", "publishes")]
    [InlineData("", "      - run: terraform apply -auto-approve\n", "publishes")]
    [InlineData("", "      - run: npx semantic-release\n", "publishes")]
    [InlineData("", "      - run: ansible-playbook playbooks/site.yml\n", "publishes")]
    [InlineData("", "      - run: ansible-playbook site.yml # --syntax-check\n", "publishes")]
    [InlineData("", "      - run: ansible-playbook site.yml --syntax-check && ansible-playbook site.yml\n", "publishes")]
    [InlineData("", "      - run: ansible-playbook site.yml && ansible-playbook site.yml --syntax-check\n", "publishes")]
    public void A_workflow_that_runs_on_a_merge_with_a_power_that_deploys_raises_the_answer_even_when_declared(string permissions, string step, string said)
    {
        var frame = Judge(Workflow("  push:\n    branches: [main]\n", step.Length == 0 ? "      - run: make\n" : step, permissions), path: ".github/workflows/release.yml");

        frame.MergeMayDeploy.Should().BeTrue();
        frame.Reasons.Should().Contain(reason => reason.Contains("release.yml") && reason.Contains("push to main") && reason.Contains(said));
    }

    [Theory]
    [InlineData("permissions: read-all\n", "      - run: make\n")]
    [InlineData("permissions:\n  contents: read\n", "      - run: gh api --token ${{ secrets.GITHUB_TOKEN }}\n")]
    [InlineData("permissions: read-all\n", "      - run: '\"$RUNNER_TEMP/bin/ansible-playbook\" playbooks/site.yml --syntax-check'\n")]
    public void A_workflow_on_a_merge_that_only_reads_does_not_raise_the_answer(string permissions, string step)
    {
        Judge(Workflow("  push:\n    branches: [main]\n", step, permissions)).MergeMayDeploy.Should().BeFalse("the token of the run is read-only and nothing is published");
    }

    [Fact]
    public void What_a_quoted_scalar_spells_with_escapes_is_read_as_the_forge_decodes_it()
    {
        var frame = Judge(Workflow("  push:\n    branches: [main]\n", "      - run: \"kube\\x63tl apply -f k8s/ --token \\x24{{ secrets.KUBE_TOKEN }}\"\n"));

        frame.MergeMayDeploy.Should().BeTrue();
        frame.Reasons.Should().Contain(reason => reason.Contains("publishes"));
    }

    [Fact]
    public void A_write_permission_of_a_job_on_a_merge_raises_the_answer()
    {
        Judge(Workflow("  push:\n", job: "    permissions:\n      contents: write\n")).MergeMayDeploy.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(null, false, null)]
    [InlineData(false, false, false)]
    [InlineData(null, true, true)]
    public void The_stricter_of_two_readings_is_kept(bool? one, bool? other, bool? kept)
    {
        var worse = new RepositoryFrame(one, false, ["a"]).Worse(new RepositoryFrame(other, false, ["a", "b"]));

        worse.MergeMayDeploy.Should().Be(kept);
        worse.Reasons.Should().Equal("a", "b");
    }

    [Fact]
    public void A_job_that_deploys_to_an_environment_on_a_merge_raises_the_answer()
    {
        var frame = Judge(Workflow("  push:\n", job: "    environment: production\n"));

        frame.MergeMayDeploy.Should().BeTrue();
        frame.Reasons.Should().Contain(reason => reason.Contains("environment"));
    }

    [Fact]
    public void A_pull_request_closed_into_the_default_branch_runs_on_the_merge()
    {
        var frame = Judge(Workflow("  pull_request:\n    types: [closed]\n    branches: [main]\n", job: "    environment: production\n"));

        frame.MergeMayDeploy.Should().BeTrue();
        frame.Reasons.Should().Contain(reason => reason.Contains("a pull request closed into main"));
    }

    [Fact]
    public void A_schedule_that_publishes_ships_what_was_merged()
    {
        var frame = Judge(Workflow("  schedule:\n    - cron: '0 3 * * *'\n", "      - run: npm publish\n"));

        frame.MergeMayDeploy.Should().BeTrue();
        frame.Reasons.Should().Contain(reason => reason.Contains("a schedule on main"));
    }

    [Theory]
    [InlineData("  push:\n    tags: ['v*']\n")]
    [InlineData("  push:\n    branches: ['release/**']\n")]
    [InlineData("  push:\n    branches-ignore: [main]\n")]
    public void A_workflow_that_does_not_run_on_a_push_to_the_default_branch_does_not_raise_the_answer(string on)
    {
        Judge(Workflow(on, "      - run: npm publish\n")).MergeMayDeploy.Should().BeFalse();
    }

    [Theory]
    [InlineData("pull_request_target")]
    [InlineData("workflow_run")]
    [InlineData("issue_comment")]
    [InlineData("pull_request_review_comment")]
    public void A_workflow_of_the_base_branchs_context_hands_a_write_credential_to_the_agents_branch(string trigger)
    {
        var frame = Judge($"on: {trigger}\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n      - run: make\n", path: ".github/workflows/target.yml");

        frame.BranchCanReachWriteCredential.Should().BeTrue();
        frame.Notices.Should().Contain(reason => reason.Contains("target.yml") && reason.Contains(trigger));
    }

    [Theory]
    [InlineData(false, "", true)]
    [InlineData(null, "", null)]
    [InlineData(true, "", false)]
    [InlineData(false, "    permissions:\n      contents: read\n", false)]
    [InlineData(null, "    permissions:\n      contents: read\n", false)]
    public void A_merge_time_job_with_no_permissions_is_judged_by_the_default_token_of_the_repository(bool? readOnly, string permissions, bool? mayDeploy)
    {
        var workflow = new WorkflowFile(".github/workflows/ci.yml", $"on:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: ubuntu-latest\n{permissions}    steps:\n      - run: make\n");

        var frame = RepositoryFrame.Judge("main", readOnly is { } value ? new ActionsSettings(value, false) : null, [workflow], true);

        frame.MergeMayDeploy.Should().Be(mayDeploy);
    }

    [Fact]
    public void Unread_settings_of_the_workflows_are_noted_and_decide_nothing_about_a_merge_that_runs_nothing()
    {
        var frame = RepositoryFrame.Judge("main", null, [], true);

        frame.MergeMayDeploy.Should().BeFalse();
        frame.BranchCanReachWriteCredential.Should().BeNull();
        frame.Notices.Should().Contain(notice => notice.Contains("could not be read"));
    }

    [Theory]
    [InlineData("pull_request_target")]
    [InlineData("workflow_run")]
    public void The_secrets_of_a_workflow_of_the_base_branchs_context_are_looked_for_after_the_change(string trigger)
    {
        var frame = Judge($"on: {trigger}\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n      - run: make\n        env:\n          KEY: ${{{{ secrets.DEPLOY_KEY }}}}\n", path: ".github/workflows/target.yml");

        frame.GivenSecrets.Should().Contain("DEPLOY_KEY");
        frame.Notices.Should().Contain(notice => notice.Contains("DEPLOY_KEY") && notice.Contains("revoke"));
    }

    [Theory]
    [InlineData("  push:\n")]
    [InlineData("  push:\n    branches: ['agent/**']\n")]
    [InlineData("  push:\n    branches: ['agent/*']\n")]
    [InlineData("  push:\n    branches: ['orchestrarr/**']\n")]
    [InlineData("  push:\n    branches: ['**']\n")]
    [InlineData("  push:\n    branches-ignore: [main]\n")]
    [InlineData("  push:\n    branches-ignore: ['agent/**']\n")]
    [InlineData("  push:\n    branches: ['!main', '[aA]gent/**']\n")]
    [InlineData("  pull_request:\n")]
    [InlineData("  pull_request:\n    branches: [main]\n")]
    [InlineData("  create:\n")]
    [InlineData("  merge_group:\n")]
    [InlineData("  pull_request_review:\n")]
    [InlineData("  push:\n    tags: ['v*']\n")]
    [InlineData("  release:\n    types: [published]\n")]
    [InlineData("  push:\n    branches: ['agents?/**']\n")]
    [InlineData("  push:\n    branches: ['agent/case-*']\n")]
    [InlineData("  push:\n    branches: ['deploy/**']\n")]
    [InlineData("  repository_dispatch:\n")]
    [InlineData("  pull_request:\n    branches: ['release/**']\n")]
    [InlineData("  push:\n    branches-ignore: ['agent/p-*', 'orchestrarr/**']\n")]
    [InlineData("  push:\n    branches-ignore: ['**-abcdef', '**sample**']\n")]
    [InlineData("  push:\n    branches-ignore: ['*/**']\n")]
    public void A_workflow_that_a_branch_the_product_pushes_triggers_with_an_id_token_reaches_a_write_credential(string on)
    {
        var frame = Judge(Workflow(on, permissions: "permissions:\n  id-token: write\n"));

        frame.BranchCanReachWriteCredential.Should().BeTrue("the free agent pushes agent/<problem>-…, the gateway's repair orchestrarr/<problem>-…, and a filter this reading cannot translate counts as running");
        frame.Notices.Should().Contain(reason => reason.Contains("agent's branch") && reason.Contains("write permission"));
    }

    [Theory]
    [InlineData("  push:\n    branches: [main]\n")]
    [InlineData("  schedule:\n    - cron: '0 3 * * *'\n")]
    [InlineData("  workflow_dispatch:\n")]
    [InlineData("  workflow_call:\n")]
    public void A_workflow_that_no_branch_the_product_pushes_triggers_does_not_reach_it(string on)
    {
        var frame = Judge(Workflow(on, permissions: "permissions:\n  id-token: write\n"));

        frame.Notices.Should().NotContain(reason => reason.Contains("agent's branch"));
    }

    [Fact]
    public void A_plain_secret_given_to_a_pushed_branch_is_noted_and_refuses_nothing()
    {
        // The maintainer, 2026-11-30: the risk of a plain secret (an analysis token) reaching what the agent pushes is accepted, said, and controlled afterwards
        var frame = Judge(Workflow("  pull_request:\n", "      - run: make ${{ secrets.SONAR_TOKEN }}\n"), path: ".github/workflows/ci.yml");

        frame.BranchCanReachWriteCredential.Should().BeFalse();
        frame.MergeMayDeploy.Should().BeFalse();
        frame.Notices.Should().ContainSingle().Which.Should().Contain("ci.yml gives SONAR_TOKEN to the branches the agent pushes");
        frame.GivenSecrets.Should().Equal("SONAR_TOKEN");
    }

    [Fact]
    public void A_plain_secret_read_on_a_merge_does_not_make_it_deploy_and_is_not_said_as_given_to_the_agent()
    {
        var frame = Judge(Workflow("  push:\n    branches: [main]\n", "      - run: deploy --token ${{ secrets.DEPLOY_TOKEN }}\n"));

        frame.MergeMayDeploy.Should().BeFalse("a secret alone is not a power; a step that publishes or a write permission is");
        frame.Notices.Should().BeEmpty("no branch the agent pushes runs that workflow");
        frame.GivenSecrets.Should().BeEmpty();
    }

    [Fact]
    public void A_secret_read_by_index_is_named_and_the_notices_of_two_readings_are_kept()
    {
        var byIndex = Judge(Workflow("  pull_request:\n", "      - run: make ${{ secrets['SONAR_TOKEN'] }}\n"));
        byIndex.Notices.Should().ContainSingle().Which.Should().Contain("SONAR_TOKEN");

        var both = new RepositoryFrame(false, false, []) { Notices = ["a"] }.Worse(new RepositoryFrame(false, false, []) { Notices = ["a", "b"] });
        both.Notices.Should().Equal("a", "b");

        var given = new RepositoryFrame(false, false, []) { GivenSecrets = ["B"] }.Worse(new RepositoryFrame(false, false, []) { GivenSecrets = ["A", "B"] });
        given.GivenSecrets.Should().Equal("A", "B");
    }

    [Theory]
    [InlineData("${{ toJSON(secrets || github) }}")]
    [InlineData("${{ join(secrets.*, ' ') }}")]
    [InlineData("${{ format('{0}', secrets, github) }}")]
    public void Every_way_of_handing_the_secrets_over_is_seen(string expression)
    {
        Judge(Workflow("  pull_request:\n", $"      - run: echo \"{expression}\"\n")).Notices.Should().ContainSingle().Which.Should().Contain("every secret");
    }

    [Fact]
    public void A_secret_hidden_after_a_quoted_end_of_expression_is_seen()
    {
        Judge(Workflow("  pull_request:\n", "      - run: curl -H \"${{ format('}}') && secrets.DEPLOY_KEY }}\" https://deploy.example\n")).Notices
            .Should().ContainSingle().Which.Should().Contain("DEPLOY_KEY");
    }

    [Fact]
    public void The_token_of_the_run_is_not_a_secret_that_reaches_the_agents_branch()
    {
        Judge(Workflow("  pull_request:\n", "      - run: gh pr view --token ${{ secrets.GITHUB_TOKEN }}\n")).BranchCanReachWriteCredential.Should().BeFalse("the default token is read-only");
    }

    [Theory]
    [InlineData("# pull requests from forks never get the secrets.\nname: AI review\n")]
    [InlineData("name: AI review\n  # Without them, no secrets.Nothing runs\n")]
    [InlineData("name: Check the secrets. Then build\n")]
    public void A_sentence_about_secrets_is_not_a_secret_that_the_workflow_reads(string head)
    {
        var frame = Judge(head + Workflow("  pull_request:\n", "      - run: make ${{ secrets.SONAR_TOKEN }}\n"));

        frame.GivenSecrets.Should().Equal("SONAR_TOKEN");
    }

    [Theory]
    [InlineData("      - run: |\n          cat > cfg <<EOF\n          #${{ secrets.DEPLOY_KEY }}\n          EOF\n")]
    [InlineData("      - uses: actions/github-script@v7\n        with:\n          body: |\n            # Report ${{ secrets.DEPLOY_KEY }}\n")]
    public void A_line_that_starts_with_a_hash_inside_a_block_is_content_and_its_secret_is_seen(string step)
    {
        Judge(Workflow("  pull_request:\n", step)).GivenSecrets.Should().Equal("DEPLOY_KEY");
    }

    [Fact]
    public void Every_secret_handed_to_a_called_workflow_is_noted()
    {
        var frame = Judge("on: pull_request\njobs:\n  a:\n    uses: ./.github/workflows/x.yml\n    secrets: inherit\n");
        frame.Notices.Should().ContainSingle(notice => notice.Contains("every secret"));
        frame.GivenSecrets.Should().Equal("every secret");
    }

    [Fact]
    public void A_runner_of_the_repositorys_own_has_the_powers_of_its_host()
    {
        var frame = Judge("on: push\njobs:\n  a:\n    runs-on: [self-hosted, linux]\n    steps:\n      - run: make\n");

        frame.BranchCanReachWriteCredential.Should().BeTrue();
        frame.MergeMayDeploy.Should().BeTrue();
        frame.Notices.Should().Contain(reason => reason.Contains("runner that is not one of the forge's"));
        Judge("on: push\njobs:\n  a:\n    runs-on: ${{ matrix.os }}\n    steps:\n      - run: make\n").BranchCanReachWriteCredential.Should().BeTrue("an expression could name any runner");
        Judge("on: push\njobs:\n  a:\n    runs-on: ubuntu-prod\n    steps:\n      - run: make\n").BranchCanReachWriteCredential.Should().BeTrue("only the forge's own labels are its runners");
        Judge("on: push\njobs:\n  a:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: make\n").BranchCanReachWriteCredential.Should().BeFalse();
    }

    [Theory]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest, windows-latest]", false)]
    [InlineData("strategy:\n      matrix:\n        include:\n          - { runner: ubuntu-24.04 }\n          - { runner: windows-latest }", false)]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest]\n        include:\n          - { os: ubuntu-prod }", true)]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest]\n        include:\n          - { node: 20 }\n          - { os: windows-latest }", false)]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest]\n        include:\n          - ubuntu-prod", true)]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest]\n        include:\n          - { os: [ubuntu-latest] }", true)]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest]\n        include: { os: ubuntu-latest }", true)]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest, deploy]", true)]
    [InlineData("strategy:\n      matrix:\n        os: ${{ fromJSON(vars.RUNNERS) }}", true)]
    [InlineData("strategy:\n      matrix:\n        node: [20, 22]", true)]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest, windows-latest]", false, "${{ matrix.os == 'ubuntu-latest' && 'ubuntu-24.04' || matrix.os }}")]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest, windows-latest]", true, "${{ matrix.os == 'ubuntu-latest' && 'ubuntu-prod' || matrix.os }}")]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest, windows-latest]", true, "${{ matrix.os == 'ubuntu-latest' }}")]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest, windows-latest]", true, "${{ !matrix.os }}")]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest, windows-latest]", true, "${{ matrix.os == 'ubuntu-latest' && 'ubuntu-24.04' }}")]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest, windows-latest]", false, "${{ (matrix.os != 'windows-latest' && 'ubuntu-24.04') || matrix.os }}")]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest, windows-latest]", true, "${{ 'ubuntu-latest''windows-latest' }}")]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest, windows-latest]", true, "${{ matrix.os && }}")]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest, windows-latest]", true, "${{ (matrix.os }}")]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest, windows-latest]", true, "${{ matrix.os matrix.os }}")]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest, windows-latest]", true, "${{ matrix.os == }}")]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest, windows-latest]", false, "${{ matrix.os && 'ubuntu-24.04' }}")]
    [InlineData("strategy:\n      matrix:\n        os: ['false', ubuntu-latest]", true, "${{ matrix.os || 'ubuntu-24.04' }}")]
    [InlineData("strategy:\n      matrix:\n        os: [0, ubuntu-latest]", true, "${{ matrix.os && 'ubuntu-24.04' }}")]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest]", true, "${{ 'false' || 'ubuntu-latest' }}")]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest]", false, "${{ ((((((((((matrix.os)))))))))) }}")]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest]", true, "${{ ((((((((((((((((((((((((((((((((((((((((((((((((((((((((((((((((((((((matrix.os)))))))))))))))))))))))))))))))))))))))))))))))))))))))))))))))))))))) }}")]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest, windows-latest]", true, "${{ format('{0}', matrix.os) }}")]
    [InlineData("strategy:\n      matrix:\n        os: [ubuntu-latest, windows-latest]", true, "${{ matrix.os && github.ref }}")]
    [InlineData("strategy:\n      matrix: ${{ fromJSON(vars.MATRIX) }}", true)]
    public void A_runner_named_by_the_matrix_is_the_forges_only_when_every_value_is_one_of_its_labels(string strategy, bool ownRunner, string? expression = null)
    {
        var key = strategy.Contains("runner:", StringComparison.Ordinal) ? "runner" : "os";
        var frame = Judge($"on: push\njobs:\n  a:\n    runs-on: {expression ?? $"${{{{ matrix.{key} }}}}"}\n    {strategy}\n    steps:\n      - run: make\n");

        frame.BranchCanReachWriteCredential.Should().Be(ownRunner);
    }

    // The shape of a repository released by a branch (ADR 0098): on a push to its default branch the pipeline builds an image and publishes it with the write right that needs, a release job being skipped there
    private const string IntegrationBuild = "on:\n  push:\n    branches: [main]\njobs:\n  image:\n    runs-on: ubuntu-latest\n    permissions:\n      contents: read\n      packages: write\n    steps:\n      - uses: docker/build-push-action@v7\n";

    [Fact]
    public void A_pipeline_that_publishes_an_image_on_the_default_branch_may_deploy_unless_a_release_branch_is_named()
    {
        var workflow = new WorkflowFile(".github/workflows/ci.yml", IntegrationBuild);

        RepositoryFrame.Judge("main", Safe, [workflow], mergeDeclaredNotToDeploy: true).MergeMayDeploy.Should().BeTrue("with no release branch a published image may be what a controller deploys");
        RepositoryFrame.Judge("main", Safe, [workflow], mergeDeclaredNotToDeploy: true, releasedByBranch: true).MergeMayDeploy.Should().BeFalse("the release is a merge into the release branch, and the build of the default branch is its integration");
    }

    [Fact]
    public void A_job_that_applies_to_an_environment_or_runs_on_a_runner_of_its_own_deploys_even_when_a_release_branch_is_named()
    {
        var environment = new WorkflowFile(".github/workflows/ci.yml", IntegrationBuild + "  apply:\n    runs-on: ubuntu-latest\n    environment: production\n    steps:\n      - run: make\n");
        var ownRunner = new WorkflowFile(".github/workflows/ci.yml", "on:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: self-hosted\n    steps:\n      - run: make\n");

        RepositoryFrame.Judge("main", Safe, [environment], mergeDeclaredNotToDeploy: true, releasedByBranch: true).Reasons.Should().ContainSingle().Which.Should().Contain("an environment it deploys to");
        RepositoryFrame.Judge("main", Safe, [ownRunner], mergeDeclaredNotToDeploy: true, releasedByBranch: true).MergeMayDeploy.Should().BeTrue();
    }

    [Fact]
    public void A_runner_of_its_own_that_the_operator_accepts_is_noted_and_refuses_nothing_and_what_else_the_workflow_does_is_still_judged()
    {
        var ownRunner = new WorkflowFile(".github/workflows/ci.yml", "on:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: self-hosted\n    steps:\n      - run: make\n");
        var applies = new WorkflowFile(".github/workflows/ci.yml", "on:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: self-hosted\n    steps:\n      - run: kubectl apply -f k8s/\n");

        var accepted = RepositoryFrame.Judge("main", Safe, [ownRunner], mergeDeclaredNotToDeploy: true, releasedByBranch: true, ownRunnersAccepted: true);
        accepted.MergeMayDeploy.Should().BeFalse("the operator accepts the machine: it is no reason any more");
        accepted.Notices.Should().Contain(notice => notice.Contains("which the operator accepts"), "what is accepted is still said");
        RepositoryFrame.Judge("main", Safe, [applies], mergeDeclaredNotToDeploy: true, releasedByBranch: true, ownRunnersAccepted: true).MergeMayDeploy.Should().BeTrue("a step that applies to a cluster deploys, on whatever runner");
        RepositoryFrame.Judge("main", Safe, [ownRunner], mergeDeclaredNotToDeploy: true, ownRunnersAccepted: true).MergeMayDeploy.Should().BeFalse("with no release branch either");
    }

    [Fact]
    public void A_comment_that_names_a_tool_that_applies_is_not_a_step_that_applies()
    {
        var commented = new WorkflowFile(".github/workflows/ci.yml", "# main publishes what Flux deploys\non:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n      # flux reconcile is done elsewhere\n      - run: make\n");
        var real = new WorkflowFile(".github/workflows/ci.yml", "on:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n      - run: flux reconcile source git app\n");

        RepositoryFrame.Judge("main", Safe, [commented], mergeDeclaredNotToDeploy: true, releasedByBranch: true).MergeMayDeploy.Should().BeFalse();
        RepositoryFrame.Judge("main", Safe, [real], mergeDeclaredNotToDeploy: true, releasedByBranch: true).MergeMayDeploy.Should().BeTrue();
        RepositoryFrame.Judge("main", Safe, [commented], mergeDeclaredNotToDeploy: true).MergeMayDeploy.Should().BeFalse("with no release branch either: a comment publishes nothing");
        // What a block of a step holds is read whole: a line that starts with '#' there is content of the script, and the command after it applies
        var block = new WorkflowFile(".github/workflows/ci.yml", "on:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n      - run: |\n          # roll out\n          kubectl apply -f k8s/\n");
        RepositoryFrame.Judge("main", Safe, [block], mergeDeclaredNotToDeploy: true, releasedByBranch: true).MergeMayDeploy.Should().BeTrue();
    }

    [Theory]
    [InlineData("      - run: kubectl apply -f k8s/\n")]
    [InlineData("      - run: helm upgrade app ./chart\n")]
    [InlineData("      - run: terraform apply -auto-approve\n")]
    [InlineData("      - run: ansible-playbook site.yml\n")]
    [InlineData("      - uses: actions/deploy-pages@v4\n")]
    [InlineData("      - run: tofu apply -auto-approve\n")]
    [InlineData("      - run: gcloud run deploy app --image x\n")]
    [InlineData("      - run: flux reconcile kustomization apps\n")]
    [InlineData("      - run: argocd app sync app\n")]
    [InlineData("      - uses: peaceiris/actions-gh-pages@v4\n")]
    [InlineData("      - run: DOCKER_HOST=ssh://deploy@server-1 docker compose up -d\n")]
    [InlineData("      - run: docker --context prod compose up -d\n")]
    [InlineData("      - run: docker context use prod && docker compose up -d\n")]
    [InlineData("      - run: DOCKER_CONTEXT=prod docker compose up -d\n")]
    [InlineData("      - run: DOCKER_HOST=tcp://localhost:2375 docker compose up -d\n")]
    [InlineData("      - run: DOCKER_HOST=$TARGET docker compose up -d\n")]
    [InlineData("      - env:\n          DOCKER_HOST: ${{ secrets.PROD_DOCKER_HOST }}\n        run: docker compose up -d\n")]
    [InlineData("      - run: ssh deploy@server-1 'docker compose pull && docker compose up -d'\n")]
    public void A_step_that_applies_to_a_cluster_or_an_infrastructure_deploys_even_on_a_runner_of_the_forge_when_a_release_branch_is_named(string step)
    {
        var workflow = new WorkflowFile(".github/workflows/ci.yml", $"on:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n{step}");

        RepositoryFrame.Judge("main", Safe, [workflow], mergeDeclaredNotToDeploy: true, releasedByBranch: true).MergeMayDeploy.Should().BeTrue();
    }

    [Theory]
    [InlineData("id-token: write")]
    [InlineData("deployments: write")]
    [InlineData("pages: write")]
    [InlineData("actions: write")]
    public void A_write_permission_that_deploys_on_its_own_deploys_when_a_release_branch_is_named_and_one_that_builds_does_not(string permission)
    {
        static string Workflow(string granted) => $"on:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: ubuntu-latest\n    permissions:\n      {granted}\n    steps:\n      - run: make\n";

        RepositoryFrame.Judge("main", Safe, [new WorkflowFile(".github/workflows/ci.yml", Workflow(permission))], mergeDeclaredNotToDeploy: true, releasedByBranch: true).MergeMayDeploy.Should().BeTrue();
        RepositoryFrame.Judge("main", Safe, [new WorkflowFile(".github/workflows/ci.yml", Workflow("contents: write"))], mergeDeclaredNotToDeploy: true, releasedByBranch: true).MergeMayDeploy.Should().BeFalse("a tag is the repository's own release job, skipped where it does not apply");
    }

    [Theory]
    [InlineData("      - run: docker build -t app . && docker run --rm app npm test\n")]
    [InlineData("      - run: ssh-keyscan github.com >> ~/.ssh/known_hosts\n")]
    [InlineData("      - uses: docker/login-action@v4\n")]
    public void A_build_a_local_stack_or_a_harmless_ssh_line_does_not_deploy_when_a_release_branch_is_named(string step)
    {
        var workflow = new WorkflowFile(".github/workflows/ci.yml", $"on:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n{step}");

        RepositoryFrame.Judge("main", Safe, [workflow], mergeDeclaredNotToDeploy: true, releasedByBranch: true).MergeMayDeploy.Should().BeFalse();
    }

    [Fact]
    public void A_throwaway_stack_of_the_tests_and_the_release_tooling_do_not_deploy_when_a_release_branch_is_named()
    {
        var workflow = new WorkflowFile(".github/workflows/ci.yml", "on:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n      - run: docker compose -f tests/stack.yml up -d --build\n      - run: npx semantic-release\n");

        RepositoryFrame.Judge("main", Safe, [workflow], mergeDeclaredNotToDeploy: true, releasedByBranch: true).MergeMayDeploy.Should().BeFalse();
        RepositoryFrame.Judge("main", Safe, [workflow], mergeDeclaredNotToDeploy: true).MergeMayDeploy.Should().BeTrue("with no release branch the same steps may be a deployment");
    }

    [Fact]
    public void The_default_token_that_can_write_still_counts_when_a_release_branch_is_named_and_one_that_cannot_be_read_is_unknown()
    {
        var workflow = new WorkflowFile(".github/workflows/ci.yml", "on:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n      - run: make\n");

        RepositoryFrame.Judge("main", new ActionsSettings(false, false), [workflow], mergeDeclaredNotToDeploy: true, releasedByBranch: true).MergeMayDeploy.Should().BeTrue("a job with no permissions takes a token that writes");
        RepositoryFrame.Judge("main", null, [workflow], mergeDeclaredNotToDeploy: true, releasedByBranch: true).MergeMayDeploy.Should().BeNull("a token that could not be read is not known");
        RepositoryFrame.Judge("main", new ActionsSettings(true, false), [workflow], mergeDeclaredNotToDeploy: true, releasedByBranch: true).MergeMayDeploy.Should().BeFalse();
    }

    [Theory]
    [InlineData("on:\n  push:\n    branches: [main]\npermissions: write-all\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n      - run: make\n")]
    [InlineData("on:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: ubuntu-latest\n    permissions:\n      id-token: write\n      contents: read\n    steps:\n      - run: make\n")]
    [InlineData("on:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: ubuntu-latest\n    permissions: write-all\n    steps:\n      - run: make\n")]
    public void A_deploying_write_is_read_at_the_level_of_the_workflow_and_at_the_level_of_the_job(string workflow)
    {
        RepositoryFrame.Judge("main", Safe, [new WorkflowFile(".github/workflows/ci.yml", workflow)], mergeDeclaredNotToDeploy: true, releasedByBranch: true).MergeMayDeploy.Should().BeTrue();
    }

    [Fact]
    public void A_release_branch_does_not_stand_for_the_declaration_that_a_merge_does_not_deploy()
    {
        var frame = RepositoryFrame.Judge("main", Safe, [new WorkflowFile(".github/workflows/ci.yml", IntegrationBuild)], mergeDeclaredNotToDeploy: false, releasedByBranch: true);

        frame.MergeMayDeploy.Should().BeTrue("a merge is known not to deploy only on the positive declaration (ADR 0063)");
    }

    [Fact]
    public void A_called_workflow_of_the_repository_adds_its_powers_to_its_caller()
    {
        var frame = RepositoryFrame.Judge("main", Safe, [
            new WorkflowFile(".github/workflows/ci.yml", "on: pull_request\njobs:\n  call:\n    uses: ./.github/workflows/publish.yml\n"),
            new WorkflowFile(".github/workflows/publish.yml", "on: workflow_call\njobs:\n  a:\n    runs-on: self-hosted\n    steps:\n      - run: make\n"),
        ], mergeDeclaredNotToDeploy: true);

        frame.BranchCanReachWriteCredential.Should().BeTrue();
        frame.Notices.Should().Contain(reason => reason.Contains("ci.yml") && reason.Contains("runner"));
    }

    [Fact]
    public void A_cycle_of_calls_is_not_known_and_ends()
    {
        var frame = RepositoryFrame.Judge("main", Safe, [
            new WorkflowFile(".github/workflows/a.yml", "on: pull_request\njobs:\n  x:\n    uses: ./.github/workflows/b.yml\n"),
            new WorkflowFile(".github/workflows/b.yml", "on: workflow_call\njobs:\n  y:\n    uses: ./.github/workflows/a.yml\n"),
        ], mergeDeclaredNotToDeploy: true);

        frame.BranchCanReachWriteCredential.Should().BeNull();
    }

    [Fact]
    public void A_wide_fan_of_calls_is_judged_once_per_workflow()
    {
        // Three levels of four hundred jobs that call the next level: judged once per workflow, not once per job
        static string Calling(string next) => "on: pull_request\njobs:\n" + string.Concat(Enumerable.Range(0, 400).Select(n => $"  j{n}:\n    uses: ./.github/workflows/{next}.yml\n"));
        var started = System.Diagnostics.Stopwatch.StartNew();

        var frame = RepositoryFrame.Judge("main", Safe, [
            new WorkflowFile(".github/workflows/a.yml", Calling("b")),
            new WorkflowFile(".github/workflows/b.yml", Calling("c").Replace("on: pull_request", "on: workflow_call", StringComparison.Ordinal)),
            new WorkflowFile(".github/workflows/c.yml", "on: workflow_call\njobs:\n  z:\n    runs-on: ubuntu-latest\n    permissions:\n      contents: write\n    steps:\n      - run: make\n"),
        ], mergeDeclaredNotToDeploy: true);

        frame.BranchCanReachWriteCredential.Should().BeTrue();
        started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    private static RepositoryFrame WithActions(params (string Path, string Text)[] actions) =>
        RepositoryFrame.Judge("main", Safe, [
            new WorkflowFile(".github/workflows/ci.yml", Workflow("  push:\n", "      - uses: ./.github/actions/image/\n")),
            .. actions.Select(action => new WorkflowFile(action.Path, action.Text)),
        ], mergeDeclaredNotToDeploy: true);

    private static string Composite(string step) => $"name: image\nruns:\n  using: composite\n  steps:\n    - {step}\n";

    [Fact]
    public void An_action_of_the_repository_that_only_builds_keeps_nothing_out()
    {
        var frame = WithActions((".github/actions/image/action.yml", Composite("run: docker build .")));

        frame.MergeMayDeploy.Should().BeFalse();
        frame.BranchCanReachWriteCredential.Should().BeFalse();
        frame.Reasons.Should().BeEmpty("an action is judged where a workflow uses it, never as a workflow of its own");
    }

    [Theory]
    [InlineData("run: docker push example/app")]
    [InlineData("run: kubectl apply -f k8s")]
    public void What_an_action_of_the_repository_publishes_or_applies_is_its_callers(string step)
    {
        var frame = WithActions((".github/actions/image/action.yaml", Composite(step)));

        frame.MergeMayDeploy.Should().BeTrue();
        frame.Reasons.Should().ContainSingle().Which.Should().Contain(".github/workflows/ci.yml");
    }

    [Fact]
    public void An_action_that_another_one_uses_counts_too()
    {
        WithActions(
            (".github/actions/image/action.yml", Composite("uses: ./.github/actions/ship")),
            (".github/actions/ship/action.yml", Composite("run: docker push example/app"))).MergeMayDeploy.Should().BeTrue();
    }

    [Theory]
    [InlineData(".github/actions/other/action.yml", "runs:\n  using: composite\n  steps: []\n")]
    [InlineData(".github/actions/image/action.yml", "runs:\n  using: node24\n  main: index.js\n")]
    [InlineData(".github/actions/image/action.yml", "not an action")]
    [InlineData(".github/actions/image/action.yml", "runs:\n  using: composite\n  steps:\n    - uses: ./.github/actions/image\n")]
    public void An_action_of_the_repository_that_is_absent_a_program_unreadable_or_its_own_caller_is_not_known(string path, string text)
    {
        var frame = WithActions((path, text));

        frame.BranchCanReachWriteCredential.Should().BeNull();
        frame.MergeMayDeploy.Should().BeNull();
        frame.Reasons.Should().ContainSingle().Which.Should().Contain("calls a workflow or an action that is not read");
    }

    [Theory]
    [InlineData(".github/workflows/action.yml")]
    [InlineData("elsewhere/other.yml")]
    public void Only_an_action_file_out_of_the_folder_of_the_workflows_is_not_judged_as_a_workflow(string path)
    {
        Judge("on: push\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n      - run: docker push example/app\n", path: path).MergeMayDeploy.Should().BeTrue();
    }

    [Theory]
    [InlineData("../elsewhere")]
    [InlineData("a?ref=other")]
    [InlineData("")]
    public void A_folder_that_is_not_a_plain_path_of_the_repository_has_no_action_to_read(string folder)
    {
        WorkflowStructure.ActionFiles(folder).Should().BeEmpty();
    }

    [Fact]
    public void A_workflow_of_another_repository_that_a_job_calls_is_not_known()
    {
        var frame = Judge("on: pull_request\njobs:\n  a:\n    uses: example/pipelines/.github/workflows/build.yml@v1\n");

        frame.BranchCanReachWriteCredential.Should().BeNull();
        frame.Reasons.Should().Contain(reason => reason.Contains("calls a workflow or an action that is not read"));
    }

    [Theory]
    [InlineData(false, false, "can write")]
    [InlineData(true, true, "approve pull requests")]
    public void The_settings_of_the_workflows_bound_the_agents_branch(bool readOnly, bool mayApprove, string said)
    {
        var frame = Judge(Ci, new ActionsSettings(readOnly, mayApprove));

        frame.BranchCanReachWriteCredential.Should().BeTrue();
        frame.Notices.Should().Contain(reason => reason.Contains(said));
    }

    [Fact]
    public void Settings_that_could_not_be_read_leave_the_agents_branch_unknown()
    {
        RepositoryFrame.Judge("main", null, [], mergeDeclaredNotToDeploy: true).BranchCanReachWriteCredential.Should().BeNull();
    }

    [Fact]
    public void Workflows_that_could_not_be_read_leave_both_unknown()
    {
        var unread = RepositoryFrame.Judge("main", Safe, null, mergeDeclaredNotToDeploy: true);

        unread.MergeMayDeploy.Should().BeNull();
        unread.BranchCanReachWriteCredential.Should().BeNull();
    }

    [Theory]
    [InlineData("on: [push\njobs: {")]
    [InlineData("x: &a [push]\non: *a\njobs: {}\n")]
    [InlineData("on: push\n!!str permissions: write-all\njobs: {}\n")]
    public void A_workflow_that_does_not_read_leaves_both_unknown(string text)
    {
        var frame = Judge(text);

        frame.MergeMayDeploy.Should().BeNull();
        frame.BranchCanReachWriteCredential.Should().BeNull();
        frame.Reasons.Should().Contain(reason => reason.Contains("does not read"));
    }

    [Fact]
    public void What_was_raised_is_not_lowered_by_what_could_not_be_read()
    {
        RepositoryFrame.Judge("main", Safe, [new WorkflowFile("a.yml", "on: [push"), new WorkflowFile("b.yml", "on: pull_request_target\njobs: {}")], true)
            .BranchCanReachWriteCredential.Should().BeTrue("what was read raised it");
    }

    [Fact]
    public void An_unknown_frame_says_why()
    {
        var unknown = RepositoryFrame.Unknown("the forge did not answer");

        (unknown.MergeMayDeploy, unknown.BranchCanReachWriteCredential).Should().Be((null, null));
        unknown.Reasons.Should().Equal("the forge did not answer");
    }
}
