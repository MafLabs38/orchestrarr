using AwesomeAssertions;
using Orchestrarr.Core.Launch;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

public sealed class EarlierTriesTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 19, 17, 35, 0, TimeSpan.Zero);

    private static AuditEntry Entry(string @event, string subject, string? detail, int minutes = 0) => new(At.AddMinutes(minutes), @event, subject, null, detail);

    [Fact]
    public void What_a_controller_decided_and_how_a_try_ended_are_told_with_their_world_and_nothing_else()
    {
        var entries = new[]
        {
            Entry(MissionAuditEvents.ProblemStarted, "p-1", "application shop, lead plan Staging"),
            Entry(MissionAuditEvents.ControllerDecided, "m-1", "SendBack (remarks: show the failure on Node 22): the need for Node 26 is not shown", 1),
            Entry(MissionAuditEvents.AgentFinding, "m-1", "the health check is old", 2),
            Entry(MissionAuditEvents.MissionEnded, "m-1", "stopped: the global stop is engaged", 3),
            Entry(MissionAuditEvents.ProblemFailed, "p-1", "the global stop is engaged", 4),
        };

        var lines = EarlierTries.Of(entries, new Dictionary<string, string> { ["m-1"] = "Staging" });

        lines.Should().HaveCount(3);
        lines[0].Should().Be("2026-12-19 17:36 (Staging) the controller decided: SendBack (remarks: show the failure on Node 22): the need for Node 26 is not shown");
        lines[1].Should().Contain("(Staging) the mission ended: stopped");
        lines[2].Should().Be("2026-12-19 17:39 the problem failed: the global stop is engaged", "the problem itself has no world");
    }

    [Fact]
    public void Only_the_newest_lines_are_kept_and_a_long_one_is_cut()
    {
        var entries = Enumerable.Range(0, EarlierTries.MaxLines + 5)
            .Select(index => Entry(MissionAuditEvents.ControllerDecided, "m-1", $"SendBack: try {index} {new string('x', index == EarlierTries.MaxLines + 4 ? 3000 : 1)}", index))
            .ToList();

        var lines = EarlierTries.Of(entries, new Dictionary<string, string>());

        lines.Should().HaveCount(EarlierTries.MaxLines);
        lines[0].Should().Contain("try 5", "the oldest are left out");
        lines[^1].Should().HaveLength(EarlierTries.MaxLineCharacters).And.EndWith("…");
    }

    [Fact]
    public void A_value_shaped_like_a_credential_never_reaches_a_prompt_from_the_trail()
    {
        var lines = EarlierTries.Of([Entry(MissionAuditEvents.ControllerDecided, "m-1", "SendBack (remarks: the change hard-codes ghp_aaaaaaaaaaaaaaaaaaaaaaaa): a token is in config.js")], new Dictionary<string, string>());

        lines.Should().ContainSingle().Which.Should().NotContain("ghp_aaaaaaaaaaaaaaaaaaaaaaaa").And.Contain("***");
    }

    [Fact]
    public void A_problem_that_was_solved_and_comes_back_starts_again()
    {
        var entries = new[]
        {
            Entry(MissionAuditEvents.ControllerDecided, "m-1", "SendBack (remarks: an old remark): long ago"),
            Entry(MissionAuditEvents.ProblemClosed, "p-1", "done", 1),
            Entry(MissionAuditEvents.ControllerDecided, "m-2", "SendBack (remarks: a new remark): now", 2),
        };

        EarlierTries.Of(entries, new Dictionary<string, string>()).Should().ContainSingle().Which.Should().Contain("a new remark");
    }

    [Fact]
    public void A_problem_never_worked_on_has_no_earlier_try() =>
        EarlierTries.Of([Entry(MissionAuditEvents.ProblemStarted, "p-1", "application shop")], new Dictionary<string, string>()).Should().BeEmpty();
}
