using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Forge;

namespace Orchestrarr.Core.Test.Decisions;

public sealed class ApplicationCatalogTests
{
    private const string Full = """
        { "applications": [ {
          "id": "repository:example/shop", "kind": "own", "source": "example/shop",
          "qualify": { "mode": "smoke" },
          "promote": { "rollback": "previous-tag", "check": "/health" },
          "update": { "promote": ["patch", "minor"] } } ] }
        """;

    [Fact]
    public void A_full_description_says_what_may_be_done_and_how_far_an_update_may_go()
    {
        var catalog = ApplicationCatalog.Parse(Full);

        var shop = catalog.Find("repository:example/shop")!;
        shop.Kind.Should().Be("own");
        shop.Source.Should().Be("example/shop");
        shop.Qualify.Should().Be(QualifyMode.Smoke);
        shop.CanRollBack.Should().BeTrue();
        shop.HasCheckAfterDeploy.Should().BeTrue();
        shop.PromotesAutomatically.Should().Equal(UpdateKind.Patch, UpdateKind.Minor);
        catalog.Find("repository:example/other").Should().BeNull();
    }

    [Fact]
    public void Only_the_id_the_kind_and_the_source_are_required_and_a_missing_field_is_unknown_never_guessed()
    {
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/a", "kind": "thirdParty", "source": "example/a" } ] }""");

