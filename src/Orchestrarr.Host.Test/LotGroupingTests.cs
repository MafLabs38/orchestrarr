using AwesomeAssertions;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Forge;
using Orchestrarr.Host.Missions;
using Xunit;

namespace Orchestrarr.Host.Test;

public sealed class LotGroupingTests
{
    private static ProblemRow Row(string id, int? pullRequest, string? head, string repository = "example/shop", ProblemKind kind = ProblemKind.DependencyUpdate, Ceiling goesUpTo = Ceiling.Production) => new(
        id, "repository:" + repository, repository, kind, "a change", null, null, UpdateKind.Minor, ChecksState.Passing, null, pullRequest, head,
        goesUpTo, CeilingReason.None, false, Source: repository);

    private static Dictionary<string, ProblemRow> Table(params ProblemRow[] rows) => rows.ToDictionary(row => row.Id, StringComparer.Ordinal);

    private static ValidatedRow Chosen(ProblemRow row) => new(row.Id, row.HeadSha);

    [Fact]
    public void Two_bot_pull_requests_of_one_repository_are_one_lot_planned_in_the_place_of_the_first()
    {
        var first = Row("pr#1", 1, "a1");
        var other = Row("alert", null, null, kind: ProblemKind.DependencyAlert);
        var second = Row("pr#2", 2, "b2");
        var routed = new[] { first, other, second }.Select(Chosen).ToList();

        var (singles, lots) = LotGrouping.Group(routed, Table(first, other, second));

        lots.Should().ContainSingle();
        lots[0].Primary.Id.Should().Be("pr#1");
        lots[0].Others.Select(row => row.Id).Should().Equal("pr#2");
        singles.Select(row => row.Id).Should().Equal("pr#1", "alert");
    }

    [Fact]
    public void One_pull_request_alone_is_not_a_lot()
    {
        var only = Row("pr#1", 1, "a1");

        var (singles, lots) = LotGrouping.Group([Chosen(only)], Table(only));

        lots.Should().BeEmpty();
        singles.Select(row => row.Id).Should().Equal("pr#1");
    }

    [Fact]
    public void Pull_requests_of_two_repositories_make_two_lots_and_never_one()
    {
        var rows = new[] { Row("a#1", 1, "a1", "example/a"), Row("b#1", 1, "b1", "example/b"), Row("a#2", 2, "a2", "example/a"), Row("b#2", 2, "b2", "example/b") };

        var (singles, lots) = LotGrouping.Group([.. rows.Select(Chosen)], Table(rows));

        lots.Select(lot => lot.All.Select(row => row.Id).ToArray()).Should().BeEquivalentTo([new[] { "a#1", "a#2" }, new[] { "b#1", "b#2" }]);
        singles.Select(row => row.Id).Should().Equal("a#1", "b#1");
    }

    [Fact]
    public void A_pull_request_that_moved_since_it_was_shown_keeps_its_own_path_and_does_not_join_the_lot()
    {
        var first = Row("pr#1", 1, "a1");
        var second = Row("pr#2", 2, "now");
        var third = Row("pr#3", 3, "c3");

        var (singles, lots) = LotGrouping.Group([Chosen(first), new ValidatedRow("pr#2", "was"), Chosen(third)], Table(first, second, third));

        lots.Should().ContainSingle().Which.All.Select(row => row.Id).Should().Equal("pr#1", "pr#3");
        singles.Select(row => row.Id).Should().Equal("pr#1", "pr#2");
    }

    [Fact]
    public void A_row_with_nothing_to_act_on_or_that_is_not_a_pull_request_of_a_bot_is_not_a_member()
    {
        var first = Row("pr#1", 1, "a1");
        var none = Row("pr#2", 2, "b2", goesUpTo: Ceiling.NoAction);
        var red = Row("ci", null, null, kind: ProblemKind.FailingCi);

        var (_, lots) = LotGrouping.Group([Chosen(first), Chosen(none), Chosen(red)], Table(first, none, red));

        lots.Should().BeEmpty();
    }
}
