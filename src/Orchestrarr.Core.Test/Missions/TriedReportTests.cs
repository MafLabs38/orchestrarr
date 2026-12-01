using AwesomeAssertions;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

public sealed class TriedReportTests
{
    private static Mission Mission(string id, World world, MissionState state, MissionEnd? end = null, string? reason = null, int sendBacks = 0) =>
        new(id, "p1", "shop", world, "Fix it", new MissionFrame(["example/shop"], [], "slot-1"), new MissionBudget(20, 3, 50), state, SendBacks: sendBacks, End: end, EndReason: reason);

    [Fact]
    public void Each_mission_says_its_world_how_it_ended_how_often_it_was_sent_back_and_what_its_worker_said()
    {
        var missions = new[]
        {
            Mission("m1", World.Staging, MissionState.Accepted, sendBacks: 2),
            Mission("m2", World.Git, MissionState.Ended, MissionEnd.Failed, "its attempts are used up"),
        };
        var dossiers = new Dictionary<string, Dossier> { ["m1"] = new("m1", "Raised lodash to 4.17.21.\nThe tests pass.", "why", [], [], false, null) };

        var report = TriedReport.Of(missions, id => dossiers.GetValueOrDefault(id));

        report.Should().Be("What was tried: (1) Staging: Accepted, sent back 2 time(s); its worker said: Raised lodash to 4.17.21. The tests pass. (2) Git: Failed (its attempts are used up); nothing handed over.");
    }

    [Fact]
    public void Nothing_tried_is_no_report_and_a_long_one_is_cut()
    {
        TriedReport.Of([], _ => null).Should().BeNull();

        var many = Enumerable.Range(1, 40).Select(i => Mission($"m{i}", World.Staging, MissionState.Ended, MissionEnd.Failed, new string('x', 300))).ToList();
        var cut = TriedReport.Of(many, _ => null)!;
        cut.Length.Should().BeLessThanOrEqualTo(1600);
        cut.Should().StartWith("What was tried: (the earliest missions are left out)").And.Contain("(40) Staging", "the latest missions say the most").And.NotContain("(1) Staging");
    }
}
