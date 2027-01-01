using AwesomeAssertions;
using NSubstitute;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

public sealed class OpenFlawsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PlanEntry Alerts() => new("p", "example/shop", "DependencyAlert", "Mend the flaws", ["example/shop"], World.Release, new MissionBudget(30, 3, 50), new Validation("alice"), DateTimeOffset.UnixEpoch);

    private static IDependencyFindings Says(params DependencyFinding[] findings)
    {
        var source = Substitute.For<IDependencyFindings>();
        source.ReadAsync("example/shop", Arg.Any<CancellationToken>()).Returns(findings);
        return source;
    }

    [Theory]
    [InlineData(World.Git)]
    [InlineData(World.Release)]
    public async Task Only_the_staging_world_is_told_and_the_source_is_not_asked_for_the_others(World world)
    {
        var source = Says(new DependencyFinding("advisory", "tar", null, "8.2.2", "low", null, null));

        (await OpenFlaws.ReadAsync(Alerts(), world, source, Ct)).Should().BeNull();

        await source.DidNotReceive().ReadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_source_that_lists_nothing_adds_nothing() => (await OpenFlaws.ReadAsync(Alerts(), World.Staging, Says(), Ct)).Should().BeNull();
}
