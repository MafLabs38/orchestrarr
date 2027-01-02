using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Fleet;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.SecondFactor;
using Orchestrarr.Host.Missions.Acts;
using Orchestrarr.Providers.GitHub;
using Orchestrarr.Providers.Portarr;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// **Sandbox only.** The facts of a problem that is a pull request, read from GitHub by the control plane itself: the head and base commits, the checks of the head, the paths that change, and the frame of the merge in
/// the repository (whether a merge may deploy, whether the agent's branch could reach a write credential: <see cref="FrameReadings"/>, ADR 0063), read on every check. The test bed has no agent identity to confine
/// with rulesets, so nothing is read or declared about tags and branches the agent could write (ADR 0063 point 7).
/// </summary>
internal sealed class SandboxFacts(IProblemStore problems, IPullRequestFacts pulls, IMissionStore missions, IDossierStore dossiers, ISandboxHealth? health = null, RepairRegistry? repairs = null, FrameReadings? frames = null,
    TimeSpan? forgeDeadline = null, IBranchSource? branches = null, IDefaultBranchSource? defaults = null, MergeReleaseReading? releases = null)
    : IFactsSource
{
    private readonly TimeSpan _forgeDeadline = forgeDeadline ?? TimeSpan.FromSeconds(20);

    // The health of what was released. Where the merge is the release, the applications are those of the release (ADR 0119, ADR 0120): the same reading as the gateway's, and when it cannot say who they are
    // the health is said unreadable, never read for a name that runs nothing
    private async Task<string?> HealthAsync(PlanEntry entry, PullRequestFacts read, bool byMerge, CancellationToken ct)
    {
        if (health is null)
        {
            return null;
        }
        if (!byMerge || releases is null)
        {
            return await health.ReadAsync(entry.Repositories[0], entry.Applications(), ct);
        }
        // Who the applications are is read on the forge and in the fleet, within the time of the forge: this is called while the lock of the problem is held, and a slow source must not hold its stop
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_forgeDeadline);
        IReadOnlyList<string> found = [];
        try
        {
            found = (await releases.ApplicationsAsync(entry, entry.Repositories[0], read, deadline.Token))?.Ids ?? [];
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Not read in time: not known
        }
        return found.Count > 0
            ? await health.ReadAsync(entry.Repositories[0], found, ct)
            : $"{ProductionHealth.Unreadable} the applications of this change, so what runs in production is not known";
    }

    // What was proved in staging is the result of the merge (the tree), and the release is the same tree: a merge made on a base that moved since is another artifact. Unknown until the pull request is merged.
    private bool? ArtifactProvedInStaging(string problemId, PullRequestFacts read)
    {
        if (!read.Merged || read.MergeTree is null)
        {
            return null;
        }
        var proved = missions.ForProblem(problemId).Where(mission => mission.World == World.Staging).Select(mission => dossiers.Get(mission.Id))
            .LastOrDefault(dossier => dossier is not null)?.EvidenceDigests.FirstOrDefault(digest => digest.StartsWith(MissionEvidence.ArtifactTree, StringComparison.Ordinal));
        return proved is not null && string.Equals(proved[MissionEvidence.ArtifactTree.Length..], read.MergeTree, StringComparison.Ordinal);
    }

    // Where the merge is the release (ADR 0119), the change is one of versions of images and its proof is that the runner of staging started them, for the very commit that the pull request is at. The tree of the merge
    // is not compared: the base of such a repository moves at every release of another application, and the merge adds only the lines of the versions, which the release world reads one by one before it merges
    private bool? ProvedBeforeItsMerge(string problemId, PullRequestFacts read)
    {
        var staged = missions.ForProblem(problemId).Where(mission => mission.World == World.Staging).Select(mission => dossiers.Get(mission.Id)).LastOrDefault(dossier => dossier is not null);
        return staged is { Commit: { } commit } && string.Equals(commit, read.HeadSha, StringComparison.Ordinal)
            && staged.EvidenceDigests.Any(digest => digest.StartsWith(MissionEvidence.ImageStarted, StringComparison.Ordinal));
    }

    public async ValueTask<ObservedFacts> FactsAsync(FactsQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var entry = problems.Get(query.ProblemId)?.Entry;
        // The forge is read within a time of its own: this is called while the lock of the problem is held, and a slow forge must not hold its stop
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_forgeDeadline);
        var repositories = entry?.Repositories ?? query.Frame.Repositories;
        PullRequestFacts? read = null;
        // The pull request that the problem is about: the one that carries its repair once there is one, else the one it started from
        (int Number, string Head)? current = null;
        if (entry is not null)
        {
            current = repairs?.Effective(query.ProblemId, entry);
            if (current is null && entry is { PullRequest: { } started, HeadSha: { } startedHead })
            {
                current = (started, startedHead);
            }
        }
        // A change that the agent finished on a branch has no pull request to read until the gateway opens the one that carries it (and, for a pull request that did not pass, that replaces the original): what is known then is the branch that the agent finished, as the control plane read it on the forge
        if (entry is not null && repairs?.FixOf(query.ProblemId) is null && entry.Repositories.Count == 1 && repairs?.PendingOf(query.ProblemId) is { Branch: var branch } change)
        {
            var (mayDeploy, frame) = await FrameAsync(repositories, query.World, branch.Sha, cancellationToken);
            return new ObservedFacts(
                BudgetAvailable: true,
                // The policy was applied by the control plane to what the forge says the branch holds, before the branch was kept
                DiffIsClean: true,
                // No pipeline has run on a change that is not in a pull request yet: at the crossing into the Git world it is declared green (as a repair that waits is: the pipeline of the pull request that will carry it is what the merge
                // is judged on), and at an act it is not known, which the act of opening a pull request accepts and nothing else does
                CiGreenOnExactCommit: query.Repository is null ? true : null,
                ArtifactIsTheOneProvedInStaging: null,
                // The dossier names the commit that the agent finished at, and that is the commit that the control plane audited
                WorkerClaimMatchesFacts: query.Dossier?.Commit is { } stated && string.Equals(stated, branch.Sha, StringComparison.Ordinal),
                MergeMayDeploy: mayDeploy,
                MergeLeftToTheRelease: frames?.MergeIsTheRelease(entry.Repositories[0]) == true,
                HeadCommit: branch.Sha,
                ChangedPaths: branch.Paths,
                Repository: entry.Repositories[0],
                BaseCommit: change.OriginalHead,
                ForgeNotRead: NotRead(mayDeploy, frame),
                ChangeReading: branch.Reading,
                PullRequestReading: branch.PullRequestReading,
                FrameReasons: frame.Reasons, FrameNotices: frame.Notices);
        }
        if (entry is not null && current is { } target && entry.Repositories.Count == 1)
        {
            try
            {
                read = await pulls.ReadAsync(entry.Repositories[0], target.Number, deadline.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The forge did not answer in time: the facts are unknown, which fails the checks
            }
        }
        // Staging proves the merge onto the default branch: a pull request that targets another base is not one that this source can speak for (unknown counts as failing)
        if (entry is null || read is null || !read.TargetsDefaultBranch)
        {
            // A problem with no pull request and no change handed over has nothing on the forge to read: that is not a budget that ran out (the other facts are unknown, which fails their checks). At the admission of a pull
            // request the problem is not stored yet: the head that its plan entry names (the conductor's, never a worker's claim) is the change whose workflows are read
            var (mayDeploy, frame) = await FrameAsync(repositories, query.World, entry is null ? query.ChangeHead : read?.HeadSha, cancellationToken);
            return new ObservedFacts(BudgetAvailable: entry is { PullRequest: null }, DiffIsClean: null, CiGreenOnExactCommit: null, ArtifactIsTheOneProvedInStaging: null, WorkerClaimMatchesFacts: false,
                MergeMayDeploy: mayDeploy, ForgeNotRead: (current is not null && read is null) || NotRead(mayDeploy, frame), FrameReasons: frame.Reasons, FrameNotices: frame.Notices, MergeLeftToTheRelease: repositories is [var only] && frames?.MergeIsTheRelease(only) == true);
        }
        // Once the pull request is merged, what runs is the commit that the merge made on the base branch: the commit, the checks and the tree that the later worlds are about. Where the merge is the release (ADR 0119), the
        // merge is the deployment of the head that was proved and accepted: every world is about that head and its pipeline, before the merge and after it
        var byMerge = frames?.MergeIsTheRelease(entry.Repositories[0]) == true;
        var commit = read.Merged && !byMerge && read.MergeCommit is { } merged ? merged : read.HeadSha;
        var checks = read.Merged && !byMerge ? read.MergeChecks : read.Checks;
        var (mergeMayDeploy, frameRead) = await FrameAsync(repositories, query.World, commit, cancellationToken);
        // A pull request proved as it is has no change of an agent to show: its lines are read on the forge in the world where the version is chosen, so that the controller judges what is written and not what a title says (ADR 0091)
        var lines = query.World == World.Staging && branches is not null && defaults is not null ? await LinesAsync(entry.Repositories[0], read.HeadSha, deadline.Token, cancellationToken) : null;
        return new ObservedFacts(
            BudgetAvailable: true,
            DiffIsClean: read.PathsComplete,
            CiGreenOnExactCommit: checks switch { ChecksState.Passing => true, ChecksState.Failing => false, _ => null },
            ArtifactIsTheOneProvedInStaging: byMerge ? ProvedBeforeItsMerge(query.ProblemId, read) : ArtifactProvedInStaging(query.ProblemId, read),
            WorkerClaimMatchesFacts: query.Dossier?.Commit is { } claimed && string.Equals(claimed, commit, StringComparison.Ordinal),
            MergeMayDeploy: mergeMayDeploy,
            MergeLeftToTheRelease: byMerge,
            HeadCommit: commit,
            ChangedPaths: read.ChangedPaths,
            Repository: entry.Repositories[0],
            BaseCommit: read.BaseSha,
            ChangeReading: lines,
            Merged: read.Merged,
            BaseWasRedBeforeMerge: read.Merged ? read.BaseWasRed : null,
            ForgeNotRead: NotRead(mergeMayDeploy, frameRead),
            Health: query.World == World.Release ? await HealthAsync(entry, read, byMerge, cancellationToken) : null,
            FrameReasons: frameRead.Reasons, FrameNotices: frameRead.Notices);
    }

    // The change of the pull request against the default branch, as the control plane reads it; said unreadable when the forge does not answer in time or has nothing to compare
    private async Task<string> LinesAsync(string repository, string head, CancellationToken deadline, CancellationToken cancellationToken)
    {
        try
        {
            if (await RepairBase.ReadPullRequestAsync(branches!, defaults!, repository, head, deadline) is { } change)
            {
                return ChangePolicy.Reading(change);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Told as unreadable below
        }
        return "it could not be read";
    }

    // The frame is the repository's (ADR 0063): read now, also for a problem that is not stored yet (its admission) or that has nothing on the forge yet, with the workflows of the change when its head is known (they run on its
    // branch and come in with its merge), within a time of its own so that it does not use the time of the pull request's reading. The staging world does not use it (nothing is merged there), so it is not read for it.
    // Unknown counts as failing
    // A frame that could not be read and that says nothing either way: a merge known to deploy stays a refusal whatever else was not read
    private static bool NotRead(bool? mayDeploy, RepositoryFrame frame) => frame.NotRead && mayDeploy is null;

    private async Task<(bool? MayDeploy, RepositoryFrame Frame)> FrameAsync(IReadOnlyList<string> repositories, World world, string? changeHead, CancellationToken cancellationToken)
    {
        var frame = await ReadFrameAsync(repositories, world, changeHead, cancellationToken);
        return (frame.MergeMayDeploy, frame);
    }

    private async Task<RepositoryFrame> ReadFrameAsync(IReadOnlyList<string> repositories, World world, string? changeHead, CancellationToken cancellationToken)
    {
        if (world == World.Staging)
        {
            return RepositoryFrame.Unknown("the frame of the merge is not read for the staging world");
        }
        if (repositories is not [var repository] || frames is null)
        {
            return RepositoryFrame.Unknown("the repository of the problem is not known, or no reader of the forge is configured");
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_forgeDeadline);
        try
        {
            return await frames.ReadAsync(repository, changeHead, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return RepositoryFrame.Unread("the forge did not answer in time");
        }
    }
}

/// <summary>The push credentials of the test bed are made for its repositories only (<c>Missions:SandboxMergeRepositories</c>), whatever the App is installed on.</summary>
internal sealed class GuardedPushCredentials(IPushCredentials inner, IReadOnlyList<string> allowed) : IPushCredentials
{
    public Task<PushCredential?> IssueAsync(string repositoryFullName, bool pipelines, CancellationToken cancellationToken) =>
        Covers(repositoryFullName) ? inner.IssueAsync(repositoryFullName, pipelines, cancellationToken) : Task.FromResult<PushCredential?>(null);

    public bool Covers(string repositoryFullName) => allowed.Any(pattern => Orchestrarr.Core.Tasks.RepositoryPattern.Matches(pattern, repositoryFullName));

    public Task<bool> RevokeAsync(string token, CancellationToken cancellationToken) => inner.RevokeAsync(token, cancellationToken);
}

/// <summary>What the gateway writes (a merge, a branch and a pull request, the closing of a pull request) is done on the repositories that the settings name and no other: the gateway does not write where it was not told it may, whatever a row says.</summary>
internal sealed class GuardedForgeActs(IForgeActs inner, IReadOnlyList<string> allowed) : IForgeActs
{
    public Task<MergeResult> MergePullRequestAsync(string repositoryFullName, int number, string expectedHeadSha, CancellationToken cancellationToken) =>
        Allowed(repositoryFullName)
            ? inner.MergePullRequestAsync(repositoryFullName, number, expectedHeadSha, cancellationToken)
            : Task.FromResult(new MergeResult(false, null, "the gateway may not merge on this repository (Missions:SandboxMergeRepositories)"));

    public Task<MergeResult> MergeReleasePullRequestAsync(string repositoryFullName, int number, string expectedHeadSha, CancellationToken cancellationToken) =>
        Allowed(repositoryFullName)
            ? inner.MergeReleasePullRequestAsync(repositoryFullName, number, expectedHeadSha, cancellationToken)
            : Task.FromResult(new MergeResult(false, null, "the gateway may not merge on this repository (Missions:SandboxMergeRepositories)"));

    public Task<OpenedPullRequest> OpenReleasePullRequestAsync(string repositoryFullName, string releaseBranch, string integrationBranch, string expectedSha, string title, string body, CancellationToken cancellationToken) =>
        Allowed(repositoryFullName)
            ? inner.OpenReleasePullRequestAsync(repositoryFullName, releaseBranch, integrationBranch, expectedSha, title, body, cancellationToken)
            : Task.FromResult(new OpenedPullRequest(false, 0, null, "the gateway may not write on this repository (Missions:SandboxMergeRepositories)"));

    public Task<bool> ClosePullRequestAsync(string repositoryFullName, int number, string comment, CancellationToken cancellationToken) =>
        Allowed(repositoryFullName) ? inner.ClosePullRequestAsync(repositoryFullName, number, comment, cancellationToken) : Task.FromResult(false);

    public Task<OpenedPullRequest> OpenPullRequestFromBranchAsync(string repositoryFullName, string baseBranch, string branch, string expectedSha, string title, string body, CancellationToken cancellationToken) =>
        Allowed(repositoryFullName)
            ? inner.OpenPullRequestFromBranchAsync(repositoryFullName, baseBranch, branch, expectedSha, title, body, cancellationToken)
            : Task.FromResult(new OpenedPullRequest(false, 0, null, "the gateway may not write on this repository (Missions:SandboxMergeRepositories)"));

    public Task<bool> RequestBotRebaseAsync(string repositoryFullName, int number, string command, CancellationToken cancellationToken) =>
        Allowed(repositoryFullName) ? inner.RequestBotRebaseAsync(repositoryFullName, number, command, cancellationToken) : Task.FromResult(false);

    public Task<string?> AccountAsync(CancellationToken cancellationToken) => inner.AccountAsync(cancellationToken);

    public Task<BranchUpdate> UpdateBranchAsync(string repositoryFullName, int number, string expectedHeadSha, CancellationToken cancellationToken) =>
        Allowed(repositoryFullName) ? inner.UpdateBranchAsync(repositoryFullName, number, expectedHeadSha, cancellationToken)
            : Task.FromResult(new BranchUpdate(false, null, "the gateway may not write on this repository (Missions:SandboxMergeRepositories)"));

    public Task<PipelineRerun> RerunFailedJobsAsync(string repositoryFullName, string headSha, CancellationToken cancellationToken) =>
        Allowed(repositoryFullName) ? inner.RerunFailedJobsAsync(repositoryFullName, headSha, cancellationToken)
            : Task.FromResult(new PipelineRerun(false, "the gateway may not act on this repository (Missions:SandboxMergeRepositories)"));

    public Task<PipelineFailure?> ReadPipelineFailureAsync(string repositoryFullName, string headSha, CancellationToken cancellationToken) =>
        Allowed(repositoryFullName) ? inner.ReadPipelineFailureAsync(repositoryFullName, headSha, cancellationToken) : Task.FromResult<PipelineFailure?>(null);

    private bool Allowed(string repository) => allowed.Any(pattern => Orchestrarr.Core.Tasks.RepositoryPattern.Matches(pattern, repository));
}

/// <summary>The health of a deployed application, read by the control plane itself (never the worker's word): a sentence for the controller, or null when it is not read.</summary>
internal interface ISandboxHealth
{
    /// <param name="repository">The repository of the problem.</param>
    /// <param name="applicationIds">The applications of the problem: what is read where the repository only writes the images of applications that somebody else makes (ADR 0119).</param>
    /// <param name="cancellationToken">Stops the reading.</param>
    Task<string?> ReadAsync(string repository, IReadOnlyList<string> applicationIds, CancellationToken cancellationToken);
}

internal sealed class HttpSandboxHealth(string host, int basePort, IApplicationCatalog? applications = null) : ISandboxHealth
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };

    public async Task<string?> ReadAsync(string repository, IReadOnlyList<string> applicationIds, CancellationToken cancellationToken)
    {
        // An application that has no health route (a database) declares in the private description that its port is the check (CASE-12): the control plane then reads that the port accepts a connection, the same fact that the runner reads
        if (applications?.Find($"repository:{repository}")?.Declared?.CheckByPort == true)
        {
            return await ReadPortAsync(DeploymentPort.Of(repository, basePort), cancellationToken);
        }
        // The applications of the test bed serve plain HTTP on the lab network and carry nothing secret: the probe reads a health route only
#pragma warning disable S5332
        var address = new Uri($"http://{host}:{DeploymentPort.Of(repository, basePort)}/health");
#pragma warning restore S5332
        try
        {
            using var response = await Client.GetAsync(address, cancellationToken);
            return $"GET {address} answered {(int)response.StatusCode}, read by the control plane";
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException)
        {
            return $"GET {address} did not answer, read by the control plane";
        }
    }

    private async Task<string> ReadPortAsync(int port, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var client = new System.Net.Sockets.TcpClient();
        try
        {
            await client.ConnectAsync(host, port, timeout.Token);
            return $"TCP {host}:{port} accepted a connection, read by the control plane";
        }
        catch (Exception failure) when (failure is System.Net.Sockets.SocketException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return $"TCP {host}:{port} did not accept a connection, read by the control plane";
        }
    }
}

