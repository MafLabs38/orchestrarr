using System.Diagnostics;
using Orchestrarr.Core.Traces;

namespace Orchestrarr.MissionRunner;

/// <summary>The mission that the work in progress belongs to, so that what a command printed is kept in that mission's trace (ADR 0085). It follows the work, so the missions that run side by side keep apart.</summary>
public static class TraceScope
{
    private static readonly AsyncLocal<string?> Current = new();

    public static string Subject => Current.Value ?? "runner";

    public static IDisposable Begin(string subject)
    {
        var before = Current.Value;
        Current.Value = subject;
        return new Restore(before);
    }

    private sealed class Restore(string? before) : IDisposable
    {
        public void Dispose() => Current.Value = before;
    }
}

/// <summary>
/// Runs what the inner shell runs and keeps, in the trace of the mission, the command, how it ended and everything it printed. What the agent printed is its whole conversation (messages, thoughts,
/// commands, results), read as a transcript; the input that is written to a program (a secret) is never kept.
/// </summary>
public sealed class TracingShell(IShell inner, ITraceLog traces) : IShell
{
    private const int MaxCommandCharacters = 6000;

    public Task<ShellResult> RunAsync(string file, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken) =>
        TraceAsync(file, arguments, hasInput: false, () => inner.RunAsync(file, arguments, timeout, cancellationToken));

    public Task<ShellResult> RunAsync(string file, IReadOnlyList<string> arguments, string input, TimeSpan timeout, CancellationToken cancellationToken) =>
        TraceAsync(file, arguments, hasInput: true, () => inner.RunAsync(file, arguments, input, timeout, cancellationToken));

    private async Task<ShellResult> TraceAsync(string file, IReadOnlyList<string> arguments, bool hasInput, Func<Task<ShellResult>> run)
    {
        var subject = TraceScope.Subject;
        var command = $"{file} {string.Join(' ', arguments)}";
        var clock = Stopwatch.StartNew();
        try
        {
            var result = await run();
            traces.Write(subject, "shell", Describe(command, hasInput, result, clock.Elapsed));
            return result;
        }
        catch (OperationCanceledException)
        {
            traces.Write(subject, "shell", $"$ {Cut(command)}{Environment.NewLine}stopped after {clock.Elapsed.TotalSeconds:0.0} s");
            throw;
        }
    }

    private static string Describe(string command, bool hasInput, ShellResult result, TimeSpan took)
    {
        var output = command.Contains(AgentStream.Flags, StringComparison.Ordinal) ? AgentStream.Read(result.Output).Transcript : result.Output;
        return $"$ {Cut(command)}{(hasInput ? "   (with an input that is not kept)" : string.Empty)}{Environment.NewLine}exit {result.ExitCode}{(result.TimedOut ? ", timed out" : string.Empty)}, {took.TotalSeconds:0.0} s{Environment.NewLine}{output}";
    }

    private static string Cut(string text) => text.Length > MaxCommandCharacters ? text[..MaxCommandCharacters] + $" [cut: {text.Length} characters]" : text;
}
