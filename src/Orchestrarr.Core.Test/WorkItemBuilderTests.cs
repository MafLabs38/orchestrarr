using Orchestrarr.Core.Fleet;
using Orchestrarr.Core.WorkItems;
using static Orchestrarr.Core.Test.FleetBuilders;

namespace Orchestrarr.Core.Test;

public sealed class WorkItemBuilderTests
{
    [Fact]
    public void A_repository_with_nothing_wrong_gives_no_work_item()
    {
        Build(Snapshot([Repository()])).Should().BeEmpty();
    }

    [Fact]
    public void A_repository_that_the_source_says_has_no_pipeline_is_a_finding_and_one_whose_pipeline_is_not_known_is_not()
    {
        // CASE-17: nothing verifies a change to a repository without a pipeline; a source that does not know (null) says nothing
        Build(Snapshot([Repository(hasPipeline: false)])).Should().ContainSingle().Which.Findings.Should().ContainSingle(finding => finding.Kind == FindingKind.NoPipeline && finding.Severity == Severity.Warning);
        Build(Snapshot([Repository(hasPipeline: true)])).Should().BeEmpty();
        Build(Snapshot([Repository(hasPipeline: null)])).Should().BeEmpty();
    }

    [Fact]
    public void A_repository_whose_backup_the_source_says_does_not_work_is_a_finding_and_one_whose_backup_is_not_known_is_not()
    {
        // CASE-18: a backup that fails or is too old is a problem of the repository; a source that does not know (null) says nothing
        Build(Snapshot([Repository(backupFailing: true)])).Should().ContainSingle().Which.Findings.Should().ContainSingle(finding => finding.Kind == FindingKind.BackupFailing && finding.Severity == Severity.Warning);
        Build(Snapshot([Repository(backupFailing: false)])).Should().BeEmpty();
        Build(Snapshot([Repository(backupFailing: null)])).Should().BeEmpty();
    }

    [Fact]
    public void An_archived_repository_and_a_fork_are_ignored_whatever_their_alerts()
    {
        var alerts = new AlertCounts(3, 0, 0, 0);

        Build(Snapshot([Repository("example/old", archived: true, dependencyAlerts: alerts), Repository("example/fork", fork: true, dependencyAlerts: alerts)]))
            .Should().BeEmpty();
    }

    [Fact]
    public void Critical_dependency_alerts_make_a_dangerous_work_item_that_carries_the_numbers()
    {
        var item = Build(Snapshot([Repository(dependencyAlerts: new AlertCounts(1, 2, 1, 0))])).Should().ContainSingle().Which;

        item.Id.Should().Be("repository:example/app");
        item.Severity.Should().Be(Severity.Danger);
        var finding = item.Findings.Should().ContainSingle().Which;
        finding.Kind.Should().Be(FindingKind.DependencyAlerts);
        finding.Count.Should().Be(4);
        finding.Alerts.Should().Be(new AlertCounts(1, 2, 1, 0));
    }

    [Theory]
    [InlineData(0, 0, 1, 0, Severity.Warning)]
    [InlineData(0, 0, 0, 2, Severity.Info)]
    [InlineData(0, 1, 0, 0, Severity.Danger)]
    public void The_severity_of_an_alert_finding_follows_its_worst_alert(int critical, int high, int medium, int low, Severity expected)
    {
        var item = Build(Snapshot([Repository(codeScanning: new AlertCounts(critical, high, medium, low))])).Should().ContainSingle().Which;

        item.Findings.Should().ContainSingle().Which.Kind.Should().Be(FindingKind.CodeScanningAlerts);
        item.Severity.Should().Be(expected);
    }

    [Fact]
    public void An_exposed_secret_is_dangerous()
    {
        var item = Build(Snapshot([Repository(secrets: 2)])).Should().ContainSingle().Which;

        item.Severity.Should().Be(Severity.Danger);
        item.Findings.Should().ContainSingle().Which.Should().Be(new Finding(FindingKind.SecretScanningAlerts, Severity.Danger, 2));
    }

    [Theory]
    [InlineData(AlertScanState.Off)]
    [InlineData(AlertScanState.Unknown)]
    public void A_dependency_scan_that_is_off_or_unreadable_is_not_a_clean_repository(AlertScanState state)
    {
        var item = Build(Snapshot([Repository(dependencyScan: state)])).Should().ContainSingle().Which;

        item.Findings.Should().ContainSingle().Which.Kind.Should().Be(FindingKind.DependencyScanUnavailable);
        item.Severity.Should().Be(Severity.Info);
    }

    [Fact]
    public void Alerts_of_a_scan_that_is_off_are_not_counted()
    {
        var item = Build(Snapshot([Repository(dependencyScan: AlertScanState.Off, dependencyAlerts: new AlertCounts(5, 0, 0, 0))])).Should().ContainSingle().Which;

        item.Findings.Select(f => f.Kind).Should().Equal(FindingKind.DependencyScanUnavailable);
    }

    [Fact]
    public void Waiting_dependency_pull_requests_and_a_failing_ci_are_findings()
    {
        var item = Build(Snapshot([Repository(pullRequests: 3, ci: CiState.Failing)])).Should().ContainSingle().Which;

        item.Findings.Select(f => (f.Kind, f.Count)).Should().BeEquivalentTo([(FindingKind.OpenDependencyPullRequests, 3), (FindingKind.FailingCi, 1)]);
        item.Severity.Should().Be(Severity.Warning);
    }

