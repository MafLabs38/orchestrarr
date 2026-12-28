using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Orchestrarr.Core.Metrics;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.Tasks;

namespace Orchestrarr.MissionRunner;

/// <summary>
/// The work of the staging world for a pull request: the staging machine is put back to its reference, the pull request is fetched there at the commit that the mandate names,
/// built and tested in a container, and what was seen is handed over as a dossier. The machine is put back again when the work ends (ADR 0041): the next job never works in what this one left.
/// </summary>
public sealed partial class StagingProof(IShell shell, MissionRunnerOptions options, ChangeProof? change = null) : IWorldWork
{
    public string World => "Staging";

    // The messages of git are read by the code (a conflict): every command of the staging proof runs in the C locale, whatever the machine speaks
    private const string Prelude = "export LC_ALL=C DOCKER_HOST=unix:///run/user/$(id -u)/docker.sock; set -e; ";

    public async Task<MissionHandOver> RunAsync(ClaimedMission mission, Func<string, Task> report, CancellationToken cancellationToken)
    {
        // A problem that has no pull request is solved by a free agent, not proved (ADR 0048)
        if (mission.PullRequest is null && change is not null)
        {
            return await change.RunAsync(mission, report, cancellationToken);
        }
        if (mission.PullRequest is not { } number || !RepositoryShape().IsMatch(mission.Repository))
        {
            return Refused(mission, "This runner proves pull requests only for now: the mission names no pull request or an unreadable repository.");
        }
        if (!options.Repositories.Any(pattern => RepositoryPattern.Matches(pattern, mission.Repository)))
        {
            return Refused(mission, $"This runner does not accept {mission.Repository} (MissionRunner:Repositories): it is the one check it makes of its own.");
        }
        if (mission.HeadSha is not { Length: > 0 })
        {
            return Refused(mission, "The mission names no commit for the pull request: nothing is built without knowing which commit was approved.");
        }
        if ((mission.Machine ?? options.StagingMachine) is not { Length: > 0 } machine)
        {
            return Refused(mission, "The runner is not told which machine to work on (MissionRunner:StagingMachine).");
        }
        var timeout = TimeSpan.FromMinutes(options.StepTimeoutMinutes);
        var evidence = new List<string>();
        await report($"Fetching {mission.Repository} pull request #{number}");
        var checkout = await StepReport.RunAsync(StepNames.Fetch, () => CheckoutAsync(mission, machine, number, timeout, cancellationToken), result => result.ExitCode != 0 || result.TimedOut);
        Keep(evidence, "checkout", checkout);
        var head = HeadLine().Match(checkout.Output) is { Success: true } found ? found.Groups[1].Value : null;
        var tree = TreeLine().Match(checkout.Output) is { Success: true } treeFound ? treeFound.Groups[1].Value : null;
        // The commit that was approved is a hard line, for a pull request that does not merge as for one that does: a pull request that moved is not worked on
        if (head is not null && mission.HeadSha is { Length: > 0 } expected && !head.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            return Refused(mission, $"The pull request moved since it was approved (approved {Short(expected)}, found {Short(head)}): nothing was built.", MissionEvidence.RefusedMoved);
        }
        if (checkout.ExitCode != 0 || head is null || tree is null)
        {
            var conflict = checkout.Output.Contains("CONFLICT (", StringComparison.Ordinal);
            // A conflict is work for a developer, not a stop: the free agent resolves it in the clone, where the merge waits, and pushes its own branch (ADR 0083). When it pushes nothing the pull request is refused as it was
            // before, so the problem ends and the line goes on; when it worked and did not deliver (it ran out of time, its branch does not pass) the controller reads what it did, as for any change of the agent
            if (conflict && head is not null && change is { IsConfigured: true })
            {
                await report("The pull request conflicts with its base: a free agent resolves it on the staging machine");
                var conflicted = new PullRequestWork(number, head, Tail(checkout.Output), null, evidence) { Conflict = true };
                var resolved = await change.RunAsync(mission, report, cancellationToken, conflicted);
                if (resolved.Branch is not null || !conflicted.ChangedNothing)
                {
                    return resolved;
                }

                return Refused(mission, $"The pull request conflicts with its base branch and the agent that was given the conflict pushed no resolution{(conflicted.Said.Length > 0 ? $" (it said: {Tail(conflicted.Said)})" : string.Empty)}: {Tail(checkout.Output)}", MissionEvidence.RefusedConflict);
            }

            if (conflict)
            {
                return Refused(mission, $"The pull request could not be fetched and merged on the staging machine (a conflict with the base branch): {Tail(checkout.Output)}", MissionEvidence.RefusedConflict);
            }
            // Nothing was fetched at all (the head is read as soon as the fetch ends, before the checkout): the forge or the network, not the change (ADR 0110)
            return Refused(mission, $"The pull request could not be fetched and merged on the staging machine (the checkout failed): {Tail(checkout.Output)}", head is null ? MissionEvidence.InfrastructureFetch : null);
        }
        // What is built and tested is the result of the merge, and its tree names the artifact: the release must be that tree (FR-WLD-14)
        evidence.Add($"{MissionEvidence.ArtifactTree}{tree}");

        var recipe = await OnMachineAsync(machine, "cd ~/work/repo && ls -1", timeout, cancellationToken);
        var files = recipe.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        var (kind, command) = Recipe(files, mission.WholeStack, options.StackWaitSeconds);
        if (command is null)
        {
            // A repository that holds nothing the runner builds (its pipelines, its scripts) is proved by its pipeline on the forge, which the Git world requires green on the exact head: said as it is (ADR 0055)
            evidence.Add(MissionEvidence.NoBuild);
            // The images of others that the pull request writes are started by the runner, as those that an agent's change writes are (ADR 0119): a bot's change of a version is proved the same way
            var started = await StartWrittenImagesAsync(machine, timeout, evidence, report, cancellationToken);
            return new MissionHandOver($"Pull request #{number} of {mission.Repository} was fetched and merged on its base at {Short(head)} on a staging machine; the repository has nothing that the runner builds (no package.json, requirements.txt, Dockerfile or compose file), so what it changes is proved by its pipeline on the forge, which the Git world requires green on the exact head.",
                $"Fetched {mission.Repository}#{number} at {head}. Nothing to build here: the proof of this change is the pipeline of the pull request{started}.",
                evidence, [], Complex: false, null, head);
        }

        var baseRun = await RunBaseAsync(machine, mission.ProblemId, mission.WholeStack, timeout, evidence, report, cancellationToken);
        if (baseRun.Result == BaseResult.Unprepared)
        {
            return Refused(mission, $"The unchanged base could not be prepared on the staging machine, so a failure could not be told apart: {baseRun.LastLines}");
        }

        await report($"Building and testing ({kind}) in a container");
        var build = await StepReport.RunAsync(StepNames.Proof, () => OnMachineAsync(machine, $"cd ~/work/repo && {command}", timeout, cancellationToken), result => result.ExitCode != 0 || result.TimedOut);
        Keep(evidence, kind, build);
        var passed = build.ExitCode == 0 && !build.TimedOut;
        string? agentSaid = null, agentFailure = null;
        IReadOnlyList<string>? findings = null;
        // A change that does not pass (a failure that its unchanged base shares included, a build that timed out included) is worked by the free agent, free on the staging machine, like a developer: it finds the cause, in the code or in
        // the machine, and either pushes a branch (the hand-over of that branch) or leaves the pull request as it is. The base is a fact told to it, never a stop (ADR 0076)
        // A change that the controller sent back with remarks is worked too, although its steps pass: proving it again as it is would leave the controller's judgement without effect (ADR 0091)
        var sentBack = mission.Rework && mission.Remarks is { Length: > 0 };
        if ((!passed || sentBack) && change is { IsConfigured: true })
        {
            await report(passed ? "The controller sent the change back: a free agent works on the staging machine" : "The change does not pass: a free agent works on the staging machine");
            var mergeCommit = HeadLine().Match((await OnMachineAsync(machine, "cd ~/work/repo && echo \"HEAD $(git rev-parse HEAD)\"", timeout, cancellationToken)).Output) is { Success: true } merged ? merged.Groups[1].Value : head;
            // What the checks ran on the unchanged base: the recipe that a change of the agent is compared with (a change of recipe is the controller's to judge, ADR 0055)
            evidence.Add($"{MissionEvidence.BeforeKind}{baseRun.Kind ?? "none"}");
            // The agent starts from the merge result as it is in git, not from the tree that the failing build left (what an install script of the change wrote there is not the agent's work)
            _ = await OnMachineAsync(machine, $"cd ~/work/repo && git reset -q --hard {mergeCommit} && git clean -fdxq", timeout, cancellationToken);
            var work = new PullRequestWork(number, head, Excerpt(build.Output), baseRun.Result == BaseResult.Failed && baseRun.Kind == kind ? baseRun.LastLines : null, evidence) { Passed = passed };
            var handed = await change.RunAsync(mission, report, cancellationToken, work);
            if (handed.Branch is not null)
            {
                return handed;
            }

            findings = handed.Findings;
            // What the agent's side says of its own work (its exit, that it changed nothing) is kept whatever happens next; its copies of the proof's entries are not (they would mix two runs)
            evidence.AddRange((handed.EvidenceDigests ?? []).Where(entry => entry.StartsWith(MissionEvidence.AgentPrefix, StringComparison.Ordinal) || entry.StartsWith(MissionEvidence.ChangeBranch, StringComparison.Ordinal) || entry == MissionEvidence.ChangeNone).ToList());
            if (!work.ChangedNothing)
            {
                // The agent could not work (no image, no credential, no time) or did not finish: the failure of the checks is handed over as it is, with the reason, never lost behind a refusal
                agentFailure = handed.WhatChangedAndWhy;
            }
            else
            {
                // Nothing was pushed: the pull request is proved again as it is, in a clean tree of the same merge result, on the machine as the agent left it (its services stay up)
                agentSaid = work.Said;
                evidence.Add($"{MissionEvidence.AgentPrefix}changed-nothing;machine-kept");
                // What the agent left running on the machine, as a fact for the controller: the proof about to be made may rest on it
                var left = await OnMachineAsync(machine, "docker ps --format '{{.Names}} {{.Image}}' | head -20 | tr '\\n' ';'", timeout, cancellationToken);
                evidence.Add($"machine:running={Tail(left.Output)}");
                // The first run stays in the dossier under another name: the audit shows that the change failed before the agent worked
                KeepFirstRun(evidence, kind);
                build = await OnMachineAsync(machine, $"cd ~/work/repo && git reset -q --hard {mergeCommit} && git clean -fdxq && {command}", timeout, cancellationToken);
                Keep(evidence, kind, build);
                passed = build.ExitCode == 0 && !build.TimedOut;
            }
        }

        var outcome = build.TimedOut ? "timed out" : $"exit {build.ExitCode}";
        // A repository that has something to build may write images of others too (ADR 0119): they are started all the same, once the change passes
        var alsoStarted = passed ? await StartWrittenImagesAsync(machine, timeout, evidence, report, cancellationToken) : string.Empty;
        await report(passed ? $"Build and tests passed{alsoStarted}" : $"Build or tests failed ({outcome})");
        var asTheBase = baseRun.Result switch
        {
            BaseResult.Passed => ", as its unchanged base does",
            BaseResult.Failed => "; its unchanged base did not pass there and the change does",
            _ => string.Empty,
        };
        var byAgent = agentSaid is null ? string.Empty : ", then worked on by a free agent that left its services up";
        var openPoints = new List<string>();
        NoteStart(build.Output, openPoints);
        if (!passed)
        {
            openPoints.Add(Excerpt(build.Output));
            if (agentFailure is not null)
            {
                openPoints.Add(agentFailure);
            }
        }
        var claim = passed
            ? $"Pull request #{number} of {mission.Repository} at {Short(head)} builds and its tests pass on a staging machine that was restored to its reference and qualified before the job{byAgent} ({kind}){asTheBase}."
            : $"Pull request #{number} of {mission.Repository} at {Short(head)} does NOT pass on the staging machine ({kind}): {outcome}.";
        return new MissionHandOver(claim, $"Fetched at {head}; changes: {FirstLines(checkout.Output, 4)}. Output tail: {Excerpt(build.Output)}{(agentSaid is null ? string.Empty : $" A free agent worked on the staging machine before this last run, pushed nothing, and said: {agentSaid}")}", evidence,
            openPoints, Complex: false, ComplexReason: null, head, Findings: findings);
    }

