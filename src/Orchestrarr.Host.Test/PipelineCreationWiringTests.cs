using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

/// <summary>Which change is read as the creation of a pipeline when the control plane reads a free agent's branch (ADR 0071): the operation of a repository with no pipeline, and no other.</summary>
public sealed class PipelineCreationWiringTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private static PlanEntry Entry(string kind) =>
        new("p", "tiny", kind, "o", ["o/tiny"], World.Git, new MissionBudget(1, 1, 1), new Validation("x"), T0, Brief: new ProblemBrief(kind, "o/tiny", "1", false));

    private static readonly BranchChange WorkflowAndCode = new("base", 0, 1,
        [new BranchFile(".github/workflows/ci.yml", "added", 3, "@@ -0,0 +1,3 @@\n+name: ci\n+permissions:\n+  contents: read"), new BranchFile("greeting.js", "modified", 2, "@@ -1 +1 @@\n-a\n+b")], true);

    private static readonly Dictionary<string, string?> None = [];

    private static readonly Dictionary<string, string?> Plain = new() { [".github/workflows/ci.yml"] = "name: ci\non:\n  pull_request:\npermissions:\n  contents: read\njobs:\n  check:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: npm test\n" };

    [Fact]
    public void The_creation_of_a_pipeline_carries_new_files_only_and_no_other_operation_is_held_to_it()
    {
        MissionRunnerEndpoints.PolicyRefusalOf(Entry("NoPipeline"), [], WorkflowAndCode, None, Plain).Should().Contain("greeting.js");
        (MissionRunnerEndpoints.PolicyRefusalOf(Entry("FailingCi"), [], WorkflowAndCode, None, Plain) ?? string.Empty).Should().NotContain("creating a pipeline");
    }

    [Fact]
    public void A_registry_that_the_description_declares_is_given_to_the_policy_and_no_other()
    {
        var lockFile = new BranchChange("base", 0, 1, [new BranchFile("package-lock.json", "modified", 1, "@@ -1 +1 @@\n-  \"resolved\": \"https://registry.npmjs.org/a.tgz\"\n+  \"resolved\": \"https://packages.example.org/a.tgz\"")], true);

        MissionRunnerEndpoints.PolicyRefusalOf(Entry("DependencyUpdate"), [], lockFile, None, None).Should().Contain("not a registry");
        MissionRunnerEndpoints.PolicyRefusalOf(Entry("DependencyUpdate"), [], lockFile, None, None, ["packages.example.org"]).Should().BeNull();
    }
}
