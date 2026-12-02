using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

public sealed class MissionOrderTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 24, 8, 0, 0, TimeSpan.Zero);

    private static Mission MissionOf(string id, string problem, World world) =>
        new(id, problem, "app", world, "o", new MissionFrame(["o/r"], [], ""), new MissionBudget(1, 1, 1), MissionState.Mandated);

    private static void Add(InMemoryProblemStore store, string problem, int priority, int startedMinutes = 0, ProblemBrief? brief = null) =>
        store.Save(new ProblemRun(problem, "app", ProblemState.InProgress, T0.AddMinutes(startedMinutes), new PlanEntry(problem, "app", "c", "o", ["o/r"], World.Release, new MissionBudget(1, 1, 1), new Validation("x", null), T0) { Brief = brief },
            World.Release, true, new SignedApproval(new ApprovalCertificate("c", CertificateKind.Problem, problem, "app", ["o/r"], World.Release, new MissionBudget(1, 1, 1), T0, T0.AddHours(1), "x", "n", [], 8), []), Priority: priority));

    [Fact]
    public void The_more_urgent_problem_is_offered_before_a_later_world_of_a_normal_one()
    {
        var problems = new InMemoryProblemStore();
        Add(problems, "normal", FlowPriority.Normal);
        Add(problems, "hot", FlowPriority.FirstUrgent);

        new[] { MissionOf("m1", "normal", World.Release), MissionOf("m2", "hot", World.Staging) }.FirstNext(problems)!.Id.Should().Be("m2");
    }

    [Fact]
    public void A_mission_whose_problem_is_unknown_goes_last()
    {
        var problems = new InMemoryProblemStore();
        Add(problems, "known", FlowPriority.Normal);

        new[] { MissionOf("m1", "unknown", World.Release), MissionOf("m2", "known", World.Staging) }.FirstNext(problems)!.Id.Should().Be("m2");
    }

    [Fact]
    public void At_the_same_priority_the_later_world_goes_first_then_the_identifier()
    {
        var problems = new InMemoryProblemStore();
        Add(problems, "a", FlowPriority.Normal);
        Add(problems, "b", FlowPriority.Normal);

        new[] { MissionOf("m2", "a", World.Staging), MissionOf("m3", "b", World.Git), MissionOf("m1", "b", World.Git) }.FirstNext(problems)!.Id.Should().Be("m1");
    }

    [Fact]
    public void At_the_same_priority_and_world_the_runtime_goes_before_an_update_and_the_oldest_before_the_newest()
    {
        var problems = new InMemoryProblemStore();
        Add(problems, "update-old", FlowPriority.Normal, 0, new ProblemBrief("DependencyUpdate", "o/r", "express 4 → 5", true, Nature: "LibraryUpdate"));
        Add(problems, "runtime", FlowPriority.Normal, 9, new ProblemBrief("DependencyUpdate", "o/r", "node:14 → 22", true, Nature: "BaseImageUpdate"));
        Add(problems, "update-new", FlowPriority.Normal, 5, new ProblemBrief("DependencyUpdate", "o/r", "mocha 8 → 10", true, Nature: "LibraryUpdate"));

        // a mission is not chosen by its identifier, which says nothing of who waited longest
        new[] { MissionOf("m1", "update-new", World.Staging), MissionOf("m2", "update-old", World.Staging), MissionOf("m3", "runtime", World.Staging) }.FirstNext(problems)!.ProblemId.Should().Be("runtime");
        new[] { MissionOf("m1", "update-new", World.Staging), MissionOf("m2", "update-old", World.Staging) }.FirstNext(problems)!.ProblemId.Should().Be("update-old");
    }

    [Fact]
    public void A_raised_priority_does_not_take_the_turn_of_a_repository_from_the_older_problem()
    {
        var problems = new InMemoryProblemStore();
        Add(problems, "older", FlowPriority.Normal, 0);
        Add(problems, "raised", FlowPriority.FirstUrgent, 5);

        MissionRunnerEndpoints.IsItsTurn(MissionOf("m1", "older", World.Release), problems).Should().BeTrue("a change that is half way to production keeps the repository");
        MissionRunnerEndpoints.IsItsTurn(MissionOf("m2", "raised", World.Staging), problems).Should().BeFalse();
    }

    [Fact]
    public void The_line_waits_a_day_and_the_approval_of_the_test_bed_lasts_a_day_so_that_the_wait_for_a_machine_does_not_use_it_up()
    {
        // The wait for a turn is not work (ADR 0070): a long list takes hours, and the approval is made when the work starts
        var options = new MissionsOptions();

        options.QueuedLifetime.Should().Be(TimeSpan.FromHours(24));
        options.SandboxApprovalHours.Should().Be(24);
    }
}
