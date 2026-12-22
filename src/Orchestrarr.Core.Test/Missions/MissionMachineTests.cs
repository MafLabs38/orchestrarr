using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

public sealed class MissionMachineTests
{
    private static readonly LoopPolicy Loop = new(MaxSendBacksPerMission: 2, MaxMandatesPerProblem: 5, MaxTimePerProblem: TimeSpan.FromHours(1));

    private static Mission Proposed() => new("m1", "p1", "shop", World.Staging, "Fix the deprecated call", new MissionFrame(["example/shop"], [".github/**"], "slot-1"), new MissionBudget(20, 3, 50), MissionState.Proposed);

    private static Mission After(Mission mission, params MissionEvent[] events)
    {
        foreach (var next in events)
        {
            mission = MissionMachine.Apply(mission, next, Loop, mandateId: "mandate-1").Mission!;
        }
        return mission;
    }

    [Fact]
    public void A_mission_goes_from_proposed_to_accepted_and_a_granted_complex_one_says_so()
    {
        var done = After(Proposed(), MissionEvent.MandateIssued, MissionEvent.Started, MissionEvent.HandedOver);

        var granted = MissionMachine.Apply(done, MissionEvent.Granted, Loop, complex: true).Mission!;

        granted.State.Should().Be(MissionState.Accepted);
        granted.End.Should().Be(MissionEnd.DoneComplex);
        granted.MandateId.Should().Be("mandate-1");
        granted.IsOver.Should().BeTrue();
    }

    [Fact]
    public void An_event_that_does_not_fit_the_state_is_refused_and_never_ignored()
    {
        var proposed = Proposed();

        var transition = MissionMachine.Apply(proposed, MissionEvent.HandedOver, Loop);

        transition.Allowed.Should().BeFalse();
        transition.Refusal.Should().Contain("HandedOver").And.Contain("Running");
    }

    [Fact]
    public void A_mission_that_is_over_accepts_nothing()
    {
        var accepted = After(Proposed(), MissionEvent.MandateIssued, MissionEvent.Started, MissionEvent.HandedOver, MissionEvent.Granted);

        MissionMachine.Apply(accepted, MissionEvent.Started, Loop).Allowed.Should().BeFalse();
        MissionMachine.Apply(accepted, MissionEvent.Stopped, Loop).Allowed.Should().BeFalse();
    }

    [Fact]
    public void Sent_back_the_mission_runs_again_in_its_world_and_the_send_backs_are_counted()
    {
        var handed = After(Proposed(), MissionEvent.MandateIssued, MissionEvent.Started, MissionEvent.HandedOver);

        var sentBack = MissionMachine.Apply(handed, MissionEvent.SentBack, Loop).Mission!;

        sentBack.State.Should().Be(MissionState.Running);
        sentBack.SendBacks.Should().Be(1);
    }

    [Fact]
    public void Taken_up_again_after_a_fault_of_the_infrastructure_the_mission_runs_again_and_no_attempt_is_used()
    {
        // ADR 0110: one attempt approved, and a fault of the infrastructure does not use it
        var handed = After(Proposed() with { Budget = new MissionBudget(20, 1, 50) }, MissionEvent.MandateIssued, MissionEvent.Started, MissionEvent.HandedOver);

        var retried = MissionMachine.Apply(handed, MissionEvent.RetriedAfterInfrastructure, Loop).Mission!;

        retried.State.Should().Be(MissionState.Running);
        retried.SendBacks.Should().Be(0);
        retried.InfrastructureRetries.Should().Be(1);
        retried.Passes.Should().Be(1);
    }

    [Fact]
    public void A_mission_is_taken_up_again_a_bounded_number_of_times_and_the_next_one_is_refused()
    {
        var mission = After(Proposed(), MissionEvent.MandateIssued, MissionEvent.Started);
        for (var i = 0; i < Loop.MaxInfrastructureRetriesPerMission; i++)
        {
            mission = After(mission, MissionEvent.HandedOver, MissionEvent.RetriedAfterInfrastructure);
        }

        var last = MissionMachine.Apply(After(mission, MissionEvent.HandedOver), MissionEvent.RetriedAfterInfrastructure, Loop);

        last.Allowed.Should().BeFalse();
        last.Refusal.Should().Contain("the most the loop allows");
    }

