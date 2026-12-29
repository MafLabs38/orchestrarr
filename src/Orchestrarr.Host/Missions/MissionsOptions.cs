using Orchestrarr.Core.Machines;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>The settings of the missions (ADR 0030 to 0032, 0036): which runner serves each world, how long a mandate lasts, the bounds of the loop.</summary>
public sealed class MissionsOptions
{
    public const string SectionName = "Missions";

    /// <summary>How long the work should take (ADR 0105): the target of a problem that the lead gave none, and the target of each step. Passed, it is told in the bell; it stops nothing.</summary>
    public Orchestrarr.Core.Metrics.TimeTargetOptions TimeTargets { get; set; } = new();

    /// <summary>The runner of the staging world, of the Git world and of the release world. A mandate is for one runner and one world.</summary>
    public string StagingRunner { get; set; } = "runner-staging";

    public string GitRunner { get; set; } = "runner-git";

    public string ReleaseRunner { get; set; } = "runner-release";

    /// <summary>The lab machines (ADR 0047): each has a state kept by the control plane, a role, and the one runner that may take it. With none, no mission is tied to a machine.</summary>
    public MachineSetting[] Machines { get; set; } = [];

    /// <summary>A machine that went Down for a reason that a restore repairs (not a failed isolation: see <see cref="MachineRequalifyNever"/>) is qualified again by itself after this many minutes, never while the global stop is engaged (ADR 0055).</summary>
    public int MachineRequalifyMinutes { get; set; } = 5;

    /// <summary>At most this many automatic qualifications of one machine an hour; then it stays Down for a person. 0: never by itself.</summary>
    public int MachineRequalifyPerHour { get; set; } = 3;

    /// <summary>The checks of a qualification whose failure keeps a machine Down for a person, never qualified again by itself: an isolation that does not hold may mean that something ran on it that must be looked at before it is restored.</summary>
    public string[] MachineRequalifyNever { get; set; } = [];

    // An array that the configuration sets is merged index by index into a default it holds, so the defaults live apart: what is set replaces them whole
    internal IReadOnlyList<string> RequalifyNeverInEffect => MachineRequalifyNever.Length > 0 ? MachineRequalifyNever : ["isolation"];

    /// <summary>How long a lease lives without a sign of life of its runner. Generous: a long troubleshooting is normal; only a runner that has disappeared must not keep a machine for ever.</summary>
    public int MachineLeaseMinutes { get; set; } = (int)MachineOptions.Default.LeaseTimeout.TotalMinutes;

    /// <summary>
    /// How long a validated problem may wait in the line of its repository before it is put aside, with why, in the decisions taken (the maintainer validates it again). The wait for a turn is not work: a list of a hundred rows
    /// takes hours, and only the priority and the resources pace it (the maintainer, 2026-12-01), so the bound is a day, not the two hours of an approval that is made when the work starts.
    /// </summary>
    public int QueuedLifetimeHours { get; set; } = 24;

    internal TimeSpan QueuedLifetime => TimeSpan.FromHours(Math.Max(1, QueuedLifetimeHours));

    /// <summary>With <see cref="Sandbox"/>: how long the approval that the test bed makes for a problem lasts, from the start of the problem. It covers the wait for a machine and the work: a day by default.</summary>
    public int SandboxApprovalHours { get; set; } = 24;

    public int MaxSendBacksPerMission { get; set; } = LoopPolicy.Default.MaxSendBacksPerMission;

    public int MaxMandatesPerProblem { get; set; } = LoopPolicy.Default.MaxMandatesPerProblem;

    public int MaxHoursPerProblem { get; set; } = (int)LoopPolicy.Default.MaxTimePerProblem.TotalHours;

    /// <summary>How many times a problem whose merge turned the integration branch red is fixed forward before a person decides (ADR 0055): the block above the controller's judgement of each one.</summary>
    public int MaxFixesForwardPerProblem { get; set; } = LoopPolicy.Default.MaxFixesForwardPerProblem;

    /// <summary>
    /// **Sandbox only, Development only** (the host refuses to start otherwise): an approval that is made in this process for the account that validates, with no second factor to type, the facts of GitHub for the pull request of a
    /// problem, and a frame that is declared to hold (merging does not deploy, tags and credentials are out of the agent's reach). It lets the test bed run a problem end to end; a deployment never sets it.
    /// </summary>
    public bool Sandbox { get; set; }

    /// <summary>With <see cref="Sandbox"/>: the highest world the test bed grants to every application. The Git world by default; the release world is granted by setting `Release`, which is what lets the test bed deploy.</summary>
    public World SandboxMaxWorld { get; set; } = World.Git;

    /// <summary>With <see cref="Sandbox"/>: a lower world for some applications, by application id. An application that the test bed cannot deploy (a compose stack: the release runner does not bring a compose file up, ADR 0043) is granted the Git world, so that its problems end at the merge.</summary>
    public Dictionary<string, World> SandboxWorldLimits { get; set; } = new(StringComparer.Ordinal);

