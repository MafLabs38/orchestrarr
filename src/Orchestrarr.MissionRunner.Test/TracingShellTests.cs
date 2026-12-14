using Orchestrarr.Core.Traces;
using Orchestrarr.MissionRunner;

namespace Orchestrarr.MissionRunner.Test;

public sealed class TracingShellTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private sealed class Recorder : ITraceLog
    {
        public List<(string Subject, string Kind, string Text)> Written { get; } = [];

        // Two missions write at once
        public void Write(string subject, string kind, string text)
        {
            lock (Written)
            {
                Written.Add((subject, kind, text));
            }
        }
    }

    private static IShell Inner(ShellResult result)
    {
        var shell = Substitute.For<IShell>();
        shell.RunAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(result);
        shell.RunAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(result);
        return shell;
    }

    [Fact]
    public async Task What_a_command_printed_is_kept_in_the_trace_of_the_mission_and_returned_unchanged()
    {
        var traces = new Recorder();
        var shell = new TracingShell(Inner(new ShellResult(3, "boom", false)), traces);

        ShellResult result;
        using (TraceScope.Begin("Staging-m1"))
        {
            result = await shell.RunAsync("ssh", ["host", "make test"], TimeSpan.FromMinutes(1), Ct);
        }

        result.Should().Be(new ShellResult(3, "boom", false));
        var (subject, kind, text) = traces.Written.Should().ContainSingle().Subject;
        (subject, kind).Should().Be(("Staging-m1", "shell"));
        text.Should().Contain("$ ssh host make test").And.Contain("exit 3").And.Contain("boom");
    }

    [Fact]
    public async Task An_input_is_never_kept()
    {
        var traces = new Recorder();
        var shell = new TracingShell(Inner(new ShellResult(0, "ok", false)), traces);

        _ = await shell.RunAsync("ssh", ["host", "cat > file"], "the-secret-token-value", TimeSpan.FromMinutes(1), Ct);

        traces.Written.Single().Text.Should().NotContain("the-secret-token-value").And.Contain("an input that is not kept");
    }

    [Fact]
    public async Task The_agents_conversation_is_kept_as_a_transcript()
    {
        var traces = new Recorder();
        var output = "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"I start Redis\"}]}}\n{\"type\":\"result\",\"subtype\":\"success\",\"result\":\"done\"}";
        var shell = new TracingShell(Inner(new ShellResult(0, output, false)), traces);

        _ = await shell.RunAsync("ssh", ["host", "claude -p x --output-format stream-json --verbose"], TimeSpan.FromMinutes(1), Ct);

        traces.Written.Single().Text.Should().Contain("agent: I start Redis").And.NotContain("\"type\":\"assistant\"");
    }

    [Fact]
    public async Task Work_that_is_stopped_leaves_a_line_and_the_stop_goes_on()
    {
        var traces = new Recorder();
        var inner = Substitute.For<IShell>();
        inner.RunAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns<ShellResult>(_ => throw new OperationCanceledException());

        var run = async () => await new TracingShell(inner, traces).RunAsync("ssh", ["host", "sleep"], TimeSpan.FromMinutes(1), Ct);

        await run.Should().ThrowAsync<OperationCanceledException>();
        traces.Written.Single().Text.Should().Contain("stopped after");
    }

    [Fact]
    public async Task Two_missions_that_run_side_by_side_keep_their_own_subject()
    {
        var traces = new Recorder();
        var inner = Substitute.For<IShell>();
        inner.RunAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(30, Ct);
            return new ShellResult(0, "out of " + call.Arg<IReadOnlyList<string>>()[0], false);
        });
        var shell = new TracingShell(inner, traces);

        async Task Mission(string subject)
        {
            using (TraceScope.Begin(subject))
            {
                await Task.Yield();
                _ = await shell.RunAsync("ssh", [subject], TimeSpan.FromMinutes(1), Ct);
            }
        }

        await Task.WhenAll(Mission("Staging-a"), Mission("Git-b"));

        traces.Written.Should().HaveCount(2);
        traces.Written.Should().OnlyContain(block => block.Text.Contains("out of " + block.Subject, StringComparison.Ordinal), "each block lands in the trace of the mission it belongs to");
        TraceScope.Subject.Should().Be("runner");
    }
}
