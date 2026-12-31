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
    public void A_full_description_says_where_the_application_comes_from()
    {
        var catalog = ApplicationCatalog.Parse(Full);

        var shop = catalog.Find("repository:example/shop")!;
        shop.Kind.Should().Be("own");
        shop.Source.Should().Be("example/shop");
        catalog.Find("repository:example/other").Should().BeNull();
    }

    [Fact]
    public void Only_the_id_the_kind_and_the_source_are_required_and_a_missing_field_is_unknown_never_guessed()
    {
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/a", "kind": "thirdParty", "source": "example/a" } ] }""");

        var a = catalog.Find("repository:example/a")!;
        a.MergeDoesNotDeploy.Should().BeFalse("a merge is known not to deploy only when the description says so");
    }

    [Fact]
    public void A_description_that_still_writes_the_fields_nothing_reads_any_more_loads_and_says_the_rest()
    {
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "example/a", "qualify": { "mode": "magic" }, "promote": { "rollback": "tag", "check": "/health", "mergeDeploys": false }, "update": { "promote": ["patch"] } } ] }""");

        catalog.Find("repository:example/a")!.MergeDoesNotDeploy.Should().BeTrue("what is still read is read from the same block");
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
    public void A_repository_may_declare_the_registries_its_dependencies_come_from_and_an_address_or_another_kind_of_entry_is_refused()
    {
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "dependencies": { "registries": [ "Packages.Example.org", "mirror.example.org", "packages.example.org" ] } }, { "id": "repository:example/b", "kind": "own", "source": "x" } ] }""");

        catalog.Find("repository:example/a")!.Registries.Should().Equal("packages.example.org", "mirror.example.org");
        catalog.Find("repository:example/b")!.Registries.Should().BeNull();
        var address = RefusalIn("""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "dependencies": { "registries": [ "https://packages.example.org/simple" ] } } ] }""");
        address.Should().Match("*dependencies.registries of 'repository:example/a'*host names*");
        foreach (var wrong in new[] { "mirror.example.org:8443", "10.0.0.10", "localhost", "*.example.org", "example.org/simple" })
        {
            var invalid = RefusalIn($$"""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "dependencies": { "registries": [ "{{wrong}}" ] } } ] }""");
            invalid.Should().Match("*dependencies.registries*", $"'{wrong}' is not a host name");
        }
        var image = RefusalIn("""{ "applications": [ { "id": "image:example/a", "kind": "own", "source": "x", "dependencies": { "registries": [ "packages.example.org" ] } } ] }""");
        image.Should().Match("*dependencies.registries of 'image:example/a' is said of the repository*");
    }

    [Fact]
    public void A_repository_may_set_the_budget_of_its_missions_and_a_budget_that_cannot_be_read_is_refused()
    {
        // CASE-14: the operator sets the budget per application, generous by default
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "budget": { "minutes": 2, "attempts": 1 } }, { "id": "repository:example/b", "kind": "own", "source": "x" } ] }""");

        catalog.Find("repository:example/a")!.BudgetMinutes.Should().Be(2);
        catalog.Find("repository:example/a")!.BudgetAttempts.Should().Be(1);
        catalog.Find("repository:example/b")!.BudgetMinutes.Should().BeNull("the default of the control plane holds");

        var zero = RefusalIn("""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "budget": { "minutes": 0 } } ] }""");
        zero.Should().Match("*budget.minutes of 'repository:example/a' is a positive number*");
        var elsewhere = RefusalIn("""{ "applications": [ { "id": "shop", "kind": "own", "source": "x", "budget": { "attempts": 2 } } ] }""");
        elsewhere.Should().Match("*budget of 'shop' is said of the repository*");
    }

    [Fact]
    public void A_repository_declares_the_command_that_proves_its_deployment_by_its_effect()
    {
        // CASE-18: written by the maintainer in the private description; a repository that declares none is verified by its health check alone
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "promote": { "verify": "  docker exec \"$ORCH_CONTAINER\" sh /app/backup.sh  " } }, { "id": "repository:example/b", "kind": "own", "source": "x" } ] }""");

        catalog.Find("repository:example/a")!.VerifyCommand.Should().Be("docker exec \"$ORCH_CONTAINER\" sh /app/backup.sh");
        catalog.Find("repository:example/b")!.VerifyCommand.Should().BeNull();
    }

    [Theory]
    [InlineData("repository:example/a", "", "*promote.verify of 'repository:example/a' is one line*")]
    [InlineData("repository:example/a", "one\\ntwo", "*promote.verify of 'repository:example/a' is one line*")]
    [InlineData("shop", "true", "*promote.verify of 'shop' is said of the repository*")]
    public void A_declared_verification_that_cannot_be_read_where_it_is_written_is_refused(string id, string command, string message)
    {
        var read = RefusalIn($$"""{ "applications": [ { "id": "{{id}}", "kind": "own", "source": "x", "promote": { "verify": "{{command}}" } } ] }""");

        read.Should().Match(message);
    }

    [Fact]
    public void A_declared_verification_has_a_bounded_length()
    {
        var read = RefusalIn($$"""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "promote": { "verify": "{{new string('x', ApplicationCatalog.MaxVerifyLength + 1)}}" } } ] }""");

        read.Should().Match("*at most 500 characters*");
    }

    [Fact]
    public void A_repository_that_carries_data_declares_how_it_is_saved_and_loaded_again_and_how_it_is_known_alive()
    {
        // CASE-12: a database has no health route; its backup and restore are commands of the maintainer, never of an agent
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/db", "kind": "own", "source": "x", "promote": { "check": "tcp", "verify": "check-rows", "backup": "  dump > \"$ORCH_BACKUP\" ", "restore": "load < \"$ORCH_BACKUP\"" } }, { "id": "repository:example/web", "kind": "own", "source": "x", "promote": { "verify": "check-rows" } } ] }""");

        var declared = catalog.Find("repository:example/db")!.Declared!;
        declared.Backup.Should().Be("dump > \"$ORCH_BACKUP\"");
        declared.Restore.Should().Be("load < \"$ORCH_BACKUP\"");
        declared.CheckByPort.Should().BeTrue();
        declared.Migrates.Should().BeTrue();
        var web = catalog.Find("repository:example/web")!.Declared!;
        (web.Backup, web.Restore, web.CheckByPort, web.Migrates).Should().Be((null, null, false, false));
    }

    [Theory]
    [InlineData("\"backup\": \"dump\", \"verify\": \"v\"", "*promote.backup and the promote.restore of 'repository:example/a' are written together*")]
    [InlineData("\"restore\": \"load\", \"verify\": \"v\"", "*promote.backup and the promote.restore of 'repository:example/a' are written together*")]
    [InlineData("\"backup\": \"dump\", \"restore\": \"load\"", "*promote.backup of 'repository:example/a' needs a promote.verify*")]
    [InlineData("\"backup\": \"a\\nb\", \"restore\": \"load\", \"verify\": \"v\"", "*promote.backup of 'repository:example/a' is one line*")]
    [InlineData("\"restore\": \"\", \"backup\": \"dump\", \"verify\": \"v\"", "*promote.restore of 'repository:example/a' is one line*")]
    public void A_backup_without_its_restore_or_without_the_check_of_the_data_is_refused(string promote, string message)
    {
        var read = RefusalIn($$"""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "promote": { {{promote}} } } ] }""");

        read.Should().Match(message);
    }

    [Theory]
    [InlineData("backup", "shop")]
    [InlineData("restore", "shop")]
    [InlineData("check", "shop")]
    public void The_commands_around_a_deployment_are_said_of_the_repository_that_is_deployed(string key, string id)
    {
        var read = RefusalIn($$"""{ "applications": [ { "id": "{{id}}", "kind": "own", "source": "x", "promote": { "{{key}}": "tcp" } } ] }""");

        read.Should().Match($"*promote.{key} of 'shop' is said of the repository*");
    }

    [Theory]
    [InlineData("\"tcp\"", true)]
    [InlineData("\"http\"", false)]
    [InlineData("\"/health\"", false)]
    [InlineData("{ \"path\": \"/health\" }", false)]
    public void Only_the_word_tcp_makes_a_port_the_check_of_a_deployment(string check, bool byPort)
    {
        var catalog = ApplicationCatalog.Parse($$"""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "promote": { "check": {{check}} } } ] }""");

        catalog.Find("repository:example/a")!.CheckByPort.Should().Be(byPort);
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
    public void A_staging_requirement_that_cannot_be_read_where_it_is_written_is_refused(string id, string requirement, string message)
    {
        var read = RefusalIn($$"""{ "applications": [ { "id": "{{id}}", "kind": "own", "source": "x", "staging": { "requirement": "{{requirement}}" } } ] }""");

        read.Should().Match(message);
    }

    [Theory]
    [InlineData("repository:example/a", "\"no\"", "*mergeDeploys of 'repository:example/a' is true or false*")]
    [InlineData("repository:example/a", "0", "*mergeDeploys of 'repository:example/a' is true or false*")]
    [InlineData("shop", "false", "*mergeDeploys of 'shop' is said of a repository*")]
    public void A_mergeDeploys_that_cannot_be_read_where_it_is_written_is_refused(string id, string value, string message)
    {
        var read = RefusalIn($$"""{ "applications": [ { "id": "{{id}}", "kind": "own", "source": "x", "promote": { "mergeDeploys": {{value}} } } ] }""");

        read.Should().Match(message);
    }

    [Theory]
    [InlineData("main", "main")]
    [InlineData(" production ", "production")]
    [InlineData("release/stable", "release/stable")]
    public void A_release_branch_is_read_from_the_repository_whose_merge_does_not_deploy(string written, string branch)
    {
        var catalog = ApplicationCatalog.Parse($$"""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "promote": { "mergeDeploys": false, "release": "{{written}}" } } ] }""");

        catalog.Find("repository:example/a")!.ReleaseBranch.Should().Be(branch);
        ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "promote": { "mergeDeploys": false } } ] }""").Find("repository:example/a")!.ReleaseBranch.Should().BeNull();
    }

    [Theory]
    [InlineData("repository:example/a", "true", "main", "*needs promote.mergeDeploys: false*")]
    [InlineData("repository:example/a", "false", "-bad", "*is the name of a branch*")]
    [InlineData("repository:example/a", "false", "a b", "*is the name of a branch*")]
    [InlineData("repository:example/a", "false", "", "*is the name of a branch*")]
    [InlineData("repository:example/a", "false", "a/../b", "*is the name of a branch*")]
    [InlineData("repository:example/a", "false", "release/", "*is the name of a branch*")]
    [InlineData("shop", "false", "main", "*mergeDeploys of 'shop' is said of a repository*")]
    public void A_release_branch_that_cannot_be_read_where_it_is_written_is_refused(string id, string mergeDeploys, string release, string message)
    {
        var read = RefusalIn($$"""{ "applications": [ { "id": "{{id}}", "kind": "own", "source": "x", "promote": { "mergeDeploys": {{mergeDeploys}}, "release": "{{release}}" } } ] }""");

        read.Should().Match(message);
    }

    [Fact]
    public void A_release_branch_with_no_declaration_that_a_merge_does_not_deploy_is_refused()
    {
        var read = RefusalIn("""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "promote": { "release": "main" } } ] }""");

        read.Should().Match("*needs promote.mergeDeploys: false*");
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
    [InlineData("""{ "applications": [ { "id": "a", "kind": "own", "source": "x", "budget": { "minutes": "soon" } } ] }""", "could not be converted")]
    [InlineData("""{ "applications": [ null ] }""", "is empty")]
    [InlineData("""{ "applications": [ 12 ] }""", "could not be converted")]
    public void A_wrong_application_is_set_aside_and_says_why(string content, string message)
    {
        var catalog = ApplicationCatalog.Parse(content);

        catalog.Refused.Should().NotBeEmpty();
        catalog.Refused[0].Reason.Should().Contain(message);
        catalog.Find("a").Should().BeNull();
        catalog.Version.Should().NotBeEmpty();
    }

    [Fact]
    public void A_wrong_application_takes_nothing_else_down_and_its_repository_is_named()
    {
        IApplicationCatalog catalog = ApplicationCatalog.Parse("""
            { "applications": [
              { "id": "repository:example/site", "kind": "own", "source": "example/site", "promote": { "mergeDeploys": false, "release": "main", "deployStatus": "deploy/server-1", "applications": ["site"] } },
              { "id": "repository:example/shop", "kind": "own", "source": "example/shop" },
              { "id": "old-app", "kind": "mine", "source": { "repository": "example/old" } } ] }
            """);

        catalog.Find("repository:example/shop").Should().NotBeNull();
        catalog.Find("repository:example/site").Should().BeNull();
        catalog.Refused.Select(refused => refused.Subject).Should().Equal("example/site", "example/old");
        catalog.RefusalOf("Example/Site").Should().Contain("promote.deployStatus");
        catalog.RefusalOf("example/shop").Should().BeNull();
    }

    [Fact]
    public void An_application_described_twice_holds_neither_time_and_sets_both_repositories_aside()
    {
        IApplicationCatalog catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "a", "kind": "own", "source": "example/one" }, { "id": "a", "kind": "own", "source": "example/two" }, { "id": "a", "kind": "own", "source": "example/two" } ] }""");

        catalog.Find("a").Should().BeNull();
        catalog.RefusalOf("example/one").Should().NotBeNull();
        catalog.RefusalOf("example/two").Should().NotBeNull();
    }

    [Fact]
    public void The_same_application_written_twice_holds_neither_time_and_its_repository_is_named_once()
    {
        IApplicationCatalog catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "a", "kind": "own", "source": "example/one" }, { "id": "a", "kind": "own", "source": "example/one" } ] }""");

        catalog.Find("a").Should().BeNull();
        catalog.Refused.Should().ContainSingle().Which.Subject.Should().Be("example/one");
    }

    [Fact]
    public void A_file_that_cannot_be_read_still_stops_the_start()
    {
        var read = () => ApplicationCatalog.Parse("not json");

        read.Should().Throw<InvalidOperationException>().WithMessage("*cannot be read*");
    }

    // The reason an application was set aside, or nothing when all were read
    private static string RefusalIn(string content) => string.Join(" | ", ApplicationCatalog.Parse(content).Refused.Select(refused => refused.Reason));

    [Fact]
    public void A_merge_that_is_the_release_is_read_from_the_repository_that_says_so()
    {
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/infra", "kind": "own", "source": "x", "promote": { "mergeIsRelease": true } }, { "id": "repository:example/a", "kind": "own", "source": "x", "promote": { "mergeIsRelease": "false" } }, { "id": "repository:example/b", "kind": "own", "source": "x", "promote": { "mergeDeploys": false, "release": "main" } } ] }""");

        catalog.Find("repository:example/infra").Should().Match<ApplicationDescription>(infra => infra.MergeIsTheRelease && infra.ReleasedOnTheForge && !infra.MergeDoesNotDeploy && infra.ReleaseBranch == null);
        catalog.Find("repository:example/a").Should().Match<ApplicationDescription>(plain => !plain.MergeIsTheRelease && !plain.ReleasedOnTheForge);
        catalog.Find("repository:example/b").Should().Match<ApplicationDescription>(branch => !branch.MergeIsTheRelease && branch.ReleasedOnTheForge);
    }

    [Theory]
    [InlineData("""{ "id": "browser", "kind": "thirdParty", "source": "x", "promote": { "mergeIsRelease": true } }""", "*is said of the repository whose merge deploys*")]
    [InlineData("""{ "id": "repository:example/a", "kind": "own", "source": "x", "promote": { "mergeIsRelease": true, "mergeDeploys": false } }""", "*cannot be said with promote.mergeDeploys: false or with promote.release*")]
    [InlineData("""{ "id": "repository:example/a", "kind": "own", "source": "x", "promote": { "mergeIsRelease": 1 } }""", "*is true or false*")]
    public void A_merge_that_is_the_release_said_where_it_cannot_hold_is_refused(string application, string message)
    {
        var read = RefusalIn($$"""{ "applications": [ {{application}} ] }""");

        read.Should().Match(message);
    }

    [Fact]
    public void A_release_branch_that_a_deployer_applies_names_the_status_by_which_it_says_so()
    {
        // ADR 0122
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/stack", "kind": "own", "source": "x", "promote": { "mergeDeploys": false, "release": "main", "deployStatus": " deploy/server-1 " } }, { "id": "repository:example/a", "kind": "own", "source": "x", "promote": { "mergeDeploys": false, "release": "main" } } ] }""");

        catalog.Find("repository:example/stack")!.DeployStatus.Should().Be("deploy/server-1");
        catalog.Find("repository:example/a")!.DeployStatus.Should().BeNull();
    }

    [Theory]
    [InlineData("""{ "mergeDeploys": false, "deployStatus": "deploy/server-1" }""", "*needs promote.release*")]
    [InlineData("""{ "mergeDeploys": false, "release": "main", "deployStatus": "" }""", "*is the context of a commit status*")]
    [InlineData("""{ "mergeDeploys": false, "applications": ["shop"] }""", "*needs promote.release*")]
    [InlineData("""{ "mergeDeploys": false, "release": "main", "deployStatus": "deploy/server-1", "applications": ["shop"] }""", "*not said with promote.deployStatus*")]
    [InlineData("""{ "mergeDeploys": false, "release": "main", "applications": [] }""", "*different ids of applications*")]
    [InlineData("""{ "mergeDeploys": false, "release": "main", "applications": ["shop", "shop"] }""", "*different ids of applications*")]
    [InlineData("""{ "mergeDeploys": false, "release": "main", "applications": ["example/shop"] }""", "*different ids of applications*")]
    [InlineData("""{ "mergeDeploys": false, "release": "main", "applications": [".."] }""", "*different ids of applications*")]
    [InlineData("""{ "mergeDeploys": false, "release": "main", "applications": [null] }""", "*different ids of applications*")]
    [InlineData("""{ "mergeDeploys": false, "release": "main", "applications": ["Shop"] }""", "*different ids of applications*")]
    [InlineData("""{ "mergeDeploys": false, "release": "main", "applications": ["a0", "a1", "a2", "a3", "a4", "a5", "a6", "a7", "a8", "a9", "a10", "a11", "a12", "a13", "a14", "a15", "a16", "a17", "a18", "a19", "a20"] }""", "*one to 20 different ids*")]
    public void A_deploy_status_or_a_list_of_released_applications_that_is_not_one_is_refused(string promote, string message)
    {
        var parse = RefusalIn($$"""{ "applications": [ { "id": "repository:example/a", "kind": "own", "source": "x", "promote": {{promote}} } ] }""");

        parse.Should().Match(message);
    }

    [Fact]
    public void A_repository_may_name_the_applications_that_its_release_deploys()
    {
        // ADR 0125
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/suite", "kind": "own", "source": "x", "promote": { "mergeDeploys": false, "release": "main", "applications": ["shop", "shop-api"] } }, { "id": "repository:example/twenty", "kind": "own", "source": "x", "promote": { "mergeDeploys": false, "release": "main", "applications": ["a0", "a1", "a2", "a3", "a4", "a5", "a6", "a7", "a8", "a9", "a10", "a11", "a12", "a13", "a14", "a15", "a16", "a17", "a18", "a19"] } }, { "id": "repository:example/a", "kind": "own", "source": "x", "promote": { "mergeDeploys": false, "release": "main" } } ] }""");

        catalog.Find("repository:example/suite")!.ReleasedApplications.Should().Equal("shop", "shop-api");
        catalog.Find("repository:example/twenty")!.ReleasedApplications.Should().HaveCount(20);
        catalog.Find("repository:example/a")!.ReleasedApplications.Should().BeNull();
        catalog.Find("repository:example/a")!.ApplicationsReleasedBy("example/a").Should().Equal("example/a");
    }
}