        var a = catalog.Find("repository:example/a")!;
        a.Qualify.Should().Be(QualifyMode.Unknown);
        a.CanRollBack.Should().BeFalse();
        a.HasCheckAfterDeploy.Should().BeFalse();
        a.PromotesAutomatically.Should().BeEmpty("nothing is promoted unless the description says which classes may be");
        a.MergeDoesNotDeploy.Should().BeFalse("a merge is known not to deploy only when the description says so");
    }

    [Theory]
    [InlineData("false", true)]
    [InlineData("\"false\"", true)]
    [InlineData("true", false)]
    [InlineData("\"True\"", false)]
    [InlineData("null", false)]
    public void A_merge_is_declared_not_to_deploy_only_by_mergeDeploys_false(string value, bool declared)
    {
        var catalog = ApplicationCatalog.Parse($$"""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "promote": { "mergeDeploys": {{value}} } } ] }""");

        catalog.Find("repository:example/a")!.MergeDoesNotDeploy.Should().Be(declared);
    }

    [Fact]
    public void A_repository_may_set_the_budget_of_its_missions_and_a_budget_that_cannot_be_read_stops_the_start()
    {
        // CASE-14: the operator sets the budget per application, generous by default
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "budget": { "minutes": 2, "attempts": 1 } }, { "id": "repository:example/b", "kind": "own", "source": "x" } ] }""");

        catalog.Find("repository:example/a")!.BudgetMinutes.Should().Be(2);
        catalog.Find("repository:example/a")!.BudgetAttempts.Should().Be(1);
        catalog.Find("repository:example/b")!.BudgetMinutes.Should().BeNull("the default of the control plane holds");

        var zero = () => ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "budget": { "minutes": 0 } } ] }""");
        zero.Should().Throw<InvalidOperationException>().WithMessage("*budget.minutes of 'repository:example/a' is a positive number*");
        var elsewhere = () => ApplicationCatalog.Parse("""{ "applications": [ { "id": "shop", "kind": "own", "source": "x", "budget": { "attempts": 2 } } ] }""");
        elsewhere.Should().Throw<InvalidOperationException>().WithMessage("*budget of 'shop' is said of the repository*");
    }

    [Theory]
    [InlineData("full-stack", true)]
    [InlineData("dependencies", false)]
    [InlineData("blank-machine", false)]
    public void Only_a_repository_declared_full_stack_is_proved_as_its_whole_stack_in_staging(string requirement, bool whole)
    {
        // ADR 0066: the stack is run when the description says the application needs it, never guessed from the files
        var catalog = ApplicationCatalog.Parse($$"""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "staging": { "requirement": "{{requirement}}" } }, { "id": "repository:example/b", "kind": "own", "source": "x" } ] }""");

        catalog.Find("repository:example/a")!.WholeStackInStaging.Should().Be(whole);
        catalog.Find("repository:example/b")!.WholeStackInStaging.Should().BeFalse("what is not declared is proved by its tests alone");
    }

    [Theory]
    [InlineData("repository:example/a", "everything", "*staging requirement of 'repository:example/a' is blank-machine, dependencies or full-stack*")]
    [InlineData("shop", "full-stack", "*staging requirement of 'shop' is said of the repository*")]
    [InlineData("shop", "dependencies", "*staging requirement of 'shop' is said of the repository*")]
    public void A_staging_requirement_that_cannot_be_read_where_it_is_written_stops_the_start(string id, string requirement, string message)
    {
        var read = () => ApplicationCatalog.Parse($$"""{ "applications": [ { "id": "{{id}}", "kind": "own", "source": "x", "staging": { "requirement": "{{requirement}}" } } ] }""");

        read.Should().Throw<InvalidOperationException>().WithMessage(message);
    }

    [Theory]
    [InlineData("repository:example/a", "\"no\"", "*mergeDeploys of 'repository:example/a' is true or false*")]
    [InlineData("repository:example/a", "0", "*mergeDeploys of 'repository:example/a' is true or false*")]
    [InlineData("shop", "false", "*mergeDeploys of 'shop' is said of a repository*")]
    public void A_mergeDeploys_that_cannot_be_read_where_it_is_written_stops_the_start(string id, string value, string message)
    {
        var read = () => ApplicationCatalog.Parse($$"""{ "applications": [ { "id": "{{id}}", "kind": "own", "source": "x", "promote": { "mergeDeploys": {{value}} } } ] }""");

        read.Should().Throw<InvalidOperationException>().WithMessage(message);
    }

    [Fact]
    public void The_version_changes_with_the_content_and_is_empty_without_descriptions()
    {
        var one = ApplicationCatalog.Parse(Full).Version;

        one.Should().HaveLength(12);
        ApplicationCatalog.Parse(Full).Version.Should().Be(one);
        ApplicationCatalog.Parse(Full.Replace("smoke", "e2e", StringComparison.Ordinal)).Version.Should().NotBe(one);
        ApplicationCatalog.Parse("""{ "applications": [] }""").Version.Should().BeEmpty();
        new EmptyApplicationCatalog().Version.Should().BeEmpty();
        new EmptyApplicationCatalog().Find("repository:example/shop").Should().BeNull();
    }

    [Theory]
    [InlineData("""{ "applications": [ { "kind": "own", "source": "x" } ] }""", "id, a kind and a source")]
    [InlineData("""{ "applications": [ { "id": "a", "source": "x" } ] }""", "id, a kind and a source")]
    [InlineData("""{ "applications": [ { "id": "a", "kind": "own" } ] }""", "id, a kind and a source")]
    [InlineData("""{ "applications": [ { "id": "a", "kind": "mine", "source": "x" } ] }""", "own or thirdParty")]
    [InlineData("""{ "applications": [ { "id": "a", "kind": "own", "source": "x" }, { "id": "a", "kind": "own", "source": "y" } ] }""", "described twice")]
    [InlineData("""{ "applications": [ { "id": "a", "kind": "own", "source": "x", "qualify": { "mode": "magic" } } ] }""", "cannot be read")]
    [InlineData("not json", "cannot be read")]
    public void A_wrong_description_stops_the_start_and_says_why(string content, string message)
    {
        var read = () => ApplicationCatalog.Parse(content);

        read.Should().Throw<InvalidOperationException>().WithMessage($"*{message}*");
    }

    [Fact]
    public void Classes_that_are_not_a_kind_of_update_are_ignored()
    {
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "a", "kind": "own", "source": "x", "update": { "promote": ["unknown", "patch", "patch"] } } ] }""");

        catalog.Find("a")!.PromotesAutomatically.Should().Equal(UpdateKind.Patch);
    }
}
