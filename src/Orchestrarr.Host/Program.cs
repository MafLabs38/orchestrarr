using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Json;
using Orchestrarr.Core.Accounts;
using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Fleet;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.Launch;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.Tasks;
using Orchestrarr.Core.WorkItems;
using Orchestrarr.Host;
using Orchestrarr.Host.Approvals;
using Orchestrarr.Host.Accounts;
using Orchestrarr.Host.Decisions;
using Orchestrarr.Host.Live;
using Orchestrarr.Host.Missions;
using Orchestrarr.Host.Settings;
using Orchestrarr.Host.Storage;
using Orchestrarr.Host.Tasks;
using Orchestrarr.Providers.GitHub;
using Orchestrarr.Storage;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<JsonOptions>(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
});
builder.Services.AddSingleton(TimeProvider.System);
// What changes is pushed to the screens as it changes (ADR 0025): a WebSocket that says what to read again, never the data itself
builder.Services.AddSignalR();
builder.Services.AddSingleton<LiveBroadcaster>();
builder.Services.AddSingleton<ILiveNotifier>(provider => provider.GetRequiredService<LiveBroadcaster>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<LiveBroadcaster>());
builder.Services.AddSingleton<IFleetSource>(provider => FleetSourceFactory.Create(builder.Configuration, builder.Environment.ContentRootPath, provider.GetRequiredService<TimeProvider>()));
// What the rules that keep a row honest take for granted; a wrong value stops the host at its start
builder.Services.AddSingleton((builder.Configuration.GetSection(RelevanceOptions.SectionName).Get<RelevanceOptions>() ?? new RelevanceOptions()).ToPolicy() with { ActOnProblems = builder.Configuration.GetValue<bool>("Missions:Sandbox") });
// The icons come from the source of the fleet when it serves them (Portarr does), otherwise there are none
builder.Services.AddSingleton<IIconSource>(provider => provider.GetRequiredService<IFleetSource>() as IIconSource ?? new NoIconSource());
// One transport under every client of the forge: conditional reads, merged reads, the budget of the rate limit by priority, and the count of the calls (ADR 0060)
builder.Services.AddSingleton(provider =>
{
    var github = builder.Configuration.GetSection(GitHubOptions.SectionName).Get<GitHubOptions>() ?? new GitHubOptions();
    // The reserves keep their order (the facts of a mission go on after the table stops), and the deadline and the bound of a read are the ones of the clients
    if (github.MissionReserve < 0 || github.MissionReserve > github.DisplayReserve || github.DisplayReserve >= 1)
    {
        throw new InvalidOperationException("GitHub:MissionReserve and GitHub:DisplayReserve must keep 0 <= MissionReserve <= DisplayReserve < 1.");
    }
    return new ForgeTransport(provider.GetRequiredService<TimeProvider>(), github.DisplayReserve, github.MissionReserve, TimeSpan.FromSeconds(Math.Max(1, github.TimeoutSeconds)), Math.Max(1, github.MaxResponseBytes));
});
// The events of the forge (webhooks, ADR 0060), received only when a secret signs them
var webhookSecret = builder.Configuration.GetSection(GitHubOptions.SectionName).Get<GitHubOptions>()?.WebhookSecret;
if (!string.IsNullOrWhiteSpace(webhookSecret))
{
    builder.Services.AddSingleton<IForgeEvents>(provider => new GitHubForgeEvents(webhookSecret, provider.GetRequiredService<TimeProvider>()));
    builder.Services.AddRateLimiter(limits => limits.AddPolicy(ForgeEventEndpoints.Policy, context => System.Threading.RateLimiting.RateLimitPartition.GetConcurrencyLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.ConcurrencyLimiterOptions { PermitLimit = 8, QueueLimit = 64 })));
}
builder.Services.AddSingleton(provider => PullRequestSourceFactory.Create(builder.Configuration, builder.Environment.ContentRootPath, provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ForgeTransport>()));
// Approving: recording the operator's decision, with its trail and the global stop. Nothing here runs anything yet.
var approvals = builder.Configuration.GetSection(ApprovalsOptions.SectionName).Get<ApprovalsOptions>() ?? new ApprovalsOptions();
approvals.Validate();
// People sign in with the local accounts of the product (ADR 0018), the same way as in Portarr and Mnemarr. Checked now: a missing value stops the host.
var auth = (builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions()).Validate();
// Where the approvals, the trail and the global stop are kept: checked now, so that a file that cannot be used stops the host
var storage = (builder.Configuration.GetSection(StorageOptions.SectionName).Get<StorageOptions>() ?? new StorageOptions()).Validate(builder.Environment.ContentRootPath, builder.Environment.IsDevelopment(), approving: true);
// The tasks and the runners (ADR 0017): the code of the second factor, how long an approval waits, the tokens of the runners. Checked now.
var tasks = (builder.Configuration.GetSection(TasksOptions.SectionName).Get<TasksOptions>() ?? new TasksOptions()).Validate();
if (builder.Environment.IsProduction() && !tasks.Options.RequireSecondFactor)
{
    throw new InvalidOperationException("Tasks:RequireSecondFactor=false is for tests: in production the approvals carry the code of the authenticator.");
}
// What the screen of options may lower, if anything: off unless the host is started with it, and only in Development and Testing (ADR 0023)
var optionsSettings = (builder.Configuration.GetSection(SecurityOptionsConfiguration.SectionName).Get<SecurityOptionsConfiguration>() ?? new SecurityOptionsConfiguration()).Validate(builder.Environment.EnvironmentName);
builder.Services.AddApprovals(approvals, storage, tasks, optionsSettings);
// The accounts share the database of the approvals, so they come after it; the cookie's keys sit next to the database when there is one
builder.Services.AddAccounts(auth, storage);
// The missions, the mandates and the conductor of a problem (ADR 0030 to 0032); they share the database too
builder.Services.AddMissions(builder.Configuration, storage, builder.Environment.IsDevelopment());
builder.Services.AddOrchestrarrSecurity(auth, storage is SqliteStorage file ? Path.Combine(Path.GetDirectoryName(file.Path) ?? builder.Environment.ContentRootPath, "keys") : null);
builder.Services.AddSingleton(builder.Configuration.GetSection(WorkItemCatalogOptions.SectionName).Get<WorkItemCatalogOptions>() ?? new WorkItemCatalogOptions());
builder.Services.AddSingleton<WorkItemCatalog>();
// What may be done to each application, from the private configuration (ADR 0020): checked now, a wrong file stops the host
builder.Services.AddSingleton(_ => DescriptionFile.Load(builder.Configuration, builder.Environment.ContentRootPath));
builder.Services.AddSingleton(provider => provider.GetRequiredService<DescriptionContent>().Applications);
builder.Services.AddSingleton(provider => provider.GetRequiredService<DescriptionContent>().Scope);
// The code of the scope, read from the forge with a read-only token of its own (GitHub:ContentsToken, Contents: read on the repositories of the description only); without one, with GitHub:Token (ADR 0028)
builder.Services.AddSingleton<IInfrastructureSource>(provider =>
{
    var github = builder.Configuration.GetSection(GitHubOptions.SectionName).Get<GitHubOptions>() ?? new GitHubOptions();
    var reader = github.ForContents();
    return string.IsNullOrWhiteSpace(reader.Token) ? new NoInfrastructureSource() : GitHubInfrastructureSource.Create(reader, provider.GetRequiredService<ForgeTransport>().Handler(ForgeCallPriority.Display), provider.GetRequiredService<TimeProvider>());
});
builder.Services.AddSingleton(builder.Configuration.GetSection(InfrastructureCatalogOptions.SectionName).Get<InfrastructureCatalogOptions>() ?? new InfrastructureCatalogOptions());
builder.Services.AddSingleton(provider =>
{
    var catalog = new InfrastructureCatalog(provider.GetRequiredService<IInfrastructureSource>(), provider.GetRequiredService<DescriptionScope>(), provider.GetRequiredService<TimeProvider>(),
        provider.GetRequiredService<InfrastructureCatalogOptions>());
    // A reading that ends in the background is told to the screens (ADR 0025)
    var live = provider.GetRequiredService<ILiveNotifier>();
    var log = provider.GetRequiredService<ILoggerFactory>().CreateLogger("Orchestrarr.Infrastructure");
    // The reason of a failed reading is in the log as well as on the bell (the provider owns that no credential is in the message)
    catalog.Failed += failure => log.LogWarning(failure, "The code of the description could not be read; the last reading is kept");
    // The table changes, and so does what the bell says of the code (it is carried by the status)
    catalog.Changed += () =>
    {
        live.Publish(LiveTopics.Problems);
        live.Publish(LiveTopics.Status);
    };
    return catalog;
});

