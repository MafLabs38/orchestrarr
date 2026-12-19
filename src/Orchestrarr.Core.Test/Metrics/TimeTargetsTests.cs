using Orchestrarr.Core.Metrics;

namespace Orchestrarr.Core.Test.Metrics;

public sealed class TimeTargetsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 15, 0, 0, TimeSpan.Zero);

    private static StepSpan Running(string problem, string step, double minutes) =>
        new(problem, "m1", "Staging", "LibraryUpdate", "o/shop", step, Now.AddMinutes(-minutes), null, "running");

    private static StepSpan Ended(string problem, string step, double minutes) =>
        new(problem, "m1", "Staging", "LibraryUpdate", "o/shop", step, Now.AddMinutes(-minutes - 5), Now.AddMinutes(-5), "done");

    [Fact]
    public void A_running_step_beyond_its_target_is_an_overrun_and_one_within_it_is_not()
    {
        var overruns = TimeTargets.Of([Running("p1", StepNames.Agent, 63), Running("p2", StepNames.Agent, 10)], _ => null, new TimeTargetOptions(), Now);

        overruns.Should().ContainSingle();
        (overruns[0].ProblemId, overruns[0].Step, overruns[0].ElapsedSeconds, overruns[0].TargetSeconds).Should().Be(("p1", StepNames.Agent, 63 * 60d, 25 * 60d));
    }

    [Fact]
    public void A_step_that_ended_is_never_an_overrun_however_long_it_took()
    {
        TimeTargets.Of([Ended("p1", StepNames.Agent, 200)], _ => null, new TimeTargetOptions(), Now).Should().BeEmpty();
    }

    // The cycle of a problem is measured against the lead's target when it gave one, else the default of the settings
    [Theory]
    [InlineData(null, 50, true)]
    [InlineData(null, 40, false)]
    [InlineData(90, 60, false)]
    [InlineData(20, 25, true)]
    public void A_problem_is_held_to_the_target_of_its_lead_or_to_the_default(int? leadTarget, double minutes, bool overrun)
    {
        TimeTargets.Of([Running("p1", StepNames.Cycle, minutes)], _ => leadTarget, new TimeTargetOptions(), Now).Any().Should().Be(overrun);
    }

    [Fact]
    public void A_target_set_in_the_settings_replaces_the_default_and_a_step_with_none_is_never_an_overrun()
    {
        // The configuration keeps a key as the operator wrote it
        var options = new TimeTargetOptions { StepMinutes = new() { ["Agent"] = 90 } };

        TimeTargets.Of([Running("p1", StepNames.Agent, 63), Running("p1", StepNames.Waiting, 600), Running("p1", StepNames.Work, 600)], _ => null, options, Now).Should().BeEmpty();
    }

    [Fact]
    public void The_furthest_beyond_its_target_comes_first()
    {
        var overruns = TimeTargets.Of([Running("p1", StepNames.Agent, 30), Running("p2", StepNames.BaseRun, 14)], _ => null, new TimeTargetOptions(), Now);

        overruns.Select(overrun => overrun.Step).Should().Equal(StepNames.BaseRun, StepNames.Agent);
    }
}
