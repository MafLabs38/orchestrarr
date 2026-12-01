using AwesomeAssertions;
using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.WorkItems;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

public sealed class PlanBudgetTests
{
    private static ProblemRow Row(string repository) =>
        new($"pr:{repository}#1", $"repository:{repository}", repository, ProblemKind.ImageUpdate, "nginx:1.14 → 1.28", Severity.Info, 1, null, null, null, null, null, Ceiling.Production, CeilingReason.None, false);

    [Fact]
    public void The_budget_approved_with_a_row_is_its_repositorys_or_a_generous_default()
    {
        // CASE-14: the operator sets the budget per repository; without it, a budget that never cuts a legitimate job
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/tight", "kind": "own", "source": "example/tight", "budget": { "minutes": 2 } } ] }""");

        var tight = PlanEndpoints.BudgetOf(Row("example/tight"), catalog);
        var other = PlanEndpoints.BudgetOf(Row("example/other"), catalog);

        tight.MaxMinutes.Should().Be(2);
        tight.MaxAttempts.Should().Be(other.MaxAttempts, "only what the description sets changes");
        other.MaxMinutes.Should().Be(120);
        other.MaxAttempts.Should().Be(4, "the hand-over and the three send-backs of the loop");
    }
}
