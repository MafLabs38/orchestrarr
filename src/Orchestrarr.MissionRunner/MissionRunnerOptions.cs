using System.Text.RegularExpressions;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.MissionRunner;

/// <summary>The settings of a runner that serves the missions of some worlds (<c>MissionRunner</c> section).</summary>
public sealed partial class MissionRunnerOptions
{
    public const string SectionName = "MissionRunner";

    /// <summary>The most missions of the Git world that a runner works on at once: more would not be a bound, and the forge and the agents would be the first to refuse.</summary>
    public const int MaxGitLanes = 10;

    /// <summary>The most releases by the forge that a runner follows at once.</summary>
    public const int MaxReleaseLanes = 10;

    /// <summary>The name that its token carries in the control plane's <c>Tasks:Runners</c> and that its mandates name.</summary>
    public string Name { get; set; } = "runner-staging";

    public Uri? ControlPlaneUrl { get; set; }

    public string? Token { get; set; }

    public string? TokenFile { get; set; }

    /// <summary>The worlds this runner serves: the missions of these worlds whose mandate names it. A world it does not serve is never claimed (it would block the missions behind it).</summary>
    public string[] Worlds { get; set; } = ["Staging"];

    /// <summary>The SSH alias of the staging machine, and the name that the lab tool knows it by. Required: a runner that is not told which machine to restore does not guess one.</summary>
    public string? StagingMachine { get; set; }

    /// <summary>
    /// The staging machines when the runner has several (ADR 0053): each is a lane of the staging world, one job at a time on each, so that two jobs never share a machine and none is left idle while another waits. Empty: the one machine of
    /// <see cref="StagingMachine"/>.
    /// </summary>
    public string[] StagingMachines { get; set; } = [];

    /// <summary>The deployment machines: each is a lane of the release world. One is supported for now (ADR 0053): a deployment machine is a target environment, and applications are not yet bound to one. Empty: the one machine of <see cref="DeployMachine"/>.</summary>
    public string[] DeployMachines { get; set; } = [];

    /// <summary>How many missions of the Git world the runner works on at once (ADR 0053). The Git world has no machine, so its capacity is a limit that is set, not a count: the forge and the agents are what saturates. 1 by default.</summary>
    public int GitLanes { get; set; } = 1;

    /// <summary>How many releases by the forge the runner follows at once (ADR 0128). Such a release holds no machine and mostly waits (a pipeline, a rollout, the source read again), so one that waits does not hold the others. A release on a deployment machine has that machine's lane instead. 3 by default.</summary>
    public int ReleaseLanes { get; set; } = 3;

    /// <summary>The tool that puts a staging machine back to its reference (<c>lab.sh</c>): called as <c>tool reset machine</c>.</summary>
    public string? LabTool { get; set; }

    /// <summary>
    /// The addresses (<c>host:port</c>) that a lab machine must NOT reach: the control plane, the other lab machine, the hypervisor, the other hosts of the network (ADR 0047). The qualification tries each from inside the machine,
    /// and a machine that reaches one is not qualified. With none, isolation cannot be verified and no machine is qualified.
    /// </summary>
    public string[] IsolationCanaries { get; set; } = [];

    /// <summary>The addresses (<c>host:port</c>) that a lab machine must reach to work: the package registries and the forge.</summary>
    public string[] RequiredRoutes { get; set; } = ["github.com:443", "registry.npmjs.org:443"];

    /// <summary>The repositories whose pull requests this runner accepts (patterns like <c>owner/name</c> or <c>owner/*</c>): the control plane shows a problem as actionable only for them.</summary>
    public string[] Repositories { get; set; } = [];

    /// <summary>
    /// How the release world releases: <c>Lab</c> (the default) deploys a container on <see cref="DeployMachine"/>, the way of a test bed; <c>Forge</c> asks the control plane's gateway for the release of the repository's description (a pull request from the default
    /// branch into its release branch, ADR 0098) and waits for the release to reach production, which the control plane reads itself. A runner of the forge holds no machine and no credential.
    /// </summary>
    public string ReleaseBy { get; set; } = "Lab";

    /// <summary>How long a release by the forge is waited for after its merge: the pipeline of the release branch, the rollout of the new version and the verification (ADR 0098). Generous: an image is built and a cluster rolls out.</summary>
    public int ReleaseWaitMinutes { get; set; } = 90;

    /// <summary>After a release by the forge is seen healthy in production, how long to wait for Portarr's HTTP check on the address of the application to run again on the new version (the smoke test, ADR 0101).</summary>
    public int SmokeWaitMinutes { get; set; } = 15;

