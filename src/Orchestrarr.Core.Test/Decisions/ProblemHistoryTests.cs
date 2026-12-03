using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Tasks;

namespace Orchestrarr.Core.Test.Decisions;

public sealed class ProblemHistoryTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);

    private static HistoryEntry Skip(string row, string target) =>
        new(0, row, target, HistoryState.Skipped, "example/shop", ProblemKind.DependencyUpdate, target, null, null, null, null, null, Noon, "alice", null);

    [Fact]
    public void A_skip_holds_for_its_target_only_and_a_new_target_is_another_problem()
    {
        var history = new InMemoryProblemHistory();
        history.Record(Skip("image:n8n", "n8n 1.108.2 → 1.123.94"));

        var skips = history.ActiveSkips();

        skips.Should().Contain(new ActiveSkip("image:n8n", "n8n 1.108.2 → 1.123.94"));
        skips.Should().NotContain(new ActiveSkip("image:n8n", "n8n 1.108.2 → 1.123.95"));
    }

    [Fact]
    public void The_memory_keeps_the_same_promises_as_the_file()
    {
        var history = new InMemoryProblemHistory();
        var first = history.Record(Skip("a", "x"));
        history.Record(Skip("b", "y"));

        history.Page(null, 10, null).Select(line => line.RowId).Should().Equal("b", "a");
        history.Page(null, 10, history.Page(null, 1, null)[0].Id).Select(line => line.RowId).Should().Equal("a");
        history.UndoSkip(first, Noon).Should().BeTrue();
        history.UndoSkip(first, Noon).Should().BeFalse();
        history.ActiveSkips().Should().ContainSingle().Which.RowId.Should().Be("b");
    }
}