var app = builder.Build();
if (!storage.Persistent && !app.Environment.IsDevelopment())
{
    app.Logger.LogWarning("Storage:Provider is Memory: the accounts, the approvals, the audit trail and the global stop are lost at every restart. Use Sqlite.");
}
if (!auth.SecureCookie && !app.Environment.IsDevelopment())
{
    app.Logger.LogWarning("Auth:CookieSecurity is SameAsRequest: over plain HTTP the passwords and the session cookie cross the network in clear. Use Always behind HTTPS.");
}
app.UseSecurityHeaders(overHttps: auth.SecureCookie);
// The files of the interface say nothing about the fleet: they are served before the sign-in is asked for, or the page itself could not load
// (a file with an extension matches no route, and the fallback policy would refuse it)
if (app.Environment.WebRootFileProvider.GetDirectoryContents("/").Exists)
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
}
// Everything the API says, reads included, is for a person who signed in: who approved what is not for anybody (the fallback policy)
app.UseOrchestrarrSecurity();

// A change made through the API (an approval, the stop, an option, an account) is told to every screen once it has succeeded
var live = app.Services.GetRequiredService<ILiveNotifier>();
app.UseMiddleware<LiveChangeMiddleware>();
// The status carries what the bell says of the last reading (the exposed secrets, ADR 0061): it is told when that changes, not on every change of the table
var workItems = app.Services.GetRequiredService<WorkItemCatalog>();
var exposedSecrets = new ExposedSecretsStatus();
workItems.Changed += () =>
{
    live.Publish(LiveTopics.Problems);
    if (exposedSecrets.Changed(workItems.Peek()))
    {
        live.Publish(LiveTopics.Status);
    }
};
app.Services.GetRequiredService<RunnerRegistry>().Changed += () => live.Publish(LiveTopics.Status);

