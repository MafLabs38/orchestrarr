using Orchestrarr.Core.Metrics;

namespace Orchestrarr.MissionRunner;

/// <summary>
/// The steps of the mission that is being worked on, told to the control plane as they begin and end (ADR 0100), so that where the time goes is known strictly. Like the trace, it follows the work of one mission: the places that
/// do a step only say <c>await using var step = await StepReport.BeginAsync(StepNames.Agent)</c>. A report that cannot be sent is lost for that step and never a failure of the work.
/// </summary>
public static class StepReport
{
    private static readonly AsyncLocal<Func<string, string, string?, Task>?> Sink = new();

    /// <summary>For the work of one mission: <paramref name="send"/> is called with the step, <c>begin</c> or <c>end</c>, and the outcome of an end.</summary>
    public static IDisposable Use(Func<string, string, string?, Task> send)
    {
        var before = Sink.Value;
        Sink.Value = send;
        return new Restore(before);
    }

    /// <summary>The step begins now; disposing it ends it, as <c>done</c> unless <see cref="Step.Fail"/> was called.</summary>
    public static async ValueTask<Step> BeginAsync(string step)
    {
        var send = Sink.Value;
        await TellAsync(send, step, "begin", null);
        return new Step(send, step);
    }

    /// <summary>Does the work as a step: it ends as failed when the work throws or when <paramref name="failed"/> says that what it returned is a failure.</summary>
    public static async Task<T> RunAsync<T>(string step, Func<Task<T>> work, Func<T, bool>? failed = null)
    {
        await using var measured = await BeginAsync(step);
        var returned = false;
        try
        {
            var result = await work();
            returned = true;
            if (failed?.Invoke(result) == true)
            {
                measured.Fail();
            }
            return result;
        }
        finally
        {
            if (!returned)
            {
                measured.Fail();
            }
        }
    }

    private static async Task TellAsync(Func<string, string, string?, Task>? send, string step, string state, string? outcome)
    {
        if (send is null)
        {
            return;
        }
        try
        {
            await send(step, state, outcome);
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            // The measure of a step is lost; the step goes on
        }
    }

    public sealed class Step(Func<string, string, string?, Task>? send, string name) : IAsyncDisposable
    {
        private string outcome = StepOutcomes.Done;

        /// <summary>The step did not do what it was for (a run that failed, a wait that ran out): it ends as failed.</summary>
        public void Fail() => outcome = StepOutcomes.Failed;

        public async ValueTask DisposeAsync() => await TellAsync(send, name, "end", outcome);
    }

    private sealed class Restore(Func<string, string, string?, Task>? before) : IDisposable
    {
        public void Dispose() => Sink.Value = before;
    }
}
