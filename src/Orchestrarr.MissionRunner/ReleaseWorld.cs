using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.MissionRunner;

/// <summary>
/// The work of the release world: the act gateway says whether the commit that the controller accepted may be deployed now, then the runner deploys it **the way the environment is deployed** (here a container built on the deployment
/// machine from the repository at that commit), and verifies the application by its health check (Q-06). The previous version is read before anything is replaced and said in the dossier, and nothing is rolled back by this runner: a release that
/// does not verify is a failed push, and the loop goes on with the same problem (ADR 0040).
/// </summary>
public sealed partial class ReleaseWorld(IMissionControlPlane controlPlane, IShell shell, MissionRunnerOptions options) : IWorldWork
{
    private const string Prelude = "export DOCKER_HOST=unix:///run/user/$(id -u)/docker.sock; set -e; ";

    public string World => "Release";

    public async Task<MissionHandOver> RunAsync(ClaimedMission mission, Func<string, Task> report, CancellationToken cancellationToken)
    {
        if ((mission.Machine ?? options.DeployMachine) is not { Length: > 0 } machine || !RepositoryShape().IsMatch(mission.Repository))
        {
            return Refused(mission, "The runner has no deployment machine, or the mission names an unreadable repository.");
        }
        if (!options.Repositories.Any(pattern => Orchestrarr.Core.Tasks.RepositoryPattern.Matches(pattern, mission.Repository)))
        {
            return Refused(mission, $"This runner does not accept {mission.Repository} (MissionRunner:Repositories).");
        }
        var answer = await controlPlane.DeployAsync(mission.MissionId, cancellationToken);
        if (!answer.Allowed || answer.Commit is not { } commit || !Sha().IsMatch(commit))
        {
            var why = answer.Failures.Count > 0 ? string.Join(", ", answer.Failures) : answer.Refusal ?? "refused";
            return new MissionHandOver($"The deployment of {mission.Repository} was not allowed: {why}.", $"The act gateway did not allow the deployment: {why}.", ["deploy:refused"], [why], Complex: false, ComplexReason: null, Commit: null);
        }

        var run = new Release(mission, machine, AppName(mission.Repository), PortOf(mission.Repository), commit, mission.Declared, report, options.DeployHost ?? machine);
        // The steps, in the order that keeps the data: what a step returns is the hand-over that stops the release there, or nothing when the next step may go on
        Func<Release, CancellationToken, Task<MissionHandOver?>>[] steps = [SaveAsync, DeployAsync, RestoreAsync, VerifyAsync, CheckDataAsync];
        foreach (var step in steps)
        {
            if (await step(run, cancellationToken) is { } stopped)
            {
                return stopped;
            }
        }
        return await FinishAsync(run, cancellationToken);
    }

    // What one release carries from step to step: what it is about, and what the steps learned
    private sealed class Release(ClaimedMission mission, string machine, string app, int port, string commit, DeclaredCommands? declared, Func<string, Task> report, string host)
    {
        public ClaimedMission Mission { get; } = mission;
        public string Machine { get; } = machine;
        public string App { get; } = app;
        public int Port { get; } = port;
        public string Commit { get; } = commit;
        public DeclaredCommands? Declared { get; } = declared;
        public Func<string, Task> Report { get; } = report;
        public string Address { get; } = $"{host}:{port}";
        public List<string> Evidence { get; } = [];
        public string? Backup { get; set; }
        public string Previous { get; set; } = "none";
        public string VerifyOutput { get; set; } = string.Empty;
        public string? DataCheck { get; set; }
        public bool ByPort => Declared?.CheckByPort == true;
    }

