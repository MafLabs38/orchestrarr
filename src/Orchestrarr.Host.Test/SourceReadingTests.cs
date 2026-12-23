using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Fleet;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.WorkItems;
using Orchestrarr.Host.Missions.Acts;

namespace Orchestrarr.Host.Test;

public sealed class SourceReadingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static WorkItemReport Report(bool stale = false, SourceError? error = null, string kind = "portarr") => new(Now, kind, [], error, stale);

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
}