    [Fact]
    public void An_outdated_image_built_from_a_repository_joins_that_repository_instead_of_making_its_own_work_item()
    {
        var image = Image("ghcr.io/example/app:1.0.0", repository: "example/app", placements: Place("a"));

        var item = Build(Snapshot([Repository(pullRequests: 1)], [image])).Should().ContainSingle().Which;

        item.Findings.Select(f => f.Kind).Should().Contain(FindingKind.OutdatedImage);
    }

    [Fact]
    public void An_image_known_by_both_the_repository_and_the_image_is_counted_once()
    {
        var image = Image("ghcr.io/example/app:1.0.0", repository: "example/app", placements: Place("a"));

        var item = Build(Snapshot([Repository(images: ["ghcr.io/example/app:1.0.0"])], [image])).Should().ContainSingle().Which;

        item.Findings.Should().ContainSingle(f => f.Kind == FindingKind.OutdatedImage);
    }

    [Fact]
    public void An_image_listed_by_the_repository_joins_it_even_when_the_image_does_not_name_it()
    {
        var image = Image("ghcr.io/example/app:1.0.0", placements: Place("a"));

        Build(Snapshot([Repository(images: ["ghcr.io/example/app:1.0.0"])], [image])).Should().ContainSingle().Which.Id.Should().Be("repository:example/app");
    }

    [Fact]
    public void The_image_of_an_ignored_repository_becomes_a_third_party_work_item()
    {
        var image = Image("ghcr.io/example/old:1.0.0", repository: "example/old", placements: Place("a", "Cluster"));

        var item = Build(Snapshot([Repository("example/old", archived: true)], [image])).Should().ContainSingle().Which;

        item.Id.Should().Be("image:ghcr.io/example/old:1.0.0");
    }

    [Fact]
    public void A_third_party_image_makes_a_work_item()
    {
        var image = Image("grafana/grafana:11.2.0", placements: Place("a", "Cluster"));

        var item = Build(Snapshot(images: [image])).Should().ContainSingle().Which;

        item.Id.Should().Be("image:grafana/grafana:11.2.0");
        item.RepositoryFullName.Should().BeNull();
    }

    [Fact]
    public void An_outdated_image_finding_carries_the_update()
    {
        var image = Image("grafana/grafana:11.2.0", placements: Place("a"));

        var finding = Build(Snapshot(images: [image])).Should().ContainSingle().Which.Findings.Should().ContainSingle().Which;

        finding.Kind.Should().Be(FindingKind.OutdatedImage);
        finding.Image.Should().BeEquivalentTo(new ImageUpdate("grafana/grafana:11.2.0", "1.0.0", "1.1.0", ImageChange.Minor), options => options.Excluding(update => update.Placements));
        finding.Image.Placements.Should().NotBeNull("the places where the image runs go with its finding: a change is made for those");
    }

    [Fact]
    public void A_newer_build_of_the_same_version_is_a_finding_without_versions_to_show()
    {
        var image = new ImageState("app:1", null, null, ImageStatus.NewerBuild, ImageChange.None, null, [Place("a")]);

        var finding = Build(Snapshot(images: [image])).Should().ContainSingle().Which.Findings.Should().ContainSingle().Which;

        finding.Image.Should().BeEquivalentTo(new ImageUpdate("app:1", null, null, ImageChange.None), options => options.Excluding(update => update.Placements));
    }

    [Theory]
    [InlineData(ImageStatus.UpToDate)]
    [InlineData(ImageStatus.Unknown)]
    [InlineData(ImageStatus.Pending)]
    public void Only_a_behind_or_newer_build_or_floating_image_is_a_finding(ImageStatus status)
    {
        Build(Snapshot(images: [Image(status: status, placements: Place("a"))])).Should().BeEmpty();
    }

    [Fact]
    public void An_image_run_under_a_tag_that_moves_is_a_finding_of_its_own_with_no_latest_version()
    {
        var finding = Build(Snapshot(images: [Image("app:latest", status: ImageStatus.Floating, placements: Place("a"))])).Should().ContainSingle().Which.Findings.Should().ContainSingle().Which;

        finding.Kind.Should().Be(FindingKind.FloatingImage);
        finding.Image!.Latest.Should().BeNull();
    }

    [Fact]
    public void A_major_image_update_is_a_warning_and_a_patch_is_info()
    {
        var major = Image("a:1", change: ImageChange.Major, placements: Place("x"));
        var patch = Image("b:1", change: ImageChange.Patch, placements: Place("x"));

        Build(Snapshot(images: [major, patch])).Select(i => (i.Title, i.Severity)).Should().Equal(("a:1", Severity.Warning), ("b:1", Severity.Info));
    }

    [Fact]
    public void Work_items_are_ordered_by_severity_then_title()
    {
        var items = Build(Snapshot([
            Repository("example/b", pullRequests: 1),
            Repository("example/a", pullRequests: 1),
            Repository("example/z", secrets: 1),
        ]));

        items.Select(i => i.Title).Should().Equal("example/z", "example/a", "example/b");
    }
}
