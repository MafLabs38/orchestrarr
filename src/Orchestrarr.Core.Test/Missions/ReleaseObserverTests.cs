using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

public sealed class ReleaseObserverTests
{
    private static readonly DateTimeOffset MergedAt = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly string Head = new('a', 40);

    private static ReleasePullRequest Merged() => new(9, ReleasePullRequest.Merged, Head, MergedAt, new string('b', 40));

    private static PublishedRelease Published(string tag = "v1.2.3", int minutesAfter = 5) => new(tag, MergedAt.AddMinutes(minutesAfter));

    private static ProductionView Running(string status, params string[] images) => new("shop", status, images);

    private static MissionReleaseResponse Observe(ReleasePullRequest? pull, ChecksState pipeline, PublishedRelease? published, ProductionView? production) =>
        ReleaseObserver.Observe("example/shop", pull, pipeline, published, production);

    [Fact]
    public void A_release_whose_version_runs_in_production_and_is_healthy_is_verified()
    {
        var seen = Observe(Merged(), ChecksState.Passing, Published(), Running("Healthy", "registry.example/shop:1.2.3"));

        seen.State.Should().Be(MissionReleaseState.Verified);
        seen.Version.Should().Be("1.2.3");
        seen.Detail.Should().Contain("v1.2.3").And.Contain("Healthy");
    }

    [Fact]
    public void A_verified_release_carries_the_moment_of_the_check_on_the_address_of_the_application_and_says_what_it_saw()
    {
        var checkedAt = MergedAt.AddMinutes(9);
        var view = new ProductionView("shop", "Healthy", ["registry.example/shop:1.2.3"], new ProductionCheck("Healthy", "HTTP 302 in 28 ms", checkedAt));

        var seen = ReleaseObserver.Observe("example/shop", Merged(), ChecksState.Passing, Published(), view);

        seen.State.Should().Be(MissionReleaseState.Verified);
        seen.CheckedAt.Should().Be(checkedAt);
        seen.Detail.Should().Contain("HTTP 302 in 28 ms");
    }

    [Theory]
    [InlineData("Critical", "HTTP 502 in 12 ms")]
    [InlineData("Warning", "timeout")]
    public void A_check_that_sees_an_error_on_the_address_is_not_a_verified_release_whatever_the_status_of_the_application(string status, string reason)
    {
        var view = new ProductionView("shop", "Healthy", ["registry.example/shop:1.2.3"], new ProductionCheck(status, reason, MergedAt.AddMinutes(9)));

        var seen = ReleaseObserver.Observe("example/shop", Merged(), ChecksState.Passing, Published(), view);

        seen.State.Should().Be(MissionReleaseState.Waiting);
        seen.Detail.Should().Contain(reason);
    }

    [Fact]
    public void An_application_with_no_check_is_verified_with_no_moment_of_check()
    {
        var seen = Observe(Merged(), ChecksState.Passing, Published(), Running("Healthy", "registry.example/shop:1.2.3"));

        seen.CheckedAt.Should().BeNull();
    }

    [Theory]
    [InlineData("registry.example/shop:v1.2.3")]
    [InlineData("registry.example:5000/team/shop:1.2.3")]
    public void The_tag_of_the_image_is_what_is_compared_whatever_the_registry_or_a_leading_v(string image)
    {
        Observe(Merged(), ChecksState.Passing, Published(), Running("Healthy", image)).State.Should().Be(MissionReleaseState.Verified);
    }

    [Fact]
    public void A_production_that_still_runs_another_version_or_is_not_healthy_is_waited_for()
    {
        Observe(Merged(), ChecksState.Passing, Published(), Running("Healthy", "registry.example/shop:1.2.2")).State.Should().Be(MissionReleaseState.Waiting);
        Observe(Merged(), ChecksState.Passing, Published(), Running("Healthy", "registry.example/shop@sha256:abc")).State.Should().Be(MissionReleaseState.Waiting);
        var sick = Observe(Merged(), ChecksState.Passing, Published(), Running("Critical", "registry.example/shop:1.2.3"));
        sick.State.Should().Be(MissionReleaseState.Waiting);
        sick.Detail.Should().Contain("Critical");
        Observe(Merged(), ChecksState.Passing, Published(), null).State.Should().Be(MissionReleaseState.Waiting);
    }

    [Fact]
    public void A_release_that_was_published_before_the_merge_is_an_older_one()
    {
        // The pipeline is still running: nothing yet; once it passed with no new release, nothing in what it carries asked for one
        Observe(Merged(), ChecksState.Pending, Published(minutesAfter: -30), Running("Healthy", "registry.example/shop:1.2.3")).State.Should().Be(MissionReleaseState.Waiting);
        var nothing = Observe(Merged(), ChecksState.Passing, Published(minutesAfter: -30), Running("Healthy", "registry.example/shop:1.2.3"));
        nothing.State.Should().Be(MissionReleaseState.Failed);
        nothing.Detail.Should().Contain("published no release");
        Observe(Merged(), ChecksState.Unknown, null, null).State.Should().Be(MissionReleaseState.Waiting);
    }

