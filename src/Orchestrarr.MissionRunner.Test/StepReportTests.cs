using Orchestrarr.Core.Metrics;

namespace Orchestrarr.MissionRunner.Test;

public sealed class StepReportTests
{
    private static (List<string> Told, IDisposable Scope) Listen(Exception? failure = null)
    {
        var told = new List<string>();
        return (told, StepReport.Use((step, state, outcome) =>
        {
            told.Add(state == "end" ? $"{step}:end:{outcome}" : $"{step}:{state}");
            return failure is null ? Task.CompletedTask : Task.FromException(failure);
        }));
    }

    [Fact]
    public async Task A_step_is_told_when_it_begins_and_when_it_ends_as_done()
    {
        var (told, scope) = Listen();
        using (scope)
        {
            var result = await StepReport.RunAsync(StepNames.Fetch, () => Task.FromResult(7));

            result.Should().Be(7);
        }

        told.Should().Equal("fetch:begin", "fetch:end:done");
    }

    [Fact]
    public async Task A_step_whose_result_is_a_failure_or_that_throws_ends_as_failed()
    {
        var (told, scope) = Listen();
        using (scope)
        {
            _ = await StepReport.RunAsync(StepNames.Proof, () => Task.FromResult(1), result => result != 0);
            var thrown = async () => await StepReport.RunAsync<int>(StepNames.Agent, () => throw new InvalidOperationException("boom"));
            await thrown.Should().ThrowAsync<InvalidOperationException>();
        }

        told.Should().Equal("proof:begin", "proof:end:failed", "agent:begin", "agent:end:failed");
    }

    [Fact]
    public async Task A_step_that_is_not_said_to_be_done_ends_as_failed()
    {
        var (told, scope) = Listen();
        using (scope)
        {
            await using var waiting = await StepReport.BeginAsync(StepNames.PipelineWait);
        }

        told.Should().Equal("pipeline-wait:begin", "pipeline-wait:end:failed");
    }

    [Fact]
    public async Task A_step_that_the_work_says_it_did_ends_as_done()
    {
        var (told, scope) = Listen();
        using (scope)
        {
            await using var waiting = await StepReport.BeginAsync(StepNames.PipelineWait);
            waiting.Done();
        }

        told.Should().Equal("pipeline-wait:begin", "pipeline-wait:end:done");
    }

    [Fact]
    public async Task A_report_that_is_cancelled_or_unreadable_is_lost_too()
    {
        using (StepReport.Use((_, _, _) => throw new OperationCanceledException()))
        {
            (await StepReport.RunAsync(StepNames.Agent, () => Task.FromResult(5))).Should().Be(5);
        }

        using (StepReport.Use((_, _, _) => throw new System.Text.Json.JsonException("not json")))
        {
            (await StepReport.RunAsync(StepNames.Agent, () => Task.FromResult(6))).Should().Be(6);
        }
    }

    [Fact]
    public async Task A_report_that_cannot_be_sent_is_lost_and_never_stops_the_work()
    {
        var (told, scope) = Listen(new HttpRequestException("the control plane is down"));
        using (scope)
        {
            var result = await StepReport.RunAsync(StepNames.Fetch, () => Task.FromResult("fetched"));

            result.Should().Be("fetched");
        }

        told.Should().Equal("fetch:begin", "fetch:end:done");
    }

    [Fact]
    public async Task Without_a_mission_nothing_is_told_and_the_work_is_done()
    {
        var result = await StepReport.RunAsync(StepNames.Fetch, () => Task.FromResult(3));

        result.Should().Be(3);
    }

    [Fact]
    public async Task The_scope_ends_with_the_mission_and_the_one_before_it_is_back()
    {
        var (outer, outerScope) = Listen();
        using (outerScope)
        {
            var (inner, innerScope) = Listen();
            using (innerScope)
            {
                _ = await StepReport.RunAsync(StepNames.Fetch, () => Task.FromResult(1));
            }
            _ = await StepReport.RunAsync(StepNames.Proof, () => Task.FromResult(1));

            inner.Should().Equal("fetch:begin", "fetch:end:done");
            outer.Should().Equal("proof:begin", "proof:end:done");
        }
    }
}
