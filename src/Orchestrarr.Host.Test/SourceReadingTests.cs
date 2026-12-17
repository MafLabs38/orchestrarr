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
        new(id, "w", "shop", kind, description, null, null, null, null, null, null, null, Ceiling.Production, CeilingReason.None, true);

    [Fact]
    public void A_problem_that_the_table_still_lists_is_reported_with_its_words_and_one_that_it_does_not_is_cleared()
    {
        var table = new[] { Row("row-1") };

        var still = SourceReading.Judge(PlanEntryFactory.ProblemIdOf("row-1"), Report(), table);
        var gone = SourceReading.Judge(PlanEntryFactory.ProblemIdOf("row-2"), Report(), table);

        still.State.Should().Be(MissionSourceState.Reported);
        still.Detail.Should().Contain("The pipeline of shop is red");
        gone.State.Should().Be(MissionSourceState.Cleared);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, SourceError.Unreachable)]
    public void A_table_that_is_not_whole_says_nothing_of_the_problem_rather_than_call_it_gone(bool stale, SourceError? error)
    {
        SourceReading.Judge(PlanEntryFactory.ProblemIdOf("row-2"), Report(stale, error), [Row("row-1")]).State.Should().Be(MissionSourceState.Unknown);
    }

    [Fact]
    public void A_problem_missing_from_a_table_whose_pull_requests_were_cut_short_is_not_said_to_be_gone_but_one_that_is_listed_still_is_reported()
    {
        static WorkItem Item(PullRequestsRead read) => new("repository:example/shop", "example/shop", "example/shop", [], Severity.Info, [], [], read);
        var cut = Report() with { Items = [Item(new PullRequestsRead(PullRequestsStatus.Read, [], Truncated: true))] };

        SourceReading.Judge(PlanEntryFactory.ProblemIdOf("row-2"), cut, [Row("row-1")]).State.Should().Be(MissionSourceState.Unknown);
        SourceReading.Judge(PlanEntryFactory.ProblemIdOf("row-1"), cut, [Row("row-1")]).State.Should().Be(MissionSourceState.Reported);
    }

    [Fact]
    public void Pull_requests_that_were_not_read_or_no_source_at_all_say_nothing_too()
    {
        SourceReading.Judge(PlanEntryFactory.ProblemIdOf("row-2"), Report(), [Row("row-1", ProblemKind.PullRequestsNotRead)]).State.Should().Be(MissionSourceState.Unknown);
        SourceReading.Judge(PlanEntryFactory.ProblemIdOf("row-2"), Report(kind: FleetSourceKinds.None), [Row("row-1")]).State.Should().Be(MissionSourceState.Unknown);
    }
}
