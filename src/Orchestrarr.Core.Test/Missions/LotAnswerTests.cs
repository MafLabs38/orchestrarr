using AwesomeAssertions;
using Orchestrarr.Core.Missions;
using Xunit;

namespace Orchestrarr.Core.Test.Missions;

public class LotAnswerTests
{
    private static readonly IReadOnlyList<LotMember> Members =
    [
        new("a", 12, "aaa", "bump a"), new("b", 13, "bbb", "bump b"), new("c", 14, "ccc", "bump c"),
    ];

    [Fact]
    public void Each_member_kept_or_dropped_is_an_answer()
    {
        var answer = LotAnswer.Parse(["Fixed.", "- Lot kept: #12 (commit abc)", "* Lot kept: #13", "Lot dropped: #14: its tests fail with the new major"]);

        answer.Kept.Should().Equal("#12", "#13");
        answer.Dropped.Should().ContainKey("#14").WhoseValue.Should().Be("its tests fail with the new major");
        answer.Refusal(Members).Should().BeNull();
        answer.KeptOf(Members).Select(member => member.PullRequest).Should().Equal(12, 13);
    }

    [Fact]
    public void A_member_that_is_not_answered_is_asked_for()
    {
        var refusal = LotAnswer.Parse(["Lot kept: #12", "Lot kept: #13"]).Refusal(Members);

        refusal.Should().Contain("#14");
    }

    [Fact]
    public void A_pull_request_that_is_not_in_the_lot_is_refused()
    {
        LotAnswer.Parse(["Lot kept: #12", "Lot kept: #13", "Lot kept: #14", "Lot kept: #99"]).Refusal(Members).Should().Contain("not in the lot");
    }

    [Fact]
    public void A_lot_that_keeps_nothing_is_refused()
    {
        LotAnswer.Parse(["Lot dropped: #12: x", "Lot dropped: #13: y", "Lot dropped: #14: z"]).Refusal(Members).Should().Contain("keeps nothing");
    }

    [Fact]
    public void A_pull_request_said_both_ways_is_refused()
    {
        var answer = LotAnswer.Parse(["Lot kept: #12", "Lot kept: #13", "Lot kept: #14", "Lot dropped: #12: changed my mind"]);

        answer.Refusal(Members).Should().Contain("#12").And.Contain("both");
    }

    private static readonly IReadOnlyList<LotMember> Mixed =
    [
        new("a", 12, "aaa", "bump a"), new("alerts", null, null, "3 finding(s) of kind DependencyAlert", "DependencyAlert", 1), new("image", null, null, "a problem of kind ImageUpdate", "ImageUpdate", 2),
    ];

    [Fact]
    public void A_member_that_has_no_pull_request_is_answered_under_its_item_name()
    {
        // ADR 0111: the lot is the whole application, and an alert or an image has no number
        var answer = LotAnswer.Parse(["Lot kept: #12", "Lot kept: item-1 (already solved by #12)", "Lot dropped: ITEM-2: the newer image does not start"]);

        answer.Refusal(Mixed).Should().BeNull();
        answer.KeptOf(Mixed).Select(member => member.RowId).Should().Equal("a", "alerts");
        answer.Dropped.Should().ContainKey("item-2").WhoseValue.Should().Be("the newer image does not start");
    }

    [Fact]
    public void An_item_that_is_not_answered_is_asked_for_and_one_that_is_not_in_the_lot_is_refused()
    {
        LotAnswer.Parse(["Lot kept: #12", "Lot kept: item-1"]).Refusal(Mixed).Should().Contain("missing: item-2");
        LotAnswer.Parse(["Lot kept: #12", "Lot kept: item-1", "Lot kept: item-2", "Lot kept: item-7"]).Refusal(Mixed).Should().Contain("not in the lot");
        LotAnswer.Parse(["Lot kept: #12", "Lot kept: item-1", "Lot kept: #2"]).Refusal(Mixed).Should().Contain("missing: item-2", "the number of a pull request never names an item");
    }
}
