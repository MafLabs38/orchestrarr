using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Security.Cryptography;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Launch;
using Orchestrarr.Core.Machines;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Journal;
using Orchestrarr.Core.Metrics;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.Traces;
using Orchestrarr.Host.Agents;
using Orchestrarr.Host.Storage;
using Orchestrarr.Storage;

namespace Orchestrarr.Host.Missions;

internal static class MissionsServiceCollectionExtensions
{
    /// <summary>The stores and the conductor of a problem (ADR 0030 to 0032, 0072), in the SQLite file or, in the sandbox, in memory.</summary>
    public static IServiceCollection AddMissions(this IServiceCollection services, IConfiguration configuration, IStorageSettings storage, bool isDevelopment = false)
    {
        var options = configuration.GetSection(MissionsOptions.SectionName).Get<MissionsOptions>() ?? new MissionsOptions();
        services.AddSingleton(options);
        services.AddSingleton(configuration.GetSection(JournalOptions.SectionName).Get<JournalOptions>() ?? new JournalOptions()).AddHttpClient(nameof(MnemarrJournal));
        var agents = configuration.GetSection(AgentsOptions.SectionName).Get<AgentsOptions>() ?? new AgentsOptions();
        // Refused here, at start, not on the first use of the controller
        var controllerTimeout = agents.ControllerTimeoutSeconds >= 10 ? TimeSpan.FromSeconds(agents.ControllerTimeoutSeconds) : throw new InvalidOperationException($"Agents:ControllerTimeoutSeconds must be at least 10 seconds, not {agents.ControllerTimeoutSeconds}.");
        // What the agents are asked and answer is kept, bounded in age and size (ADR 0085)
        var traces = configuration.GetSection(TraceOptions.SectionName).Get<TraceOptions>() ?? new TraceOptions();
        // Beside the database, in the volume that is kept (a container's own folders are not), unless a folder is named
        traces.Directory ??= storage is SqliteStorage database ? Path.Join(Path.GetDirectoryName(database.Path) ?? ".", "traces") : null;
        services.AddSingleton(traces).AddSingleton<ITraceLog>(provider => new FileTraceLog(traces, lost: kind => provider.GetRequiredService<ILogger<FileTraceLog>>().LogWarning("A trace could not be written ({Kind})", kind)));
        services.AddSingleton(agents).AddSingleton<IAgentGateway>(provider => agents.Enabled ? new ClaudeCliGateway(agents, provider.GetRequiredService<ILogger<ClaudeCliGateway>>(), provider.GetRequiredService<ITraceLog>()) : new DisabledGateway())
            .AddSingleton(provider => new ControllerAgent(provider.GetRequiredService<IAgentGateway>(), agents.ControllerModel, controllerTimeout, provider.GetService<TimeProvider>()))
            .AddSingleton(provider => new LeadPlanner(provider.GetRequiredService<ControllerAgent>(), agents.LeadMaxConcurrent >= 1 ? agents.LeadMaxConcurrent : throw new InvalidOperationException("Agents:LeadMaxConcurrent must be at least 1.")));
        if (storage is SqliteStorage)
        {
            services
                .AddSingleton<IMissionStore>(provider => new SqliteMissionStore(provider.GetRequiredService<SqliteDatabase>()))
                .AddSingleton<IMandateLedger>(provider => new SqliteMandateLedger(provider.GetRequiredService<SqliteDatabase>()))
                .AddSingleton<IProblemStore>(provider => new SqliteProblemStore(provider.GetRequiredService<SqliteDatabase>()))
                .AddSingleton<IDossierStore>(provider => new SqliteDossierStore(provider.GetRequiredService<SqliteDatabase>()))
                .AddSingleton<IMissionUnit>(provider => new SqliteMissionUnit(provider.GetRequiredService<SqliteDatabase>()))
                .AddSingleton<IStepSpanStore>(provider => new SqliteStepSpanStore(provider.GetRequiredService<SqliteDatabase>()))
                .AddSingleton<IProblemLineStore>(provider => new SqliteProblemLineStore(provider.GetRequiredService<SqliteDatabase>()))
                .AddSingleton<IRepairStore>(provider => new SqliteRepairStore(provider.GetRequiredService<SqliteDatabase>()));
        }
        else
        {
            services.AddSingleton<IMissionStore, InMemoryMissionStore>().AddSingleton<IMandateLedger, InMemoryMandateLedger>()
                .AddSingleton<IProblemStore, InMemoryProblemStore>().AddSingleton<IDossierStore, InMemoryDossierStore>().AddSingleton<IMissionUnit, InMemoryMissionUnit>()
                .AddSingleton<IStepSpanStore, InMemoryStepSpanStore>().AddSingleton<IProblemLineStore, NoProblemLineStore>().AddSingleton<IRepairStore, InMemoryRepairStore>();
        }
        services
            .AddSingleton<ProblemLocks>()
            .AddSingleton(provider => new ProblemQueue(provider.GetRequiredService<IProblemLineStore>()))
            .AddSingleton<ProblemParking>()
            .AddSingleton<ProblemHolds>()
            .AddSingleton<ProblemPlanning>()
            .AddSingleton<IRunnerDirectory>(new ConfiguredRunners(options))
            .AddSingleton<IFactsSource, ConservativeFacts>()
            .AddSingleton<IApprovalSource, NoApprovals>()
            .AddSingleton<IGrantSource>(new ConfiguredGrants(configuration))
            .AddSingleton<IStopSignal>(provider => new KillSwitchSignal(provider.GetRequiredService<IKillSwitchControl>()))
            .AddSingleton<IMissionAudit>(provider => Journaled(provider, new AuditTrailMissions(provider.GetRequiredService<IAuditSink>(), provider.GetRequiredService<TimeProvider>())))
            .AddHostedService<MissionSweeper>()
            .AddSingleton<DemoRun>()
            .AddHostedService<MissionsNotWiredNotice>()
            .AddSingleton(provider => new MissionStores(provider.GetRequiredService<IMissionStore>(), provider.GetRequiredService<IMandateLedger>(), provider.GetRequiredService<IProblemStore>(), provider.GetRequiredService<IDossierStore>(), provider.GetRequiredService<IMissionUnit>()))
            .AddSingleton(provider => new PowerSources(provider.GetRequiredService<IApprovalSource>(), provider.GetRequiredService<IGrantSource>(), provider.GetRequiredService<IStopSignal>()))
            .AddSingleton(provider => new ConductorServices(provider.GetRequiredService<IFactsSource>(), provider.GetRequiredService<IRunnerDirectory>(), provider.GetRequiredService<IMissionAudit>(), provider.GetRequiredService<TimeProvider>(), () => Guid.NewGuid().ToString("N"),
                provider.GetRequiredService<Orchestrarr.Core.Applications.IApplicationCatalog>(), provider.GetService<RepairRegistry>()))
            .AddSingleton(provider => new ProblemConductor(
                provider.GetRequiredService<MissionStores>(), provider.GetRequiredService<PowerSources>(), provider.GetRequiredService<ConductorServices>(), options.Conductor(), provider.GetRequiredService<ProblemLocks>()));
        services.AddSingleton(options.TimeTargets).AddSingleton<MissionProgress>().AddSingleton<StepMetricsSource>().AddSingleton<RunnerStepReports>();
        services.TryAddSingleton<IDependencyFindings>(_ => new NoDependencyFindings());
        services.TryAddSingleton<IPipelineFailures>(_ => new NoPipelineFailures());
        services.TryAddSingleton<IExposedSecrets>(_ => new NoExposedSecrets());
        if (options.Machines.Length > 0)
        {
            services.AddMachines(options, storage);
        }
        if (options.Sandbox)
        {
            services.AddSandboxMissions(configuration, isDevelopment).AddSingleton<MissionDriver>().AddHostedService(provider => provider.GetRequiredService<MissionDriver>()).AddHostedService<ProblemQueueDriver>();
        }
        return services;
    }