    // A deployment that carries data is backed up first: nothing is replaced when the backup cannot be taken (ADR 0074)
    private async Task<MissionHandOver?> SaveAsync(Release run, CancellationToken cancellationToken)
    {
        if (run.Declared is not { Migrates: true } declared)
        {
            return null;
        }
        await run.Report("Saving the data before the deployment, with the command its repository declares");
        var saved = await OnMachineAsync(run.Machine, BackupScript(run.App, run.Port, run.Commit, declared), TimeSpan.FromMinutes(options.StepTimeoutMinutes), cancellationToken);
        Keep(run.Evidence, MissionEvidence.BackupStep, saved);
        if (saved.ExitCode != 0 || saved.TimedOut)
        {
            await run.Report("The backup failed: nothing is deployed");
            return Failed(run.Commit, run.Evidence, $"The backup that {run.Mission.Repository} declares failed before the deployment (exit {saved.ExitCode}), so nothing was deployed and the data was not touched: {Tail(saved.Output)}", "none");
        }
        // Only a clear word that nothing ran there lets a deployment go ahead with no data to load: a backup that was taken at a path that cannot be trusted in a script stops the release before anything is replaced
        run.Backup = BackupPathOf(saved.Output, run.App);
        if (run.Backup is null && !BackupNone().IsMatch(saved.Output))
        {
            return Failed(run.Commit, run.Evidence, $"The backup that {run.Mission.Repository} declares said something that is not a plain path, so nothing was deployed and the data was not touched.", "none");
        }
        return null;
    }

    private async Task<MissionHandOver?> DeployAsync(Release run, CancellationToken cancellationToken)
    {
        await run.Report($"Deploying {Short(run.Commit)} to {run.Machine} as {run.App} on port {run.Port}");
        var deploy = await OnMachineAsync(run.Machine, DeployScript(run.Mission.Repository, run.Commit, run.App, run.Port), TimeSpan.FromMinutes(options.StepTimeoutMinutes), cancellationToken);
        Keep(run.Evidence, MissionEvidence.DeployStep, deploy);
        run.Previous = PreviousLine().Match(deploy.Output) is { Success: true } found ? found.Groups[1].Value.Trim() : "none";
        run.Evidence.Add($"previous:{run.Previous}");
        if (deploy.ExitCode == 0 && !deploy.TimedOut)
        {
            return null;
        }
        await run.Report("The deployment did not complete");
        return Failed(run.Commit, run.Evidence, $"The deployment of {Short(run.Commit)} to {run.Machine} did not complete (exit {deploy.ExitCode}): {Tail(deploy.Output)}", run.Previous, run.Backup);
    }

    // The data is loaded into the new deployment before it is asked whether it is alive: a database that has no data is not the one that was running
    private async Task<MissionHandOver?> RestoreAsync(Release run, CancellationToken cancellationToken)
    {
        if (run.Declared is not { Migrates: true } declared)
        {
            return null;
        }
        if (run.Backup is null)
        {
            // A first deployment: there was nothing to save, so nothing to load
            run.Evidence.Add(MissionEvidence.RestoreNone);
            return null;
        }
        await run.Report("Loading the data again, with the command its repository declares");
        var loaded = await OnMachineAsync(run.Machine, RestoreScript(run.App, run.Port, run.Backup, declared.Restore!), TimeSpan.FromMinutes(options.StepTimeoutMinutes), cancellationToken);
        Keep(run.Evidence, MissionEvidence.RestoreStep, loaded);
        if (loaded.ExitCode == 0 && !loaded.TimedOut)
        {
            return null;
        }
        await run.Report("The data could not be loaded again");
        return Failed(run.Commit, run.Evidence, $"{run.App} was deployed at {Short(run.Commit)} on {run.Address} but the data could not be loaded into it again (the backup is kept: {run.Backup}): {Tail(loaded.Output)}", run.Previous, run.Backup);
    }

    private async Task<MissionHandOver?> VerifyAsync(Release run, CancellationToken cancellationToken)
    {
        await run.Report(run.ByPort ? "Verifying the application: its port accepts a connection" : "Verifying the application by its health check");
        var verify = await OnMachineAsync(run.Machine, run.ByPort ? PortScript(run.App, run.Port) : VerifyScript(run.App, run.Port), TimeSpan.FromMinutes(3), cancellationToken);
        Keep(run.Evidence, MissionEvidence.VerifyStep, verify);
        run.VerifyOutput = verify.Output;
        if (verify.ExitCode == 0 && !verify.TimedOut)
        {
            return null;
        }
        await run.Report("The verification failed");
        return Failed(run.Commit, run.Evidence, $"{run.App} was deployed at {Short(run.Commit)} on {run.Address} but its verification failed: {Tail(verify.Output)}", run.Previous, run.Backup);
    }

