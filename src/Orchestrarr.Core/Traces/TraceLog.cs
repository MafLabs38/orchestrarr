using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Orchestrarr.Core.Traces;

/// <summary>
/// Where the traces go, and how long they are kept (ADR 0085). A trace is the readable record of what an agent was asked, what it said and did, and what each command of a runner printed: it is kept to
/// understand a decision afterwards, so it is bounded in age and in size and never grows without a limit.
/// </summary>
public sealed class TraceOptions
{
    public const string SectionName = "Traces";

    /// <summary>On by default: a trace is part of the product, not a debugging switch. Off writes nothing.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The folder of the traces. Unset: <c>traces</c> beside the database of the control plane (the volume that is kept), and for a runner or a control plane with no database <c>orchestrarr/traces</c> in the local application data of the user that runs the process (never a temporary folder, which may be memory).</summary>
    public string? Directory { get; set; }

    /// <summary>A trace older than this is removed at the next write.</summary>
    public int RetentionHours { get; set; } = 72;

    /// <summary>When the folder is larger than this, the oldest traces are removed first.</summary>
    public int MaxMegabytes { get; set; } = 500;

    /// <summary>One trace file stops growing at this size: what comes after is counted, not kept.</summary>
    public int MaxFileMegabytes { get; set; } = 20;

    public string ResolvedDirectory() => Directory is { Length: > 0 } configured
        ? configured
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "orchestrarr", "traces");
}

/// <summary>Writes the readable record of what happened for one subject (a mission, a problem, a decision). It never fails the caller: a trace that cannot be written is lost, the work goes on.</summary>
public interface ITraceLog
{
    /// <summary>Adds a block to the trace of a subject. The subject names the file (a mission id, a problem id); the kind says what the block is (<c>shell</c>, <c>agent</c>, <c>controller</c>).</summary>
    void Write(string subject, string kind, string text);
}

public sealed class NoTraceLog : ITraceLog
{
    public static readonly NoTraceLog Instance = new();

    public void Write(string subject, string kind, string text)
    {
        // Nothing is kept
    }
}

/// <summary>One text file for each subject, in a folder of days; secrets are taken out before anything is written; old and large traces are removed (only the files this log wrote).</summary>
public sealed partial class FileTraceLog(TraceOptions options, TimeProvider? time = null, Action<string>? lost = null) : ITraceLog
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private DateTimeOffset _lastCleaned = DateTimeOffset.MinValue;

    public void Write(string subject, string kind, string text)
    {
        if (!options.Enabled)
        {
            return;
        }
        try
        {
            var now = _time.GetUtcNow();
            var folder = Path.Combine(options.ResolvedDirectory(), now.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
            var file = Path.Combine(folder, Safe(subject) + ".log");
            var block = $"=== {now:HH:mm:ss}Z {Safe(kind)}{Environment.NewLine}{Scrub(text)}{Environment.NewLine}";
            lock (_gate)
            {
                _ = Directory.CreateDirectory(folder);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                var size = File.Exists(file) ? new FileInfo(file).Length : 0;
                var room = (long)options.MaxFileMegabytes * 1024 * 1024 - size;
                if (room <= 0)
                {
                    return;
                }
                if (block.Length > room)
                {
                    block = block[..(int)room] + Environment.NewLine + "[the trace of this subject is full: the rest is not kept]" + Environment.NewLine;
                }
                File.AppendAllText(file, block, Encoding.UTF8);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                if (now - _lastCleaned > TimeSpan.FromMinutes(1))
                {
                    _lastCleaned = now;
                    Clean(options.ResolvedDirectory(), now);
                }
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            lost?.Invoke(failure.GetType().Name);
        }
    }

    // Old traces first, then the oldest until the folder is within its size
    private void Clean(string root, DateTimeOffset now)
    {
        if (!Directory.Exists(root))
        {
            return;
        }
        // Only what this log wrote: the folders of the days (yyyyMMdd) directly under the root, and the .log files in them. A folder that holds other things (a shared log folder) keeps them
        var days = new DirectoryInfo(root).EnumerateDirectories().Where(day => DayFolder().IsMatch(day.Name)).ToList();
        var files = days.SelectMany(day => day.EnumerateFiles("*.log")).OrderBy(file => file.LastWriteTimeUtc).ToList();
        var limit = now - TimeSpan.FromHours(options.RetentionHours);
        var total = files.Sum(file => file.Length);
        var cap = (long)options.MaxMegabytes * 1024 * 1024;
        foreach (var file in files)
        {
            if (file.LastWriteTimeUtc >= limit && total <= cap)
            {
                break;
            }
            total -= file.Length;
            file.Delete();
        }
        foreach (var empty in days.Where(day => !day.EnumerateFileSystemInfos().Any()))
        {
            empty.Delete();
        }
    }

    private static string Safe(string name)
    {
        var clean = UnsafeCharacters().Replace(name, "-");
        if (clean.Length == 0)
        {
            return "unnamed";
        }
        return clean.Length > 120 ? clean[..120] : clean;
    }

    /// <summary>A trace is read by people and agents: the shapes of the credentials that a command or an agent may have printed are taken out, whoever wrote them.</summary>
    public static string Scrub(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }
        try
        {
            return Credentials().Replace(text, "***");
        }
        catch (RegexMatchTimeoutException)
        {
            // A text that cannot be read in time is never written as it is: it could hold what the pattern did not reach
            return "[not kept: the text could not be scrubbed in time]";
        }
    }

    [GeneratedRegex(@"^\d{8}$", RegexOptions.None, 250)]
    private static partial Regex DayFolder();

    [GeneratedRegex(@"[^A-Za-z0-9._-]", RegexOptions.None, 250)]
    private static partial Regex UnsafeCharacters();

    [GeneratedRegex(@"(gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-ant-[A-Za-z0-9_-]{20,}|x-access-token:[^@\s]{8,}@|(?i:bearer)\s+[A-Za-z0-9._~+/=-]{20,}|(?i:password|token|secret)[=:]\s*[^\s""']{8,})", RegexOptions.None, 250)]
    private static partial Regex Credentials();
}