    // What the pull request adds since it parted from the default branch, in the clone where it was fetched as the branch pr
    private Task<string> StartWrittenImagesAsync(string machine, TimeSpan timeout, List<string> evidence, Func<string, Task> report, CancellationToken cancellationToken) =>
        WrittenImages.StartAsync((script, limit) => OnMachineAsync(machine, script, limit, cancellationToken), "$(git merge-base origin/HEAD pr)", "pr", timeout, evidence, report);

    private enum BaseResult
    {
        Passed,
        Failed,
        NotRun,
        Unprepared,
    }

    private sealed record BaseRun(BaseResult Result, string Outcome, string LastLines, string? Kind = null);

    // The application's checks run first on the unchanged base, in a full clone of its own (git works in it as in the change) with the recipe of the base's own files, so that a failure can be told apart: the change's, or one
    // that the base shares (CASE-20, FR-MAN-6, ADR 0059). A base that cannot be prepared is not a base that fails; a base with nothing to build is not run
    private async Task<BaseRun> RunBaseAsync(string machine, string problem, bool wholeStack, TimeSpan timeout, List<string> evidence, Func<string, Task> report, CancellationToken cancellationToken)
    {
        await report("Preparing the unchanged base, to run the application's checks on it before the change");
        var prepared = await OnMachineAsync(machine, "cd ~/work && git clone --quiet repo base && cd base && base=$(git -C ../repo rev-parse origin/HEAD) && git checkout --quiet --detach \"$base\" && echo \"BASE $base\" && ls -1", timeout, cancellationToken);
        if (prepared.ExitCode != 0 || prepared.TimedOut || BaseLine().Match(prepared.Output) is not { Success: true } found)
        {
            return new BaseRun(BaseResult.Unprepared, "not prepared", Tail(prepared.Output));
        }
        evidence.Add($"{MissionEvidence.BaselineCommit}{found.Groups[1].Value}");
        var files = prepared.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        if (Recipe(files, wholeStack, options.StackWaitSeconds) is not (var kind, { } command))
        {
            return new BaseRun(BaseResult.NotRun, "nothing to build", string.Empty);
        }
        // Kept for the tries of one problem only: another problem runs on a machine restored from a reference that may have changed since
        var key = $"{problem}\n{found.Groups[1].Value}\n{command}";
        if (PassedBase(key) is { } known)
        {
            // An earlier try of this problem proved the same commit with the same command: it passed then, and running it again tells nothing new (ADR 0105)
            evidence.AddRange(known.Evidence);
            await report($"The unchanged base at {Short(found.Groups[1].Value)} passed these checks in an earlier try: not run again");
            return known.Run;
        }
        await report($"Running the application's checks on the unchanged base ({kind}), before the change");
        var first = evidence.Count;
        var run = await StepReport.RunAsync(StepNames.BaseRun, () => OnMachineAsync(machine, $"cd ~/work/base && {command}", timeout, cancellationToken), result => result.ExitCode != 0 || result.TimedOut);
        Keep(evidence, MissionEvidence.BaselineStep, run);
        var outcome = run.TimedOut ? "timed out" : $"exit {run.ExitCode}";
        var held = run.ExitCode == 0 && !run.TimedOut;
        await report(held ? "The unchanged base passes" : $"The unchanged base does not pass on the staging machine ({outcome})");
        var result = new BaseRun(held ? BaseResult.Passed : BaseResult.Failed, outcome, Excerpt(run.Output), kind);
        if (held)
        {
            KeepPassedBase(key, new PassedBaseRun(result, [.. evidence.Skip(first)]));
        }
        return result;
    }