    // What the repository declares to prove its deployment by its effect (CASE-18): the maintainer wrote it in the private description, the control plane carried it in the claim
    private async Task<MissionHandOver?> CheckDataAsync(Release run, CancellationToken cancellationToken)
    {
        if (run.Declared?.Verify is not { Length: > 0 } declaredCheck)
        {
            return null;
        }
        await run.Report("Checking the deployment with the command its repository declares");
        var checkedByCommand = await OnMachineAsync(run.Machine, DataCheckScript(run.App, run.Port, declaredCheck), TimeSpan.FromMinutes(options.StepTimeoutMinutes), cancellationToken);
        Keep(run.Evidence, MissionEvidence.DataCheckStep, checkedByCommand);
        if (checkedByCommand.ExitCode != 0 || checkedByCommand.TimedOut)
        {
            await run.Report("The declared check failed");
            return Failed(run.Commit, run.Evidence, $"{run.App} was deployed at {Short(run.Commit)} on {run.Address} and answers, but the check its repository declares failed (exit {checkedByCommand.ExitCode}): {Tail(checkedByCommand.Output)}", run.Previous, run.Backup);
        }
        run.DataCheck = Tail(checkedByCommand.Output);
        return null;
    }

    private async Task<MissionHandOver> FinishAsync(Release run, CancellationToken cancellationToken)
    {
        if (run.Backup is not null)
        {
            // The release is whole: the backup that waited for it is not waiting any more (it is kept, and never deleted by the runner)
            _ = await OnMachineAsync(run.Machine, DoneScript(run.App), TimeSpan.FromMinutes(1), cancellationToken);
        }
        await run.Report($"{run.App} answers on {run.Address}");
        var mission = run.Mission;
        var replaces = mission.Replaces is { } original ? $" (it replaces #{original}, which did not pass as it was: it carries the same change with a repair of the source)" : string.Empty;
        var what = mission.PullRequest is { } number ? $"pull request #{number} of {mission.Repository}{replaces}, merged as {Short(run.Commit)} after its proof in staging," : $"{mission.Repository} at {Short(run.Commit)}";
        var saving = run.Backup is null ? string.Empty : $" The data was saved first ({run.Backup}) and loaded again after the deployment.";
        var tail = Tail(run.VerifyOutput);
        return new MissionHandOver($"The change ({what.TrimEnd(',')}) is deployed on {run.Machine} as {run.App} ({run.Address}) and verified: {tail}{(run.DataCheck is null ? string.Empty : $"; the check its repository declares passed: {run.DataCheck}")}.",
            $"Deployed {run.Commit}, the commit that the controller accepted for {mission.Repository}, on {run.Machine} as the container orch-{run.App} (image orch-{run.App}:{run.Commit[..8]}), from the repository at that commit. Previous version: {run.Previous}. "
            + $"The application was then checked by its {(run.ByPort ? "port" : "health route")}: {tail}. {(run.DataCheck is null ? string.Empty : $"The check that its repository declares passed: {run.DataCheck}. ")}{saving}The deployment was allowed by the act gateway on that commit; nothing else was changed or rolled back.", run.Evidence, [], Complex: false, ComplexReason: null, run.Commit);
    }

    // What is run on the deployment machine: every value in it is validated here (repository, commit, port); the application is built from the Dockerfile of the repository. A port that another application already holds stops the deployment.
    // A compose file is not brought up: it can mount the host, join its network or add devices, and nothing here judges it (ADR 0043).
    private static string DeployScript(string repository, string commit, string app, int port)
    {
        var published = port.ToString(CultureInfo.InvariantCulture);
        return $"mkdir -p ~/deploy && cd ~/deploy && {{ [ -d {app} ] || git clone --quiet https://github.com/{repository}.git {app}; }} && cd {app} && git fetch --quiet origin && git checkout --quiet -f {commit} && "
            + $"echo \"PREVIOUS $(docker inspect -f '{{{{.Config.Image}}}}' orch-{app} 2>/dev/null || echo none)\" && "
            + $"other=$(docker ps --filter publish={published} --format '{{{{.Names}}}}' | grep -vx orch-{app} || true); if [ -n \"$other\" ]; then echo \"port {published} is used by $other\" >&2; exit 4; fi && "
            + "if [ -f Dockerfile ]; then "
            + $"inner=$(grep -m1 -i '^EXPOSE' Dockerfile | awk '{{print $2}}' | cut -d/ -f1); inner=${{inner:-80}}; "
            + $"docker build --quiet -t orch-{app}:{commit[..8]} . >/dev/null && (docker rm -f orch-{app} >/dev/null 2>&1 || true) && "
            + $"docker run -d --name orch-{app} --restart unless-stopped -p {published}:$inner orch-{app}:{commit[..8]} >/dev/null; "
            + "else echo 'nothing to deploy: no Dockerfile (a compose file is not deployed here)' >&2; exit 3; fi";
    }

