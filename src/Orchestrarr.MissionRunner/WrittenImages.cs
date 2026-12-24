using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.MissionRunner;

/// <summary>
/// The images that a change writes (the added lines of its diff that a reader of the scope reads as an image with a tag) are started by the runner itself on the staging machine, each alone and with no setting, and seen
/// still running after a moment (ADR 0119): "the image starts" is then the runner's evidence, not the word of whoever wrote the change, an agent or a bot. The text of a reference comes from a file that the runner did
/// not write: only one that has the grammar of a reference is handed to docker, between quotes. An image that does not stay up alone is not proved, and the release that needs it is a person's.
/// </summary>
internal static class WrittenImages
{
    // A lot of one repository may write many images (ADR 0117): the bound is there for a change that would write hundreds
    private const int Max = 40;

    // Long enough for an image that fails at its start to have stopped
    private const int StartSeconds = 20;

    /// <summary>Starts the images that <paramref name="range"/> (the two ends of a <c>git diff</c> in the clone of the machine) adds, keeps what was seen running as evidence, and returns what is said of it for the report (empty when the change writes no image).</summary>
    public static async Task<string> StartAsync(Func<string, TimeSpan, Task<ShellResult>> onMachine, string range, TimeSpan timeout, List<string> evidence, Func<string, Task> report, TimeProvider? time = null)
    {
        var diff = await onMachine($"cd ~/work/repo && git diff -U0 {range}", TimeSpan.FromMinutes(2));
        var images = diff.ExitCode != 0 || diff.TimedOut ? [] : ImageOnlyChange.AddedIn(diff.Output).Where(image => image.IsPullable).Select(image => image.Written).ToList();
        // Said in the sentence below, so that an image that was not tried is not read as one that did not start
        var written = images.Count;
        images = [.. images.Take(Max)];
        var seen = new List<string>();
        // The whole of it has the time of one step: a change that writes many slow images does not hold the machine for hours
        var clock = time ?? TimeProvider.System;
        var since = clock.GetTimestamp();
        var tried = 0;
        foreach (var image in images)
        {
            if (clock.GetElapsedTime(since) >= timeout)
            {
                await report($"The time of the step is used up: {image} and the images after it were not tried");
                break;
            }
            tried++;
            await report($"Starting {image} to see that it starts");
            var run = await onMachine(
                $"docker pull -q '{image}' >/dev/null && c=$(docker run -d '{image}') && sleep {StartSeconds} && running=$(docker inspect -f '{{{{.State.Running}}}}' \"$c\"); docker rm -f \"$c\" >/dev/null 2>&1; [ \"$running\" = true ] && echo IMAGE-STARTED",
                timeout);
            if (run.ExitCode == 0 && !run.TimedOut && run.Output.Contains("IMAGE-STARTED", StringComparison.Ordinal))
            {
                evidence.Add($"{MissionEvidence.ImageStarted}{image}");
                seen.Add(image);
            }
            else
            {
                await report($"{image} did not start and stay up alone: {run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault()}");
            }
        }
        if (images.Count == 0)
        {
            return string.Empty;
        }
        return $"; of the {written} image(s) it writes, the runner tried {tried} and saw running: {(seen.Count == 0 ? "none" : string.Join(", ", seen))}";
    }
}
