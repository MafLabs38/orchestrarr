using NSubstitute;
using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

/// <summary>What the controller reads of the health of a released application is what the control plane read in Portarr, never a word of the worker (ADR 0098).</summary>
public sealed class ProductionHealthTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static readonly ApplicationCatalog Catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/shop", "kind": "own", "source": "example/shop", "promote": { "mergeDeploys": false, "release": "main" } }, { "id": "repository:example/lab", "kind": "own", "source": "example/lab" } ] }""");

    private sealed class LabHealth : ISandboxHealth
    {
        public Task<string?> ReadAsync(string repository, IReadOnlyList<string> applicationIds, CancellationToken cancellationToken) => Task.FromResult<string?>(repository == "example/lab" ? "lab says fine" : null);
    }

    [Fact]
    public async Task A_repository_with_a_release_branch_is_read_in_production_and_the_others_by_the_lab_reader()
    {
        var lab = new LabHealth();
        var production = Substitute.For<IProductionView>();
        production.ReadAsync("example/shop", Arg.Any<CancellationToken>()).Returns(new ProductionView("shop", "Healthy", ["registry.example/shop:1.2.3"]));
        var health = new ProductionHealth(lab, Catalog, production);

        (await health.ReadAsync("example/shop", [], Ct)).Should().Contain("shop as Healthy").And.Contain("registry.example/shop:1.2.3").And.Contain("read by the control plane");
        (await health.ReadAsync("example/lab", [], Ct)).Should().Be("lab says fine");
        await production.DidNotReceive().ReadAsync("example/lab", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_repository_that_names_the_applications_it_releases_is_read_by_those_names()
    {
        // ADR 0125
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/suite", "kind": "own", "source": "x", "promote": { "mergeDeploys": false, "release": "main", "applications": ["shop", "shop-api"] } } ] }""");
        var production = Substitute.For<IProductionView>();
        production.ReadAsync("shop", Arg.Any<CancellationToken>()).Returns(new ProductionView("shop", "Healthy", ["example/shop:2"]));
        production.ReadAsync("shop-api", Arg.Any<CancellationToken>()).Returns(new ProductionView("shop-api", "Healthy", ["example/shop-api:2"]));

        (await new ProductionHealth(null, catalog, production).ReadAsync("example/suite", ["dependency"], Ct)).Should().Contain("shop as Healthy").And.Contain("shop-api as Healthy");
        await production.DidNotReceive().ReadAsync("example/suite", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_production_that_cannot_be_read_is_not_known_and_never_looks_healthy()
    {
        var production = Substitute.For<IProductionView>();
        production.ReadAsync("example/shop", Arg.Any<CancellationToken>()).Returns((ProductionView?)null);

        var said = await new ProductionHealth(null, Catalog, production).ReadAsync("example/shop", [], Ct);

        said.Should().Contain("not known").And.NotContain("Healthy");
        (await new ProductionHealth(null, Catalog, production).ReadAsync("example/lab", [], Ct)).Should().BeNull("no lab reader, no word");
    }


    [Fact]
    public async Task Where_the_merge_is_the_release_the_applications_of_the_problem_are_read_and_one_that_is_not_healthy_is_what_is_said()
    {
        // ADR 0119: the repository deploys applications that somebody else makes; none is named like it
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/infra", "kind": "own", "source": "example/infra", "promote": { "mergeIsRelease": true } } ] }""");
        var production = Substitute.For<IProductionView>();
        production.ReadAsync("browser", Arg.Any<CancellationToken>()).Returns(new ProductionView("browser", "Healthy", ["example/browser:v2"]));
        production.ReadAsync("player", Arg.Any<CancellationToken>()).Returns(new ProductionView("player", "Degraded", ["example/player:1.5"]));
        var health = new ProductionHealth(null, catalog, production);

        var one = await health.ReadAsync("example/infra", ["browser"], Ct);
        var both = await health.ReadAsync("example/infra", ["browser", "player"], Ct);
        var unknown = await health.ReadAsync("example/infra", ["browser", "ghost"], Ct);

        one.Should().Contain("browser as Healthy in production").And.Contain("example/browser:v2");
        ProductionHealth.IsNotHealthy(one).Should().BeFalse();
        both.Should().Contain("player as Degraded").And.NotContain("browser as Healthy", "the healthy one does not hide the other");
        ProductionHealth.IsNotHealthy(both).Should().BeTrue();
        ProductionHealth.IsUnreadable(unknown).Should().BeTrue("an application that Portarr does not show is not known to be up");
        await production.DidNotReceive().ReadAsync("example/infra", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Where_a_deployer_applies_the_release_branch_the_applications_of_the_problem_are_read()
    {
        // ADR 0122: the repository describes applications that somebody else makes; none is named like it
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/stack", "kind": "own", "source": "example/stack", "promote": { "mergeDeploys": false, "release": "main", "deployStatus": "deploy/server-1" } } ] }""");
        var production = Substitute.For<IProductionView>();
        production.ReadAsync("indexer", Arg.Any<CancellationToken>()).Returns(new ProductionView("indexer", "Healthy", ["example/indexer:2"]));

        var said = await new ProductionHealth(null, catalog, production).ReadAsync("example/stack", ["indexer"], Ct);

        said.Should().Contain("indexer as Healthy in production");
        production.ReadAsync("stack", Arg.Any<CancellationToken>()).Returns((ProductionView?)null);
        (await new ProductionHealth(null, catalog, production).ReadAsync("example/stack", ["stack"], Ct)).Should().BeNull("a problem filed under the name of the repository, which Portarr does not show, names no application that runs");
        ProductionHealth.IsUnreadable(await new ProductionHealth(null, catalog, production).ReadAsync("example/stack", ["ghost"], Ct)).Should().BeTrue("any other name that Portarr does not show is not known to be up");
        production.ReadAsync("stack", Arg.Any<CancellationToken>()).Returns(new ProductionView("stack", "Degraded", ["example/stack:1"]));
        (await new ProductionHealth(null, catalog, production).ReadAsync("example/stack", ["stack"], Ct)).Should().Contain("stack as Degraded", "an application that really runs under the name of the repository is read like any other");
        await production.DidNotReceive().ReadAsync("example/stack", Arg.Any<CancellationToken>());
    }
}