/// <summary>The standing grant of the test bed: every application may go up to one world, set by <c>Missions:SandboxMaxWorld</c> (the last world: the test bed merges and deploys).</summary>
internal sealed class SandboxGrants(World highest, IReadOnlyDictionary<string, World>? limits = null) : IGrantSource
{
    // An application with a limit of its own is granted the lower of the two
    public World? MaxWorldFor(string applicationId) => limits is not null && limits.TryGetValue(applicationId, out var limit) && limit < highest ? limit : highest;
}

/// <summary>Says at start, once, what the test bed declares to hold instead of reading it, so that nobody takes the sandbox for a deployment.</summary>
internal sealed class SandboxNotice(World highest, ILogger<SandboxNotice> logger, IReadOnlyDictionary<string, World>? limits = null) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        logger.LogWarning("Missions:Sandbox is on: the approvals are made by an authority in this process with no code to type, every application is granted up to {World}{Limits}, the act gateway MERGES pull requests on the repositories of Missions:SandboxMergeRepositories with Missions:SandboxMergeToken (nothing is merged without both); whether a merge may deploy and whether a credential is in reach of the branch are read from the forge (ADR 0063), and the tags and branches that the agent's identity could write are not checked (the test bed has no identity to confine). A deployment never sets it.", highest, limits is { Count: > 0 } ? $" (lowered for {string.Join(", ", limits.Select(limit => $"{limit.Key}: {limit.Value}"))})" : string.Empty);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal static class SandboxMissionsExtensions
{
    /// <summary>Replaces the sources that fail closed by the ones of the test bed. Only where the host says that it is a development host.</summary>
    public static IServiceCollection AddSandboxMissions(this IServiceCollection services, IConfiguration configuration, bool isDevelopment)
    {
        if (!isDevelopment)
        {
            throw new InvalidOperationException("Missions:Sandbox is for a development host only: it declares part of the frame to hold and approves with an account of its own.");
        }
        var github = configuration.GetSection(GitHubOptions.SectionName).Get<GitHubOptions>() ?? new GitHubOptions();
        var missions = configuration.GetSection(MissionsOptions.SectionName).Get<MissionsOptions>() ?? new MissionsOptions();
        if (missions.SandboxDeployHost is { Length: > 0 } deployHost)
        {
            if (Uri.CheckHostName(deployHost) == UriHostNameType.Unknown)
            {
                throw new InvalidOperationException("Missions:SandboxDeployHost must be a host name or an address.");
            }
            if (!DeploymentPort.IsValidBase(missions.SandboxDeployPortBase))
            {
                throw new InvalidOperationException("Missions:SandboxDeployPortBase must leave room for 100 ports below 65535.");
            }
            services.AddSingleton(provider => new HttpSandboxHealth(deployHost, missions.SandboxDeployPortBase, provider.GetRequiredService<IApplicationCatalog>()));
        }
        var portarr = configuration.GetSection(PortarrOptions.SectionName).Get<PortarrOptions>() ?? new PortarrOptions();
        // One reader of the forge for the facts of a pull request and for the default branch, made when it is first needed, under the transport of the forge at the priority of a mission (ADR 0060)
        services.AddSingleton(provider => new SandboxFactsReader(string.IsNullOrWhiteSpace(github.Token) ? null : GitHubPullRequestFacts.Create(github, TransportOf(provider).Handler(ForgeCallPriority.Mission))));
        // The fake source of findings reaches the rows: the lab can plant an advisory that no real scanner reports (ADR 0055)
        if (!string.IsNullOrWhiteSpace(missions.SandboxFindingsFile))
        {
            // A file that is set and cannot be read in is said at start, never ignored: the demo would run without the faults it plants
            if (services.LastOrDefault(descriptor => descriptor.ServiceType == typeof(IFleetSource)) is not { ImplementationFactory: { } real } fleet)
            {
                throw new InvalidOperationException("Missions:SandboxFindingsFile is set but the source of the fleet is not registered by a factory that it can wrap.");
            }
            var file = missions.SandboxFindingsFile;
            services.Remove(fleet);
            services.AddSingleton<IFleetSource>(provider => new SandboxFleetFindings((IFleetSource)real(provider), file));
        }
        return services
            .AddSingleton(provider => new PreparedApprovals(provider.GetRequiredService<TimeProvider>(), () => Guid.NewGuid().ToString("N"), TimeSpan.FromHours(Math.Max(1, missions.SandboxApprovalHours))))
            .AddSingleton<RepairRegistry>()
            .AddSingleton<BotPullRequests>()
            .AddSingleton<PipelineReruns>()
            .AddSingleton<ProblemStarter>()
            .AddSingleton<IApprovalSource>(provider => provider.GetRequiredService<PreparedApprovals>())
            .AddSingleton<IGrantSource>(new SandboxGrants(missions.SandboxMaxWorld, missions.SandboxWorldLimits))
            .AddHostedService(provider => new SandboxNotice(missions.SandboxMaxWorld, provider.GetRequiredService<ILogger<SandboxNotice>>(), missions.SandboxWorldLimits))
            .AddSingleton<IPullRequestFacts>(provider => provider.GetRequiredService<SandboxFactsReader>().Facts is { } facts ? facts : new NoPullRequestFacts())
            .AddSingleton<IReviewDecisions>(provider => provider.GetRequiredService<SandboxFactsReader>().Facts is { } facts ? facts : new NoReviewDecisions())
            .AddSingleton<IDefaultBranchSource>(provider => provider.GetRequiredService<SandboxFactsReader>().Facts is { } facts ? facts : new NoDefaultBranchSource())
            .AddSingleton<IBranchSource>(provider => provider.GetRequiredService<SandboxFactsReader>().Facts is { } facts ? facts : new NoBranchSource())
            .AddSingleton<IPipelineFailures>(provider => provider.GetRequiredService<SandboxFactsReader>().Facts is { } facts ? facts : new NoPipelineFailures())
            // How a release by the release branch stands (ADR 0098): the forge says where its pull request and its pipeline are, Portarr says what runs. The control plane reads both itself
            .AddSingleton<IReleaseSource>(provider => string.IsNullOrWhiteSpace(github.Token) ? new NoReleaseSource() : GitHubReleaseSource.Create(github, TransportOf(provider).Handler(ForgeCallPriority.Mission)))
            .AddSingleton<IProductionView>(_ => portarr.BaseUrl is null ? new NoProductionView() : PortarrProductionView.Create(portarr))
            .AddSingleton<ISandboxHealth>(provider => new ProductionHealth(provider.GetService<HttpSandboxHealth>(), provider.GetRequiredService<IApplicationCatalog>(), provider.GetRequiredService<IProductionView>()))
            .AddSingleton<IForgeActs>(provider => string.IsNullOrWhiteSpace(missions.SandboxMergeToken) ? new NoForgeActs() : new GuardedForgeActs(GitHubForgeActs.Create(github.WithToken(missions.SandboxMergeToken), TransportOf(provider).Handler(ForgeCallPriority.Act)), missions.SandboxMergeRepositories))
            .AddSingleton<IPushCredentials>(provider => PushCredentialsOf(provider, github, missions))
            .AddSingleton<RepairForge>()
            .AddSingleton<RepairWork>()
            .AddSingleton<RepairPublisher>()
            .AddSingleton<PushCredentialLedger>()
            // The acts of the gateway (ADR 0043, ADR 0098): one class for each, which the routes of MissionActEndpoints call
            .AddSingleton<ActSupport>()
            .AddSingleton<MergeAct>()
            .AddSingleton<DeployAct>()
            .AddSingleton<MergeReleaseReading>()
            .AddSingleton<MergeRelease>()
            .AddSingleton<ReleaseAct>()
            .AddSingleton<ReleaseForge>()
            .AddSingleton<ReleaseState>()
            .AddSingleton<SourceReading>()
            .AddSingleton<PushCredentialAct>()
            .AddSingleton<OpenPullRequestAct>()
            .AddSingleton<MissionReadings>()
            .AddSingleton<IRepositoryFrames>(provider => provider.GetRequiredService<SandboxFactsReader>().Facts is { } facts ? facts : new NoRepositoryFrames())
            // Which repositories Gradle builds, for the option that keeps them out of staging (ADR 0126)
            .AddSingleton<IRepositoryBuilds>(provider => provider.GetRequiredService<SandboxFactsReader>().Facts is { } facts ? facts : new NoRepositoryBuilds())
            .AddSingleton<StagingBuildGuard>()
            // What the product read of the repositories' code (the lines that Flux rewrites) raises the frame (ADR 0063)
            .AddSingleton(provider => new FrameReadings(provider.GetRequiredService<IRepositoryFrames>(), provider.GetRequiredService<Orchestrarr.Core.Applications.IApplicationCatalog>(),
                () => provider.GetService<Orchestrarr.Core.Infrastructure.InfrastructureCatalog>() is { } catalog && catalog.Peek() is var report
                    ? new CodeView(report.ReadAt is not null && report.Error is null, report.Index.Locations, [.. catalog.Scope.Repositories.Select(scope => scope.Repository)])
                    : null))
            .AddSingleton<IFactsSource, SandboxFacts>()
            // What the lab planted for a repository wins (its fake advisories, the grain of sand); else what the forge says of the alerts of the repository
            .AddSingleton<IDependencyFindings>(provider => new FirstDependencyFindings([
                string.IsNullOrWhiteSpace(missions.SandboxFindingsFile) ? new NoDependencyFindings() : new FileDependencyFindings(missions.SandboxFindingsFile),
                provider.GetRequiredService<SandboxFactsReader>().Facts is { } facts ? facts : new NoDependencyFindings()]))
            // Where the lab planted a credential (CASE-13): the kind and the place, never the value
            .AddSingleton<IExposedSecrets>(_ => string.IsNullOrWhiteSpace(missions.SandboxFindingsFile) ? new NoExposedSecrets() : new FileExposedSecrets(missions.SandboxFindingsFile));
    }