    // The bases that passed, by problem, commit and command, in the runner's memory and never on the machine (ADR 0099): only a pass is kept, a failure may have been the network of a moment and is run again (ADR 0105)
    private sealed record PassedBaseRun(BaseRun Run, IReadOnlyList<string> Evidence);

    private const int MaxPassedBases = 64;
    private readonly Lock passedGate = new();
    private readonly Dictionary<string, PassedBaseRun> passedBases = new(StringComparer.Ordinal);
    private readonly Queue<string> passedOrder = new();

    private PassedBaseRun? PassedBase(string key)
    {
        lock (passedGate)
        {
            return passedBases.GetValueOrDefault(key);
        }
    }

    private void KeepPassedBase(string key, PassedBaseRun run)
    {
        lock (passedGate)
        {
            if (passedBases.TryAdd(key, run))
            {
                passedOrder.Enqueue(key);
            }
            while (passedOrder.Count > MaxPassedBases)
            {
                _ = passedBases.Remove(passedOrder.Dequeue());
            }
        }
    }

    // How long the stack is watched after it came up, for a service that stops on an error
    private const int StackSettleSeconds = 8;

    /// <summary>
    /// What a stack may not ask for on the staging machine (ADR 0066), read on the file as compose resolves it (<c>docker compose config</c>): a mount of its clone that is not read-only (a service could make a link there
    /// while the stack runs, which another one would then mount: data goes in named volumes), a mount, a build context, an environment file or a configuration outside its clone
    /// (the machine's container engine, the user's home), a namespace of the host, a device, or a volume with driver options (a mount of anything). Each is said, joined; nothing said is nothing refused. A privileged service is
    /// let through: the engine is rootless, so it holds the user's rights only, and none of what it could reach is mounted. A jq program, run on the machine.
    /// </summary>
    internal const string StackPolicy = "def outside: . != $pwd and (startswith($pwd + \"/\") | not); "
        + "[(.services // {} | to_entries[] | .key as $s | .value | "
        + "((.volumes // [])[] | select(.type == \"bind\" and (.source | outside)) | \"\\($s) mounts \\(.source)\"), "
        + "((.volumes // [])[] | select(.type == \"bind\" and (.source | outside | not) and (.read_only | not)) | \"\\($s) mounts \\(.source) writable\"), "
        + "((.build.context // empty), ((.build.additional_contexts // {}) | to_entries[] | .value) | select(startswith(\"/\") and outside) | \"\\($s) builds from \\(.)\"), "
        + "(select(.build.ssh != null) | \"\\($s) asks for an ssh agent of the host\"), "
        + "((.env_file // [])[] | (if type == \"object\" then .path else . end) | select(outside) | \"\\($s) reads \\(.)\"), "
        + "(select(.network_mode == \"host\" or .pid == \"host\" or .ipc == \"host\" or .userns_mode == \"host\" or .uts == \"host\" or .cgroup == \"host\") | \"\\($s) shares a namespace of the host\"), "
        + "(select((.devices // []) | length > 0) | \"\\($s) asks for devices of the host\")), "
        + "((.volumes // {}) | to_entries[] | select(.value.driver_opts != null) | \"the volume \\(.key) has driver options\"), "
        + "((.configs // {}), (.secrets // {}) | to_entries[] | select(.value.file != null and (.value.file | outside)) | \"\\(.key) reads \\(.value.file)\")] | join(\"; \")";

