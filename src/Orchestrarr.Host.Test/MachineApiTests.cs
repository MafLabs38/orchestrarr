using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Launch;
using Orchestrarr.Core.Machines;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

/// <summary>The lab machines (ADR 0047): a mission is claimed only with a lease on an Idle machine of its runner, the state is told to the screens, and a runner touches its own machines only.</summary>
public sealed class MachineApiTests
{
    private const string Header = "X-Orchestrarr-Request";
    private static readonly string Token = new('m', 48);
    private static readonly string Head = new('d', 40);
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private class MachineFactory : AccountsApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services => services.AddSingleton<IRepositoryFrames>(new FixedFrames()));
            builder.UseEnvironment("Development");
            builder.UseSetting("Missions:Sandbox", "true");
            builder.UseSetting("Missions:StagingRunner", "runner-staging");
            builder.UseSetting("Tasks:Runners:0:Name", "runner-staging");
            builder.UseSetting("Tasks:Runners:0:Token", Token);
            builder.UseSetting("Missions:Machines:0:Id", "leipzig");
            builder.UseSetting("Missions:Machines:0:Role", "Staging");
            builder.UseSetting("Missions:Machines:0:Runner", "runner-staging");
            builder.UseSetting("Missions:Machines:1:Id", "bilbao");
            builder.UseSetting("Missions:Machines:1:Role", "Release");
            builder.UseSetting("Missions:Machines:1:Runner", "runner-staging");
            builder.UseSetting("Missions:Machines:2:Id", "elsewhere");
            builder.UseSetting("Missions:Machines:2:Role", "Staging");
            builder.UseSetting("Missions:Machines:2:Runner", "another-runner");
        }
    }

    // A second staging machine for the same runner: two lanes of the staging world
    private sealed class TwoStagingFactory : MachineFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Missions:Machines:3:Id", "nantes");
            builder.UseSetting("Missions:Machines:3:Role", "Staging");
            builder.UseSetting("Missions:Machines:3:Runner", "runner-staging");
        }
    }

    private static async Task<HttpClient> SignedIn(AccountsApiFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(Header, "test");
        (await client.PostAsJsonAsync("/api/v1/auth/login", new { name = AccountsApiFactory.AdminName, password = AccountsApiFactory.AdminPassword }, Ct)).EnsureSuccessStatusCode();
        return client;
    }

    private static HttpClient Runner(AccountsApiFactory factory, string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static readonly object Hello = new { hello = new { name = "runner-staging", version = "1", kinds = new[] { "validatePullRequest" }, repositories = new[] { "example/*" }, delegations = Array.Empty<object>() } };

    private static async Task<string> StartProblemAsync(AccountsApiFactory factory)
    {
        var approvals = factory.Services.GetRequiredService<PreparedApprovals>();
        var conductor = factory.Services.GetRequiredService<ProblemConductor>();
        var entry = new PlanEntry("p-test", "example/shop", "dependency-update", "Prove pull request #7", ["example/shop"], World.Release, new MissionBudget(30, 3, 50), new Validation("alice"), DateTimeOffset.UtcNow, 7, Head);
        approvals.Prepare(entry, entry.Validation.By);
        var started = await conductor.StartAsync(entry, StagingDeclaration.DeclaredStaging, StagingRequirement.Dependencies, StagingState.BaselineProven, Ct);
        started.Ok.Should().BeTrue(started.Refusal);
        return started.Mission!.Id;
    }

    private static object Checks(bool passed) => new
    {
        checks = new[]
        {
            new { name = "restored", passed = true, detail = "back" },
            new { name = "reachable", passed = true, detail = "ssh" },
            new { name = "isolation", passed, detail = passed ? "closed" : "the control plane answers on 5180" },
            new { name = "routes", passed = true, detail = "open" },
        },
    };

    private static async Task Qualify(HttpClient runner, string machine, bool passed)
    {
        (await runner.PostAsync($"/api/v1/runner/machines/{machine}/qualifying", null, Ct)).EnsureSuccessStatusCode();
        (await runner.PostAsJsonAsync($"/api/v1/runner/machines/{machine}/qualification", Checks(passed), Ct)).EnsureSuccessStatusCode();
    }

    private static async Task<JsonElement> ClaimAsync(HttpClient runner, string? machine) =>
        (await (await runner.PostAsJsonAsync("/api/v1/runner/missions/claim" + (machine is null ? string.Empty : $"?machine={machine}"), Hello, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("mission");

    private static async Task<JsonElement> MachineOf(HttpClient person, string id)
    {
        var all = await person.GetFromJsonAsync<JsonElement>("/api/v1/machines", Ct);
        return all.GetProperty("machines").EnumerateArray().Single(machine => machine.GetProperty("id").GetString() == id);
    }

    [Fact]
    public async Task At_start_every_machine_is_being_qualified_and_a_mission_is_not_given_to_a_machine_that_is_not_idle()
    {
        using var factory = new MachineFactory();
        await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        using var person = await SignedIn(factory);

        (await MachineOf(person, "leipzig")).GetProperty("state").GetString().Should().Be("Qualifying");
        (await ClaimAsync(runner, "leipzig")).ValueKind.Should().Be(JsonValueKind.Null, "a machine is Idle only after a qualification");

        await Qualify(runner, "leipzig", passed: true);

        (await MachineOf(person, "leipzig")).GetProperty("state").GetString().Should().Be("Idle");
        (await ClaimAsync(runner, "leipzig")).GetProperty("missionId").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_machine_taken_out_of_the_configuration_is_no_longer_shown_though_the_store_keeps_it()
    {
        using var factory = new MachineFactory();
        using var person = await SignedIn(factory);
        // A machine the store knows from an earlier configuration: no runner serves it any more, it would stay Qualifying for ever
        _ = factory.Services.GetRequiredService<MachinePool>().Register("retired", MachineRole.Release);

        var all = await person.GetFromJsonAsync<JsonElement>("/api/v1/machines", Ct);
        var board = await person.GetFromJsonAsync<JsonElement>("/api/v1/flow/board", Ct);

        all.GetProperty("machines").EnumerateArray().Select(machine => machine.GetProperty("id").GetString()).Should().BeEquivalentTo("leipzig", "bilbao", "elsewhere");
        board.GetRawText().Should().Contain("leipzig", "the declared machines stay on the board").And.NotContain("retired");
        factory.Services.GetRequiredService<MachinePool>().Get("retired").Should().NotBeNull();
    }

    [Fact]
    public async Task A_claim_takes_the_machine_and_the_view_says_who_holds_it_and_giving_it_back_makes_it_finished()
    {
        using var factory = new MachineFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        using var person = await SignedIn(factory);
        await Qualify(runner, "leipzig", passed: true);

        (await ClaimAsync(runner, "leipzig")).GetProperty("missionId").GetString().Should().Be(missionId);

        var held = await MachineOf(person, "leipzig");
        held.GetProperty("state").GetString().Should().Be("InProcess");
        held.GetProperty("missionId").GetString().Should().Be(missionId);
        held.GetProperty("stats").GetProperty("lots").GetInt32().Should().Be(1);
        (await (await runner.PostAsJsonAsync("/api/v1/runner/machines/leipzig/heartbeat", new { missionId }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("ok").GetBoolean().Should().BeTrue();

        (await (await runner.PostAsJsonAsync("/api/v1/runner/machines/leipzig/release", new { missionId }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("ok").GetBoolean().Should().BeTrue();

        (await MachineOf(person, "leipzig")).GetProperty("state").GetString().Should().Be("Finished");
    }

    [Fact]
    public async Task A_mission_whose_machine_was_taken_back_by_a_start_of_the_control_plane_is_offered_again_a_few_times_and_not_while_a_machine_holds_it()
    {
        using var factory = new TwoStagingFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        var pool = factory.Services.GetRequiredService<MachinePool>();
        var missions = factory.Services.GetRequiredService<IMissionStore>();
        await Qualify(runner, "leipzig", passed: true);
        await Qualify(runner, "nantes", passed: true);
        (await ClaimAsync(runner, "leipzig")).GetProperty("resumed").GetBoolean().Should().BeFalse();
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).EnsureSuccessStatusCode();
        missions.Get(missionId)!.State.Should().Be(MissionState.Running);

        // While a machine holds it, its runner works on it: another lane is not given it
        (await ClaimAsync(runner, "nantes")).ValueKind.Should().Be(JsonValueKind.Null, "a running mission whose machine is held is its runner's");

        for (var resume = 1; resume <= MissionProgress.ResumesAllowed; resume++)
        {
            // The control plane starts again: the machine that was in process is put to qualify, and the heartbeat of the work says it is no longer the mission's
            _ = pool.Register("leipzig", MachineRole.Staging);
            (await (await runner.PostAsJsonAsync("/api/v1/runner/machines/leipzig/heartbeat", new { missionId }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("ok").GetBoolean().Should().BeFalse();
            await Qualify(runner, "leipzig", passed: true);

            var again = await ClaimAsync(runner, "leipzig");
            again.GetProperty("missionId").GetString().Should().Be(missionId, "the work stopped with nothing handed over: the mission does not wait for its mandate to expire");
            again.GetProperty("rework").GetBoolean().Should().BeTrue("the runner does not start a mission that is already running");
            again.GetProperty("resumed").GetBoolean().Should().BeTrue();
            pool.Get("leipzig")!.MissionId.Should().Be(missionId);
        }

        _ = pool.Register("leipzig", MachineRole.Staging);
        await Qualify(runner, "leipzig", passed: true);
        (await ClaimAsync(runner, "leipzig")).ValueKind.Should().Be(JsonValueKind.Null, "a work that stops each time is left to the sweep");
        missions.Get(missionId)!.State.Should().Be(MissionState.Running);
    }

    [Fact]
    public async Task A_pass_taken_up_again_after_a_send_back_keeps_its_remarks_and_nothing_is_taken_up_while_the_global_stop_is_engaged()
    {
        using var factory = new MachineFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        var pool = factory.Services.GetRequiredService<MachinePool>();
        var missions = factory.Services.GetRequiredService<IMissionStore>();
        var progress = factory.Services.GetRequiredService<MissionProgress>();
        await Qualify(runner, "leipzig", passed: true);
        (await ClaimAsync(runner, "leipzig")).GetProperty("missionId").GetString().Should().Be(missionId);
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).EnsureSuccessStatusCode();
        // The controller sent the first try back with remarks, and the pass it asks for was handed out
        missions.Save(missions.Get(missionId)! with { SendBacks = 1 });
        factory.Services.GetRequiredService<IDossierStore>().Save(new Dossier(missionId, "claim", "why", [], [], false, null, Head));
        progress.Remark(missionId, "the lint fails");
        progress.TakeRework(missionId, 1).Should().BeTrue();

        _ = pool.Register("leipzig", MachineRole.Staging);
        await Qualify(runner, "leipzig", passed: true);
        _ = await factory.Services.GetRequiredService<IKillSwitchControl>().ChangeAsync(true, new AuditEntry(DateTimeOffset.UtcNow, AuditEvents.KillSwitchEngaged, "alice", null, null), Ct);
        (await ClaimAsync(runner, "leipzig")).ValueKind.Should().Be(JsonValueKind.Null, "a work that the stop cut looks the same, and is not taken up while the stop is engaged");

        _ = await factory.Services.GetRequiredService<IKillSwitchControl>().ChangeAsync(false, new AuditEntry(DateTimeOffset.UtcNow, AuditEvents.KillSwitchReleased, "alice", null, null), Ct);
        var again = await ClaimAsync(runner, "leipzig");
        again.GetProperty("missionId").GetString().Should().Be(missionId);
        again.GetProperty("resumed").GetBoolean().Should().BeTrue();
        again.GetProperty("remarks").GetString().Should().Be("the lint fails", "the pass that stopped was the one the send-back asked for");
    }

    [Fact]
    public async Task A_heartbeat_made_after_the_control_plane_ended_the_mission_says_it_is_no_longer_the_holders_and_gives_the_machine_back()
    {
        using var factory = new MachineFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        using var person = await SignedIn(factory);
        await Qualify(runner, "leipzig", passed: true);
        (await ClaimAsync(runner, "leipzig")).GetProperty("missionId").GetString().Should().Be(missionId);
        var missions = factory.Services.GetRequiredService<IMissionStore>();

        (await (await runner.PostAsJsonAsync("/api/v1/runner/machines/leipzig/heartbeat", new { missionId }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("ok").GetBoolean().Should().BeTrue();
        missions.Save(missions.Get(missionId)! with { State = MissionState.Ended, End = MissionEnd.Stopped });

        (await (await runner.PostAsJsonAsync("/api/v1/runner/machines/leipzig/heartbeat", new { missionId }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("ok").GetBoolean().Should().BeFalse();
        (await MachineOf(person, "leipzig")).GetProperty("state").GetString().Should().Be("Finished");
        (await runner.PostAsJsonAsync("/api/v1/runner/machines/elsewhere/heartbeat", new { missionId }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound, "a machine that is not the runner's is an answer the runner must read as 'not yours'");
    }

    [Fact]
    public async Task A_claim_with_no_machine_or_with_the_machine_of_another_world_is_refused_and_a_machine_that_failed_its_qualification_is_down_with_why()
    {
        using var factory = new MachineFactory();
        await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        using var person = await SignedIn(factory);
        await Qualify(runner, "leipzig", passed: true);

        (await ClaimAsync(runner, null)).ValueKind.Should().Be(JsonValueKind.Null, "a world that works on a machine is claimed with its machine");
        (await ClaimAsync(runner, "bilbao")).ValueKind.Should().Be(JsonValueKind.Null, "bilbao is a release machine, the staging world needs a staging one");

        await Qualify(runner, "bilbao", passed: false);
        var down = await MachineOf(person, "bilbao");
        down.GetProperty("state").GetString().Should().Be("Down");
        down.GetProperty("reason").GetString().Should().Contain("isolation").And.Contain("5180");
        down.GetProperty("qualificationPassed").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_runner_touches_the_machines_that_the_configuration_gives_it_and_no_other()
    {
        using var factory = new MachineFactory();
        using var runner = Runner(factory, Token);

        (await runner.GetAsync("/api/v1/runner/machines/elsewhere", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await runner.PostAsync("/api/v1/runner/machines/elsewhere/qualifying", null, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await runner.PostAsJsonAsync("/api/v1/runner/machines/elsewhere/qualification", Checks(true), Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await runner.PostAsJsonAsync("/api/v1/runner/machines/elsewhere/release", new { missionId = "m" }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await runner.GetAsync("/api/v1/runner/machines/unknown", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        factory.Services.GetRequiredService<MachinePool>().Get("elsewhere")!.State.Should().Be(MachineState.Qualifying);
        (await ClaimAsync(runner, "elsewhere")).ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_person_asks_for_a_new_qualification_of_a_machine_that_is_down_and_an_anonymous_caller_cannot()
    {
        using var factory = new MachineFactory();
        using var runner = Runner(factory, Token);
        using var person = await SignedIn(factory);
        await Qualify(runner, "leipzig", passed: false);

        (await MachineOf(person, "leipzig")).GetProperty("state").GetString().Should().Be("Down");
        (await person.PostAsync("/api/v1/machines/leipzig/requalify", null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await MachineOf(person, "leipzig")).GetProperty("state").GetString().Should().Be("Qualifying");
        using var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Add(Header, "test");
        (await anonymous.PostAsync("/api/v1/machines/leipzig/requalify", null, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/v1/machines", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_person_cannot_pull_a_machine_that_is_idle_or_in_process_out_of_service()
    {
        using var factory = new MachineFactory();
        using var runner = Runner(factory, Token);
        using var person = await SignedIn(factory);
        await Qualify(runner, "leipzig", passed: true);

        (await person.PostAsync("/api/v1/machines/leipzig/requalify", null, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        (await MachineOf(person, "leipzig")).GetProperty("state").GetString().Should().Be("Idle");
    }

    [Fact]
    public async Task Without_machines_in_the_configuration_the_list_is_empty_and_nothing_is_tied_to_a_machine()
    {
        using var factory = new AccountsApiFactory();
        using var person = await SignedIn(factory);

        var all = await person.GetFromJsonAsync<JsonElement>("/api/v1/machines", Ct);

        all.GetProperty("machines").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Two_lanes_that_ask_at_the_same_time_are_not_given_the_same_mission_nor_a_second_machine_for_it()
    {
        using var factory = new TwoStagingFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        using var person = await SignedIn(factory);
        await Qualify(runner, "leipzig", passed: true);
        await Qualify(runner, "nantes", passed: true);

        var claims = await Task.WhenAll(ClaimAsync(runner, "leipzig"), ClaimAsync(runner, "nantes"));

        claims.Count(claim => claim.ValueKind != JsonValueKind.Null).Should().Be(1, "one mission goes to one lane");
        claims.Single(claim => claim.ValueKind != JsonValueKind.Null).GetProperty("missionId").GetString().Should().Be(missionId);
        var states = new[] { (await MachineOf(person, "leipzig")).GetProperty("state").GetString(), (await MachineOf(person, "nantes")).GetProperty("state").GetString() };
        states.Should().BeEquivalentTo("InProcess", "Idle");
    }

    [Fact]
    public async Task The_flow_is_read_by_a_person_who_may_read_the_fleet_and_by_nobody_else_and_says_why_a_mission_waits()
    {
        using var factory = new MachineFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        using var person = await SignedIn(factory);
        using var stranger = factory.CreateClient();

        (await stranger.GetAsync("/api/v1/flow", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var flow = await person.GetFromJsonAsync<JsonElement>("/api/v1/flow", Ct);

        var problem = flow.EnumerateArray().Single(entry => entry.GetProperty("problemId").GetString() == "p-test");
        problem.GetProperty("state").GetString().Should().Be("inProgress");
        problem.GetProperty("activity").GetProperty("waiting").GetProperty("code").GetString().Should().Be("machine", "the machine is still being qualified");
        missionId.Should().NotBeNullOrEmpty();
        _ = runner;
    }

    [Fact]
    public async Task The_factory_view_places_the_operation_in_its_workshop_in_front_of_the_machine_it_waits_for_and_is_read_by_a_person_only()
    {
        using var factory = new MachineFactory();
        _ = await StartProblemAsync(factory);
        using var person = await SignedIn(factory);
        using var stranger = factory.CreateClient();

        (await stranger.GetAsync("/api/v1/flow/board", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var board = await person.GetFromJsonAsync<JsonElement>("/api/v1/flow/board", Ct);

        board.GetProperty("places").EnumerateArray().Select(place => place.GetString()).Should().StartWith("queue").And.Contain("Staging").And.EndWith("out");
        var staging = board.GetProperty("workshops").EnumerateArray().Single(workshop => workshop.GetProperty("world").GetString() == "Staging");
        staging.GetProperty("equipment").EnumerateArray().Select(equipment => equipment.GetProperty("id").GetString()).Should().Contain("leipzig");
        staging.GetProperty("waiting").GetInt32().Should().Be(1, "the operation waits in front of the workshop for a machine");
        var operation = board.GetProperty("lots").EnumerateArray().SelectMany(lot => lot.GetProperty("operations").EnumerateArray()).Single(entry => entry.GetProperty("problemId").GetString() == "p-test");
        operation.GetProperty("place").GetString().Should().Be("Staging");
        operation.GetProperty("state").GetString().Should().Be("waitingMachine");
    }
}
