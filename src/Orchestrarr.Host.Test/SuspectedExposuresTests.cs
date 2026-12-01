using AwesomeAssertions;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host;

namespace Orchestrarr.Host.Test;

public sealed class SuspectedExposuresTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static ProblemRun Run(string id, ProblemState state, string? note) =>
        new(id, "shop", state, T0, new PlanEntry(id, "shop", "dependency-update", "Fix", ["example/shop"], World.Release, new MissionBudget(1, 1, 1), new Validation("alice", null), T0), World.Release, true,
            new SignedApproval(new ApprovalCertificate("c", CertificateKind.Problem, id, "shop", ["example/shop"], World.Release, new MissionBudget(1, 1, 1), T0, T0.AddHours(1), "x", "n", [], 8), []), Note: note);

    [Fact]
    public void Every_problem_that_waits_escalated_on_a_suspected_exposure_is_told_however_old_and_no_other()
    {
        // ADR 0065: the bell holds while the problem waits, whatever the missions since; it reads the problems, never a window of recent missions
        var problems = new InMemoryProblemStore();
        problems.Save(Run("old", ProblemState.Escalated, $"{ExposureSign.NotePrefix} the change reads SONAR_TOKEN"));
        problems.Save(Run("other", ProblemState.Escalated, "a person decides"));
        problems.Save(Run("dealt", ProblemState.Failed, $"{ExposureSign.NotePrefix} the change reads NPM_TOKEN"));

        var told = SuspectedExposures.Of(problems);

        told.Should().ContainSingle().Which.Should().Be(new SuspectedExposure("example/shop", $"{ExposureSign.NotePrefix} the change reads SONAR_TOKEN"));
        SuspectedExposures.Of(null).Should().BeEmpty("a control plane with no missions has none");
    }
}
