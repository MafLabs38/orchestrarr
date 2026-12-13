using AwesomeAssertions;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Launch;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host;

namespace Orchestrarr.Host.Test;

public sealed class AgentFindingsStatusTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private static AuditEntry Finding(string mission, string text, TimeSpan ago, string eventName = MissionAuditEvents.AgentFinding) => new(Now - ago, eventName, mission, null, text);

    [Fact]
    public async Task The_bell_tells_what_the_agents_found_in_the_last_day_with_the_repository_they_worked_on_and_nothing_else()
    {
        var missions = new InMemoryMissionStore();
        missions.Save(new Mission("m-1", "p-1", "example/shop", World.Staging, "x", new MissionFrame(["example/shop"], [], ""), new MissionBudget(30, 3, 50), MissionState.Accepted));
        var audit = new InMemoryAuditLog();
        foreach (var entry in new[]
        {
            Finding("m-1", "the health check answers too early", TimeSpan.FromHours(2)),
            Finding("m-1", "found two days ago", TimeSpan.FromHours(48)),
            Finding("m-1", "not a finding", TimeSpan.FromHours(1), MissionAuditEvents.MissionHandedOver),
        })
        {
            (await audit.TryRecordAsync(entry, TestContext.Current.CancellationToken)).Should().BeTrue();
        }
        var time = new FixedTime(Now);

        var told = AgentFindings.Of(audit, missions, time);

        told.Should().ContainSingle().Which.Should().Match<AgentFindingNotice>(notice => notice.Repository == "example/shop" && notice.Text == "the health check answers too early" && notice.ProblemId == "p-1");
        AgentFindings.Of(audit, missions, time, MissionAuditEvents.MissionHandedOver).Should().ContainSingle("what the controller flags is read the same way, by its own event").Which.Text.Should().Be("not a finding");
        AgentFindings.Of(null, missions, time).Should().BeEmpty("a control plane with no trail has none");
    }

    [Fact]
    public async Task A_finding_of_an_unknown_mission_names_the_mission_and_the_bell_shows_ten_at_most()
    {
        var audit = new InMemoryAuditLog();
        for (var index = 0; index < 12; index++)
        {
            (await audit.TryRecordAsync(Finding("m-gone", $"finding {index}", TimeSpan.FromMinutes(index + 1)), TestContext.Current.CancellationToken)).Should().BeTrue();
        }

        var told = AgentFindings.Of(audit, new InMemoryMissionStore(), new FixedTime(Now));

        told.Should().HaveCount(10).And.OnlyContain(notice => notice.Repository == "m-gone");
    }

    [Fact]
    public async Task The_bell_says_a_flag_once_for_a_mission_in_its_latest_words()
    {
        var audit = new InMemoryAuditLog();
        foreach (var entry in new[]
        {
            Finding("m-1", "a link out of the repository", TimeSpan.FromHours(2), MissionAuditEvents.ControllerFlagged),
            Finding("m-1", "the same link, said again", TimeSpan.FromHours(1), MissionAuditEvents.ControllerFlagged),
        })
        {
            (await audit.TryRecordAsync(entry, TestContext.Current.CancellationToken)).Should().BeTrue();
        }

        var told = AgentFindings.Of(audit, new InMemoryMissionStore(), new FixedTime(Now), MissionAuditEvents.ControllerFlagged, latestPerMission: true);

        told.Should().ContainSingle().Which.Text.Should().Be("the same link, said again");
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
