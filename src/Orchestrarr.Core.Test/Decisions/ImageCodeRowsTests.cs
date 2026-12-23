using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Fleet;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.WorkItems;

namespace Orchestrarr.Core.Test.Decisions;

/// <summary>A row about an image says where its version is written in the code of the scope, and what that changes (ADR 0028).</summary>
public sealed class ImageCodeRowsTests
{
    private static InfrastructureIndex Code(string manifest, string path = "k8s/n8n.yaml") =>
        InfrastructureIndex.Build(new InfrastructureSnapshot(DateTimeOffset.UnixEpoch, [new InfrastructureFile("example/infra", path, "kubernetes", manifest)], []));

    private static WorkItem ImageItem(Finding finding, string? space = null) =>
        new("image:example", "n8n", null, [], Severity.Info, [finding], space is null ? [] : [new Placement("k3s", "K3s", space, "pod")], PullRequestsRead.NotNeeded);

    private static Finding Behind(string reference = "n8nio/n8n:1.108.2", string current = "1.108.2", string latest = "1.121.0", ImageChange change = ImageChange.Minor) =>
        new(FindingKind.OutdatedImage, Severity.Info, 1, Image: new ImageUpdate(reference, current, latest, change));

    private static ProblemRow Row(WorkItem item, InfrastructureIndex? index) =>
        DecisionTable.Build([item], new EmptyApplicationCatalog(), [], infrastructure: index).Single();

    [Fact]
    public void An_outdated_image_found_in_the_code_shows_where_its_version_is_written_and_stays_information()
    {
        var row = Row(ImageItem(Behind()), Code("        image: n8nio/n8n:1.108.2\n"));

        row.Why.Should().Be(CeilingReason.NoActionDefined);
        row.Locations.Should().ContainSingle().Which.Should().Match<CodeLocation>(location => location.Repository == "example/infra" && location.Path == "k8s/n8n.yaml" && location.Line == 1);
    }

    private static readonly RelevancePolicy Acting = RelevancePolicy.Default with { ActOnProblems = true };

    private static IApplicationCatalog Described(string repository = "example/infra") =>
        ApplicationCatalog.Parse($$"""{ "applications": [ { "id": "repository:{{repository}}", "kind": "own", "source": "{{repository}}" } ] }""");

    // ADR 0117: an image that somebody else makes is solved where its version is written
    [Fact]
    public void An_image_whose_version_is_written_in_one_described_repository_is_a_problem_of_that_repository()
    {
        var item = ImageItem(Behind()) with { AppIds = ["n8n"] };

        var row = DecisionTable.Build([item], Described(), [new ApplicationInfo("n8n", "n8n", null)], policy: Acting, infrastructure: Code("        image: n8nio/n8n:1.108.2\n")).Single();

        row.GoesUpTo.Should().Be(Ceiling.Qualification, "merging and releasing such a repository is not built");
        row.Why.Should().Be(CeilingReason.ImageMadeElsewhere);
        row.CanStopBeforeProduction.Should().BeFalse();
        row.Source.Should().Be("example/infra", "the repository is what the agent clones");
        row.Application.Should().Be("n8n", "the application stays the one the image is");
        row.ApplicationId.Should().Be("n8n");
    }

    [Fact]
    public void An_image_under_a_tag_that_moves_is_tied_to_its_repository_the_same_way()
    {
        var floating = new Finding(FindingKind.FloatingImage, Severity.Info, 1, Image: new ImageUpdate("n8nio/n8n:latest", "1.108.2", null, ImageChange.None));

        var row = DecisionTable.Build([ImageItem(floating)], Described(), [], policy: Acting, infrastructure: Code("image: n8nio/n8n:latest\n")).Single();

        row.Kind.Should().Be(ProblemKind.FloatingImage);
        row.Source.Should().Be("example/infra");
        row.Why.Should().Be(CeilingReason.ImageMadeElsewhere);
    }