    /// <summary>With <see cref="Sandbox"/>: the address of the machine that releases are deployed to, so that the control plane looks at the deployed application itself (<c>http://host:port/health</c>, the port being the repository's own, <see cref="Orchestrarr.Core.Missions.DeploymentPort"/>). Unset: the health of a release is not read.</summary>
    public string? SandboxDeployHost { get; set; }

    /// <summary>
    /// With <see cref="Sandbox"/>: the token with which the control plane's act gateway merges, **its own and with no fallback to <c>GitHub:Token</c>** (which reads), and the repositories it may merge on (patterns like <c>owner/name</c> or <c>owner/*</c>).
    /// Without both, nothing is merged.
    /// </summary>
    public string? SandboxMergeToken { get; set; }

    public string[] SandboxMergeRepositories { get; set; } = [];

    /// <summary>
    /// With <see cref="Sandbox"/>: the GitHub App with which the control plane makes the push credential of a free agent (ADR 0057): its client id and a file that holds its private key (PEM). The App is installed on the repositories
    /// of the test bed with <c>Contents: write</c> and <c>Workflows: write</c>; each credential is for one repository of <see cref="SandboxMergeRepositories"/>, an hour at most, and carries <c>workflows</c> unless
    /// the frame of the mission forbids the pipeline files (whatever the operation). Without both, a free agent cannot push and its problem is refused by the runner.
    /// </summary>
    public string? SandboxAgentAppClientId { get; set; }

    public string? SandboxAgentAppKeyFile { get; set; }

    /// <summary>
    /// With <see cref="Sandbox"/> and without the App above: a file that holds a write key of the operator, handed to the agent that repairs so that it pushes its branch (ADR 0095). It is long-lived and Orchestrarr
    /// cannot take it back; make it without the permission on workflow files. Only for the repositories of <see cref="SandboxMergeRepositories"/>.
    /// </summary>
    public string? SandboxAgentTokenFile { get; set; }

    /// <summary>The first port of the deployed applications. It must be the same value as <c>MissionRunner:DeployPortBase</c>, or the control plane probes another port than the one deployed to.</summary>
    public int SandboxDeployPortBase { get; set; } = DeploymentPort.DefaultBase;

    /// <summary>
    /// With <see cref="Sandbox"/>: a JSON file of what is known about the dependencies of the test-bed repositories (advisories, abandoned libraries), read at each validation, so that the lab can plant a finding without restarting anything.
    /// <c>{ "owner/name": [ { "kind": "advisory", "package": "lodash", "installed": "4.17.4", "fixedIn": "4.17.21", "severity": "high", "summary": "..." } ] }</c>
    /// </summary>
    public string? SandboxFindingsFile { get; set; }

    /// <summary>
    /// The accounts whose pull requests a bot makes and rebases by itself (ADR 0055): only for those is the bot asked to rebase a pull request that is behind or in conflict, and only those are followed when the bot made the pull
    /// request again. Anyone else's pull request that moved is left to be ticked again. A deployment names its bots; the test bed adds the account of the lab, which plays one.
    /// </summary>
    public string[] BotAuthors { get; set; } = [];

    /// <summary>The accounts that are bots: <see cref="BotAuthors"/> when it is set (it replaces the default whole), else <c>dependabot[bot]</c> and <c>renovate[bot]</c>.</summary>
    internal IReadOnlyList<string> BotAuthorsInEffect => BotAuthors.Length > 0 ? BotAuthors : ["dependabot[bot]", "renovate[bot]"];

    /// <summary>How long a problem waits for its bot to rebase its pull request before it is put aside (ADR 0055).</summary>
    public int BotRebaseWaitMinutes { get; set; } = 30;

    /// <summary>How long a grant waits for the pipeline of the change to give its result before a person decides (ADR 0098 point 12). A pipeline with an end-to-end stage takes a quarter of an hour or more; one that gives no result at all (no check, a workflow that never starts) must not hold its lane for ever.</summary>
    public int PipelineWaitMinutes { get; set; } = 90;

    /// <summary>The time that the mandate of the release world is given when the control plane merges the release, or runs its failed jobs again (ADR 0082): the runner's waits after that merge together (its release, smoke and source waits), so it is kept at least their sum.</summary>
    public int ReleaseWaitMinutes { get; set; } = 125;

    /// <summary>How long a release waits for Portarr to be read before the controller judges it on what is not known (ADR 0104): an application that is released may be Portarr itself, which restarts.</summary>
    public int ProductionReadWaitMinutes { get; set; } = 15;

    /// <summary>How many times the bot is asked to rebase one pull request in one wait.</summary>
    public int BotRebaseRequests { get; set; } = 2;

