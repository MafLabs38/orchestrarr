using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Fleet;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.WorkItems;
using Orchestrarr.Host.Missions.Acts;

namespace Orchestrarr.Host.Test;

public sealed class SourceReadingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    // The source shows the repository of the problem, its pull requests read whole
    private static WorkItemReport Report(bool stale = false, SourceError? error = null, string kind = "portarr") =>
        new(Now, kind, [new WorkItem("repository:example/shop", "example/shop", "example/shop", [], Severity.Info, [], [], new PullRequestsRead(PullRequestsStatus.Read, [], Truncated: false))], error, stale);

    private static ProblemRow Row(string id, ProblemKind kind = ProblemKind.FailingCi, string description = "The pipeline of shop is red") =>
        new(id, "w", "shop", kind, description, null, null, null, null, null, null, null, Ceiling.Production, CeilingReason.None, true, Source: "example/shop");

    // The problem of a row of the repository, as it was planned
    private static PlanEntry Of(string rowId, string repository = "example/shop") =>
        new(PlanEntryFactory.ProblemIdOf(rowId), "shop", "FailingCi", "o", [repository], World.Release, new MissionBudget(20, 3, 50), new Validation("alice"), Now);

    [Fact]
    public void A_problem_that_the_table_still_lists_is_reported_with_its_words_and_one_that_it_does_not_is_cleared()
    {
        var table = new[] { Row("row-1") };

        var still = SourceReading.Judge(Of("row-1"), Report(), table);
        var gone = SourceReading.Judge(Of("row-2"), Report(), table);

        still.State.Should().Be(MissionSourceState.Reported);
        still.Detail.Should().Contain("The pipeline of shop is red");
        gone.State.Should().Be(MissionSourceState.Cleared);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, SourceError.Unreachable)]
    public void A_table_that_is_not_whole_says_nothing_of_the_problem_rather_than_call_it_gone(bool stale, SourceError? error)
    {
        SourceReading.Judge(Of("row-2"), Report(stale, error), [Row("row-1")]).State.Should().Be(MissionSourceState.Unknown);
    }

    [Fact]
    public void A_problem_missing_from_a_table_whose_pull_requests_were_cut_short_is_not_said_to_be_gone_but_one_that_is_listed_still_is_reported()
    {
        static WorkItem Item(PullRequestsRead read) => new("repository:example/shop", "example/shop", "example/shop", [], Severity.Info, [], [], read);
        var cut = Report() with { Items = [Item(new PullRequestsRead(PullRequestsStatus.Read, [], Truncated: true))] };

        SourceReading.Judge(Of("row-2"), cut, [Row("row-1")]).State.Should().Be(MissionSourceState.Unknown);
        SourceReading.Judge(Of("row-1"), cut, [Row("row-1")]).State.Should().Be(MissionSourceState.Reported);
    }

    [Fact]
    public void Pull_requests_that_were_not_read_or_no_source_at_all_say_nothing_too()
    {
        SourceReading.Judge(Of("row-2"), Report(), [Row("row-1", ProblemKind.PullRequestsNotRead)]).State.Should().Be(MissionSourceState.Unknown);
        SourceReading.Judge(Of("row-2"), Report(kind: FleetSourceKinds.None), [Row("row-1")]).State.Should().Be(MissionSourceState.Unknown);
    }

    [Fact]
    public void A_list_of_pull_requests_cut_short_on_another_repository_says_nothing_against_this_one()
    {
        // On a real fleet some repository always has more pull requests than the reader takes: judged on the fleet, no release was ever said to have solved its problem
        static WorkItem Item(string repository, PullRequestsRead read) => new("repository:" + repository, repository, repository, [], Severity.Info, [], [], read);
        var report = Report() with { Items = [Item("example/shop", new PullRequestsRead(PullRequestsStatus.Read, [], Truncated: false)), Item("example/other", new PullRequestsRead(PullRequestsStatus.Read, [], Truncated: true))] };
        var otherRow = Row("row-9", ProblemKind.PullRequestsNotRead) with { Source = "example/other" };

        SourceReading.Judge(Of("row-2"), report, [Row("row-1"), otherRow]).State.Should().Be(MissionSourceState.Cleared);
        SourceReading.Judge(Of("row-2", "example/other"), report, [Row("row-1"), otherRow]).State.Should().Be(MissionSourceState.Unknown);
    }

    [Fact]
    public void A_lot_is_still_reported_while_one_of_its_members_is_and_cleared_when_none_is()
    {
        // ADR 0111: the lot has an identifier that no row carries; its members are what the source is asked about
        var lot = Of("lot") with { Members = [new LotMember("row-1", null, null, "a problem of kind DependencyAlert", "DependencyAlert", 1), new LotMember("row-2", null, null, "a problem of kind ImageUpdate", "ImageUpdate", 2)] };

        SourceReading.Judge(lot, Report(), [Row("row-2", ProblemKind.ImageUpdate, "The image of shop is behind")]).Detail.Should().Contain("The image of shop is behind");
        SourceReading.Judge(lot, Report(), [Row("row-7")]).State.Should().Be(MissionSourceState.Cleared);
    }

    [Fact]
    public void An_image_of_a_lot_is_found_again_by_its_reference_when_its_row_changed_identifier()
    {
        // Two images behind: each row names its image. Once one is done, the row of the other loses the name of the image in its identifier
        var lot = Of("lot") with { Members = [new LotMember("finding:w:ImageUpdate:nginx:1.25", null, null, "image nginx:1.25 → 1.27", "ImageUpdate", 1), new LotMember("finding:w:ImageUpdate:redis:7.0", null, null, "image redis:7.0 → 7.4", "ImageUpdate", 2)] };

        SourceReading.Judge(lot, Report(), [Row("finding:w:ImageUpdate", ProblemKind.ImageUpdate, "redis:7.0 → 7.4")]).State.Should().Be(MissionSourceState.Reported);
        SourceReading.Judge(lot, Report(), [Row("finding:w:ImageUpdate", ProblemKind.ImageUpdate, "postgres:16 → 17")]).State.Should().Be(MissionSourceState.Cleared);
    }

    [Fact]
    public void A_problem_of_images_only_is_cleared_when_the_source_lists_nothing_of_it_any_more()
    {
        // The image is no longer behind, so it is no longer an item, and the repository that writes it is not one either: the source was read and says nothing, which is the answer
        var nothing = new WorkItemReport(Now, "portarr", [], null, false);
        var image = Of("row-1") with { ProblemClass = "ImageUpdate" };

        SourceReading.Judge(image, nothing, []).State.Should().Be(MissionSourceState.Cleared);
        SourceReading.Judge(Of("row-1"), nothing, []).State.Should().Be(MissionSourceState.Unknown, "a repository that the source does not show says nothing of another kind of problem");
        SourceReading.Judge(image with { PullRequest = 3 }, nothing, []).State.Should().Be(MissionSourceState.Unknown, "a pull request is listed by the repository, which is not shown");
    }

    // ADR 0115: staging left an alert open, and the source counts fewer alerts than before: waiting longer would say the same
    [Fact]
    public void What_staging_left_open_is_settled_once_the_source_counts_fewer_findings_and_never_otherwise()
    {
        var lot = Of("lot") with { Members = [new LotMember("row-1", null, null, "3 finding(s) of kind DependencyAlert", "DependencyAlert", 1), new LotMember("pr", 12, "abc", "a 1 → 2")] };
        static ProblemRow Alerts(int count) => Row("row-1", ProblemKind.DependencyAlert, "alerts") with { Count = count };

        var settled = SourceReading.Judge(lot, Report(), [Alerts(1)], leftOpen: true);
        settled.State.Should().Be(MissionSourceState.Reported);
        settled.Settled.Should().BeTrue();

        SourceReading.Judge(lot, Report(), [Alerts(3)], leftOpen: true).Settled.Should().BeFalse("the source has not caught up with what was fixed");
        SourceReading.Judge(lot, Report(), [Alerts(1)]).Settled.Should().BeFalse("staging left nothing open: the alert that is left was to be fixed");
        // A pull request of the lot that is still listed is not something staging left open
        var pending = Row("pr", ProblemKind.DependencyUpdate, "a") with { PullRequest = 12, ParsedChange = "a 1 → 2" };
        SourceReading.Judge(lot, Report(), [Alerts(1), pending], leftOpen: true).Should().Match<MissionSourceResponse>(answer => answer.State == MissionSourceState.Reported && !answer.Settled);
    }

    [Fact]
    public void Alerts_that_could_not_be_read_or_a_repository_that_the_source_does_not_show_say_nothing_of_a_problem_about_alerts()
    {
        var lot = Of("lot") with { Members = [new LotMember("row-1", null, null, "3 finding(s) of kind DependencyAlert", "DependencyAlert", 1), new LotMember("pr", 12, "abc", "a 1 → 2")] };
        var unread = new[] { Row("row-8", ProblemKind.DependencyScanUnavailable, "1") };

        SourceReading.Judge(lot, Report(), unread).State.Should().Be(MissionSourceState.Unknown);
        SourceReading.Judge(Of("row-2") with { ProblemClass = "DependencyAlert" }, Report(), unread).State.Should().Be(MissionSourceState.Unknown);
        // A problem that is not about alerts is not held by them
        SourceReading.Judge(Of("row-2"), Report(), unread).State.Should().Be(MissionSourceState.Cleared);
        SourceReading.Judge(Of("row-2"), Report() with { Items = [] }, [Row("row-1")]).State.Should().Be(MissionSourceState.Unknown);
    }


    [Fact]
    public void An_image_that_the_repository_only_writes_is_read_as_the_item_of_its_application()
    {
        // ADR 0117, ADR 0119: the image is an item of its own, with no repository; the problem is of the repository that writes it. Without it the source would say nothing for ever
        var image = new WorkItem("image:example/browser", "example/browser", null, ["browser"], Severity.Info, [], [], new PullRequestsRead(PullRequestsStatus.Read, [], Truncated: false));
        var report = Report() with { Items = [image] };
        var entry = Of("row-1") with { ApplicationId = "browser" };
        var row = Row("row-1", ProblemKind.ImageUpdate, "example/browser v1 → v2") with { ApplicationId = "browser" };

        SourceReading.Judge(entry, report, [row]).State.Should().Be(MissionSourceState.Reported);
        SourceReading.Judge(entry, report, []).State.Should().Be(MissionSourceState.Cleared);
        SourceReading.Judge(entry with { ApplicationId = "player" }, report, []).State.Should().Be(MissionSourceState.Unknown, "the image of another application says nothing of this problem");
    }
}