    [Fact]
    public void A_row_that_stopped_for_a_reason_of_its_own_is_not_tied()
    {
        var unreadable = new RepositoryProblem("example/gone", "not found or no access");
        var notRead = InfrastructureIndex.Build(new InfrastructureSnapshot(DateTimeOffset.UnixEpoch, [new InfrastructureFile("example/infra", "k8s/n8n.yaml", "kubernetes", "image: other:1\n")], [unreadable]));

        var row = DecisionTable.Build([ImageItem(Behind())], Described(), [], policy: Acting, infrastructure: notRead).Single();

        row.GoesUpTo.Should().Be(Ceiling.NoAction);
        row.Why.Should().Be(CeilingReason.CodeNotFullyRead, "the code was not read whole: nothing says where the image is written");
    }

    [Fact]
    public void An_image_written_in_several_repositories_or_in_one_that_is_not_described_or_on_a_host_that_does_not_act_stays_without_action()
    {
        var one = new InfrastructureFile("example/infra", "k8s/n8n.yaml", "kubernetes", "image: n8nio/n8n:1.108.2\n");
        var two = InfrastructureIndex.Build(new InfrastructureSnapshot(DateTimeOffset.UnixEpoch, [one, one with { Repository = "example/other" }], []));

        DecisionTable.Build([ImageItem(Behind())], Described(), [], policy: Acting, infrastructure: two).Single().Should().Match<ProblemRow>(row => row.GoesUpTo == Ceiling.NoAction && row.Source == "n8n", "nothing says which repository to change");
        DecisionTable.Build([ImageItem(Behind())], Described("example/elsewhere"), [], policy: Acting, infrastructure: Code("image: n8nio/n8n:1.108.2\n")).Single().GoesUpTo.Should().Be(Ceiling.NoAction, "the repository is not described");
        DecisionTable.Build([ImageItem(Behind())], Described(), [], infrastructure: Code("image: n8nio/n8n:1.108.2\n")).Single().GoesUpTo.Should().Be(Ceiling.NoAction, "the host does not act on problems that have no pull request");
    }

    [Fact]
    public void An_image_written_in_no_repository_of_the_scope_asks_for_the_description_to_be_completed()
    {
        var row = Row(ImageItem(Behind()), Code("image: other:1\n"));

        row.Why.Should().Be(CeilingReason.NotInScope);
        row.Locations.Should().BeEmpty();
    }

    [Fact]
    public void A_row_that_stopped_because_a_repository_could_not_be_read_carries_the_repository_and_the_reason_a_row_found_in_the_code_carries_none()
    {
        var unreadable = new RepositoryProblem("example/gone", "not found or no access");
        var snapshot = new InfrastructureSnapshot(DateTimeOffset.UnixEpoch, [new InfrastructureFile("example/infra", "k8s/n8n.yaml", "kubernetes", "image: other:1\n")], [unreadable]);

        var stopped = Row(ImageItem(Behind()), InfrastructureIndex.Build(snapshot));
        var found = Row(ImageItem(Behind()), InfrastructureIndex.Build(new InfrastructureSnapshot(snapshot.ReadAt, [new InfrastructureFile("example/infra", "k8s/n8n.yaml", "kubernetes", "image: n8nio/n8n:1.108.2\n")], [unreadable])));

        stopped.Why.Should().Be(CeilingReason.CodeNotFullyRead);
        stopped.Warnings.Should().ContainSingle().Which.Should().Be(unreadable);
        found.Warnings.Should().BeNull();
    }

    [Fact]
    public void Without_a_scope_nothing_is_said_about_the_code_and_the_row_is_as_before()
    {
        var withoutIndex = Row(ImageItem(Behind()), null);
        var emptyIndex = Row(ImageItem(Behind()), InfrastructureIndex.Empty);

        withoutIndex.Why.Should().Be(CeilingReason.NoActionDefined);
        emptyIndex.Why.Should().Be(CeilingReason.NoActionDefined);
        withoutIndex.Locations.Should().BeNull();
    }

    [Fact]
    public void A_line_that_Flux_rewrites_is_shown_with_its_automation_and_stops_nothing()
    {
        var row = Row(ImageItem(Behind()), Code("image: n8nio/n8n:1.108.2 # {\"$imagepolicy\": \"flux-system:n8n\"}\n"));

        row.Why.Should().Be(CeilingReason.NoActionDefined);
        row.Locations.Should().ContainSingle().Which.Managed.Should().NotBeNull();
    }

