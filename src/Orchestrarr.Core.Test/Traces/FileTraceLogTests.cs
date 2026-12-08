using Orchestrarr.Core.Traces;

namespace Orchestrarr.Core.Test.Traces;

public sealed class FileTraceLogTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("traces-test-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private TraceOptions Options(int hours = 72, int megabytes = 500, int fileMegabytes = 20) => new() { Directory = _root, RetentionHours = hours, MaxMegabytes = megabytes, MaxFileMegabytes = fileMegabytes };

    private string[] Files() => Directory.GetFiles(_root, "*.log", SearchOption.AllDirectories);

    [Fact]
    public void A_block_is_added_to_the_file_of_its_subject_in_the_folder_of_the_day()
    {
        var clock = new FakeTime(new DateTimeOffset(2026, 12, 8, 9, 30, 0, TimeSpan.Zero));
        var log = new FileTraceLog(Options(), clock);

        log.Write("Staging-m1", "shell", "first");
        log.Write("Staging-m1", "agent", "second");

        var file = Files().Should().ContainSingle().Subject;
        file.Should().EndWith(Path.Combine("20261208", "Staging-m1.log"));
        File.ReadAllText(file).Should().Contain("=== 09:30:00Z shell").And.Contain("first").And.Contain("=== 09:30:00Z agent").And.Contain("second");
    }

    [Fact]
    public void The_shapes_of_credentials_are_taken_out_whoever_wrote_them()
    {
        var log = new FileTraceLog(Options());

        log.Write("m", "shell", "push with ghp_abcdefghijklmnopqrstuvwxyz0123 and sk-ant-oat01-abcdefghijklmnopqrstuvwx, header Bearer abcdefghijklmnopqrstuvwxyz, password=hunter2hunter2, url https://x-access-token:abcdefgh12345678@github.com/o/r");

        var written = File.ReadAllText(Files().Single());
        written.Should().NotContain("ghp_abc").And.NotContain("sk-ant-oat01").And.NotContain("hunter2").And.NotContain("abcdefgh12345678").And.NotContain("Bearer abcdef");
        written.Should().Contain("***");
    }

    [Fact]
    public void A_subject_with_odd_characters_stays_in_the_folder()
    {
        new FileTraceLog(Options()).Write("../../etc/passwd", "shell", "x");

        Path.GetDirectoryName(Path.GetDirectoryName(Files().Single())).Should().Be(_root, "the file is in the folder of a day inside the trace folder, whatever the subject says");
    }

    [Fact]
    public void Cleaning_removes_only_what_the_log_wrote_a_folder_shared_with_other_files_keeps_them()
    {
        var clock = new FakeTime(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
        var foreign = Path.Combine(_root, "app.log");
        File.WriteAllText(foreign, "not a trace");
        File.SetLastWriteTimeUtc(foreign, clock.GetUtcNow().UtcDateTime.AddDays(-30));
        var otherFolder = Directory.CreateDirectory(Path.Combine(_root, "nginx"));
        File.WriteAllText(Path.Combine(otherFolder.FullName, "access.log"), "not a trace either");
        File.SetLastWriteTimeUtc(Path.Combine(otherFolder.FullName, "access.log"), clock.GetUtcNow().UtcDateTime.AddDays(-30));
        var log = new FileTraceLog(Options(hours: 24), clock);

        log.Write("m", "shell", "x");

        File.Exists(foreign).Should().BeTrue();
        File.Exists(Path.Combine(otherFolder.FullName, "access.log")).Should().BeTrue();
    }

    [Fact]
    public void An_old_trace_is_removed_at_the_next_write()
    {
        var clock = new FakeTime(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
        var log = new FileTraceLog(Options(hours: 24), clock);
        log.Write("old", "shell", "x");
        File.SetLastWriteTimeUtc(Files().Single(), clock.GetUtcNow().UtcDateTime.AddHours(-30));
        clock.Advance(TimeSpan.FromMinutes(5));

        log.Write("new", "shell", "y");

        Files().Select(Path.GetFileName).Should().Equal("new.log");
    }

    [Fact]
    public void When_the_folder_is_too_large_the_oldest_traces_go_first()
    {
        var clock = new FakeTime(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
        var log = new FileTraceLog(Options(megabytes: 1), clock);
        var big = new string('a', 600 * 1024);
        log.Write("first", "shell", big);
        File.SetLastWriteTimeUtc(Files().Single(), clock.GetUtcNow().UtcDateTime.AddMinutes(-3));
        log.Write("second", "shell", big);
        File.SetLastWriteTimeUtc(Files().Single(f => f.EndsWith("second.log", StringComparison.Ordinal)), clock.GetUtcNow().UtcDateTime.AddMinutes(-2));
        clock.Advance(TimeSpan.FromMinutes(5));

        log.Write("third", "shell", "small");

        Files().Select(Path.GetFileName).Should().BeEquivalentTo("second.log", "third.log");
    }

    [Fact]
    public void A_file_stops_growing_at_its_limit_and_says_so()
    {
        var log = new FileTraceLog(Options(fileMegabytes: 1));

        log.Write("m", "shell", new string('a', 2 * 1024 * 1024));
        log.Write("m", "shell", "after");

        var written = File.ReadAllText(Files().Single());
        written.Length.Should().BeLessThan(1024 * 1024 + 200);
        written.Should().Contain("the trace of this subject is full").And.NotContain("after");
    }

    [Fact]
    public void A_trace_that_cannot_be_written_is_lost_and_never_fails_the_work()
    {
        var blocked = Path.Combine(_root, "file");
        File.WriteAllText(blocked, "a file where a folder is needed");
        var lost = new List<string>();
        var log = new FileTraceLog(new TraceOptions { Directory = blocked }, lost: lost.Add);

        var write = () => log.Write("m", "shell", "x");

        write.Should().NotThrow();
        lost.Should().ContainSingle();
    }

    [Fact]
    public void A_switched_off_log_writes_nothing()
    {
        var options = Options();
        options.Enabled = false;

        new FileTraceLog(options).Write("m", "shell", "x");

        Files().Should().BeEmpty();
    }

    private sealed class FakeTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