    /// <summary>
    /// The links of the clone that lead outside it, one "link -> target" per line (the policy reads the paths as text, and the engine follows a link when it mounts: a link that the change or a script of its tests made
    /// would mount what it points to). A shell loop, run in the clone right before the stack is started, after the tests.
    /// </summary>
    internal const string OutsideLinks = "root=$(pwd -P); find . -path ./.git -prune -o -type l -print | while IFS= read -r l; do t=$(readlink -f -- \"$l\"); case \"$t\" in \"$root\"|\"$root\"/*) ;; *) echo \"$l -> $t\" ;; esac; done";

    /// <summary>The services that stopped on an error, from <c>docker compose ps -a</c> as "service state exit-code" lines: exited with a code other than 0, restarting, or dead. An awk program.</summary>
    internal const string StoppedFilter = "($2==\"exited\" && $3!=\"0\") || $2==\"restarting\" || $2==\"dead\"";

    /// <summary>
    /// The application's checks, from the files of the repository: the image of its root <c>Dockerfile</c>, built and, when it declares a health check, started until it is healthy (ADR 0093); its build and its tests
    /// (Node: the <c>build</c> and <c>test</c> scripts that it has; Python); and for an application whose description declares that it needs its whole stack in staging (<paramref name="wholeStack"/>,
    /// <c>staging.requirement: full-stack</c>), **the whole stack of its compose file brought up on the staging machine** after the tests (CASE-19, ADR 0066): every service started, healthy where the file declares a health
    /// check, and none stopped on an error a few seconds later; it is brought down with its volumes whatever happens. A stack that asks for what the staging does not give (<see cref="StackPolicy"/>) is not started and fails
    /// the step. A compose file that is not declared so is only read (<c>config -q</c>), as before.
    /// </summary>
    internal static (string Kind, string? Command) Recipe(IReadOnlySet<string> files, bool wholeStack = false, int stackWaitSeconds = MissionRunnerOptions.DefaultStackWaitSeconds, string defaultBranch = "git archive origin/HEAD")
    {
        var compose = new[] { "docker-compose.yml", "docker-compose.yaml", "compose.yml", "compose.yaml" }.FirstOrDefault(files.Contains);
        string? tests = null;
        string? kind = null;
        if (files.Contains("package.json"))
        {
            var install = Install(files);
            // The version of node is the repository's own (NodeMajor): a change that raises it (an update that needs a newer node) would otherwise fail here whatever it does
            // The full image, not the alpine one: it has python and a compiler, as the runners of the forge do. A native module with no prebuilt binary failed on the bare one, and no change to the repository could pass.
            // Its headers are named to node-gyp: it downloads them otherwise, and unpacking them changes owners, which a container with no capability may not do
            (kind, tests) = ("node", $"{{ {NodeMajor} docker run --rm --network host --cap-drop ALL --security-opt no-new-privileges --pids-limit 512 --memory 2g --cpus 2 -e npm_config_nodedir=/usr/local -v \"$PWD\":/app -v \"$PWD/.git\":/app/.git:ro -w /app node:$node sh -c \"{install} && npm run build --if-present && npm run test --if-present && {{ npm pkg get scripts.test | grep -qx '{{}}' && echo 'package.json has no test script: nothing was tested'; true; }}\"; }}");
        }
        else if (files.Contains("requirements.txt"))
        {
            (kind, tests) = ("python", "docker run --rm --network host --cap-drop ALL --security-opt no-new-privileges --pids-limit 512 --memory 2g --cpus 2 -v \"$PWD\":/app -v \"$PWD/.git\":/app/.git:ro -w /app python:3.12-slim sh -c \"pip install -q -r requirements.txt pytest && python -m pytest -q\"");
        }
        if (wholeStack)
        {
            // The declaration is the operator's word: it is honoured or the step fails, never dropped for the tests alone
            var stack = compose is null ? "(echo \"the description declares the whole stack, and no compose file is at the root of the repository\"; exit 1)" : Stack(compose, stackWaitSeconds);
            return tests is null ? ("compose", stack) : ($"{kind}+compose", $"{tests} && {stack}");
        }
        // The image is built before the tests run: they write into the clone (node_modules), which a build would then copy in. A whole stack builds its own images
        var image = files.Contains("Dockerfile") ? Image(stackWaitSeconds, defaultBranch) : null;
        var read = compose is null ? null : $"docker compose -f {compose} config -q";
        return (image, tests, read) switch
        {
            ({ } built, { } unit, _) => ($"{kind}+image", $"{built} && {unit}"),
            (null, { } unit, _) => (kind!, unit),
            ({ } built, null, { } file) => ("compose+image", $"{file} && {built}"),
            ({ } built, null, null) => ("image", built),
            (null, null, { } file) => ("compose", file),
            _ => ("none", null),
        };
    }

