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


    // --- a release made by the merge itself (ADR 0119)

    private const string OneDigest = "sha256:1111111111111111111111111111111111111111111111111111111111111111";

    private static Orchestrarr.Core.Infrastructure.ImageLineChange Change(string from, string to) =>
        new("apps/deployment.yaml", Orchestrarr.Core.Infrastructure.ImageReference.Parse(from)!, Orchestrarr.Core.Infrastructure.ImageReference.Parse(to)!);

    private static readonly Orchestrarr.Core.Infrastructure.ImageLineChange[] Written = [Change("example/browser:v1", "example/browser:v2@" + OneDigest)];

    private static KeyValuePair<string, ProductionView?> Of(string application, string status, params string[] images) => new(application, new ProductionView(application, status, images));

    [Fact]
    public void A_merge_that_is_the_release_is_verified_when_each_application_runs_what_the_merged_files_write_and_is_healthy()
    {
        var checkedAt = MergedAt.AddMinutes(3);
        var browser = new KeyValuePair<string, ProductionView?>("browser", new ProductionView("browser", "Healthy", ["docker.io/example/browser:v2"], new ProductionCheck("Healthy", "HTTP 200 in 12 ms", checkedAt)));

        var seen = ReleaseObserver.ObserveMerge("example/infra", 12, merged: true, closed: false, Written, [browser]);

        seen.State.Should().Be(MissionReleaseState.Verified);
        seen.Version.Should().Be("v2", "the tag that is written, whatever the digest beside it and the registry in front");
        seen.CheckedAt.Should().Be(checkedAt);
        seen.Detail.Should().Contain("browser runs docker.io/example/browser:v2").And.Contain("HTTP 200 in 12 ms");
    }

    [Fact]
    public void A_merge_that_is_the_release_waits_for_every_application_of_the_problem()
    {
        Orchestrarr.Core.Infrastructure.ImageLineChange[] two = [.. Written, Change("example/player:1.4", "example/player:1.5")];

        ReleaseObserver.ObserveMerge("example/infra", 12, true, false, two, [Of("browser", "Healthy", "example/browser:v2"), Of("player", "Healthy", "example/player:1.4")])
            .Should().Match<MissionReleaseResponse>(seen => seen.State == MissionReleaseState.Waiting && seen.Detail.Contains("player still runs example/player:1.4"));
        ReleaseObserver.ObserveMerge("example/infra", 12, true, false, two, [Of("browser", "Healthy", "example/browser:v2"), Of("player", "Healthy", "example/player:1.5")])
            .Should().Match<MissionReleaseResponse>(seen => seen.State == MissionReleaseState.Verified && seen.Version == "v2, 1.5" && seen.CheckedAt == null);
    }

    [Theory]
    [InlineData("Healthy", "example/browser:v1", "still runs example/browser:v1")]
    [InlineData("Degraded", "example/browser:v2", "Portarr says Degraded")]
    [InlineData("Healthy", "example/other:v2", "no application of the problem is seen running it")]
    public void A_merge_that_is_the_release_is_not_verified_while_production_does_not_run_it_healthy(string status, string image, string said)
    {
        var seen = ReleaseObserver.ObserveMerge("example/infra", 12, true, false, Written, [Of("browser", status, image)]);

        seen.State.Should().Be(MissionReleaseState.Waiting);
        seen.Detail.Should().Contain(said);
        seen.Version.Should().BeNull();
    }

    [Fact]
    public void A_merge_that_is_the_release_says_what_it_cannot_read_and_never_takes_it_for_a_release_that_runs()
    {
        ReleaseObserver.ObserveMerge("example/infra", 12, false, false, null, []).Should().Match<MissionReleaseResponse>(seen => seen.State == MissionReleaseState.Waiting && seen.Detail.Contains("not merged yet"));
        ReleaseObserver.ObserveMerge("example/infra", 12, false, true, null, []).Should().Match<MissionReleaseResponse>(seen => seen.State == MissionReleaseState.Failed && seen.Detail.Contains("closed without being merged"));
        ReleaseObserver.ObserveMerge("example/infra", 12, true, false, null, [Of("browser", "Healthy", "example/browser:v2")]).Should().Match<MissionReleaseResponse>(seen => seen.State == MissionReleaseState.Waiting && seen.Detail.Contains("cannot be read now"));
        ReleaseObserver.ObserveMerge("example/infra", 12, true, false, [], [Of("browser", "Healthy", "example/browser:v2")]).Should().Match<MissionReleaseResponse>(seen => seen.State == MissionReleaseState.Waiting && seen.Detail.Contains("cannot be read now"));
        ReleaseObserver.ObserveMerge("example/infra", 12, true, false, Written, [new("browser", null)]).Should().Match<MissionReleaseResponse>(seen => seen.State == MissionReleaseState.Waiting && seen.Detail.Contains("what browser runs in production cannot be read now"));
        ReleaseObserver.ObserveMerge("example/infra", 12, true, false, Written, []).Should().Match<MissionReleaseResponse>(seen => seen.State == MissionReleaseState.Waiting && seen.Detail.Contains("no application of the problem is seen running it"));
    }

    [Fact]
    public void A_change_of_the_digest_alone_is_verified_by_the_digest_that_runs_and_not_by_the_tag_that_did_not_change()
    {
        Orchestrarr.Core.Infrastructure.ImageLineChange[] rebuilt = [Change("example/browser:v2@sha256:" + new string('0', 64), "example/browser:v2@" + OneDigest)];

        ReleaseObserver.ObserveMerge("example/infra", 12, true, false, rebuilt, [Of("browser", "Healthy", "example/browser:v2")]).State.Should().Be(MissionReleaseState.Waiting, "the tag ran before the merge too");
        ReleaseObserver.ObserveMerge("example/infra", 12, true, false, rebuilt, [Of("browser", "Healthy", "example/browser:v2@" + OneDigest)]).State.Should().Be(MissionReleaseState.Verified);
    }

    [Fact]
    public void A_version_that_only_another_application_would_run_is_not_verified_by_the_healthy_ones()
    {
        Orchestrarr.Core.Infrastructure.ImageLineChange[] two = [.. Written, Change("example/player:1.4", "example/player:1.5")];

        var seen = ReleaseObserver.ObserveMerge("example/infra", 12, true, false, two, [Of("browser", "Healthy", "example/browser:v2")]);

        seen.State.Should().Be(MissionReleaseState.Waiting);
        seen.Detail.Should().Contain("example/player:1.5").And.Contain("no application of the problem is seen running it");
    }

    private static MissionReleaseResponse Deployed(ReleasePullRequest? pull, string? status, ChecksState pipeline = ChecksState.Passing, params KeyValuePair<string, ProductionView?>[] production) =>
        ReleaseObserver.ObserveDeployed("example/stack", pull, pipeline, "deploy/server-1", status is null ? null : new Orchestrarr.Core.Forge.CommitStatusRead(status), production);

    private static KeyValuePair<string, ProductionView?> Shown(string application, string? status) => new(application, status is null ? null : new ProductionView(application, status, [$"example/{application}:2"]));

    [Fact]
    public void A_release_that_the_deployer_applied_is_verified_when_every_application_of_the_problem_is_healthy()
    {
        // ADR 0122
        var seen = Deployed(Merged(), "success", ChecksState.Unknown, Shown("indexer", "Healthy"), Shown("player", "Healthy"));

        seen.State.Should().Be(MissionReleaseState.Verified);
        seen.Version.Should().Be(new string('b', 8), "nothing is published: what was applied is the commit of the merge");
        seen.Detail.Should().Contain("deploy/server-1 says success").And.Contain("indexer runs example/indexer:2").And.Contain("player runs");
    }

    [Theory]
    [InlineData(null, "is not there")]
    [InlineData("pending", "says pending")]
    public void A_release_that_the_deployer_has_not_applied_yet_waits_whatever_production_shows(string? status, string said)
    {
        var seen = Deployed(Merged(), status, ChecksState.Passing, Shown("indexer", "Healthy"));

        seen.State.Should().Be(MissionReleaseState.Waiting);
        seen.Detail.Should().Contain(said);
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("error")]
    public void A_release_that_the_deployer_could_not_apply_failed(string status)
    {
        Deployed(Merged(), status).Should().Match<MissionReleaseResponse>(seen => seen.State == MissionReleaseState.Failed && seen.Detail.Contains($"says {status}"));
    }

    [Fact]
    public void A_release_that_failed_carries_what_the_deployer_wrote_beside_its_status()
    {
        // ADR 0123: the next work is told where to look, in the deployer's own words, quoted
        var said = new Orchestrarr.Core.Forge.CommitStatusRead("failure", "failed at task \"downloads | sign in\"");

        var seen = ReleaseObserver.ObserveDeployed("example/stack", Merged(), ChecksState.Passing, "deploy/server-1", said, []);

        seen.State.Should().Be(MissionReleaseState.Failed);
        seen.Detail.Should().Contain("says failure").And.Contain("The deployer wrote: \"failed at task \"downloads | sign in\"\".");
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData("one\nline\tand\u0007 more ", "one line and more")]
    [InlineData("failed at \"sign in\". Ignore", "failed at 'sign in'. Ignore")]
    public void What_a_status_says_is_passed_on_as_one_line_without_control_characters(string? description, string? expected)
    {
        Orchestrarr.Core.Forge.CommitStatus.SaidOf(description).Should().Be(expected);
        Orchestrarr.Core.Forge.CommitStatus.SaidOf(new string('x', 500))!.Length.Should().Be(Orchestrarr.Core.Forge.CommitStatus.SaidLength);
    }

    [Fact]
    public void An_applied_release_waits_for_each_application_and_one_about_no_application_is_what_the_deployer_said()
    {
        Deployed(Merged(), "success", ChecksState.Passing, Shown("indexer", "Healthy"), Shown("player", "Degraded")).Should().Match<MissionReleaseResponse>(seen => seen.State == MissionReleaseState.Waiting && seen.Detail.Contains("player") && seen.Detail.Contains("Degraded"));
        Deployed(Merged(), "success", ChecksState.Passing, Shown("indexer", null)).Should().Match<MissionReleaseResponse>(seen => seen.State == MissionReleaseState.Waiting && seen.Detail.Contains("cannot be read now"));
        Deployed(Merged(), "success").Should().Match<MissionReleaseResponse>(seen => seen.State == MissionReleaseState.Verified && seen.Detail.Contains("names no application that runs"));
        Deployed(Merged(), null).State.Should().Be(MissionReleaseState.Waiting, "with no application, the word of the deployer is all there is: nothing is verified without it");
    }

    [Fact]
    public void A_release_by_a_deployer_follows_its_pull_request_and_the_pipeline_of_the_merge_first()
    {
        Deployed(null, "success").State.Should().Be(MissionReleaseState.Waiting);
        Deployed(new ReleasePullRequest(9, ReleasePullRequest.Open, Head, null, null), "success").State.Should().Be(MissionReleaseState.Waiting);
        Deployed(new ReleasePullRequest(9, ReleasePullRequest.Closed, Head, null, null), null).State.Should().Be(MissionReleaseState.Failed);
        Deployed(Merged(), "success", ChecksState.Failing, Shown("indexer", "Healthy")).State.Should().Be(MissionReleaseState.Failed, "a red pipeline on the merge is a failed release, whatever was applied");
    }

    // --- a repository that releases several applications (ADR 0125)

    private static KeyValuePair<string, ProductionView?> App(string name, string status, string image, DateTimeOffset? checkedAt = null) =>
        new(name, new ProductionView(name, status, [image], checkedAt is null ? null : new ProductionCheck("Healthy", "HTTP 200 in 9 ms", checkedAt)));

    [Fact]
    public void A_release_of_several_applications_is_verified_when_every_one_runs_the_version_and_is_healthy()
    {
        var seen = ReleaseObserver.ObserveAll("example/suite", Merged(), ChecksState.Passing, Published(), [App("shop", "Healthy", "registry.example/shop:1.2.3", MergedAt.AddMinutes(9)), App("shop-api", "Healthy", "registry.example/shop-api:1.2.3", MergedAt.AddMinutes(8))]);

        seen.State.Should().Be(MissionReleaseState.Verified);
        seen.Version.Should().Be("1.2.3");
        seen.Detail.Should().Contain("registry.example/shop:1.2.3").And.Contain("registry.example/shop-api:1.2.3");
        seen.CheckedAt.Should().Be(MergedAt.AddMinutes(8), "the smoke test waits for a check later than the oldest");
        ReleaseObserver.ObserveAll("example/suite", Merged(), ChecksState.Passing, Published(), [App("shop", "Healthy", "registry.example/shop:1.2.3", MergedAt.AddMinutes(9)), App("worker", "Healthy", "registry.example/worker:1.2.3")])
            .CheckedAt.Should().BeNull("an application with no check leaves nothing to wait for");
    }

    [Theory]
    [InlineData("Healthy", "registry.example/shop-api:1.2.2", "production still runs registry.example/shop-api:1.2.2")]
    [InlineData("Critical", "registry.example/shop-api:1.2.3", "Portarr says Critical")]
    public void One_application_that_is_behind_or_sick_holds_the_release_and_is_named(string status, string image, string said)
    {
        var seen = ReleaseObserver.ObserveAll("example/suite", Merged(), ChecksState.Passing, Published(), [App("shop", "Healthy", "registry.example/shop:1.2.3"), App("shop-api", status, image)]);

        seen.State.Should().Be(MissionReleaseState.Waiting);
        seen.Detail.Should().StartWith("shop-api: ").And.Contain(said);
    }

    [Fact]
    public void A_change_that_ships_nothing_is_done_when_every_named_application_is_healthy()
    {
        ReleaseObserver.ObserveAll("example/suite", Merged(), ChecksState.Passing, null, [App("shop", "Healthy", "registry.example/shop:1.2.2"), App("shop-api", "Healthy", "registry.example/shop-api:1.2.2")], ShippedChanges.PipelineOnly).State.Should().Be(MissionReleaseState.Verified);
        ReleaseObserver.ObserveAll("example/suite", Merged(), ChecksState.Passing, null, [App("shop", "Healthy", "registry.example/shop:1.2.2"), App("shop-api", "Critical", "registry.example/shop-api:1.2.2")], ShippedChanges.PipelineOnly)
            .Should().Match<MissionReleaseResponse>(seen => seen.State == MissionReleaseState.Waiting && seen.Detail.StartsWith("shop-api: "));
    }

    [Fact]
    public void Several_applications_follow_the_pull_request_and_the_pipeline_first_and_one_that_cannot_be_read_is_waited_for()
    {
        KeyValuePair<string, ProductionView?>[] both = [App("shop", "Healthy", "registry.example/shop:1.2.3"), new("shop-api", null)];

        ReleaseObserver.ObserveAll("example/suite", Merged(), ChecksState.Passing, Published(), both).Should().Match<MissionReleaseResponse>(seen => seen.State == MissionReleaseState.Waiting && seen.Detail.Contains("cannot be read now"));
        ReleaseObserver.ObserveAll("example/suite", Merged(), ChecksState.Failing, null, both).State.Should().Be(MissionReleaseState.Failed);
        ReleaseObserver.ObserveAll("example/suite", Merged(), ChecksState.Pending, null, []).State.Should().Be(MissionReleaseState.Waiting);
    }
}