    // The audit trail, and a note for the agents journal when it is set up (ADR 0086); with no journal the trail is what it was
    private static IMissionAudit Journaled(IServiceProvider provider, IMissionAudit trail)
    {
        var journal = provider.GetRequiredService<JournalOptions>();
        if (!journal.IsConfigured)
        {
            return trail;
        }
        var sender = new MnemarrJournal(provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(MnemarrJournal)), journal, provider.GetRequiredService<ILogger<MnemarrJournal>>());
        return new JournalingMissionAudit(trail, provider.GetRequiredService<IMissionStore>(), provider.GetRequiredService<IProblemStore>(), provider.GetRequiredService<IDossierStore>(), sender, provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger<JournalingMissionAudit>>());
    }

    private static void AddMachines(this IServiceCollection services, MissionsOptions options, IStorageSettings storage)
    {
        if (options.Machines.Any(machine => string.IsNullOrWhiteSpace(machine.Id) || string.IsNullOrWhiteSpace(machine.Runner)) || options.Machines.Select(machine => machine.Id).Distinct(StringComparer.Ordinal).Count() != options.Machines.Length)
        {
            throw new InvalidOperationException("Missions:Machines: each machine needs a distinct Id and a Runner.");
        }
        if (options.MachineLeaseMinutes < 1)
        {
            throw new InvalidOperationException("Missions:MachineLeaseMinutes must be at least 1.");
        }
        if (storage is SqliteStorage)
        {
            services.AddSingleton<IMachineStore>(provider => new SqliteMachineStore(provider.GetRequiredService<SqliteDatabase>()));
        }
        else
        {
            services.AddSingleton<IMachineStore, InMemoryMachineStore>();
        }
        services
            .AddSingleton(provider => new MachinePool(provider.GetRequiredService<IMachineStore>(), provider.GetRequiredService<TimeProvider>(), new MachineOptions(TimeSpan.FromMinutes(options.MachineLeaseMinutes))))
            .AddHostedService<MachineKeeper>();
    }
}
