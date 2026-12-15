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
}