    [Fact]
    public void When_the_code_says_another_version_than_the_one_that_runs_the_places_show_it_and_nothing_stops()
    {
        var row = Row(ImageItem(Behind()), Code("image: n8nio/n8n:1.110.0\n"));

        row.Why.Should().Be(CeilingReason.NoActionDefined);
        row.Locations.Should().ContainSingle().Which.Image.Tag.Should().Be("1.110.0");
    }

    [Fact]
    public void A_major_version_and_a_pin_by_digest_stop_nothing()
    {
        var major = Row(ImageItem(Behind(latest: "2.0.0", change: ImageChange.Major)), Code("image: n8nio/n8n:1.108.2\n"));
        var pinned = Row(ImageItem(Behind()), Code($"image: n8nio/n8n:1.108.2@sha256:{new string('a', 64)}\n"));

        major.Why.Should().Be(CeilingReason.NoActionDefined);
        pinned.Why.Should().Be(CeilingReason.NoActionDefined);
        pinned.Locations.Should().ContainSingle().Which.Image.Digest.Should().NotBeNull();
    }

    [Fact]
    public void A_floating_image_shows_where_its_version_is_written_whether_or_not_the_running_version_is_known()
    {
        var floating = new Finding(FindingKind.FloatingImage, Severity.Info, 1, Image: new ImageUpdate("pihole/pihole:latest", "2025.07.1", null, ImageChange.None));
        var unknown = new Finding(FindingKind.FloatingImage, Severity.Info, 1, Image: new ImageUpdate("pihole/pihole:latest", null, null, ImageChange.None));
        var code = Code("image: pihole/pihole:latest\n");

        var pinned = Row(ImageItem(floating), code);
        var cannot = Row(ImageItem(unknown), code);

        pinned.Why.Should().Be(CeilingReason.NoActionDefined);
        cannot.Locations.Should().ContainSingle();
    }

    [Fact]
    public void An_image_that_runs_in_the_namespace_of_the_platform_is_read_in_the_code_like_any_other()
    {
        var row = Row(ImageItem(Behind("rancher/mirrored-coredns-coredns:1.14.7", "1.14.7", "1.15.0"), space: "kube-system"), Code("image: rancher/mirrored-coredns-coredns:1.14.7\n"));

        row.Why.Should().Be(CeilingReason.NoActionDefined);
        row.Locations.Should().ContainSingle();
    }

    [Fact]
    public void An_image_written_at_two_versions_is_about_the_places_that_write_the_version_that_runs()
    {
        var code = InfrastructureIndex.Build(new InfrastructureSnapshot(DateTimeOffset.UnixEpoch,
            [new InfrastructureFile("example/infra", "k8s/a.yaml", "kubernetes", "image: postgres:15-alpine\n"), new InfrastructureFile("example/infra", "k8s/b.yaml", "kubernetes", "image: postgres:16-alpine\n")], []));

        var row = Row(ImageItem(Behind("postgres:16-alpine", "16-alpine", "17-alpine")), code);

        row.Why.Should().Be(CeilingReason.NoActionDefined);
        row.Locations.Should().ContainSingle().Which.Path.Should().Be("k8s/b.yaml");
    }

    private static InfrastructureIndex CodeIn(string environment, string manifest) =>
        InfrastructureIndex.Build(new InfrastructureSnapshot(DateTimeOffset.UnixEpoch, [new InfrastructureFile("example/infra", "k8s/n8n.yaml", "kubernetes", manifest, environment)], []));

    [Fact]
    public void A_repository_that_deploys_to_one_environment_is_about_the_workloads_of_that_environment_only()
    {
        var item = ImageItem(Behind()) with { Placements = [new Placement("host-1", "Host 1", null, "n8n")] };

        var elsewhere = Row(item, CodeIn("k3s", "image: n8nio/n8n:1.108.2\n"));
        var there = Row(item, CodeIn("host-1", "image: n8nio/n8n:1.108.2\n"));

        elsewhere.Why.Should().Be(CeilingReason.NotInScope, "the code of another environment does not describe this workload");
        there.Why.Should().Be(CeilingReason.NoActionDefined);
    }

