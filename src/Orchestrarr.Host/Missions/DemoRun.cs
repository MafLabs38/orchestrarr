using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Approvals;

namespace Orchestrarr.Host.Missions;

/// <summary>What the demo plays: the straight path, a release whose pipelines turn red, or a controller that escalates at the Git world.</summary>
internal enum DemoScenario
{
    Happy,
    Red,
    Escalate,
}

/// <summary>
/// Development only: drives a problem through the three worlds with **fake agents and fake facts**, so that the machinery (mandates, the controller's crossings, the loop, the stop) can be seen in the sandbox
/// before a real runner or agent exists. It holds no power: nothing leaves the stores.
/// </summary>
internal sealed class DemoRun(MissionStores stores, ProblemLocks locks, IMissionAudit audit, TimeProvider time, MissionsOptions options)
{
    /// <summary>Nothing given is the straight path; a name that is not a scenario is refused, never played as the straight path.</summary>
    public static bool IsScenario(string? text, out DemoScenario scenario)
    {
        scenario = DemoScenario.Happy;
        return string.IsNullOrWhiteSpace(text) || (Enum.TryParse(text.Trim(), ignoreCase: true, out scenario) && Enum.IsDefined(scenario));
    }

    public async Task<IResult> RunAsync(DemoScenario scenario, string? application, bool staging, CancellationToken cancellationToken)
    {
        var facts = new DemoFacts();
        // The demo makes its own approval, for its own account: the demo holds no power, nothing leaves the stores
        var approvals = new PreparedApprovals(time, () => Guid.NewGuid().ToString("N"), TimeSpan.FromHours(2));
        var conductor = new ProblemConductor(stores, new PowerSources(approvals, new DemoGrants(), new DemoStop()), new ConductorServices(facts, new DemoRunners(), audit, time, () => Guid.NewGuid().ToString("N"), new Orchestrarr.Core.Applications.EmptyApplicationCatalog()), options.Conductor(), locks);
        var name = string.IsNullOrWhiteSpace(application) ? "demo-shop" : application.Trim();
        var problemId = $"demo-{Guid.NewGuid():N}"[..13];
        var entry = new PlanEntry(problemId, name, "deprecated-dependency", "Replace the call to the removed method", [$"example/{name}"], World.Release, new MissionBudget(20, 3, 50), new Validation("demo"), time.GetUtcNow());
        approvals.Prepare(entry, "demo");
        var started = await conductor.StartAsync(entry, staging ? StagingDeclaration.DeclaredStaging : StagingDeclaration.DeclaredNoStaging, StagingRequirement.BlankMachine, StagingState.NotDefined, cancellationToken);
        var current = started.Ok ? started.Mission : null;
        // The loop of the demo ends by the limit of the loop of a problem (the conductor refuses the mandate that goes past it); the count here only guarantees that the demo ends
        for (var round = 0; current is not null && round <= options.MaxMandatesPerProblem + 2; round++)
        {
            _ = await conductor.StartedAsync(current.Id, cancellationToken);
            // In the red scenario the pipelines are red only after the release, so that every return to the first world goes through the worlds again
            facts.Ci = !(scenario == DemoScenario.Red && current.World == World.Release);
            _ = await conductor.HandOverAsync(current.Id, new Dossier(current.Id, "done", $"worked in the {current.World} world", current.World == World.Release ? ["sha256:demo", "deploy:exit=0:sha256=demo", "verify:exit=0:sha256=demo"] : ["sha256:demo"], [], current.World == World.Staging, current.World == World.Staging ? "a refactor" : null, Commit: "demo-commit"), cancellationToken);
            var decision = scenario == DemoScenario.Escalate && current.World == World.Git
                ? new ControllerDecision(ControllerDecisionKind.Escalate, ["no fixed version exists"], null)
                : new ControllerDecision(ControllerDecisionKind.Grant, ["the evidence supports the claim"], null);
            var result = await conductor.DecideAsync(current.Id, decision, cancellationToken);
            current = result.Mandate is not null ? result.Mission : null;
        }
        if (!started.Ok)
        {
            return Results.Json(new ErrorResponse(started.Refusal ?? "refused"), statusCode: StatusCodes.Status409Conflict);
        }
        return Results.Ok(stores.Missions.ForProblem(problemId).Select(mission => MissionEndpoints.View(mission, stores.Mandates, stores.Problems, stores.Dossiers)).ToList());
    }

    // The demo has a grant for every application: for the sandbox and the tests, never for a deployment
    private sealed class DemoGrants : IGrantSource
    {
        public World? MaxWorldFor(string applicationId) => World.Release;
    }

    // The demo's mandates are in the same ledger as the real ones (so they can be seen), but their runner is one that no configured runner has: the real runner can never claim them
    private sealed class DemoRunners : IRunnerDirectory
    {
        public string RunnerFor(World world, string applicationId) => "demo-runner";
    }

    private sealed class DemoStop : IStopSignal
    {
        public bool Engaged => false;
    }

    private sealed class DemoFacts : IFactsSource
    {
        public bool Ci { get; set; } = true;

        public ValueTask<ObservedFacts> FactsAsync(FactsQuery query, CancellationToken cancellationToken) => ValueTask.FromResult(new ObservedFacts(BudgetAvailable: true, DiffIsClean: true, CiGreenOnExactCommit: Ci, ArtifactIsTheOneProvedInStaging: true, WorkerClaimMatchesFacts: true, MergeMayDeploy: false, BranchCannotReachWriteCredentials: true, HeadCommit: query.Commit, ChangedPaths: ["src/Orders.cs", "tests/OrdersTests.cs"]));
    }
}