var api = app.MapGroup("/api/v1");
api.MapAuthEndpoints();
api.MapAccountEndpoints();
api.MapOptionsEndpoints();

// Approving is limited per person, so that a loop of refusals cannot fill the trail. After the sign-in, which tells who is asking.
app.UseRateLimiter();

// For a probe of the deployment: it says the host is up and nothing else
app.MapGet("/health", () => Results.Ok(new HealthStatus("ok"))).AllowAnonymous();

// The decision cards waiting for the operator, and the approvals recorded for the launcher. Approving records a decision; the runner takes it from the queue.
api.MapIconEndpoints();
api.MapGet("/work-items", async (WorkItemCatalog catalog, bool? refresh, CancellationToken ct) =>
    Results.Ok(await catalog.GetAsync(refresh ?? false, ct))).RequireAuthorization(Permissions.FleetRead);

api.MapGet("/work-items/{**id}", async (WorkItemCatalog catalog, string id, CancellationToken ct) =>
    await catalog.FindAsync(id, ct) is { } item ? Results.Ok(item) : Results.NotFound()).RequireAuthorization(Permissions.FleetRead);

api.MapApprovalEndpoints();
// The WebSocket of the screens: for whoever may read the fleet
app.MapHub<LiveHub>(LiveHub.Path, options => options.CloseOnAuthenticationExpiration = true).RequireAuthorization(Permissions.FleetRead);
api.MapProblemsEndpoints();
api.MapMissionEndpoints();
api.MapFlowEndpoints();
api.MapPlanEndpoints();
api.MapMachineEndpoints();
api.MapMetricsEndpoints();
if (app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Testing"))
{
    // Fake agents and fake facts, no power: for the sandbox and the tests, never for a deployment
    api.MapDevMissionEndpoints();
    api.MapDevControllerEndpoint();
}
// The routes of the runners carry their own token and no session: they are mapped outside the group that needs a person
app.MapRunnerEndpoints(tasks);

// What the forge was asked since the start and what is left of its rate limits (ADR 0060): counts and limits only, never an address of a repository or a credential
api.MapGet("/forge/usage", (ForgeTransport forge, IServiceProvider services) => Results.Ok(new ForgeCallsStatus(forge.Usage(), services.GetService<IForgeEvents>()?.State()))).RequireAuthorization(Permissions.FleetRead);
app.MapForgeEvents();

api.MapGet("/system/status", (WorkItemCatalog catalog, InfrastructureCatalog infrastructure, IApproverAccessor accessor, IKillSwitchControl killSwitch, ISecondFactorPolicy secondFactor, RunnerRegistry runners, HttpContext context, IServiceProvider services,
    IApplicationCatalog applications, IProblemHistory history, TimeProvider time, RelevancePolicy policy) =>
{
    // The status never reads the fleet: it says what the last read found, and nothing before the first one
    var report = catalog.Peek();
    var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0-dev";
    return Results.Ok(new SystemStatus("Orchestrarr", version, new SourceStatus(catalog.SourceKind, catalog.SourceConfigured, report?.ReadAt, report?.Error, report?.Stale ?? false), new ForgeStatus(catalog.ForgeKind, catalog.ForgeConfigured, catalog.ForgeWebUrl?.AbsoluteUri), ApprovalEndpoints.StatusOf(accessor, context, killSwitch, secondFactor.Required), new StorageStatus(storage.Kind), runners.Snapshot(), CodeStatusReader.Of(infrastructure, report, applications), ExposedSecretsStatus.Of(report),
        SuspectedExposures.Of(services.GetService<IProblemStore>()),
        ReviewsWaiting.Of(services.GetService<IProblemStore>(), run => services.GetService<RepairRegistry>()?.Effective(run.ProblemId, run.Entry)?.Number ?? run.Entry.PullRequest),
        report is null ? [] : ProblemsEndpoints.LeftOut(ProblemsEndpoints.MarkWorkedOn(ProblemsEndpoints.VisibleTable(TableInputs.Last(report, infrastructure), applications, history, time, policy, services), services)),
        AgentFindings.Of(services.GetService<IAuditLog>(), services.GetService<IMissionStore>(), time),
        AgentFindings.Of(services.GetService<IAuditLog>(), services.GetService<IMissionStore>(), time, MissionAuditEvents.ControllerFlagged, latestPerMission: true),
        // The work that runs beyond its target (ADR 0105): told in the bell while it runs
        services.GetService<StepMetricsSource>()?.Overruns() ?? []));
}).RequireAuthorization(Permissions.FleetRead);

// An unknown route of the API is a 404 for a person who signed in (a 401 for anybody else: the fallback policy), never the page of the interface
api.MapFallback(() => Results.NotFound());

// The user interface, once built into wwwroot (in development the Vite server serves it)
if (app.Environment.WebRootFileProvider.GetDirectoryContents("/").Exists)
{
    // The routes of the interface (a path with no extension) get its page; the data is behind the sign-in
    app.MapFallbackToFile("index.html").AllowAnonymous();
}

await app.RunAsync();

/// <summary>Entry point, public for the integration tests.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1118:Utility classes should not have public constructors", Justification = "The generated entry point must stay instantiable: WebApplicationFactory<Program> in the integration tests.")]
public partial class Program;

namespace Orchestrarr.Host
{
    /// <summary>What <c>GET /api/v1/system/status</c> answers. <c>ExposedSecrets</c>: the repositories in which the last read found a credential committed (FR-NOT-3, ADR 0061), told in the bell at once and for as long as the scanner reports it: removing it from the code does not revoke it.</summary>
    public sealed record SystemStatus(string Name, string Version, SourceStatus Source, ForgeStatus Forge, ApprovalStatus Approvals, StorageStatus Storage, IReadOnlyList<RunnerStatus> Runners, CodeStatus Code, IReadOnlyList<string> ExposedSecrets, IReadOnlyList<SuspectedExposure> SuspectedExposures, IReadOnlyList<WaitingReview> ReviewsWaiting, IReadOnlyList<NotActionable> NotActionable, IReadOnlyList<AgentFindingNotice> AgentFindings, IReadOnlyList<AgentFindingNotice> ControllerFlags, IReadOnlyList<Orchestrarr.Core.Metrics.Overrun> Overruns);

    /// <summary>What is wrong with the code of the scope as it was read last (the bell tells it): a repository that could not be read, a reading that failed, an environment the fleet does not know.</summary>
    public sealed record CodeStatus(IReadOnlyList<RepositoryProblem> Problems, IReadOnlyList<ScopeWarning> Warnings, string? Error);

    /// <summary>Where the approvals, the trail and the global stop are kept: <c>sqlite</c> survives a restart, <c>memory</c> does not.</summary>
    public sealed record StorageStatus(string Kind);

    /// <summary>What <c>GET /health</c> answers.</summary>
    public sealed record HealthStatus(string Status);

    /// <summary>The forge where pull requests are read: its kind, whether one is connected, and the address of its web site, from which the bell links to a pull request or an alert (none when no forge is connected).</summary>
    public sealed record ForgeStatus(string Kind, bool Configured, string? WebUrl);

    /// <summary>The source of findings: its kind, whether one is configured, and the state of the last read.</summary>
    public sealed record SourceStatus(string Kind, bool Configured, DateTimeOffset? ReadAt, SourceError? Error, bool Stale);
}