    /// <summary>How long to wait, after the release is verified, for the source of the problem to stop reporting it (ADR 0101), asked as often as the pipeline is (<c>PipelineAskSeconds</c>). Generous: a source reads on its own beat.</summary>
    public int SourceWaitMinutes { get; set; } = 20;

    /// <summary>Whether the release world releases by the forge (ADR 0098).</summary>
    public bool ReleasesByForge => string.Equals(ReleaseBy, "Forge", StringComparison.OrdinalIgnoreCase);

    /// <summary>The SSH alias of the machine that a release deploys to (the release world). Required when the runner serves it; never the staging machine, which is restored when a mission of another problem takes it (ADR 0099).</summary>
    public string? DeployMachine { get; set; }

    /// <summary>The address under which the deployed applications are reachable, only to say it in the dossier (default: the alias of the machine).</summary>
    public string? DeployHost { get; set; }

    /// <summary>The first port of the deployed applications: each one gets a stable port from here (the same repository always lands on the same port).</summary>
    public int DeployPortBase { get; set; } = DeploymentPort.DefaultBase;

    /// <summary>How long the Git and release worlds wait for a pipeline (the pull request's before the merge, the integration branch's after it, the release's), and how often it asks.</summary>
    public int PipelineWaitMinutes { get; set; } = 90;

    public int PipelineAskSeconds { get; set; } = 15;

    /// <summary>How long the Git world waits for a first check to show on the head of the pull request before it says that no pipeline started (ADR 0123). A runner that is busy shows its job queued, which is a check.</summary>
    public int PipelineStartMinutes { get; set; } = 15;

    // The control plane takes a mission nobody called about for ten minutes for dropped (and a machine-less one has no other sign of life): asking less often than this would look like that
    public const int MaxPipelineAskSeconds = 300;

    /// <summary>The agent that repairs a change that does not pass in staging (ADR 0044). Not configured: a change that does not pass is handed over as it is.</summary>
    public RepairSettings Repair { get; set; } = new();

    public int PollSeconds { get; set; } = 3;

    /// <summary>How often the global stop is read while a mission runs.</summary>
    public int StopPollSeconds { get; set; } = 5;

    /// <summary>How many reads of the stop in a row may fail before the work is stopped: a stop that cannot be confirmed for a while stops the work (about half a minute with the default poll).</summary>
    public int StopReadFailuresAllowed { get; set; } = 6;

    public int StepTimeoutMinutes { get; set; } = 15;

    /// <summary>The default of <see cref="StackWaitSeconds"/>.</summary>
    public const int DefaultStackWaitSeconds = 180;

    /// <summary>How long the whole stack of an application has to come up and be healthy in staging (ADR 0066); it runs within <see cref="StepTimeoutMinutes"/>, with the build of its images and the tests.</summary>
    public int StackWaitSeconds { get; set; } = DefaultStackWaitSeconds;

