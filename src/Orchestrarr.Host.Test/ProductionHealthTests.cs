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
        public Task<string?> ReadAsync(string repository, CancellationToken cancellationToken) => Task.FromResult<string?>(repository == "example/lab" ? "lab says fine" : null);
    }

    [Fact]
    public async Task A_repository_with_a_release_branch_is_read_in_production_and_the_others_by_the_lab_reader()
    {
        var lab = new LabHealth();
        var production = Substitute.For<IProductionView>();
        production.ReadAsync("example/shop", Arg.Any<CancellationToken>()).Returns(new ProductionView("shop", "Healthy", ["registry.example/shop:1.2.3"]));
        var health = new ProductionHealth(lab, Catalog, production);

        (await health.ReadAsync("example/shop", Ct)).Should().Contain("shop as Healthy").And.Contain("registry.example/shop:1.2.3").And.Contain("read by the control plane");
        (await health.ReadAsync("example/lab", Ct)).Should().Be("lab says fine");
        await production.DidNotReceive().ReadAsync("example/lab", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_production_that_cannot_be_read_is_not_known_and_never_looks_healthy()
    {
        var production = Substitute.For<IProductionView>();
        production.ReadAsync("example/shop", Arg.Any<CancellationToken>()).Returns((ProductionView?)null);

        var said = await new ProductionHealth(null, Catalog, production).ReadAsync("example/shop", Ct);

        said.Should().Contain("not known").And.NotContain("Healthy");
        (await new ProductionHealth(null, Catalog, production).ReadAsync("example/lab", Ct)).Should().BeNull("no lab reader, no word");
    }
}