    /// <summary>How many times, in all, the bot of one pull request is asked to rebase it without answering (each wait after another operation of its lot moved the base may ask again, never past this; a new head from the bot is its answer, and the count starts again from it).</summary>
    public int BotRebaseRequestsInAll { get; set; } = 4;

    /// <summary>
    /// The command that asks each bot to rebase its pull request, by the account that made the pull request (ADR 0055): written as a comment on the pull request. A bot that has none here (Renovate rebases from a box of its
    /// pull request, not a comment) is not waited for: its pull request is put aside at once with the reason.
    /// </summary>
    public Dictionary<string, string> BotRebaseCommands { get; set; } = new(StringComparer.OrdinalIgnoreCase) { ["dependabot[bot]"] = "@dependabot rebase" };

    /// <summary>The command, per bot account, that makes its pull request again from scratch: a bot does not rebase a branch that another account pushed to (the gateway's update), so when the forge refuses to update it too, the bot is asked this, under the bounds of the rebase requests (ADR 0107). A bot with none is put aside.</summary>
    public Dictionary<string, string> BotRecreateCommands { get; set; } = new(StringComparer.OrdinalIgnoreCase) { ["dependabot[bot]"] = "@dependabot recreate" };

    /// <summary>The forge works out the merge state of a pull request when it is asked, after a merge moved the base: an unknown state is read again, up to three times, after this many seconds (for the pull requests of the bots, and for a merge that the forge refused as not mergeable, ADR 0083).</summary>
    public int BotRebaseUnknownWaitSeconds { get; set; } = 3;

    /// <summary>How often the forge is read again for a problem that waits for its bot to rebase its pull request.</summary>
    public int BotRebaseRecheckSeconds { get; set; } = 30;

    /// <summary>The paths no mission may touch, whatever its repository, beyond the floor (the review owners, the dependency bot's configuration, the encrypted and environment files). Unset: the floor alone. The pipelines are open to every operation unless this list forbids them (ADR 0057).</summary>
    public string[]? ForbiddenPaths { get; set; }

    /// <summary>The settings of the conductor. A bound that is not a positive number is refused at start, not corrected: a loop with no bound is the mistake to catch.</summary>
    public ConductorOptions Conductor()
    {
        Positive(MaxSendBacksPerMission, nameof(MaxSendBacksPerMission));
        Positive(MaxMandatesPerProblem, nameof(MaxMandatesPerProblem));
        Positive(MaxHoursPerProblem, nameof(MaxHoursPerProblem));
        Positive(MaxFixesForwardPerProblem, nameof(MaxFixesForwardPerProblem));
        // The bounds of the bots' parking and of a machine's requalification are refused at start too, not read as something else at each use
        Positive(BotRebaseWaitMinutes, nameof(BotRebaseWaitMinutes));
        Positive(PipelineWaitMinutes, nameof(PipelineWaitMinutes));
        Positive(ReleaseWaitMinutes, nameof(ReleaseWaitMinutes));
        Positive(ProductionReadWaitMinutes, nameof(ProductionReadWaitMinutes));
        Positive(BotRebaseRequests, nameof(BotRebaseRequests));
        Positive(BotRebaseRequestsInAll, nameof(BotRebaseRequestsInAll));
        Positive(MachineRequalifyMinutes, nameof(MachineRequalifyMinutes));
        NotNegative(BotRebaseUnknownWaitSeconds, nameof(BotRebaseUnknownWaitSeconds));
        NotNegative(BotRebaseRecheckSeconds, nameof(BotRebaseRecheckSeconds));
        NotNegative(MachineRequalifyPerHour, nameof(MachineRequalifyPerHour));
        return new ConductorOptions(
            ForbiddenPaths ?? [.. ConductorOptions.Default.ForbiddenPaths],
            new LoopPolicy(MaxSendBacksPerMission, MaxMandatesPerProblem, TimeSpan.FromHours(MaxHoursPerProblem), MaxFixesForwardPerProblem));
    }

    /// <summary>What a mission of this world waits for after the control plane has set a pipeline going.</summary>
    internal TimeSpan WaitAfterPipelineStart(World world) => TimeSpan.FromMinutes(world == World.Release ? ReleaseWaitMinutes : PipelineWaitMinutes);

    private static void NotNegative(int value, string name)
    {
        if (value < 0)
        {
            throw new InvalidOperationException($"{SectionName}:{name} must be zero or more, not {value}.");
        }
    }

    private static void Positive(int value, string name)
    {
        if (value < 1)
        {
            throw new InvalidOperationException($"{SectionName}:{name} must be a positive number, not {value}.");
        }
    }
}

/// <summary>One lab machine of the configuration: its name (the alias the runner reaches it by), its role, and the runner that works on it.</summary>
public sealed class MachineSetting
{
    public string Id { get; set; } = string.Empty;

    public MachineRole Role { get; set; }

    public string Runner { get; set; } = string.Empty;
}