    [Fact]
    public void A_repository_without_an_environment_is_about_every_workload()
    {
        var item = ImageItem(Behind()) with { Placements = [new Placement("host-1", "Host 1", null, "n8n")] };

        Row(item, Code("image: n8nio/n8n:1.108.2\n")).Why.Should().Be(CeilingReason.NoActionDefined);
    }

    [Fact]
    public void When_no_place_writes_the_version_that_runs_every_place_of_the_image_is_shown()
    {
        var row = Row(ImageItem(Behind()), Code("image: n8nio/n8n:1.110.0\nimage: n8nio/n8n:1.111.0\n"));

        row.Why.Should().Be(CeilingReason.NoActionDefined);
        row.Locations.Should().HaveCount(2);
    }

    [Fact]
    public void An_image_that_runs_in_several_environments_shows_its_places()
    {
        var item = ImageItem(Behind()) with { Placements = [new Placement("staging", "Staging", null, "n8n"), new Placement("production", "Production", null, "n8n")] };

        var row = Row(item, Code("image: n8nio/n8n:1.108.2\n"));

        row.Why.Should().Be(CeilingReason.NoActionDefined);
        row.Environments.Should().Equal("production", "staging");
        row.Locations.Should().ContainSingle();
    }

    [Fact]
    public void The_environments_are_named_even_when_the_placements_of_the_image_are_not_known()
    {
        var code = InfrastructureIndex.Build(new InfrastructureSnapshot(DateTimeOffset.UnixEpoch,
            [new InfrastructureFile("example/infra", "qual/n8n.yaml", "kubernetes", "image: n8nio/n8n:1.108.2\n", "qual"), new InfrastructureFile("example/infra", "prod/n8n.yaml", "kubernetes", "image: n8nio/n8n:1.108.2\n", "prod")], []));

        var row = Row(ImageItem(Behind()), code);

        row.Environments.Should().Equal("prod", "qual");
        row.Locations.Should().HaveCount(2);
    }

    [Fact]
    public void A_repository_that_builds_two_images_has_a_row_for_each_with_its_own_places_its_own_placements_and_its_own_identifier()
    {
        var api = new Finding(FindingKind.OutdatedImage, Severity.Info, 1, Image: new ImageUpdate("ghcr.io/example/api:1.0.0", "1.0.0", "1.1.0", ImageChange.Minor, [new Placement("production", "Production", null, "api")]));
        var web = new Finding(FindingKind.OutdatedImage, Severity.Info, 1, Image: new ImageUpdate("ghcr.io/example/web:2.0.0", "2.0.0", "2.1.0", ImageChange.Minor, [new Placement("staging", "Staging", null, "web")]));
        var item = new WorkItem("repository:example/shop", "shop", "example/shop", [], Severity.Info, [api, web], [new Placement("production", "Production", null, "api"), new Placement("staging", "Staging", null, "web")], PullRequestsRead.NotNeeded);
        var code = InfrastructureIndex.Build(new InfrastructureSnapshot(DateTimeOffset.UnixEpoch,
            [new InfrastructureFile("example/infra", "prod/api.yaml", "kubernetes", "image: ghcr.io/example/api:1.0.0\n", "production"), new InfrastructureFile("example/infra", "staging/api.yaml", "kubernetes", "image: ghcr.io/example/api:1.0.0\n", "staging"),
             new InfrastructureFile("example/infra", "staging/web.yaml", "kubernetes", "image: ghcr.io/example/web:2.0.0\n", "staging")], []));

        var rows = DecisionTable.Build([item], new EmptyApplicationCatalog(), [], infrastructure: code);

        rows.Select(row => row.Id).Should().OnlyHaveUniqueItems();
        var apiRow = rows.Single(row => row.Description.StartsWith("ghcr.io/example/api", StringComparison.Ordinal));
        apiRow.Locations.Should().ContainSingle().Which.Path.Should().Be("prod/api.yaml", "the image runs in production only: the staging line is not its");
        apiRow.Why.Should().Be(CeilingReason.NoActionDefined);
        rows.Single(row => row.Description.StartsWith("ghcr.io/example/web", StringComparison.Ordinal)).Locations.Should().ContainSingle().Which.Path.Should().Be("staging/web.yaml");
    }
}
