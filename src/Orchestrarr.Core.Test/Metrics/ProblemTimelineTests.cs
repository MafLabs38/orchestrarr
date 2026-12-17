using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Launch;
using Orchestrarr.Core.Metrics;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Metrics;

public sealed class ProblemTimelineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    private static ProblemRun Problem(string kind = "CiRed") =>
        new("p-1", "app", ProblemState.InProgress, T0, new PlanEntry("p-1", "app", "class", "o", ["o/shop"], World.Release, new MissionBudget(1, 1, 1), new Validation("x"), T0) { Brief = new ProblemBrief(kind, "o/shop", "d", false) },
            World.Release, true, new Approval("c", "p-1", "app", ["o/shop"], World.Release, new MissionBudget(1, 1, 1), T0, T0.AddHours(1), "x"));

    private static Mission Mission(string id, World world, string mandate, MissionState state = MissionState.Running) =>
        new(id, "p-1", "app", world, "o", new MissionFrame(["o/shop"], [], ""), new MissionBudget(1, 1, 1), state, MandateId: mandate);

    private static AuditRow Row(int minute, string name, string subject, string? detail = null) => new(minute, new AuditEntry(T0.AddMinutes(minute), name, subject, null, detail));

    private static readonly Mission[] Missions = [Mission("m-s", World.Staging, "md-s"), Mission("m-g", World.Git, "md-g")];

    [Fact]
    public void A_problem_that_waited_was_planned_worked_in_two_worlds_and_closed_gives_each_step_its_own_time()
    {
        var rows = new[]
        {
            Row(-5, "problem.queued", "p-1"), Row(0, "problem.started", "p-1"), Row(2, "lead.planned", "p-1"),
            Row(3, "mandate.issued", "md-s"), Row(33, "mission.handed-over", "m-s"), Row(34, "controller.decided", "m-s", "grant: the steps pass"),
            Row(35, "mandate.issued", "md-g"), Row(60, "mission.handed-over", "m-g"), Row(61, "controller.decided", "m-g", "grant: green"),
            Row(62, "act.authorised", "m-g", "Merge on abc"), Row(63, "act.performed", "m-g", "merged"), Row(70, "problem.closed", "p-1", "done"),
        };

        var spans = ProblemTimeline.Derive(Problem(), Missions, rows);

        spans.Select(span => (span.Step, span.World, (int?)(span.EndedAt - span.StartedAt)?.TotalMinutes, span.Outcome)).Should().Equal(
            ("waiting", "Control", 5, "done"), ("planning", "Control", 2, "done"),
            ("handoff", "Control", 1, "done"), ("work", "Staging", 30, "done"), ("judgement", "Staging", 1, "grant"),
            ("handoff", "Control", 1, "done"), ("work", "Git", 25, "done"), ("judgement", "Git", 1, "grant"),
            ("act", "Git", 1, "done"), ("cycle", "Control", 70, "closed"));
        spans.Should().OnlyContain(span => span.Kind == "CiRed" && span.Repository == "o/shop" && span.ProblemId == "p-1");
    }

    [Fact]
    public void A_mission_that_ended_with_no_hand_over_is_closed_at_its_end_and_a_lost_one_is_no_step_in_progress()
    {
        var ended = new[] { Mission("m-s", World.Staging, "md-s", MissionState.Ended), Mission("m-g", World.Git, "md-g", MissionState.Ended) };
        var rows = new[]
        {
            Row(0, "problem.started", "p-1"), Row(1, "lead.planned", "p-1"), Row(2, "mandate.issued", "md-s"), Row(40, "mission.ended", "m-s"),
            Row(41, "mandate.issued", "md-g"),
        };

        var spans = ProblemTimeline.Derive(Problem(), ended, rows);

        spans.Where(span => span.Step == "work").Select(span => (span.World, span.Outcome, (int)(span.EndedAt!.Value - span.StartedAt).TotalMinutes)).Should().Equal(("Staging", "ended", 38));
        spans.Should().NotContain(span => span.IsRunning && span.Step == "work", "the mission of the Git world is over and said nothing: it does not work any more");
    }

    [Fact]
    public void A_send_back_starts_a_new_work_step_from_the_send_back_and_the_judgement_names_the_decision()
    {
        var rows = new[]
        {
            Row(0, "problem.started", "p-1"), Row(1, "lead.planned", "p-1"), Row(2, "mandate.issued", "md-s"),
            Row(60, "mission.handed-over", "m-s"), Row(61, "controller.decided", "m-s", "send_back, overridden by the code: nothing changed"), Row(61, "mission.sent-back", "m-s"),
            Row(100, "mission.handed-over", "m-s"), Row(101, "controller.decided", "m-s", "grant: ok"), Row(110, "problem.failed", "p-1", "x"),
        };

        var spans = ProblemTimeline.Derive(Problem(), Missions, rows);

        spans.Where(span => span.Step == "work").Select(span => (int)(span.EndedAt!.Value - span.StartedAt).TotalMinutes).Should().Equal(58, 39);
        spans.Where(span => span.Step == "judgement").Select(span => span.Outcome).Should().Equal("send_back", "grant");
        spans[^1].Should().Match<StepSpan>(span => span.Step == "cycle" && span.Outcome == "failed");
    }

    [Fact]
    public void What_has_not_ended_is_running_and_has_no_end()
    {
        var rows = new[] { Row(0, "problem.started", "p-1"), Row(1, "lead.planned", "p-1"), Row(2, "mandate.issued", "md-s") };

        var spans = ProblemTimeline.Derive(Problem(), Missions, rows);

        spans.Where(span => span.IsRunning).Select(span => span.Step).Should().BeEquivalentTo("work", "cycle");
        spans.Single(span => span.Step == "work").Should().Match<StepSpan>(span => span.StartedAt == T0.AddMinutes(2) && span.World == "Staging" && span.Outcome == "running");
    }

    [Fact]
    public void A_problem_run_again_has_a_cycle_for_each_run()
    {
        var rows = new[] { Row(0, "problem.started", "p-1"), Row(10, "problem.failed", "p-1"), Row(20, "problem.started", "p-1"), Row(50, "problem.closed", "p-1") };

        var cycles = ProblemTimeline.Derive(Problem(), Missions, rows).Where(span => span.Step == "cycle").ToList();

        cycles.Select(span => ((int)(span.EndedAt!.Value - span.StartedAt).TotalMinutes, span.Outcome)).Should().Equal((10, "failed"), (30, "closed"));
    }

    [Fact]
    public void A_mandate_or_a_mission_that_the_store_does_not_know_is_ignored_and_a_trail_with_no_start_uses_the_start_the_problem_keeps()
    {
        var rows = new[] { Row(1, "mandate.issued", "md-unknown"), Row(2, "mission.handed-over", "m-unknown"), Row(30, "problem.escalated", "p-1", "a person decides") };

        var spans = ProblemTimeline.Derive(Problem(), Missions, rows);

        spans.Should().ContainSingle().Which.Should().Match<StepSpan>(span => span.Step == "cycle" && span.StartedAt == T0 && span.Outcome == "escalated");
    }
}
