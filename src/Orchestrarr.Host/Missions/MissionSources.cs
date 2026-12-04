using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Launch;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Agents;
using Orchestrarr.Host.Storage;
using Orchestrarr.Storage;

namespace Orchestrarr.Host.Missions;

internal sealed class ConfiguredRunners(MissionsOptions options) : IRunnerDirectory
{
    public string RunnerFor(World world, string applicationId) => world switch
    {
        World.Staging => options.StagingRunner,
        World.Git => options.GitRunner,
        World.Release => options.ReleaseRunner,
        _ => throw new ArgumentOutOfRangeException(nameof(world), world, "a world that does not exist has no runner"),
    };
}

/// <summary>
/// Until the control plane can fetch the real facts (the diff and the CI status from the forge on the exact commit, the health from Portarr), it states only what it knows by construction (the plan
/// covers the problem, because the problem was started from it). **A fact it does not know counts as failing**: the diff is not known to be clean, the budget accounting is not built, the pipelines and
/// the artifact are unknown, the claim is not checked. So no mandate for another world is granted on this source: it is for the demo and the tests to bring their own.
/// </summary>
internal sealed class ConservativeFacts : IFactsSource
{
    public ValueTask<ObservedFacts> FactsAsync(FactsQuery query, CancellationToken cancellationToken) => ValueTask.FromResult(new ObservedFacts(
        BudgetAvailable: false, DiffIsClean: null, CiGreenOnExactCommit: null, ArtifactIsTheOneProvedInStaging: null, WorkerClaimMatchesFacts: false));
}

/// <summary>The approval of a plan entry (ADR 0072) is made when the maintainer validates the row. A deployment has no plan service that does it yet: none is given, so no real mandate is issued.</summary>
internal sealed class NoApprovals : IApprovalSource
{
    public Approval? For(PlanEntry entry) => null;
}

/// <summary>The grants the maintainer wrote in the settings, read from the configuration at every call (it reloads when the file changes): a grant removed from the settings is gone at the next crossing.</summary>
internal sealed class ConfiguredGrants(IConfiguration configuration) : IGrantSource
{
    // An application id is compared as it is written (ordinal), and one that holds the path separator of the configuration cannot name another section
    public World? MaxWorldFor(string applicationId)
    {
        if (applicationId.Contains(':', StringComparison.Ordinal))
        {
            return null;
        }
        var grant = configuration.GetSection($"{MissionsOptions.SectionName}:Grants").GetChildren().FirstOrDefault(child => string.Equals(child.Key, applicationId, StringComparison.Ordinal));
        return grant?.Value is { } name && Enum.TryParse<World>(name, ignoreCase: true, out var world) && Enum.IsDefined(world) ? world : null;
    }
}

internal sealed class KillSwitchSignal(IKillSwitchControl killSwitch) : IStopSignal
{
    public bool Engaged => killSwitch.Engaged;
}
