using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

public sealed class MissionMachineLeaseTests
{
    private static ApplicationDescription Described(string? releaseBranch) =>
        new("repository:example/shop", "own", "example/shop", ReleaseBranch: releaseBranch);

    [Fact]
    public void A_release_through_the_release_branch_takes_no_lab_machine_and_the_other_worlds_keep_theirs()
    {
        MissionRunnerEndpoints.TakesMachine(World.Staging, Described("production")).Should().BeTrue("the staging world always works on a machine");
        MissionRunnerEndpoints.TakesMachine(World.Release, Described("production")).Should().BeFalse("the forge releases it, there is nothing to deploy on a lab machine");
        MissionRunnerEndpoints.TakesMachine(World.Release, Described(null)).Should().BeTrue("a release that deploys on a deployment machine holds one");
        MissionRunnerEndpoints.TakesMachine(World.Release, null).Should().BeTrue("a repository with no description is not released through a branch");
        MissionRunnerEndpoints.TakesMachine(World.Git, Described("production")).Should().BeFalse("the Git world has no machine");
        MissionRunnerEndpoints.TakesMachine(World.Release, new ApplicationDescription("repository:example/infra", "own", "example/infra", MergeIsTheRelease: true)).Should().BeFalse("a merge that is the release is made on the forge (ADR 0119)");
    }
}