    /// <summary>
    /// The major version of node that the repository asks for, into <c>$node</c>: the pin of its <c>.nvmrc</c> or <c>.node-version</c> as it is; else the first number of the <c>node</c> of its package file (its engines, or
    /// its volta pin), never below 22, the version that every repository was proved on before (a floor such as <c>&gt;=18</c> would otherwise prove it on a node that its tools no longer run on); 22 when it names none.
    /// Only digits reach the name of the image. A shell line, run in the clone.
    /// </summary>
    private const string NodeMajor = "node=$(cat .nvmrc .node-version 2>/dev/null | grep -o '[0-9][0-9]*' | head -n 1); "
        + "[ -n \"$node\" ] || { node=$(sed -n 's/.*\"node\"[[:space:]]*:[[:space:]]*\"\\([^\"]*\\)\".*/\\1/p' package.json 2>/dev/null | grep -o '[0-9][0-9]*' | head -n 1); [ \"${node:-0}\" -ge 22 ] || node=22; };";

    // Node 25 and later no longer ship corepack: it is installed first when the image has none
    private const string Corepack = "{ command -v corepack >/dev/null || npm install -g --no-audit --no-fund corepack; } && corepack enable && ";

    // The repository's own package manager, told by its lock file: another one resolves other versions, or refuses what its own accepts, and then no change to the repository could ever pass
    private static string Install(IReadOnlySet<string> files)
    {
        if (files.Contains("pnpm-lock.yaml"))
        {
            return Corepack + "pnpm install --frozen-lockfile";
        }
        if (files.Contains("yarn.lock"))
        {
            // Yarn 2 and later have their settings in .yarnrc.yml and name the option otherwise
            return files.Contains(".yarnrc.yml") ? Corepack + "yarn install --immutable" : Corepack + "yarn install --frozen-lockfile";
        }
        return files.Contains("package-lock.json") ? "npm ci --no-audit --no-fund" : "npm install --no-audit --no-fund";
    }