    // The tester's check: the application answers its health route, tried for a minute because a service takes time to start
    private static string VerifyScript(string app, int port) =>
        "ok=0; for i in $(seq 1 30); do "
        + $"if docker inspect -f '{{{{.State.Running}}}}' orch-{app} 2>/dev/null | grep -q true; then code=$(curl -s -o /dev/null -w '%{{http_code}}' --max-time 3 http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/health || true); "
        + "if [ \"$code\" = 200 ]; then echo \"GET /health answers 200\"; ok=1; break; fi; fi; "
        + "sleep 2; done; "
        + $"[ \"$ok\" = 1 ] || {{ echo \"no healthy answer after a minute; last status: $(docker inspect -f '{{{{.State.Status}}}}' orch-{app} 2>/dev/null || echo none)\"; docker logs --tail 5 orch-{app} 2>&1 | tail -5; exit 1; }}";

    // What is said of a deployment that carries data (CASE-12, ADR 0074). The commands are the maintainer's, written in the private description; every other value is made here. The backup is taken from the container that runs now,
    // and only when it passes the declared check (a sick deployment is not saved over a good backup): when it does not, or when there is no container any more (a deployment that failed after the old container was removed), and a backup
    // of an earlier release is still waiting, that one is the one to load. The runner never deletes a backup. The output that the runner reads holds only the script's own lines.
    internal static string BackupScript(string app, int port, string commit, DeclaredCommands declared) =>
        $"dir=\"$HOME/orch-backups/{app}\"; mkdir -p \"$dir\"; export ORCH_CONTAINER=orch-{app} ORCH_PORT={port.ToString(CultureInfo.InvariantCulture)}; "
        + "resume() { if [ -s \"$dir/PENDING\" ] && [ -s \"$(cat \"$dir/PENDING\")\" ]; then echo \"BACKUP resumed $(cat \"$dir/PENDING\")\"; exit 0; fi; }; "
        + "if ! docker inspect \"$ORCH_CONTAINER\" >/dev/null 2>&1; then resume; echo 'BACKUP none'; exit 0; fi; "
        + $"if (\n{declared.Verify}\n) >/dev/null 2>&1; then "
        + $"export ORCH_BACKUP=\"$dir/$(date -u +%Y%m%dT%H%M%SZ)-{commit[..8]}.bak\"; "
        // What the declared command prints goes to a log file of the application's backup directory (it may hold the command's output; its last lines are quoted when it fails), never to the output that the runner reads
        + $"(\n{declared.Backup}\n) >\"$dir/last-backup.log\" 2>&1 || {{ echo \"the declared backup command failed: $(tail -n 3 \"$dir/last-backup.log\" | tr '\\n' ' ')\" >&2; exit 5; }}; "
        + "[ -s \"$ORCH_BACKUP\" ] || { echo \"the backup is empty or missing: $ORCH_BACKUP\" >&2; exit 5; }; "
        + "echo \"$ORCH_BACKUP\" > \"$dir/PENDING\"; echo \"BACKUP taken $ORCH_BACKUP\"; exit 0; fi; "
        + "resume; "
        + "echo 'the running deployment does not pass its check and no earlier backup is waiting: nothing is touched' >&2; exit 6";

    private static string RestoreScript(string app, int port, string backup, string command) =>
        $"export ORCH_CONTAINER=orch-{app} ORCH_PORT={port.ToString(CultureInfo.InvariantCulture)} ORCH_BACKUP='{backup}'; (\n{command}\n)";

    private static string DoneScript(string app) => $"rm -f \"$HOME/orch-backups/{app}/PENDING\"";

