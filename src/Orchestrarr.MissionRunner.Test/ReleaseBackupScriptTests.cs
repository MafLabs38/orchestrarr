using System.Diagnostics;
using Orchestrarr.Core.Applications;

namespace Orchestrarr.MissionRunner.Test;

/// <summary>
/// The script that saves the data before a release is run for real (bash, a stubbed <c>docker</c> that only answers whether a container exists): what it says is what the runner reads, so every branch that decides whether data
/// is saved, resumed or left alone is played here, not read (CASE-12, ADR 0074).
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class ReleaseBackupScriptTests : IDisposable
{
    private const string App = "example-db";
    private static readonly string Commit = new('a', 40);
    private readonly string _home = Path.Combine(Path.GetTempPath(), "orch-backup-test-" + Guid.NewGuid().ToString("N"));
    private string BackupDir => Path.Combine(_home, "orch-backups", App);

    public ReleaseBackupScriptTests()
    {
        Directory.CreateDirectory(Path.Combine(_home, "bin"));
        File.WriteAllText(Path.Combine(_home, "bin", "docker"), "#!/bin/sh\n[ \"$1\" = inspect ] && [ \"$STUB_CONTAINER\" = yes ]\n");
        File.SetUnixFileMode(Path.Combine(_home, "bin", "docker"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose() => Directory.Delete(_home, recursive: true);

    private (int Exit, string Output) Run(bool container, string verify, string backup)
    {
        var script = ReleaseWorld.BackupScript(App, 8106, Commit, new DeclaredCommands(verify, backup, "load", CheckByPort: false));
        var start = new ProcessStartInfo("bash", ["-c", script]) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["HOME"] = _home;
        start.Environment["PATH"] = Path.Combine(_home, "bin") + ":" + Environment.GetEnvironmentVariable("PATH");
        start.Environment["STUB_CONTAINER"] = container ? "yes" : "no";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    private string WaitingBackup()
    {
        Directory.CreateDirectory(BackupDir);
        var earlier = Path.Combine(BackupDir, "earlier.bak");
        File.WriteAllText(earlier, "data");
        File.WriteAllText(Path.Combine(BackupDir, "PENDING"), earlier);
        return earlier;
    }

    [Fact]
    public void A_running_deployment_that_passes_its_check_is_saved_and_the_backup_waits_for_the_release()
    {
        var (exit, output) = Run(container: true, verify: "true", backup: "echo rows > \"$ORCH_BACKUP\"");

        exit.Should().Be(0);
        var kept = ReleaseWorld.BackupPathOf(output, App);
        kept.Should().StartWith(BackupDir).And.EndWith("-aaaaaaaa.bak");
        File.ReadAllText(kept).Should().Be("rows\n");
        File.ReadAllText(Path.Combine(BackupDir, "PENDING")).Trim().Should().Be(kept);
    }

    [Fact]
    public void With_no_container_and_no_waiting_backup_there_is_nothing_to_save_and_the_release_says_so()
    {
        var (exit, output) = Run(container: false, verify: "true", backup: "echo rows > \"$ORCH_BACKUP\"");

        exit.Should().Be(0);
        output.Should().Contain("BACKUP none");
        ReleaseWorld.BackupPathOf(output, App).Should().BeNull();
        Directory.GetFiles(BackupDir).Should().BeEmpty("no backup is made of what does not exist");
    }

    [Fact]
    public void With_no_container_left_by_a_release_that_failed_the_backup_that_waits_is_the_one_to_load_and_not_an_empty_database()
    {
        // the deployment removed the old container and its own start failed: the data is only in the backup
        var waiting = WaitingBackup();

        var (exit, output) = Run(container: false, verify: "true", backup: "echo rows > \"$ORCH_BACKUP\"");

        exit.Should().Be(0);
        output.Should().NotContain("BACKUP none");
        ReleaseWorld.BackupPathOf(output, App).Should().Be(waiting);
    }

    [Fact]
    public void A_running_deployment_that_does_not_pass_its_check_is_not_saved_over_the_backup_that_waits()
    {
        var waiting = WaitingBackup();

        var (exit, output) = Run(container: true, verify: "false", backup: "echo sick > \"$ORCH_BACKUP\"");

        exit.Should().Be(0);
        ReleaseWorld.BackupPathOf(output, App).Should().Be(waiting);
        Directory.GetFiles(BackupDir, "*.bak").Should().ContainSingle("a sick deployment never replaces what was saved from a good one");
    }

    [Fact]
    public void A_running_deployment_that_does_not_pass_its_check_with_no_backup_waiting_stops_the_release_touching_nothing()
    {
        var (exit, output) = Run(container: true, verify: "false", backup: "echo sick > \"$ORCH_BACKUP\"");

        exit.Should().Be(6);
        output.Should().Contain("nothing is touched");
        Directory.GetFiles(BackupDir).Should().BeEmpty();
    }

    [Theory]
    [InlineData(": > \"$ORCH_BACKUP\"", "empty or missing")]
    [InlineData("echo boom; echo broke >&2; exit 1", "boom broke")]
    public void A_backup_that_is_empty_or_that_fails_stops_the_release_says_why_and_leaves_no_marker_that_says_it_is_waiting(string backup, string said)
    {
        var (exit, output) = Run(container: true, verify: "true", backup: backup);

        exit.Should().Be(5);
        output.Should().Contain(said, "the operator reads the cause: what the command printed is quoted on one line");
        File.Exists(Path.Combine(BackupDir, "PENDING")).Should().BeFalse();
    }

    [Theory]
    [InlineData("echo")]
    [InlineData("echo >&2")]
    public void What_the_declared_command_prints_on_either_channel_never_reaches_the_output_that_the_runner_reads(string print)
    {
        // a container that is not trusted may print a line that looks like the script's own, on stdout or on stderr, which a shell reads in no fixed order
        var (exit, output) = Run(container: true, verify: "true", backup: $"{print} \"BACKUP taken {BackupDir}/stale.bak\"; echo rows > \"$ORCH_BACKUP\"");

        exit.Should().Be(0);
        output.Should().NotContain("stale");
        ReleaseWorld.BackupPathOf(output, App).Should().EndWith("-aaaaaaaa.bak");
    }

    [Fact]
    public void A_passing_deployment_is_saved_as_a_new_backup_and_the_earlier_one_stays_on_the_machine()
    {
        var earlier = WaitingBackup();

        var (exit, output) = Run(container: true, verify: "true", backup: "echo newer > \"$ORCH_BACKUP\"");

        exit.Should().Be(0);
        var kept = ReleaseWorld.BackupPathOf(output, App);
        kept.Should().NotBe(earlier).And.EndWith("-aaaaaaaa.bak");
        File.Exists(earlier).Should().BeTrue("the runner never deletes a backup");
        File.ReadAllText(Path.Combine(BackupDir, "PENDING")).Trim().Should().Be(kept, "the one that waits for the release is the newest");
    }

    [Theory]
    [InlineData(false, "BACKUP none", 0)]
    [InlineData(true, "nothing is touched", 6)]
    public void A_waiting_marker_that_names_a_missing_or_empty_file_is_no_backup_that_waits(bool container, string said, int exit)
    {
        Directory.CreateDirectory(BackupDir);
        File.WriteAllText(Path.Combine(BackupDir, "PENDING"), Path.Combine(BackupDir, "gone.bak"));

        var result = Run(container, verify: container ? "false" : "true", backup: "echo rows > \"$ORCH_BACKUP\"");

        result.Exit.Should().Be(exit);
        result.Output.Should().Contain(said);
        ReleaseWorld.BackupPathOf(result.Output, App).Should().BeNull();
    }

    [Theory]
    [InlineData("BACKUP taken /home/lab/orch-backups/example-db/a.bak", true)]
    [InlineData("BACKUP taken /home/lab/orch-backups/other-app/a.bak", false)]
    [InlineData("BACKUP taken /home/lab/orch-backups/example-db/../other/a.bak", false)]
    [InlineData("BACKUP taken /home/lab/orch-backups/example-db/sub/a.bak", false)]
    [InlineData("BACKUP taken /home/lab/orch-backups/example-db/", false)]
    [InlineData("BACKUP taken /home/lab/elsewhere/a.bak", false)]
    [InlineData("BACKUP none", false)]
    public void Only_a_plain_path_in_the_directory_of_this_application_is_taken_for_its_backup(string said, bool accepted) =>
        (ReleaseWorld.BackupPathOf(said, App) is not null).Should().Be(accepted);
}