    // The App when it is configured (a credential of an hour, for one repository), else the key that the operator gave, else nothing: the agent cannot push then
    private static IPushCredentials PushCredentialsOf(IServiceProvider provider, GitHubOptions github, MissionsOptions missions)
    {
        IPushCredentials made;
        if (!string.IsNullOrWhiteSpace(missions.SandboxAgentAppClientId) && !string.IsNullOrWhiteSpace(missions.SandboxAgentAppKeyFile))
        {
            made = GitHubAppPushCredentials.Create(github, missions.SandboxAgentAppClientId, File.ReadAllText(missions.SandboxAgentAppKeyFile), TransportOf(provider).Handler(ForgeCallPriority.Act),
                said: refusal => provider.GetRequiredService<ILoggerFactory>().CreateLogger("Orchestrarr.Missions.PushCredentials").LogWarning("{Refusal}", refusal));
        }
        else if (!string.IsNullOrWhiteSpace(missions.SandboxAgentTokenFile))
        {
            made = new OperatorPushCredentials(File.ReadAllText(missions.SandboxAgentTokenFile).Trim(), provider.GetRequiredService<TimeProvider>());
        }
        else
        {
            return new NoPushCredentials();
        }
        return new GuardedPushCredentials(made, missions.SandboxMergeRepositories);
    }

    // The transport of the forge that the host registered (one for every client: one budget, one count)
    private static ForgeTransport TransportOf(IServiceProvider provider) => provider.GetRequiredService<ForgeTransport>();
}

/// <summary>The one reader of the forge for the facts of a mission, or none when no token is set.</summary>
internal sealed record SandboxFactsReader(GitHubPullRequestFacts? Facts);