    [Fact]
    public void A_send_back_after_a_fault_forgets_the_wait_of_the_fault()
    {
        // The pass that a send-back asks for is the controller's: the runner must not be told that the infrastructure failed
        var handed = After(Proposed(), MissionEvent.MandateIssued, MissionEvent.Started, MissionEvent.HandedOver);
        var retried = MissionMachine.Apply(handed, MissionEvent.RetriedAfterInfrastructure, Loop).Mission! with { NotBefore = DateTimeOffset.UnixEpoch };

        var sentBack = MissionMachine.Apply(After(retried, MissionEvent.HandedOver), MissionEvent.SentBack, Loop).Mission!;

        sentBack.NotBefore.Should().BeNull();
        (sentBack.SendBacks, sentBack.InfrastructureRetries, sentBack.Passes).Should().Be((1, 1, 2));
    }

    [Fact]
    public void Only_a_mission_that_handed_over_is_taken_up_again()
    {
        var running = After(Proposed(), MissionEvent.MandateIssued, MissionEvent.Started);

        MissionMachine.Apply(running, MissionEvent.RetriedAfterInfrastructure, Loop).Allowed.Should().BeFalse();
    }

    [Fact]
    public void A_mission_sent_back_too_many_times_stops_instead_of_looping()
    {
        var mission = After(Proposed(), MissionEvent.MandateIssued, MissionEvent.Started);
        for (var i = 0; i < Loop.MaxSendBacksPerMission; i++)
        {
            mission = After(mission, MissionEvent.HandedOver, MissionEvent.SentBack);
        }

        var last = MissionMachine.Apply(After(mission, MissionEvent.HandedOver), MissionEvent.SentBack, Loop).Mission!;

        last.State.Should().Be(MissionState.Ended);
        last.End.Should().Be(MissionEnd.Stopped);
        last.EndReason.Should().Contain("attempts are used up");
    }

    [Fact]
    public void A_mission_hands_over_no_more_times_than_its_budget_of_attempts_allows()
    {
        // CASE-14: one attempt approved is one hand-over; the loop's own bound is higher
        var mission = After(Proposed() with { Budget = new MissionBudget(20, 1, 50) }, MissionEvent.MandateIssued, MissionEvent.Started, MissionEvent.HandedOver);

        var sent = MissionMachine.Apply(mission, MissionEvent.SentBack, Loop).Mission!;

        sent.State.Should().Be(MissionState.Ended);
        sent.EndReason.Should().Contain("its budget allows 1 attempt(s)");
    }

    [Theory]
    [InlineData(MissionEvent.BudgetExhausted, MissionEnd.Stopped)]
    [InlineData(MissionEvent.Stopped, MissionEnd.Stopped)]
    [InlineData(MissionEvent.MandateExpired, MissionEnd.Stopped)]
    public void A_running_mission_ends_cleanly_on_a_budget_a_stop_or_an_expiry(MissionEvent stop, MissionEnd expected)
    {
        var running = After(Proposed(), MissionEvent.MandateIssued, MissionEvent.Started);

        var ended = MissionMachine.Apply(running, stop, Loop).Mission!;

        ended.State.Should().Be(MissionState.Ended);
        ended.End.Should().Be(expected);
        ended.EndReason.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void A_mission_with_no_mandate_has_nothing_to_stop()
    {
        MissionMachine.Apply(Proposed(), MissionEvent.Stopped, Loop).Allowed.Should().BeFalse();
    }

    [Fact]
    public void The_controller_can_end_a_mission_that_handed_over_with_its_reason()
    {
        var handed = After(Proposed(), MissionEvent.MandateIssued, MissionEvent.Started, MissionEvent.HandedOver);

        var ended = MissionMachine.Apply(handed, MissionEvent.EndedByController, Loop, reason: "the frame was not kept").Mission!;

        ended.End.Should().Be(MissionEnd.Refused);
        ended.EndReason.Should().Be("the frame was not kept");
    }

    [Fact]
    public void The_loop_of_a_problem_is_bounded_in_mandates_and_in_time()
    {
        Loop.Check(0, TimeSpan.Zero).Should().Be(LoopVerdict.Allowed);
        Loop.Check(Loop.MaxMandatesPerProblem, TimeSpan.Zero).Should().Be(LoopVerdict.TooManyMandates);
        Loop.Check(1, TimeSpan.FromHours(2)).Should().Be(LoopVerdict.TooLong);
        Loop.Check(Loop.MaxMandatesPerProblem - 1, TimeSpan.Zero).Should().Be(LoopVerdict.Allowed, "one below the limit is still allowed");
        Loop.Check(1, Loop.MaxTimePerProblem - TimeSpan.FromTicks(1)).Should().Be(LoopVerdict.Allowed, "just below the time bound");
        Loop.Check(1, Loop.MaxTimePerProblem).Should().Be(LoopVerdict.TooLong, "the bound itself is the limit");
    }
}
