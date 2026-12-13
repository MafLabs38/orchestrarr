using AwesomeAssertions;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host;

namespace Orchestrarr.Host.Test;

public sealed class SuspectedExposuresTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static ProblemRun Run(string id, ProblemState state, string? note) =>
        new(id, "shop", state, T0, new PlanEntry(id, "shop", "dependency-update", "Fix", ["example/shop"], World.Release, new MissionBudget(1, 1, 1), new Validation("alice"), T0), World.Release, true,
            new Approval("c", id, "shop", ["example/shop"], World.Release, new MissionBudget(1, 1, 1), T0, T0.AddHours(1), "x"), Note: note);

    [Fact]
    public void Every_problem_that_waits_escalated_on_a_suspected_exposure_is_told_however_old_and_no_other()
    {
        // ADR 0065: the bell holds while the problem waits, whatever the missions since; it reads the problems, never a window of recent missions
        var problems = new InMemoryProblemStore();
        problems.Save(Run("old", ProblemState.Escalated, $"{ExposureSign.NotePrefix} the change reads SONAR_TOKEN"));
        problems.Save(Run("other", ProblemState.Escalated, "a person decides"));
        problems.Save(Run("dealt", ProblemState.Failed, $"{ExposureSign.NotePrefix} the change reads NPM_TOKEN"));

        var told = SuspectedExposures.Of(problems);

        told.Should().ContainSingle().Which.Should().Be(new SuspectedExposure("example/shop", $"{ExposureSign.NotePrefix} the change reads SONAR_TOKEN", "old"));
        SuspectedExposures.Of(null).Should().BeEmpty("a control plane with no missions has none");
    }

    [Fact]
    public void A_merge_that_waits_for_a_review_is_told_with_its_pull_request_and_its_problem()
    {
        var problems = new InMemoryProblemStore();
        problems.Save(Run("waits", ProblemState.InProgress, null) with { WaitingForReviewSince = T0 });
        problems.Save(Run("works", ProblemState.InProgress, null));

        ReviewsWaiting.Of(problems, _ => 7).Should().ContainSingle().Which.Should().Be(new WaitingReview("example/shop", 7, "waits"));
    }
}
