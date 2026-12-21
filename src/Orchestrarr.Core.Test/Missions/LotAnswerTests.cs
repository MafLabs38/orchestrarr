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

        answer.Kept.Should().Equal(12, 13);
        answer.Dropped.Should().ContainKey(14).WhoseValue.Should().Be("its tests fail with the new major");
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
        LotAnswer.Parse(["Lot dropped: #12: x", "Lot dropped: #13: y", "Lot dropped: #14: z"]).Refusal(Members).Should().Contain("keeps no pull request");
    }

    [Fact]
    public void A_pull_request_said_both_ways_is_refused()
    {
        var answer = LotAnswer.Parse(["Lot kept: #12", "Lot kept: #13", "Lot kept: #14", "Lot dropped: #12: changed my mind"]);

        answer.Refusal(Members).Should().Contain("#12").And.Contain("both");
    }
}
