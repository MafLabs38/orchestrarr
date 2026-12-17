using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orchestrarr.Core.Traces;

namespace Orchestrarr.MissionRunner;

/// <summary>The runner of missions: settings in <c>mission-runner.json</c> or <c>ORCHESTRARR_MissionRunner__…</c> variables. It serves one world and connects out only.</summary>
public static class MissionRunnerProgram
{
    public static async Task<int> RunAsync(string[] args)
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile("mission-runner.json", optional: true)
            .AddEnvironmentVariables("ORCHESTRARR_")
            .AddCommandLine(args)
            .Build();
        var options = configuration.GetSection(MissionRunnerOptions.SectionName).Get<MissionRunnerOptions>() ?? new MissionRunnerOptions();
        try
        {
            options.Validate();
        }
        catch (InvalidOperationException failure)
        {
            await Console.Error.WriteLineAsync(failure.Message);
            return 2;
        }
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(options);
        // What the commands print, and what the agent says and does, is kept in the trace of the mission (ADR 0085)
        var traces = configuration.GetSection(TraceOptions.SectionName).Get<TraceOptions>() ?? new TraceOptions();
        builder.Services.AddSingleton(traces).AddSingleton<ITraceLog>(new FileTraceLog(traces));
        builder.Services.AddSingleton<IShell>(provider => new TracingShell(new ProcessShell(), provider.GetRequiredService<ITraceLog>()));
        builder.Services.AddSingleton<StagingMemory>();
        builder.Services.AddSingleton<MachineQualifier>();
        builder.Services.AddSingleton<ChangeProof>();
        builder.Services.AddSingleton<IWorldWork, StagingProof>();
        builder.Services.AddSingleton<IWorldWork, GitWorld>();
        // The release world releases by the forge (the control plane's gateway merges the release, ADR 0098) or deploys a container on a deployment machine (a test bed): one or the other, as the settings say
        if (options.ReleasesByForge)
        {
            builder.Services.AddSingleton<IWorldWork, ForgeReleaseWorld>();
        }
        else
        {
            builder.Services.AddSingleton<IWorldWork, ReleaseWorld>();
        }
        builder.Services.AddSingleton(_ => new MissionControlPlane(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }), options));
        builder.Services.AddSingleton<IMissionControlPlane>(provider => provider.GetRequiredService<MissionControlPlane>());
        builder.Services.AddSingleton<IPushCredentialSource>(provider => provider.GetRequiredService<MissionControlPlane>());
        builder.Services.AddHostedService<MissionRunnerWorker>();
        await builder.Build().RunAsync();
        return 0;
    }
}
