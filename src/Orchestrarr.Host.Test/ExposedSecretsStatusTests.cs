using Orchestrarr.Core.WorkItems;

namespace Orchestrarr.Host.Test;

/// <summary>The repositories that the bell names for an exposed secret (ADR 0061), and when the status is told to the screens.</summary>
public sealed class ExposedSecretsStatusTests
{
    private static WorkItem Item(string? repository, params Finding[] findings) =>
        new(repository ?? "fleet:x", repository ?? "x", repository, [], Severity.Info, findings, [], [], PullRequestsRead.NotNeeded);

    private static WorkItemReport Report(params WorkItem[] items) => new(DateTimeOffset.UnixEpoch, "test", items, null, false);

    private static readonly Finding Secret = new(FindingKind.SecretScanningAlerts, Severity.Danger, 1);

    [Fact]
    public void Only_repositories_with_a_counted_secret_are_named_once_in_order()
    {
        var report = Report(
            Item("example/shop", Secret),
            Item("Example/Shop", Secret),
            Item("example/api", new Finding(FindingKind.SecretScanningAlerts, Severity.Danger, 0)),
            Item("example/auth", new Finding(FindingKind.DependencyAlerts, Severity.Danger, 3)),
            Item(null, Secret),
            Item("example/billing", Secret));

        ExposedSecretsStatus.Of(report).Should().Equal("example/billing", "example/shop");
        ExposedSecretsStatus.Of(null).Should().BeEmpty();
    }

    [Fact]
    public void The_status_is_told_when_the_list_changes_and_not_on_every_change_of_the_table()
    {
        var watch = new ExposedSecretsStatus();

        watch.Changed(Report(Item("example/auth", new Finding(FindingKind.DependencyAlerts, Severity.Danger, 3)))).Should().BeFalse("nothing to tell before and after");
        watch.Changed(Report(Item("example/shop", Secret))).Should().BeTrue();
        watch.Changed(Report(Item("example/shop", Secret), Item("example/auth"))).Should().BeFalse("the same repositories");
        watch.Changed(Report()).Should().BeTrue("the alert was closed");
    }
}
