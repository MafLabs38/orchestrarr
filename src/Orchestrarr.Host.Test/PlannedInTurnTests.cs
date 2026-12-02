using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.WorkItems;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

public sealed class PlannedInTurnTests
{
    private static ProblemRow Row(string id, string repository) =>
        new(id, $"repository:{repository}", repository, ProblemKind.DependencyUpdate, id, Severity.Info, 1, null, null, null, null, null, Ceiling.Production, CeilingReason.None, true);

    [Fact]
    public async Task The_lead_is_asked_for_the_first_operation_of_every_lot_before_the_second_of_any()
    {
        // In the order of the route: three operations on o/a, one on o/b, two on o/c
        var rows = new[] { ("a1", "o/a"), ("a2", "o/a"), ("a3", "o/a"), ("b1", "o/b"), ("c1", "o/c"), ("c2", "o/c") };
        var table = rows.ToDictionary(row => row.Item1, row => Row(row.Item1, row.Item2), StringComparer.Ordinal);
        var asked = new List<string>();

        var plans = PlanEndpoints.PlannedInTurn([.. rows.Select(row => new ValidatedRow(row.Item1, null))], table, 1, async chosen =>
        {
            await Task.Yield();
            lock (asked)
            {
                asked.Add(chosen.Id!);
            }
            return chosen.Id!;
        });
        var answers = await Task.WhenAll(plans);

        // A lot is placed in the order of its route and waits for its first plan: every lot gets work early, and each answer is the one of its row
        asked.Should().Equal("a1", "b1", "c1", "a2", "c2", "a3");
        answers.Should().Equal("a1", "a2", "a3", "b1", "c1", "c2");
    }

    [Fact]
    public async Task A_row_whose_planning_fails_fails_alone()
    {
        var table = new Dictionary<string, ProblemRow>(StringComparer.Ordinal) { ["a1"] = Row("a1", "o/a"), ["b1"] = Row("b1", "o/b") };

        var plans = PlanEndpoints.PlannedInTurn<string>([new ValidatedRow("a1", null), new ValidatedRow("b1", null)], table, 2,
            chosen => chosen.Id == "a1" ? throw new InvalidOperationException("the lead is down") : Task.FromResult(chosen.Id!));

        await plans[0].Invoking(async plan => await plan).Should().ThrowAsync<InvalidOperationException>();
        (await plans[1]).Should().Be("b1");
    }
}