    // Seconds between two looks at the health of the image, which also replaces the interval of its health check
    private const int HealthLookSeconds = 5;

    // The image of the root Dockerfile, built; an image that declares a health check is started and must become healthy, in place of the interval and the retries it declares (the base and the change are built under a name of
    // their own, and the machine is put back after the work). Without a health check nothing says that it can run alone, so it is built only, and the dossier says it. An image that does not become healthy alone while the
    // default branch's does not either (it needs a setting or a database that the machine does not give) says nothing of the change: it is judged by its build, and the dossier says it
    private static string Image(int waitSeconds, string defaultBranch)
    {
        var looks = Math.Max(1, waitSeconds / HealthLookSeconds);
        const string Declared = "docker image inspect -f '{{if .Config.Healthcheck}}declared{{end}}'";
        return "(tag=\"staging-proof-$(basename \"$PWD\")\"; docker build -t \"$tag\" . || exit 1; "
            + $"if [ \"$({Declared} \"$tag\")\" != declared ]; then echo 'the image declares no health check: it is built, not started'; exit 0; fi; "
            + "starts() { docker rm -f -v \"$1\" >/dev/null 2>&1 || true; rc=1; state='not started'; "
            + $"if docker run -d --name \"$1\" --security-opt no-new-privileges --pids-limit 512 --memory 1g --cpus 2 --health-interval {HealthLookSeconds}s --health-retries {looks} \"$1\" >/dev/null; then "
            + $"for look in $(seq 1 {looks}); do sleep {HealthLookSeconds}; state=$(docker inspect -f '{{{{.State.Health.Status}}}} running={{{{.State.Running}}}}' \"$1\") || break; "
            + "case \"$state\" in 'healthy running=true') rc=0; break;; unhealthy*|*running=false) break;; esac; done; docker logs --tail 15 \"$1\" 2>&1 || true; fi; "
            + "docker rm -f -v \"$1\" >/dev/null 2>&1 || true; echo \"image health check: $state\"; return $rc; }; "
            + "starts \"$tag\" && exit 0; "
            + $"if [ \"$(basename \"$PWD\")\" != base ]; then {defaultBranch} | docker build -t \"$tag-default\" - >/dev/null || exit 1; [ \"$({Declared} \"$tag-default\")\" = declared ] || exit 1; starts \"$tag-default\" && exit 1; fi; "
            + $"echo '{StartProvesNothing}'; exit 0)";
    }