    // A deployment with no web route is alive when its port accepts a connection (promote.check: tcp), tried for a minute like the web route
    private static string PortScript(string app, int port) =>
        "ok=0; for i in $(seq 1 30); do "
        + $"if docker inspect -f '{{{{.State.Running}}}}' orch-{app} 2>/dev/null | grep -q true && bash -c 'exec 3<>/dev/tcp/127.0.0.1/{port.ToString(CultureInfo.InvariantCulture)}' 2>/dev/null; then echo \"port {port.ToString(CultureInfo.InvariantCulture)} accepts a connection\"; ok=1; break; fi; "
        + "sleep 2; done; "
        + $"[ \"$ok\" = 1 ] || {{ echo \"no connection after a minute; last status: $(docker inspect -f '{{{{.State.Status}}}}' orch-{app} 2>/dev/null || echo none)\"; docker logs --tail 5 orch-{app} 2>&1 | tail -5; exit 1; }}";

    // The command is the maintainer's, written in the private description of the repository (CASE-18): it runs in a subshell of the deployment machine with the name and the port of the deployment, and nothing else of the mission
    private static string DataCheckScript(string app, int port, string command) =>
        $"export ORCH_CONTAINER=orch-{app} ORCH_PORT={port.ToString(CultureInfo.InvariantCulture)}; (\n{command}\n)";

    private Task<ShellResult> OnMachineAsync(string machine, string script, TimeSpan timeout, CancellationToken cancellationToken) =>
        shell.RunAsync("ssh", ["-o", "BatchMode=yes", "-o", "ConnectTimeout=15", machine, Prelude + script], timeout, cancellationToken);

    // The name of the container is the repository's, with only what a container name takes; the port is stable for a repository, from the base port
    internal static string AppName(string repository) => NotAName().Replace(repository, "-").ToLowerInvariant();

    internal int PortOf(string repository) => DeploymentPort.Of(repository, options.DeployPortBase);

    private static MissionHandOver Failed(string commit, List<string> evidence, string claim, string previous, string? backup = null) =>
        new(claim, $"{claim} Previous version: {previous}.{(backup is null ? string.Empty : $" The backup is kept ({backup}) and the next release loads it again.")} Nothing was rolled back.", evidence, [claim], Complex: false, ComplexReason: null, commit);

    private static MissionHandOver Refused(ClaimedMission mission, string reason) =>
        new($"Nothing was deployed for {mission.Repository}: {reason}", reason, [], [reason], Complex: true, reason, Commit: null);

    private static void Keep(List<string> evidence, string step, ShellResult result) =>
        evidence.Add(MissionEvidence.StepExit(step, result.ExitCode, result.TimedOut, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(result.Output)))));

    private static string Short(string sha) => sha.Length > 8 ? sha[..8] : sha;

    private static string Tail(string output) => string.Join(" | ", output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(4));

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?/[A-Za-z0-9_][A-Za-z0-9._-]{0,99}$")]
    private static partial Regex RepositoryShape();

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex Sha();

    [GeneratedRegex("[^A-Za-z0-9_.-]")]
    private static partial Regex NotAName();

    // The path that the backup step says it kept. What guards it is where it points: a file directly in the directory of this application's backups, nothing else is loaded
    internal static string? BackupPathOf(string output, string app)
    {
        var path = BackupPath().Matches(output).LastOrDefault()?.Groups[1].Value;
        var segment = $"/orch-backups/{app}/";
        var at = path?.LastIndexOf(segment, StringComparison.Ordinal) ?? -1;
        // a file directly in the directory of this application: nothing after the segment but a name
        return path is not null && at >= 0 && path[(at + segment.Length)..] is { Length: > 0 } name && !name.Contains('/') && !path.Contains("..", StringComparison.Ordinal) ? path : null;
    }

    // What the backup step says it kept, a path that is checked before it goes into a script
    [GeneratedRegex(@"^BACKUP (?:taken|resumed) (/[A-Za-z0-9/_.:-]{1,300})$", RegexOptions.Multiline)]
    private static partial Regex BackupPath();

    [GeneratedRegex(@"^BACKUP none$", RegexOptions.Multiline)]
    private static partial Regex BackupNone();

    [GeneratedRegex(@"^PREVIOUS (.+)$", RegexOptions.Multiline)]
    private static partial Regex PreviousLine();
}
