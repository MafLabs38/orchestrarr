using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

/// <summary>A change that fixes part of a problem is delivered with what the agent left open, for the person who takes the rest.</summary>
public sealed class RepairPublisherHandOverTests
{
    [Fact]
    public void A_change_that_leaves_nothing_open_keeps_its_body_as_it_is()
    {
        RepairPublisher.WithHandOver("Opened by Orchestrarr.", []).Should().Be("Opened by Orchestrarr.");
        RepairPublisher.WithHandOver("Opened by Orchestrarr.", ["   ", ""]).Should().Be("Opened by Orchestrarr.");
    }

    [Fact]
    public void What_is_left_open_is_listed_one_line_each_in_a_code_span_under_its_own_heading()
    {
        var body = RepairPublisher.WithHandOver("Opened by Orchestrarr.", ["Left open: glib 0.18.5\nheld by gtk 0.18", "Left open: minimatch `3.x` @user"]);

        body.Should().StartWith("Opened by Orchestrarr.");
        body.Should().Contain("### Left for a person");
        body.Should().Contain("- `Left open: glib 0.18.5 held by gtk 0.18`");
        body.Should().Contain("- `Left open: minimatch '3.x' @user`", "a backtick of the agent cannot close the code span");
    }

    [Fact]
    public void A_long_point_is_cut()
    {
        var body = RepairPublisher.WithHandOver("b", [$"Left open: {new string('x', 700)}"]);

        body.Should().NotContain(new string('x', 700));
        body.Should().Contain("…`");
    }

    [Fact]
    public void The_body_of_a_lot_lists_what_it_carries_as_the_control_plane_read_it()
    {
        var body = RepairPublisher.LotBody([new Orchestrarr.Core.Missions.LotMember("pr:o/s#12", 12, "abc", "bump a from 1 to 2"), new Orchestrarr.Core.Missions.LotMember("pr:o/s#13", 13, "def", "bump b from 3 to 4")], 4);

        body.Should().Contain("a lot of 2 dependency pull request(s)").And.Contain("(4 file(s) changed in all)").And.Contain("one commit for each")
            .And.Contain("- #12: `bump a from 1 to 2`").And.Contain("- #13: `bump b from 3 to 4`");
    }

    [Fact]
    public void The_bots_of_the_pull_requests_that_a_merged_lot_carried_are_asked_and_nothing_else_is()
    {
        // Left alone they stay open, in conflict, and come back to the table although their change is merged
        var now = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        var single = new Orchestrarr.Core.Missions.PlanEntry("p-1", "shop", "DependencyUpdate", "o", ["o/s"], Orchestrarr.Core.Missions.World.Release, new Orchestrarr.Core.Missions.MissionBudget(1, 1, 1), new Orchestrarr.Core.Missions.Validation("alice"), now, PullRequest: 12, HeadSha: "abc");
        var lot = single with { PullRequest = null, HeadSha = null, Members = [new Orchestrarr.Core.Missions.LotMember("pr:o/s#12", 12, "abc", "a 1 → 2"), new Orchestrarr.Core.Missions.LotMember("alerts", null, null, "3 finding(s) of kind DependencyAlert", "DependencyAlert", 1), new Orchestrarr.Core.Missions.LotMember("pr:o/s#13", 13, "def", "b 1 → 2")] };

        Orchestrarr.Host.Missions.Acts.MergeAct.ToAsk(lot, 40).Select(member => member.PullRequest).Should().Equal(12, 13);
        Orchestrarr.Host.Missions.Acts.MergeAct.ToAsk(lot, 13).Select(member => member.PullRequest).Should().Equal(12);
        Orchestrarr.Host.Missions.Acts.MergeAct.ToAsk(single, 40).Should().BeEmpty();
    }

    [Fact]
    public void The_title_of_a_lot_says_a_dependency_update_for_pull_requests_only_and_maintenance_when_it_solves_something_else()
    {
        var bot = new Orchestrarr.Core.Missions.LotMember("pr:o/s#12", 12, "abc", "a 1 → 2");
        var item = new Orchestrarr.Core.Missions.LotMember("alerts", null, null, "3 finding(s) of kind DependencyAlert", "DependencyAlert", 1);

        RepairPublisher.LotTitle([bot, bot with { PullRequest = 13 }], "o/s").Should().Be("fix(deps): update 2 dependencies of o/s");
        RepairPublisher.LotTitle([bot, item], "o/s").Should().Be("fix: 2 maintenance changes of o/s");
    }

    [Fact]
    public void The_body_of_a_lot_names_the_members_that_have_no_pull_request_by_their_item()
    {
        var body = RepairPublisher.LotBody([new Orchestrarr.Core.Missions.LotMember("pr:o/s#12", 12, "abc", "bump a from 1 to 2"), new Orchestrarr.Core.Missions.LotMember("alerts:o/s", null, null, "3 finding(s) of kind DependencyAlert", "DependencyAlert", 1)], 4);

        body.Should().Contain("a lot of 2 changes (1 pull request(s) of a dependency bot, and 1 problem(s) that have no pull request").And.Contain("- #12: `bump a from 1 to 2`").And.Contain("- item-1: `3 finding(s) of kind DependencyAlert`");
    }
}
