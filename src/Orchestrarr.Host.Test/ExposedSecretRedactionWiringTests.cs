using NSubstitute;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

/// <summary>Which change has its exposed value hidden when the control plane reads a free agent's branch (ADR 0061): an exposed secret's, from the places read again now; no other.</summary>
public sealed class ExposedSecretRedactionWiringTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static PlanEntry Entry(string kind) =>
        new("p", "shop", kind, "o", ["o/shop"], World.Release, new MissionBudget(1, 1, 1), new Validation("x", null), T0, Brief: new ProblemBrief(kind, "o/shop", "1", false));

    private static readonly BranchChange Change = new("base", 0, 1, [new BranchFile("app.py", "modified", 2, "@@ -6 +6 @@\n-TOKEN = \"acct-lab-0000-not-real\"\n+TOKEN = os.environ[\"TOKEN\"]")], true);

    [Fact]
    public async Task An_exposed_secret_reads_its_places_and_any_other_problem_hides_nothing()
    {
        var secrets = Substitute.For<IExposedSecrets>();
        secrets.ReadAsync("o/shop", Arg.Any<CancellationToken>()).Returns([new ExposedSecretFinding("token", "app.py", 6)]);

        var exposed = await MissionRunnerEndpoints.RedactionOfAsync(Entry("ExposedSecret"), "o/shop", Change, secrets, Ct);
        var alert = await MissionRunnerEndpoints.RedactionOfAsync(Entry("DependencyAlert"), "o/shop", Change, secrets, Ct);

        exposed.Values.Should().Equal("acct-lab-0000-not-real");
        alert.Should().BeSameAs(SecretRedaction.None);
        await secrets.Received(1).ReadAsync("o/shop", Arg.Any<CancellationToken>());
    }
}