    // A start that proves nothing is said to the controller and on the pull request
    internal static void NoteStart(string output, List<string> openPoints)
    {
        if (output.Contains(StartProvesNothing, StringComparison.Ordinal))
        {
            openPoints.Add(StartProvesNothing);
        }
    }

    /// <summary>What the image step says when neither the change nor the default branch becomes healthy alone.</summary>
    internal const string StartProvesNothing = "the image of the default branch does not become healthy alone either: the start proves nothing here, the image is judged by its build";

    // The stack runs under a project of its own (the clone's directory: the base and the change never share containers or volumes) and is always brought down; the last lines of its logs, the state of its services and the services that stopped on an error are what the dossier shows (in that order, as the dossier keeps the end of the output; the services that stopped on an error are named only when the stack came up, otherwise the table of states says which one stopped)
    private static string Stack(string compose, int waitSeconds)
    {
        var dc = $"docker compose -p \"staging-$(basename \"$PWD\")\" -f {compose}";
        return "(set -o pipefail; rc=0; bad=''; command -v jq >/dev/null || { echo \"the staging machine has no jq to read the stack\"; exit 1; }; "
            + $"links=$({OutsideLinks}); if [ -n \"$links\" ]; then echo \"the stack is not started, a link of the clone leads outside it: $links\"; exit 1; fi; "
            + $"refused=$({dc} config --format json | jq -r --arg pwd \"$PWD\" '{StackPolicy}') || refused=\"the compose file cannot be read\"; "
            + "if [ -n \"$refused\" ]; then echo \"the stack is not started, it asks for what the staging does not give: $refused\"; exit 1; fi; "
            + $"{dc} up -d --build --wait --wait-timeout {waitSeconds} || rc=$?; "
            + $"if [ $rc -eq 0 ]; then sleep {StackSettleSeconds}; bad=$({dc} ps -a --format '{{{{.Service}}}} {{{{.State}}}} {{{{.ExitCode}}}}' | awk '{StoppedFilter}'); "
            + "if [ -n \"$bad\" ]; then rc=1; fi; fi; "
            + $"{dc} logs --no-color --tail 15 || true; {dc} ps -a || true; if [ -n \"$bad\" ]; then echo \"stopped on an error: $bad\"; fi; {dc} down -v --remove-orphans -t 5 >/dev/null 2>&1 || true; echo \"stack exit $rc\"; exit $rc)";
    }