    /// <summary>What a runner cannot start without: where the control plane is, its token, and the machine it works on. Throws with the name of the setting that is missing.</summary>
    public void Validate()
    {
        _ = ControlPlaneUrl ?? throw new InvalidOperationException("MissionRunner:ControlPlaneUrl is required.");
        _ = TokenValue();
        if (string.IsNullOrWhiteSpace(LabTool))
        {
            throw new InvalidOperationException("MissionRunner:LabTool is required (the tool that restores the staging machine: <tool> reset <machine>).");
        }
        var staging = StagingMachineList();
        if (staging.Count == 0)
        {
            throw new InvalidOperationException("MissionRunner:StagingMachine (or StagingMachines) is required: the SSH alias of the machine to restore and work on.");
        }
        if (staging.Concat(DeployMachineList()).FirstOrDefault(machine => !StagingMachineShape().IsMatch(machine)) is { } badAlias)
        {
            throw new InvalidOperationException($"MissionRunner: '{badAlias}' is not an SSH alias: letters, digits, dot, underscore and dash only (StagingMachine, StagingMachines, DeployMachine, DeployMachines).");
        }
        if (staging.Concat(DeployMachineList()).GroupBy(machine => machine, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1) is { } twice)
        {
            throw new InvalidOperationException($"MissionRunner: '{twice.Key}' is listed twice (StagingMachine, StagingMachines, DeployMachine, DeployMachines): a machine is a lane of one world only, and a deployment machine is never a staging machine, which is restored when a mission of another problem takes it (ADR 0099).");
        }
        if (DeployMachineList().Count > 1)
        {
            throw new InvalidOperationException("MissionRunner:DeployMachines: one deployment machine is supported for now (ADR 0053): a deployment machine is the target environment of an application, not a slot of capacity, and the health of a release is read on one machine.");
        }
        if (GitLanes is < 1 or > MaxGitLanes)
        {
            throw new InvalidOperationException($"MissionRunner:GitLanes must be 1 to {MaxGitLanes}.");
        }
        if (ReleaseLanes is < 1 or > MaxReleaseLanes)
        {
            throw new InvalidOperationException($"MissionRunner:ReleaseLanes must be 1 to {MaxReleaseLanes}.");
        }
        if (PipelineAskSeconds is < 1 or > MaxPipelineAskSeconds || PipelineWaitMinutes < 1 || PipelineStartMinutes < 1 || StepTimeoutMinutes < 1 || StackWaitSeconds < 10 || StackWaitSeconds >= StepTimeoutMinutes * 60 || !DeploymentPort.IsValidBase(DeployPortBase))
        {
            throw new InvalidOperationException("MissionRunner: PipelineAskSeconds must be 1 to 300, PipelineWaitMinutes, PipelineStartMinutes and StepTimeoutMinutes at least 1, StackWaitSeconds at least 10 and below the step's timeout, and DeployPortBase must leave room for 100 ports below 65535.");
        }
        if (IsolationCanaries.Concat(RequiredRoutes).FirstOrDefault(address => !MachineAddressShape().IsMatch(address)) is { } wrong)
        {
            throw new InvalidOperationException($"MissionRunner: '{wrong}' is not a host:port address (IsolationCanaries, RequiredRoutes).");
        }
        Repair.Validate();
        if (Worlds.Length == 0)
        {
            throw new InvalidOperationException("MissionRunner:Worlds must name at least one world.");
        }
        ValidateRelease();
    }

    // How the release world releases (ADR 0098): the two ways, the wait, and the machine that only the way of the lab needs
    private void ValidateRelease()
    {
        if (!ReleasesByForge && !string.Equals(ReleaseBy, "Lab", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("MissionRunner:ReleaseBy is Lab or Forge.");
        }
        if (ReleaseWaitMinutes < 1 || SmokeWaitMinutes < 1 || SourceWaitMinutes < 1)
        {
            throw new InvalidOperationException("MissionRunner:ReleaseWaitMinutes, SmokeWaitMinutes and SourceWaitMinutes must be at least 1.");
        }
        if (Worlds.Contains("Release", StringComparer.OrdinalIgnoreCase) && !ReleasesByForge && DeployMachineList().Count == 0)
        {
            throw new InvalidOperationException("MissionRunner:DeployMachine is required to serve the Release world: an SSH alias, and not the staging machine.");
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.None, 250)]
    private static partial Regex StagingMachineShape();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.-]{0,252}:[0-9]{1,5}$", RegexOptions.None, 250)]
    internal static partial Regex MachineAddressShape();

    /// <summary>The staging machines of the runner: the list when there is one, else the single machine (a lane each).</summary>
    public IReadOnlyList<string> StagingMachineList() => MachinesOf(StagingMachines, StagingMachine);

    /// <summary>The deployment machines of the runner: the list when there is one, else the single machine (a lane each).</summary>
    public IReadOnlyList<string> DeployMachineList() => MachinesOf(DeployMachines, DeployMachine);

    private static string[] MachinesOf(string[] list, string? single)
    {
        if (list.Length > 0)
        {
            return list;
        }
        return string.IsNullOrWhiteSpace(single) ? [] : [single];
    }

    /// <summary>How many missions the runner works on at once in each world it serves: what it tells the control plane, which shows why a mission waits.</summary>
    public IReadOnlyDictionary<string, int> LanesByWorld()
    {
        var lanes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var world in Worlds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.Equals(world, "Staging", StringComparison.OrdinalIgnoreCase))
            {
                lanes["Staging"] = StagingMachineList().Count;
            }
            else if (string.Equals(world, "Release", StringComparison.OrdinalIgnoreCase))
            {
                lanes["Release"] = ReleasesByForge ? ReleaseLanes : DeployMachineList().Count;
            }
            else if (string.Equals(world, "Git", StringComparison.OrdinalIgnoreCase))
            {
                lanes["Git"] = GitLanes;
            }
        }
        return lanes;
    }

    public string TokenValue()
    {
        if (!string.IsNullOrWhiteSpace(Token))
        {
            return Token;
        }
        if (TokenFile is { Length: > 0 } file)
        {
            return File.ReadAllText(file).Trim();
        }
        throw new InvalidOperationException("MissionRunner:Token or MissionRunner:TokenFile is required.");
    }
}