    [Fact]
    public void A_change_that_ships_nothing_is_done_when_the_pipeline_passed_and_production_is_healthy_and_never_before()
    {
        var seen = ReleaseObserver.Observe("example/shop", Merged(), ChecksState.Passing, Published(minutesAfter: -30), Running("Healthy", "registry.example/shop:1.2.3"), nothingShipped: ShippedChanges.PipelineOnly);

        seen.State.Should().Be(MissionReleaseState.Verified);
        seen.Detail.Should().Contain("only its pipeline").And.Contain("1.2.3").And.Contain("Healthy");
        // The pipeline is not over, production is sick or cannot be read: it is waited for, as for a release
        ReleaseObserver.Observe("example/shop", Merged(), ChecksState.Pending, null, Running("Healthy"), nothingShipped: ShippedChanges.PipelineOnly).State.Should().Be(MissionReleaseState.Waiting);
        ReleaseObserver.Observe("example/shop", Merged(), ChecksState.Passing, null, Running("Critical", "registry.example/shop:1.2.3"), nothingShipped: ShippedChanges.PipelineOnly).State.Should().Be(MissionReleaseState.Waiting);
        ReleaseObserver.Observe("example/shop", Merged(), ChecksState.Passing, null, null, nothingShipped: ShippedChanges.PipelineOnly).State.Should().Be(MissionReleaseState.Waiting);
        // A red pipeline is a failure whatever the change is
        ReleaseObserver.Observe("example/shop", Merged(), ChecksState.Failing, null, Running("Healthy"), nothingShipped: ShippedChanges.PipelineOnly).State.Should().Be(MissionReleaseState.Failed);
    }

    [Fact]
    public void A_change_of_the_development_dependencies_only_says_so_when_it_is_done()
    {
        var seen = ReleaseObserver.Observe("example/shop", Merged(), ChecksState.Passing, null, Running("Healthy", "registry.example/shop:1.2.3"), nothingShipped: ShippedChanges.DevelopmentOnly);

        seen.State.Should().Be(MissionReleaseState.Verified);
        seen.Detail.Should().Contain("only its development dependencies");
    }

    [Fact]
    public void A_change_that_ships_something_and_published_nothing_is_still_a_failure()
    {
        ReleaseObserver.Observe("example/shop", Merged(), ChecksState.Passing, null, Running("Healthy", "registry.example/shop:1.2.3")).State.Should().Be(MissionReleaseState.Failed);
    }

    [Fact]
    public void A_release_that_follows_a_change_that_ships_nothing_is_verified_as_any_release()
    {
        // A fix that was already waiting is released with it: what was published counts
        ReleaseObserver.Observe("example/shop", Merged(), ChecksState.Passing, Published(), Running("Healthy", "registry.example/shop:1.2.3"), nothingShipped: ShippedChanges.PipelineOnly).State.Should().Be(MissionReleaseState.Verified);
    }

    [Fact]
    public void A_pipeline_that_failed_on_the_merge_ends_the_release_whatever_an_older_release_shows()
    {
        var failed = Observe(Merged(), ChecksState.Failing, Published(minutesAfter: -30), Running("Healthy", "registry.example/shop:1.2.3"));

        failed.State.Should().Be(MissionReleaseState.Failed);
        failed.Detail.Should().Contain("failed");
    }

    [Fact]
    public void A_pull_request_that_is_not_merged_is_waited_for_and_one_that_was_closed_ends_the_release()
    {
        Observe(null, ChecksState.Unknown, null, null).State.Should().Be(MissionReleaseState.Waiting);
        Observe(new ReleasePullRequest(9, ReleasePullRequest.Open, Head, null, null), ChecksState.Unknown, null, null).State.Should().Be(MissionReleaseState.Waiting);
        var closed = Observe(new ReleasePullRequest(9, ReleasePullRequest.Closed, Head, null, null), ChecksState.Unknown, null, null);
        closed.State.Should().Be(MissionReleaseState.Failed);
        closed.Detail.Should().Contain("closed");
    }

    [Theory]
    [InlineData("registry.example/shop:1.2.3", "1.2.3")]
    [InlineData("shop", null)]
    [InlineData("registry.example:5000/shop", null)]
    [InlineData("registry.example/shop:1.2.3@sha256:abc", null)]
    public void The_tag_of_an_image_reference_is_what_follows_its_last_colon_and_a_digest_has_none(string image, string? tag)
    {
        ReleaseObserver.TagOf(image).Should().Be(tag);
    }
}