    // The pull request on the machine, merged onto its base. What is read of the forge (the clone and the fetch) is a command of its own: a private repository gives it a credential (ADR 0113), which the checkout and the
    // merge that follow never see
    private async Task<ShellResult> CheckoutAsync(ClaimedMission mission, string machine, int number, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var read = $"rm -rf ~/work && mkdir -p ~/work && cd ~/work && git clone --quiet {string.Format(CultureInfo.InvariantCulture, options.Repair.FreeRepositoryUrl, mission.Repository)} repo && cd repo && git fetch --quiet origin pull/{number}/head:pr";
        var fetched = change is { IsConfigured: true }
            ? await change.ReadForgeAsync(mission, machine, read, timeout, cancellationToken)
            : await OnMachineAsync(machine, read, timeout, cancellationToken);
        if (fetched.ExitCode != 0 || fetched.TimedOut)
        {
            return fetched;
        }
        var merged = await OnMachineAsync(machine, $"cd ~/work/repo && echo \"HEAD $(git rev-parse pr)\" && git checkout --quiet pr && {MergeResult}", timeout, cancellationToken);
        return merged with { Output = fetched.Output + "\n" + merged.Output };
    }

    private Task<ShellResult> OnMachineAsync(string machine, string script, TimeSpan timeout, CancellationToken cancellationToken) =>
        shell.RunAsync("ssh", ["-o", "BatchMode=yes", "-o", "ConnectTimeout=15", machine, Prelude + script], timeout, cancellationToken);

    private static MissionHandOver Refused(ClaimedMission mission, string reason, string? marker = null) =>
        new($"Nothing was proven for {mission.Repository}: {reason}", reason, marker is null ? [] : [marker], [reason], Complex: true, reason, Commit: null);

    // The first run of a pull request stays in the audit under another name once the agent has worked: the change failed before it
    internal static void KeepFirstRun(List<string> evidence, string kind)
    {
        for (var index = 0; index < evidence.Count; index++)
        {
            if (evidence[index].StartsWith($"{kind}:exit=", StringComparison.Ordinal))
            {
                evidence[index] = $"initial-{evidence[index]}";
            }
        }
    }

    private static void Keep(List<string> evidence, string step, ShellResult result) =>
        evidence.Add(MissionEvidence.StepExit(step, result.ExitCode, result.TimedOut, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(result.Output)))));

    private static string Short(string sha) => sha.Length > 8 ? sha[..8] : sha;

    private static string Tail(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(" | ", lines.TakeLast(6));
    }

    // What a failed step says, to the agent and to the controller: the lines that name an error, wherever they are (a build says why long before it stops), then the last ones
    internal static string Excerpt(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !line.StartsWith("npm notice", StringComparison.Ordinal)).ToList();
        var errors = lines.SkipLast(6).Where(line => ErrorLine().IsMatch(line)).Distinct(StringComparer.Ordinal).Take(8);
        var named = string.Join(" | ", errors.Select(line => line.Length > 300 ? line[..300] : line));
        var tail = Tail(string.Join('\n', lines));
        return named.Length == 0 ? tail : $"{named} | ... | {tail}";
    }

    // An error as compilers, package managers and test runners write one: "error NU1902", "error:", "ERR!", "npm error", "FAIL"
    [GeneratedRegex(@"\berror(\s+[A-Z]{2,}\d+)?\s*:|\bERR!|^npm error|\berror [A-Z]{2,}\d+|✗|^FAIL\b", RegexOptions.IgnoreCase, 250)]
    private static partial Regex ErrorLine();

    private static string FirstLines(string output, int count) =>
        string.Join(" | ", output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Skip(2).Take(count));

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?/[A-Za-z0-9_][A-Za-z0-9._-]{0,99}$")]
    private static partial Regex RepositoryShape();

    [GeneratedRegex(@"^BASE ([0-9a-f]{40})\s*$", RegexOptions.Multiline)]
    private static partial Regex BaseLine();

    [GeneratedRegex(@"^TREE ([0-9a-f]{40})\s*$", RegexOptions.Multiline)]
    private static partial Regex TreeLine();

    // The merge is made here, on the base branch as it is now, and not read from the forge: the test merge that the forge keeps is computed lazily and can be of a base that has moved since. A conflict stops the script.
    private const string MergeResult = "git checkout --quiet -B merged origin/HEAD && git -c user.name=orchestrarr -c user.email=orchestrarr@localhost merge --quiet --no-edit --no-ff pr && echo \"TREE $(git rev-parse 'HEAD^{tree}')\" && git diff --stat origin/HEAD HEAD | tail -8";

    [GeneratedRegex(@"^HEAD ([0-9a-f]{40})\s*$", RegexOptions.Multiline)]
    private static partial Regex HeadLine();
}
