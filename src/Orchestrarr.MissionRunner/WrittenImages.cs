using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.MissionRunner;

/// <summary>
/// The images that a change writes (the added lines of its diff that a reader of the scope reads as an image with a tag, and the images of its Terraform files whose version a variable holds) are started by the runner itself on the staging machine, each alone and with no setting, and seen
/// still running after a moment (ADR 0119): "the image starts" is then the runner's evidence, not the word of whoever wrote the change, an agent or a bot. The text of a reference comes from a file that the runner did
/// not write: only one that has the grammar of a reference is handed to docker, between quotes. An image that does not stay up alone is not proved, and the release that needs it is a person's.
/// </summary>
internal static class WrittenImages
{
    // A lot of one repository may write many images (ADR 0117): the bound is there for a change that would write hundreds
    private const int Max = 40;

    // Long enough for an image that fails at its start to have stopped
    private const int StartSeconds = 20;

    // The Terraform files of a repository of images are small: past this, the rest is not read
    private const int MaxTerraformBytes = 2_000_000;

    /// <summary>Starts the images that the change from <paramref name="before"/> to <paramref name="after"/> (two commits in the clone of the machine) adds, keeps what was seen running as evidence, and returns what is said of it for the report (empty when the change writes no image).</summary>
    public static async Task<string> StartAsync(Func<string, TimeSpan, Task<ShellResult>> onMachine, string before, string after, TimeSpan timeout, List<string> evidence, Func<string, Task> report, TimeProvider? time = null)
    {
        var diff = await onMachine($"cd ~/work/repo && git diff -U0 \"{before}\" \"{after}\"", TimeSpan.FromMinutes(2));
        var images = diff.ExitCode != 0 || diff.TimedOut ? [] : ImageOnlyChange.AddedIn(diff.Output).Where(image => image.IsPullable).Select(image => image.Written).ToList();
        // A version that lives in a Terraform variable is on no line with its image: those images are read in the files of the two ends, and the ones that only the change has are written by it (ADR 0121)
        var unread = string.Empty;
        if (!diff.TimedOut && diff.ExitCode == 0 && diff.Output.Contains(".tf", StringComparison.Ordinal))
        {
            // An end that could not be read whole says nothing: with no "before", every image of "after" would be taken for one that the change writes
            if (await TerraformAsync(onMachine, before) is { } was && await TerraformAsync(onMachine, after) is { } now)
            {
                images = [.. images.Concat(now.Except(was, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal)];
            }
            else
            {
                unread = "; its Terraform files could not be read whole, so the images whose version a variable holds were not looked for";
                await report("The Terraform files of the change could not be read whole: the images whose version a variable holds are not looked for");
            }
        }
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
            if (await StartsAsync(onMachine, image, timeout, report))
            {
                evidence.Add($"{MissionEvidence.ImageStarted}{image}");
                seen.Add(image);
            }
        }
        if (images.Count == 0)
        {
            return unread;
        }
        return $"{unread}; of the {written} image(s) it writes, the runner tried {tried} and saw running: {(seen.Count == 0 ? "none" : string.Join(", ", seen))}";
    }

    // Whether one image starts and stays up alone on the machine; what it wrote last is reported when it does not
    private static async Task<bool> StartsAsync(Func<string, TimeSpan, Task<ShellResult>> onMachine, string image, TimeSpan timeout, Func<string, Task> report)
    {
        await report($"Starting {image} to see that it starts");
        var run = await onMachine(
            $"docker pull -q '{image}' >/dev/null && c=$(docker run -d '{image}') && sleep {StartSeconds} && running=$(docker inspect -f '{{{{.State.Running}}}}' \"$c\"); docker rm -f \"$c\" >/dev/null 2>&1; [ \"$running\" = true ] && echo IMAGE-STARTED",
            timeout);
        if (run.ExitCode == 0 && !run.TimedOut && run.Output.Contains("IMAGE-STARTED", StringComparison.Ordinal))
        {
            return true;
        }
        await report($"{image} did not start and stay up alone: {run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault()}");
        return false;
    }

    // The Terraform files of a commit, each line with its path, read as text; null when they could not be read whole (a failure, the bound reached), which is not "no image"
    private static async Task<IReadOnlyList<string>?> TerraformAsync(Func<string, TimeSpan, Task<ShellResult>> onMachine, string commit)
    {
        // git grep ends with 1 when no file matches (a commit with no Terraform file); pipefail makes the bound a failure, since head then closes the pipe before the end
        var files = await onMachine($"cd ~/work/repo && set -o pipefail && c=$(git rev-parse --verify -q \"{commit}^{{commit}}\") && {{ git grep -I -e '' \"$c\" -- '*.tf' || [ $? = 1 ]; }} | head -c {MaxTerraformBytes}", TimeSpan.FromMinutes(2));
        if (files.TimedOut || files.ExitCode != 0 || files.Output.Length >= MaxTerraformBytes)
        {
            return null;
        }
        // A variable is of its module: the files of one folder are read together, and never with those of another (two modules may name a variable alike)
        var folders = new Dictionary<string, System.Text.StringBuilder>(StringComparer.Ordinal);
        foreach (var line in files.Output.Split('\n'))
        {
            // "<commit>:<path>:<text>"
            var path = line.IndexOf(':', StringComparison.Ordinal);
            var text = path < 0 ? -1 : line.IndexOf(':', path + 1);
            if (text < 0)
            {
                continue;
            }
            var file = line[(path + 1)..text];
            var folder = file.LastIndexOf('/') is var slash and >= 0 ? file[..slash] : string.Empty;
            if (!folders.TryGetValue(folder, out var content))
            {
                folders[folder] = content = new System.Text.StringBuilder();
            }
            content.Append(line, text + 1, line.Length - text - 1).Append('\n');
        }
        return [.. folders.Values.SelectMany(content => TerraformVariableImages.Read(content.ToString())).Select(image => image.Written).Distinct(StringComparer.Ordinal)];
    }
}
