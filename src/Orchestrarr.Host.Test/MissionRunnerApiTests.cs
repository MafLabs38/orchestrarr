using NSubstitute;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

/// <summary>The routes of a runner of missions and the plan of the test bed: a problem is started through the conductor, and a runner with its token takes it, reports and hands the dossier over.</summary>
public sealed class MissionRunnerApiTests
{
    private const string Header = "X-Orchestrarr-Request";
    private static readonly string Token = new('m', 48);
    private static readonly string Head = new('d', 40);
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private sealed class SandboxlessFactory : AccountsApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Tasks:Runners:0:Name", "runner-staging");
            builder.UseSetting("Tasks:Runners:0:Token", Token);
        }
    }

    private sealed class SandboxFactory : AccountsApiFactory
    {
        /// <summary>When set, the controller answers with this text and the forge says that the pull request is green at the head of the mission.</summary>
        public string? ControllerSays { get; init; }

        /// <summary>With <see cref="ControllerSays"/>: whether the forge reads the pull request as green (default) or cannot be read at all.</summary>
        public bool ForgeReadable { get; init; } = true;

        /// <summary>False: the forge gives no answer (its quota, a failure on its side), which is not a pull request that is not there.</summary>
        public bool ForgeAnswers { get; init; } = true;

        /// <summary>The runner that the staging mandates name (default: the one whose token the tests hold).</summary>
        public string StagingRunner { get; init; } = "runner-staging";

        /// <summary>What the source of findings says of the dependencies (default: the control plane's own source, which says nothing here).</summary>
        public IDependencyFindings? Findings { get; init; }

        /// <summary>A clock that a test moves, when it needs time to pass.</summary>
        public Microsoft.Extensions.Time.Testing.FakeTimeProvider? Clock { get; init; }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            if (ControllerSays is { } says)
            {
                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<IAgentGateway>(new SaysGateway(says));
                    services.AddSingleton<IPullRequestFacts>(new FakeFacts(ForgeReadable ? new PullRequestFacts(Head, "base", false, ChecksState.Passing, ["package.json"], PathsComplete: true, BaseRef: "main", DefaultBranch: "main") : null, ForgeAnswers));
                });
            }
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IRepositoryFrames>(new FixedFrames());
                if (Findings is not null)
                {
                    services.AddSingleton(Findings);
                }
                if (Clock is not null)
                {
                    services.AddSingleton<TimeProvider>(Clock);
                }
            });
            builder.UseEnvironment("Development");
            builder.UseSetting("Missions:Sandbox", "true");
            builder.UseSetting("Missions:StagingRunner", StagingRunner);
            builder.UseSetting("Tasks:Runners:0:Name", "runner-staging");
            builder.UseSetting("Tasks:Runners:0:Token", Token);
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

    private static readonly object Hello = new { hello = new { name = "runner-staging", version = "1", kinds = new[] { "validatePullRequest" }, repositories = new[] { "example/*" }, delegations = Array.Empty<object>(), secondFactorRequired = false } };

    private static async Task<string> StartProblemAsync(AccountsApiFactory factory, LeadPlan? plan = null)
    {
        var approvals = factory.Services.GetRequiredService<PreparedApprovals>();
        var conductor = factory.Services.GetRequiredService<ProblemConductor>();
        var entry = new PlanEntry("p-test", "example/shop", "dependency-update", "Prove pull request #7", ["example/shop"], World.Release, new MissionBudget(30, 3, 50), new Validation("alice"), DateTimeOffset.UtcNow, 7, Head, Plan: plan);
        approvals.Prepare(entry, entry.Validation.By);
        var started = await conductor.StartAsync(entry, StagingDeclaration.DeclaredStaging, StagingRequirement.Dependencies, StagingState.BaselineProven, Ct);
        started.Ok.Should().BeTrue(started.Refusal);
        return started.Mission!.Id;
    }

    // ADR 0130: the flaws that are open as the try starts go with the mission, for a problem about dependency flaws only
    [Theory]
    [InlineData("DependencyAlert", null, true)]
    [InlineData("dependency-update", "DependencyAlert", true)]
    [InlineData("dependency-update", null, false)]
    public async Task A_staging_mission_about_dependency_flaws_is_claimed_with_the_flaws_that_are_open(string problemClass, string? memberKind, bool told)
    {
        var findings = Substitute.For<IDependencyFindings>();
        findings.ReadAsync("example/shop", Arg.Any<CancellationToken>()).Returns([new DependencyFinding("advisory", "tar", null, "8.2.2", "low", null, null)]);
        using var factory = new SandboxFactory { Findings = findings };
        IReadOnlyList<LotMember>? members = memberKind is null ? null : [new LotMember("row-1", null, null, "1 finding(s) of kind DependencyAlert", memberKind, 1), new LotMember("pr", 7, Head, "bump a")];
        var entry = new PlanEntry("p-test", "example/shop", problemClass, "Mend the flaws", ["example/shop"], World.Release, new MissionBudget(30, 3, 50), new Validation("alice"), DateTimeOffset.UtcNow, members is null ? 7 : null, members is null ? Head : null, Members: members);
        factory.Services.GetRequiredService<PreparedApprovals>().Prepare(entry, entry.Validation.By);
        var started = await factory.Services.GetRequiredService<ProblemConductor>().StartAsync(entry, StagingDeclaration.DeclaredStaging, StagingRequirement.Dependencies, StagingState.BaselineProven, Ct);
        started.Ok.Should().BeTrue(started.Refusal);
        using var runner = Runner(factory, Token);

        var claim = (await (await runner.PostAsJsonAsync("/api/v1/runner/missions/claim", Hello, Ct)).Content.ReadFromJsonAsync<MissionClaimResponse>(Ct))?.Mission;

        claim.Should().NotBeNull();
        if (told)
        {
            claim.OpenFindings.Should().ContainSingle().Which.Should().Contain("tar").And.Contain("fixed in 8.2.2");
        }
        else
        {
            claim.OpenFindings.Should().BeNull();
        }
    }

    [Fact]
    public async Task A_runner_tells_the_steps_of_its_work_and_the_dashboard_shows_the_one_that_runs_and_the_one_that_ended()
    {
        using var factory = new SandboxFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        _ = await runner.PostAsJsonAsync("/api/v1/runner/missions/claim", Hello, Ct);
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/steps", new { step = "fetch", state = "begin" }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/steps", new { step = "fetch", state = "end", outcome = "done" }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/steps", new { step = "agent", state = "begin" }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        using var person = await SignedIn(factory);
        var report = await person.GetFromJsonAsync<JsonElement>("/api/v1/metrics/steps?hours=1", Ct);
        report.GetProperty("steps").EnumerateArray().Select(stat => (stat.GetProperty("step").GetString(), stat.GetProperty("world").GetString(), stat.GetProperty("count").GetInt32())).Should().Contain(("fetch", "Staging", 1));
        report.GetProperty("running").EnumerateArray().Select(step => (step.GetProperty("step").GetString(), step.GetProperty("problemId").GetString())).Should().Contain(("agent", "p-test"));
        report.GetProperty("series").GetArrayLength().Should().Be(24);
    }

    // ADR 0105: work that runs beyond its target is told in the status that the bell reads, while it runs
    [Fact]
    public async Task A_step_that_runs_beyond_its_target_is_told_in_the_status_and_one_within_it_is_not()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        using var factory = new SandboxFactory { Clock = clock };
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        _ = await runner.PostAsJsonAsync("/api/v1/runner/missions/claim", Hello, Ct);
        _ = await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct);
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/steps", new { step = "agent", state = "begin" }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        using var person = await SignedIn(factory);

        Overruns(await person.GetFromJsonAsync<JsonElement>("/api/v1/system/status", Ct)).Should().BeEmpty();
        // Within the budget of the mission (30 minutes), beyond the target of the agent's step (25)
        clock.Advance(TimeSpan.FromMinutes(26));

        Overruns(await person.GetFromJsonAsync<JsonElement>("/api/v1/system/status", Ct)).Should().Contain(("agent", "p-test", 25 * 60d));
    }

    [Fact]
    public async Task A_problem_is_held_to_the_target_that_its_lead_gave_it()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        using var factory = new SandboxFactory { Clock = clock };
        _ = await StartProblemAsync(factory, new LeadPlan([new PlannedStep(World.Staging, "Prove it")], Complex: false, ComplexReason: null, ["a patch"], TargetMinutes: 5));
        using var person = await SignedIn(factory);

        clock.Advance(TimeSpan.FromMinutes(6));

        Overruns(await person.GetFromJsonAsync<JsonElement>("/api/v1/system/status", Ct)).Should().Contain(("cycle", "p-test", 5 * 60d), "the lead's 5 minutes, not the default 45");
    }

    private static List<(string?, string?, double)> Overruns(JsonElement status) =>
        [.. status.GetProperty("overruns").EnumerateArray().Select(overrun => (overrun.GetProperty("step").GetString(), overrun.GetProperty("problemId").GetString(), overrun.GetProperty("targetSeconds").GetDouble()))];

    [Fact]
    public async Task A_step_left_open_when_the_mission_is_handed_over_is_no_step_in_progress_and_a_later_step_is_not_taken()
    {
        using var factory = new SandboxFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        _ = await runner.PostAsJsonAsync("/api/v1/runner/missions/claim", Hello, Ct);
        _ = await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct);
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/steps", new { step = "agent", state = "begin" }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        var dossier = new { claim = "It builds and passes", whatChangedAndWhy = "One file", evidenceDigests = new[] { "build:exit=0" }, openPoints = Array.Empty<string>(), complex = false, commit = Head };
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/handover", dossier, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/steps", new { step = "agent", state = "end" }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var person = await SignedIn(factory);
        var report = await person.GetFromJsonAsync<JsonElement>("/api/v1/metrics/steps?hours=1", Ct);
        report.GetProperty("running").EnumerateArray().Select(step => step.GetProperty("step").GetString()).Should().NotContain("agent");
    }

    [Fact]
    public async Task The_dashboard_is_read_again_as_soon_as_something_was_said_to_change_and_is_not_between_two_changes()
    {
        using var factory = new SandboxFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        _ = await runner.PostAsJsonAsync("/api/v1/runner/missions/claim", Hello, Ct);
        _ = await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct);
        using var person = await SignedIn(factory);
        var first = await person.GetStringAsync("/api/v1/metrics/steps?hours=1", Ct);
        (await person.GetStringAsync("/api/v1/metrics/steps?hours=1", Ct)).Should().Be(first, "nothing changed in between: one read answers both");

        _ = await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/steps", new { step = "fetch", state = "begin" }, Ct);

        (await person.GetStringAsync("/api/v1/metrics/steps?hours=1", Ct)).Should().Contain("\"step\":\"fetch\"", "a step that begins is a change: the next read sees it");
    }

    [Theory]
    [InlineData("nonsense", "begin")]
    [InlineData("fetch", "pause")]
    [InlineData("work", "begin")]
    public async Task A_step_that_is_not_one_of_the_runner_steps_or_a_state_that_is_not_begin_or_end_is_refused(string step, string state)
    {
        using var factory = new SandboxFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        _ = await runner.PostAsJsonAsync("/api/v1/runner/missions/claim", Hello, Ct);

        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/steps", new { step, state }, Ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_step_of_a_mission_that_is_not_the_runners_or_is_handed_over_is_not_taken_and_the_dashboard_needs_a_sign_in()
    {
        using var factory = new SandboxFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        _ = await runner.PostAsJsonAsync("/api/v1/runner/missions/claim", Hello, Ct);
        (await runner.PostAsJsonAsync("/api/v1/runner/missions/unknown/steps", new { step = "fetch", state = "begin" }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var stranger = Runner(factory, new string('x', 48));
        (await stranger.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/steps", new { step = "fetch", state = "begin" }, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var anonymous = factory.CreateClient();
        (await anonymous.GetAsync("/api/v1/metrics/steps", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_runner_takes_its_mission_says_it_started_reports_and_hands_the_dossier_over()
    {
        using var factory = new SandboxFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);

        var claim = await (await runner.PostAsJsonAsync("/api/v1/runner/missions/claim", Hello, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);

        var mission = claim.GetProperty("mission");
        mission.GetProperty("missionId").GetString().Should().Be(missionId);
        mission.GetProperty("repository").GetString().Should().Be("example/shop");
        mission.GetProperty("pullRequest").GetInt32().Should().Be(7);
        mission.GetProperty("headSha").GetString().Should().Be(Head);
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/progress", new { line = "Building in a container" }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        var dossier = new { claim = "It builds and passes", whatChangedAndWhy = "One file", evidenceDigests = new[] { "build:exit=0" }, openPoints = Array.Empty<string>(), complex = false, commit = Head };
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/handover", dossier, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        using var person = await SignedIn(factory);
        var view = await person.GetFromJsonAsync<JsonElement>($"/api/v1/missions/{missionId}", Ct);
        view.GetProperty("state").GetString().Should().Be("HandingOver");
        view.GetProperty("dossier").GetProperty("claim").GetString().Should().Be("It builds and passes");
        view.GetProperty("progress").EnumerateArray().Select(line => line.GetString() ?? string.Empty).Should().Contain(line => line.EndsWith("Building in a container", StringComparison.Ordinal));
        (await (await runner.PostAsJsonAsync("/api/v1/runner/missions/claim", Hello, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("mission").ValueKind.Should().Be(JsonValueKind.Null, "a mission that is handed over is not offered again");
    }

    [Fact]
    public async Task When_a_mission_is_handed_over_the_controller_reads_it_and_the_conductor_issues_the_mandate_of_the_next_world()
    {
        using var factory = new SandboxFactory { ControllerSays = """{"decision":"grant","reasons":["the evidence supports the claim"],"remarks":""}""" };
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).EnsureSuccessStatusCode();
        var dossier = new { claim = "It builds and passes", whatChangedAndWhy = "One file", evidenceDigests = new[] { "build:exit=0" }, openPoints = Array.Empty<string>(), complex = false, commit = Head };
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/handover", dossier, Ct)).EnsureSuccessStatusCode();

        using var person = await SignedIn(factory);
        JsonElement missions = default;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            missions = await person.GetFromJsonAsync<JsonElement>("/api/v1/missions", Ct);
            if (missions.EnumerateArray().Any(mission => mission.GetProperty("world").GetString() == "Git"))
            {
                break;
            }
            await Task.Delay(500, Ct);
        }

        var staging = missions.EnumerateArray().Single(mission => mission.GetProperty("world").GetString() == "Staging");
        staging.GetProperty("state").GetString().Should().Be("Accepted");
        staging.GetProperty("progress").EnumerateArray().Select(line => line.GetString() ?? string.Empty).Should().Contain(line => line.Contains("the controller decided: Grant", StringComparison.Ordinal));
        var git = missions.EnumerateArray().Single(mission => mission.GetProperty("world").GetString() == "Git");
        git.GetProperty("mandate").GetProperty("acts").EnumerateArray().Select(act => act.GetString()).Should().Contain("MergePullRequest");
    }

    [Fact]
    public async Task A_runner_with_the_wrong_token_or_for_a_mission_that_is_not_its_own_gets_nothing()
    {
        using var factory = new SandboxFactory();
        await StartProblemAsync(factory);
        using var stranger = Runner(factory, new string('x', 48));
        using var runner = Runner(factory, Token);

        (await stranger.PostAsJsonAsync("/api/v1/runner/missions/claim", Hello, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await runner.PostAsync("/api/v1/runner/missions/unknown/started", null, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await runner.PostAsJsonAsync("/api/v1/runner/missions/unknown/progress", new { line = "x" }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await runner.PostAsJsonAsync("/api/v1/runner/missions/unknown/handover", new { claim = "x", whatChangedAndWhy = "y" }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_runner_that_the_mandate_does_not_name_is_offered_nothing_and_cannot_touch_the_mission()
    {
        using var factory = new SandboxFactory { StagingRunner = "another-runner" };
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);

        (await (await runner.PostAsJsonAsync("/api/v1/runner/missions/claim", Hello, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("mission").ValueKind.Should().Be(JsonValueKind.Null);
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/progress", new { line = "x" }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/handover", new { claim = "x", whatChangedAndWhy = "y" }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_mission_of_another_world_is_not_offered_and_a_line_is_not_taken_after_the_handover()
    {
        using var factory = new SandboxFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);

        (await (await runner.PostAsJsonAsync("/api/v1/runner/missions/claim?world=Git", Hello, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("mission").ValueKind.Should().Be(JsonValueKind.Null, "the mission is of the staging world");
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).EnsureSuccessStatusCode();
        var dossier = new { claim = "c", whatChangedAndWhy = "w", evidenceDigests = new[] { "d" }, openPoints = Array.Empty<string>(), complex = false, commit = Head };
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/handover", dossier, Ct)).EnsureSuccessStatusCode();

        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/progress", new { line = "late" }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_dossier_is_kept_within_bounds_whatever_the_runner_sends()
    {
        using var factory = new SandboxFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).EnsureSuccessStatusCode();
        var dossier = new { claim = "c", whatChangedAndWhy = "w", evidenceDigests = Enumerable.Repeat(new string('x', 5000), 50).ToArray(), openPoints = Array.Empty<string>(), complex = false, commit = Head };
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/handover", dossier, Ct)).EnsureSuccessStatusCode();

        using var person = await SignedIn(factory);
        var view = await person.GetFromJsonAsync<JsonElement>($"/api/v1/missions/{missionId}", Ct);

        view.GetProperty("dossier").GetProperty("claim").GetString().Should().Be("c");
        factory.Services.GetRequiredService<IDossierStore>().Get(missionId)!.EvidenceDigests.Should().HaveCount(Orchestrarr.Host.Missions.MissionRunnerEndpoints.MaxListed).And.OnlyContain(digest => digest.Length == 2000);
    }

    [Fact]
    public async Task A_dossier_keeps_the_whole_account_of_the_agent_and_never_a_value_shaped_like_a_credential()
    {
        using var factory = new SandboxFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).EnsureSuccessStatusCode();
        var account = $"the env showed ghp_bbbbbbbbbbbbbbbbbbbbbbbb " + new string('w', 5000);
        var dossier = new { claim = "c", whatChangedAndWhy = account, evidenceDigests = new[] { $"agent:said=ghp_bbbbbbbbbbbbbbbbbbbbbbbb" }, openPoints = Array.Empty<string>(), complex = false, commit = Head };
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/handover", dossier, Ct)).EnsureSuccessStatusCode();

        var kept = factory.Services.GetRequiredService<IDossierStore>().Get(missionId)!;
        kept.WhatChangedAndWhy.Should().HaveLength(4000, "a text field is kept up to the bound that the controller reads").And.NotContain("ghp_bbbbbbbbbbbbbbbbbbbbbbbb").And.Contain("***");
        kept.EvidenceDigests.Should().ContainSingle().Which.Should().NotContain("ghp_bbbbbbbbbbbbbbbbbbbbbbbb");
    }

    [Fact]
    public async Task What_an_agent_found_beside_its_task_is_kept_to_five_lines_that_are_not_blank_and_told_to_the_bell_as_it_comes()
    {
        using var factory = new SandboxFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).EnsureSuccessStatusCode();
        var findings = new[] { "  ", "one", "two", "three", "four", "five", "six", "seven" };
        var dossier = new { claim = "c", whatChangedAndWhy = "w", evidenceDigests = new[] { "d" }, openPoints = Array.Empty<string>(), complex = false, commit = Head, findings };
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/handover", dossier, Ct)).EnsureSuccessStatusCode();

        factory.Services.GetRequiredService<IDossierStore>().Get(missionId)!.Findings.Should().Equal("one", "two", "three", "four", "five");
        using var person = await SignedIn(factory);
        var status = await person.GetFromJsonAsync<JsonElement>("/api/v1/system/status", Ct);
        status.GetProperty("agentFindings").EnumerateArray().Select(notice => notice.GetProperty("text").GetString()).Should().BeEquivalentTo("one", "two", "three", "four", "five");
    }

    [Fact]
    public async Task A_controller_that_cannot_answer_is_never_a_grant_and_is_not_asked_again_at_once()
    {
        using var factory = new SandboxFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).EnsureSuccessStatusCode();
        var dossier = new { claim = "c", whatChangedAndWhy = "w", evidenceDigests = new[] { "d" }, openPoints = Array.Empty<string>(), complex = false, commit = Head };
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/handover", dossier, Ct)).EnsureSuccessStatusCode();
        var driver = factory.Services.GetServices<IHostedService>().OfType<MissionDriver>().Single();

        await driver.PassAsync(Ct);
        var asked = factory.Services.GetRequiredService<MissionProgress>().Lines(missionId).Count(line => line.Contains("reads the dossier", StringComparison.Ordinal));
        await driver.PassAsync(Ct);

        asked.Should().Be(1);
        factory.Services.GetRequiredService<MissionProgress>().Lines(missionId).Count(line => line.Contains("reads the dossier", StringComparison.Ordinal)).Should().Be(1, "it is asked again after a while, not at every pass");
        factory.Services.GetRequiredService<MissionProgress>().Lines(missionId).Should().Contain(line => line.Contains("gave no decision", StringComparison.Ordinal));
        using var person = await SignedIn(factory);
        var missions = await person.GetFromJsonAsync<JsonElement>("/api/v1/missions", Ct);
        missions.GetArrayLength().Should().Be(1, "no mandate of the next world without an answer");
        missions[0].GetProperty("state").GetString().Should().Be("HandingOver");
    }

    [Fact]
    public async Task A_mission_that_waits_for_its_runner_behind_two_hundred_newer_ones_is_still_offered()
    {
        // The pickup of a runner looked among the newest 200 missions: a mission made when its problem started, then waiting for a machine, was never offered on a long list
        using var factory = new SandboxFactory();
        var missionId = await StartProblemAsync(factory);
        var store = factory.Services.GetRequiredService<IMissionStore>();
        for (var index = 0; index < 250; index++)
        {
            store.Save(new Mission($"newer-{index}", $"p-newer-{index}", "shop", World.Staging, "o", new MissionFrame(["example/shop"], [], ""), new MissionBudget(1, 1, 1), MissionState.Ended));
        }
        store.Recent(200).Select(mission => mission.Id).Should().NotContain(missionId);
        using var runner = Runner(factory, Token);

        var claim = await (await runner.PostAsJsonAsync("/api/v1/runner/missions/claim", Hello, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);

        claim.GetProperty("mission").GetProperty("missionId").GetString().Should().Be(missionId);
    }

    [Fact]
    public async Task A_mission_that_hands_over_behind_a_hundred_newer_ones_is_still_read_by_the_controller()
    {
        // A long list: the mission was made when its problem started, waited hours for a machine, and hands over when a hundred newer missions exist (the controller never read it, and the problem stood still)
        using var factory = new SandboxFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).EnsureSuccessStatusCode();
        var dossier = new { claim = "c", whatChangedAndWhy = "w", evidenceDigests = new[] { "d" }, openPoints = Array.Empty<string>(), complex = false, commit = Head };
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/handover", dossier, Ct)).EnsureSuccessStatusCode();
        var store = factory.Services.GetRequiredService<IMissionStore>();
        for (var index = 0; index < 150; index++)
        {
            store.Save(new Mission($"newer-{index}", $"p-newer-{index}", "shop", World.Staging, "o", new MissionFrame(["example/shop"], [], ""), new MissionBudget(1, 1, 1), MissionState.Ended));
        }
        store.Recent(100).Select(mission => mission.Id).Should().NotContain(missionId);
        var driver = factory.Services.GetServices<IHostedService>().OfType<MissionDriver>().Single();

        await driver.PassAsync(Ct);

        factory.Services.GetRequiredService<MissionProgress>().Lines(missionId).Should().Contain(line => line.Contains("reads the dossier", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_dossier_that_says_the_infrastructure_failed_is_not_judged_and_the_mission_is_offered_again_only_later()
    {
        // ADR 0110: the controller is never asked, no attempt is used, and the runner is not handed the mission again at once
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        using var factory = new SandboxFactory { Clock = clock, ControllerSays = """{"decision":"send-back","reasons":["nothing was done"],"remarks":"do it"}""" };
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).EnsureSuccessStatusCode();
        var dossier = new { claim = "Nothing was done", whatChangedAndWhy = "the forge made no credential now", evidenceDigests = new[] { MissionEvidence.InfrastructureCredential }, openPoints = Array.Empty<string>(), complex = true, complexReason = "nothing" };
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/handover", dossier, Ct)).EnsureSuccessStatusCode();
        var driver = factory.Services.GetServices<IHostedService>().OfType<MissionDriver>().Single();

        await driver.PassAsync(Ct);

        factory.Services.GetRequiredService<MissionProgress>().Lines(missionId).Should().NotContain(line => line.Contains("reads the dossier", StringComparison.Ordinal));
        var mission = factory.Services.GetRequiredService<IMissionStore>().Get(missionId)!;
        (mission.State, mission.SendBacks, mission.InfrastructureRetries).Should().Be((MissionState.Running, 0, 1));
        (await ClaimedAsync(runner)).Should().BeNull("the mission is not taken up again before its time");
        clock.Advance(TimeSpan.FromMinutes(2));
        var again = await ClaimedAsync(runner);
        again!.MissionId.Should().Be(missionId);
        again.AfterFault.Should().BeTrue();
    }

    [Fact]
    public async Task A_marker_of_the_infrastructure_beside_work_is_not_taken_for_a_fault_and_the_controller_judges_the_dossier()
    {
        // The marker is a claim: it counts only on a dossier that carries no work. One that names a commit is judged like any other
        using var factory = new SandboxFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).EnsureSuccessStatusCode();
        var dossier = new { claim = "c", whatChangedAndWhy = "w", evidenceDigests = new[] { "d", MissionEvidence.InfrastructureMachine }, openPoints = Array.Empty<string>(), complex = false, commit = Head };
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/handover", dossier, Ct)).EnsureSuccessStatusCode();
        var driver = factory.Services.GetServices<IHostedService>().OfType<MissionDriver>().Single();

        await driver.PassAsync(Ct);

        factory.Services.GetRequiredService<MissionProgress>().Lines(missionId).Should().Contain(line => line.Contains("reads the dossier", StringComparison.Ordinal));
        factory.Services.GetRequiredService<IMissionStore>().Get(missionId)!.InfrastructureRetries.Should().Be(0);
    }

    [Fact]
    public async Task A_marker_of_the_infrastructure_beside_a_refusal_marker_is_not_taken_for_a_fault()
    {
        // A conflict ends the problem at once (ADR 0049): a marker of the infrastructure beside it changes nothing to that
        using var factory = new SandboxFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).EnsureSuccessStatusCode();
        var dossier = new { claim = "c", whatChangedAndWhy = "w", evidenceDigests = new[] { MissionEvidence.RefusedConflict, MissionEvidence.InfrastructureFetch }, openPoints = Array.Empty<string>(), complex = true, complexReason = "r" };
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/handover", dossier, Ct)).EnsureSuccessStatusCode();
        var driver = factory.Services.GetServices<IHostedService>().OfType<MissionDriver>().Single();

        await driver.PassAsync(Ct);

        var mission = factory.Services.GetRequiredService<IMissionStore>().Get(missionId)!;
        (mission.State, mission.InfrastructureRetries).Should().Be((MissionState.Ended, 0));
    }

    private static async Task<ClaimedMission?> ClaimedAsync(HttpClient runner) =>
        (await (await runner.PostAsJsonAsync("/api/v1/runner/missions/claim", Hello, Ct)).Content.ReadFromJsonAsync<MissionClaimResponse>(Ct))?.Mission;

    [Fact]
    public async Task A_grant_that_the_facts_do_not_support_ends_the_mission_and_the_controller_is_not_asked_again()
    {
        using var factory = new SandboxFactory { ControllerSays = """{"decision":"grant","reasons":["fine"],"remarks":""}""", ForgeReadable = false };
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).EnsureSuccessStatusCode();
        var dossier = new { claim = "c", whatChangedAndWhy = "w", evidenceDigests = new[] { "d" }, openPoints = Array.Empty<string>(), complex = false, commit = Head };
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/handover", dossier, Ct)).EnsureSuccessStatusCode();
        var driver = factory.Services.GetServices<IHostedService>().OfType<MissionDriver>().Single();
        var progress = factory.Services.GetRequiredService<MissionProgress>();

        await driver.PassAsync(Ct);
        await driver.PassAsync(Ct);
        await driver.PassAsync(Ct);

        progress.Lines(missionId).Count(line => line.Contains("reads the dossier", StringComparison.Ordinal)).Should().Be(1, "the controller is not called again for a mission that has moved");
        progress.Lines(missionId).Should().Contain(line => line.Contains("Staging Ended", StringComparison.Ordinal), "a forge that cannot be read is not a green: the conductor ends the mission whatever the controller said");
    }

    [Fact]
    public async Task A_grant_while_the_forge_cannot_be_read_grants_nothing_and_waits_and_the_controller_is_not_asked_again()
    {
        using var factory = new SandboxFactory { ControllerSays = """{"decision":"grant","reasons":["fine"],"remarks":""}""", ForgeReadable = false, ForgeAnswers = false };
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).EnsureSuccessStatusCode();
        var dossier = new { claim = "c", whatChangedAndWhy = "w", evidenceDigests = new[] { "d" }, openPoints = Array.Empty<string>(), complex = false, commit = Head };
        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/handover", dossier, Ct)).EnsureSuccessStatusCode();
        var driver = factory.Services.GetServices<IHostedService>().OfType<MissionDriver>().Single();
        var progress = factory.Services.GetRequiredService<MissionProgress>();

        await driver.PassAsync(Ct);
        await driver.PassAsync(Ct);
        await driver.PassAsync(Ct);

        progress.Lines(missionId).Count(line => line.Contains("reads the dossier", StringComparison.Ordinal)).Should().Be(1, "the controller is not called again for a mission that has moved");
        progress.Lines(missionId).Should().Contain(line => line.Contains("the grant waits", StringComparison.Ordinal), "a forge that cannot be read is not a green: nothing is granted, and nothing is judged either");
        progress.Lines(missionId).Should().NotContain(line => line.Contains("Staging Ended", StringComparison.Ordinal));
        var mission = factory.Services.GetRequiredService<IMissionStore>().Get(missionId)!;
        mission.State.Should().Be(MissionState.HandingOver);
        mission.World.Should().Be(World.Staging);
    }

    [Fact]
    public async Task A_handover_without_a_claim_is_refused()
    {
        using var factory = new SandboxFactory();
        var missionId = await StartProblemAsync(factory);
        using var runner = Runner(factory, Token);
        (await runner.PostAsync($"/api/v1/runner/missions/{missionId}/started", null, Ct)).EnsureSuccessStatusCode();

        (await runner.PostAsJsonAsync($"/api/v1/runner/missions/{missionId}/handover", new { claim = " ", whatChangedAndWhy = "y" }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_claim_makes_the_runner_known_so_that_the_table_offers_what_it_accepts()
    {
        using var factory = new SandboxFactory();
        using var runner = Runner(factory, Token);
        (await runner.PostAsJsonAsync("/api/v1/runner/missions/claim", Hello, Ct)).EnsureSuccessStatusCode();

        using var person = await SignedIn(factory);
        var status = await person.GetFromJsonAsync<JsonElement>("/api/v1/system/status", Ct);
        status.ToString().Should().Contain("runner-staging");
    }

    [Fact]
    public async Task The_plan_is_available_only_where_the_test_bed_approvals_are_wired()
    {
        using var sandbox = new SandboxFactory();
        using var plain = new AccountsApiFactory();
        using var inSandbox = await SignedIn(sandbox);
        using var inPlain = await SignedIn(plain);

        (await inSandbox.GetFromJsonAsync<JsonElement>("/api/v1/plan", Ct)).GetProperty("available").GetBoolean().Should().BeTrue();
        (await inPlain.GetFromJsonAsync<JsonElement>("/api/v1/plan", Ct)).GetProperty("available").GetBoolean().Should().BeFalse();
        (await inPlain.PostAsJsonAsync("/api/v1/plan/validate", new { rows = Array.Empty<object>() }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotImplemented);
    }

    [Fact]
    public async Task A_row_that_is_not_in_the_table_is_not_started()
    {
        using var factory = new SandboxFactory();
        using var person = await SignedIn(factory);

        var response = await person.PostAsJsonAsync("/api/v1/plan/validate", new { rows = new[] { new { id = "pr:example/shop#99", headSha = Head } } }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var problem = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("problems")[0];
        problem.GetProperty("refusal").GetString().Should().Be("theTableChanged");
        problem.GetProperty("missionId").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void The_test_bed_sources_are_refused_outside_a_development_host()
    {
        var configuration = new ConfigurationBuilder().Build();

        var attempt = () => new ServiceCollection().AddSandboxMissions(configuration, isDevelopment: false);

        attempt.Should().Throw<InvalidOperationException>().WithMessage("*development host only*");
    }

    [Theory]
    [InlineData(Orchestrarr.Core.Decisions.Ceiling.Production, World.Release)]
    [InlineData(Orchestrarr.Core.Decisions.Ceiling.MergeIntoDevelop, World.Git)]
    [InlineData(Orchestrarr.Core.Decisions.Ceiling.Qualification, World.Staging)]
    public void The_plan_goes_no_further_than_the_row_showed_so_the_cap_of_a_kind_that_the_row_carries_reaches_the_plan(Orchestrarr.Core.Decisions.Ceiling shown, World expected)
    {
        // An exposed secret and a pipeline that is created are capped at the merge on the row, once (MissionCeilings); the plan reads the row, so a release ticked for them never reaches the certificate
        PlanEndpoints.CeilingOf(new ValidatedRow("id", Head), shown).Should().Be(expected);
    }

    [Fact]
    public void A_stop_before_production_that_the_operator_ticked_narrows_what_the_row_asks_for()
    {
        PlanEndpoints.CeilingOf(new ValidatedRow("pr:example/shop#1", Head)).Should().Be(World.Release);
        PlanEndpoints.CeilingOf(new ValidatedRow("pr:example/shop#1", Head, StopBeforeProduction: true)).Should().Be(World.Git, "the plan keeps what the operator chose, and never widens it");
        var row = new ValidatedRow("pr:example/shop#1", Head);
        PlanEndpoints.CeilingOf(row, Orchestrarr.Core.Decisions.Ceiling.Production).Should().Be(World.Release);
        PlanEndpoints.CeilingOf(row, Orchestrarr.Core.Decisions.Ceiling.MergeIntoDevelop).Should().Be(World.Git, "a row shown as a merge has an approval that does not reach the release, whatever the grant becomes while it waits");
        PlanEndpoints.CeilingOf(row, Orchestrarr.Core.Decisions.Ceiling.Qualification).Should().Be(World.Staging);
        PlanEndpoints.CeilingOf(row, Orchestrarr.Core.Decisions.Ceiling.Production, earlier: World.Git).Should().Be(World.Git, "validating again never widens what an earlier run was allowed to reach");
        PlanEndpoints.CeilingOf(new ValidatedRow("pr:example/shop#1", Head, StopBeforeProduction: true), Orchestrarr.Core.Decisions.Ceiling.Production, earlier: World.Release).Should().Be(World.Git);
    }

    [Fact]
    public void An_earlier_stop_at_the_staging_world_was_the_tables_and_a_raised_grant_is_followed()
    {
        var row = new ValidatedRow("finding:example/shop:DependencyAlerts", string.Empty);
        PlanEndpoints.CeilingOf(row, Orchestrarr.Core.Decisions.Ceiling.Production, earlier: World.Staging).Should().Be(World.Release, "a person never narrows to the staging world: the grant was lower then, and the table is read again");
        PlanEndpoints.CeilingOf(row, Orchestrarr.Core.Decisions.Ceiling.Qualification, earlier: World.Staging).Should().Be(World.Staging, "the table still says staging");
        PlanEndpoints.CeilingOf(new ValidatedRow("finding:example/shop:DependencyAlerts", string.Empty, StopBeforeProduction: true), Orchestrarr.Core.Decisions.Ceiling.Production, earlier: World.Staging).Should().Be(World.Git, "what the person ticks now still counts");
    }

    [Fact]
    public void One_selection_of_several_rows_gets_an_approval_for_each_by_the_account_that_validated()
    {
        using var factory = new SandboxFactory();
        var approvals = factory.Services.GetRequiredService<PreparedApprovals>();
        static PlanEntry Entry(string id) => new(id, "example/shop", "dependency-update", "x", ["example/shop"], World.Release, new MissionBudget(30, 3, 50), new Validation("alice"), DateTimeOffset.UtcNow, 7, Head);

        approvals.Prepare(Entry("p-a"), "alice");
        approvals.Prepare(Entry("p-b"), "alice");
        approvals.Prepare(Entry("p-c"), "alice");

        approvals.For(Entry("p-a"))!.Approver.Should().Be("alice");
        approvals.For(Entry("p-c")).Should().NotBeNull();
    }

    [Fact]
    public async Task The_plan_needs_a_session_and_the_header_of_a_write()
    {
        using var factory = new SandboxFactory();
        using var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Add(Header, "test");
        using var person = await SignedIn(factory);
        using var noHeader = await SignedIn(factory);
        noHeader.DefaultRequestHeaders.Remove(Header);

        (await anonymous.PostAsJsonAsync("/api/v1/plan/validate", new { rows = Array.Empty<object>() }, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await noHeader.PostAsJsonAsync("/api/v1/plan/validate", new { rows = Array.Empty<object>() }, Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        // no cap on the size of a selection: a long list is validated whole (rows the table does not know are refused one by one, "theTableChanged")
        var many = Enumerable.Range(0, 450).Select(n => new { id = $"pr:example/shop#{n}", headSha = Head }).ToArray();
        (await person.PostAsJsonAsync("/api/v1/plan/validate", new { rows = many }, Ct)).StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task The_routes_of_the_runners_of_missions_are_not_there_without_the_sandbox()
    {
        using var factory = new SandboxlessFactory();
        using var runner = Runner(factory, Token);

        (await runner.PostAsJsonAsync("/api/v1/runner/missions/claim", Hello, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "an unknown route needs a session like every other");
        (await runner.GetAsync("/api/v1/runner/stop", Ct)).StatusCode.Should().Be(HttpStatusCode.OK, "the runner of tasks is not affected");
    }

    [Fact]
    public void The_lines_of_a_mission_are_bounded_in_length_in_number_and_in_missions_kept()
    {
        var progress = new MissionProgress(TimeProvider.System);

        progress.Add("m-long", new string('x', 5000));
        for (var line = 0; line < 400; line++)
        {
            progress.Add("m-many", $"line {line}");
        }
        for (var mission = 0; mission < 250; mission++)
        {
            progress.Add($"m-{mission}", "hello");
        }

        progress.Lines("m-long").Should().BeEmpty("the oldest missions are forgotten first");
        progress.Lines("m-249").Should().ContainSingle();
        progress.Lines("m-0").Should().BeEmpty();
        var many = new MissionProgress(TimeProvider.System);
        for (var line = 0; line < 400; line++)
        {
            many.Add("m", $"line {line}");
        }
        many.Lines("m").Should().HaveCount(300).And.ContainSingle(entry => entry.EndsWith("line 399", StringComparison.Ordinal));
        var one = new MissionProgress(TimeProvider.System);
        one.Add("m", new string('x', 5000));
        one.Lines("m").Single().Length.Should().BeLessThan(520);
    }

    [Fact]
    public async Task The_facts_of_a_pull_request_come_from_the_forge_and_the_frame_that_is_declared_holds()
    {
        var problems = new InMemoryProblemStore();
        var entry = new PlanEntry("p-1", "example/shop", "dependency-update", "x", ["example/shop"], World.Release, new MissionBudget(30, 3, 50), new Validation("alice"), DateTimeOffset.UtcNow, 7, Head);
        problems.Save(new ProblemRun("p-1", "example/shop", ProblemState.InProgress, DateTimeOffset.UtcNow, entry, World.Git, true, null!));
        var forge = new FakeFacts(new PullRequestFacts(Head, "base", false, ChecksState.Passing, ["package.json", ".github/workflows/ci.yml"], PathsComplete: true, BaseRef: "main", DefaultBranch: "main"));
        var facts = new SandboxFacts(problems, forge, new InMemoryMissionStore(), new InMemoryDossierStore(), frames: new FrameReadings(new FixedFrames(), new EmptyApplicationCatalog()));
        var dossier = new Dossier("m1", "claim", "why", [], [], false, null, new string('e', 40));

        var seen = await facts.FactsAsync(new FactsQuery("p-1", "m1", World.Staging, new MissionFrame(["example/shop"], [], "place"), dossier, null), Ct);

        seen.CiGreenOnExactCommit.Should().BeTrue();
        seen.WorkerClaimMatchesFacts.Should().BeFalse("the dossier names another commit than the head of the pull request");
        seen.HeadCommit.Should().Be(Head);
        seen.MergeMayDeploy.Should().BeNull("the frame of the merge is not read for the staging world");
        (await facts.FactsAsync(new FactsQuery("p-1", "m1", World.Git, new MissionFrame(["example/shop"], [], "place"), dossier, null), Ct)).MergeMayDeploy.Should().BeFalse();

        var unclaimed = await facts.FactsAsync(new FactsQuery("p-1", "m1", World.Staging, new MissionFrame(["example/shop"], [], "place"), dossier with { Commit = null }, null), Ct);
        unclaimed.WorkerClaimMatchesFacts.Should().BeFalse("a dossier that names no commit does not match the head, it fails the check");

        var unknown = await facts.FactsAsync(new FactsQuery("nobody", null, World.Staging, new MissionFrame([], [], "place"), null, null), Ct);
        unknown.BudgetAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task The_frame_of_the_merge_is_read_from_the_forge_with_what_the_description_declares_even_before_the_problem_is_stored()
    {
        var read = new FixedFrames(new RepositoryFrame(true, null, ["the workflow .github/workflows/release.yml runs on a push to main and publishes"]));
        var catalog = ApplicationCatalog.Parse("""{ "applications": [ { "id": "repository:example/shop", "kind": "own", "source": "example/shop", "promote": { "mergeDeploys": false } } ] }""");
        var facts = new SandboxFacts(new InMemoryProblemStore(), new FakeFacts(null), new InMemoryMissionStore(), new InMemoryDossierStore(), frames: new FrameReadings(read, catalog));

        // The admission of a problem that is not stored yet: the repository is the one its frame names
        var seen = await facts.FactsAsync(new FactsQuery("p-new", null, World.Git, new MissionFrame(["example/shop"], [], "start"), null, null, ChangeHead: Head), Ct);

        seen.MergeMayDeploy.Should().BeTrue("a workflow that publishes on a merge raises the answer, whatever the description declares");
        seen.FrameReasons.Should().ContainSingle().Which.Should().Contain("release.yml", "what decided travels with the facts");
        read.Read.Should().Equal([("example/shop", true, Head)], "the head that the plan entry names is the change whose workflows are read too");
    }

    [Fact]
    public async Task A_line_that_Flux_rewrites_in_the_repository_raises_a_declared_frame()
    {
        var managed = new CodeLocation("example/shop", "apps/shop.yaml", 7, VersionForm.ImageLine, ImageReference.Parse("nginx:1.27")!, Managed: "Flux");
        var readings = new FrameReadings(new FixedFrames(), new EmptyApplicationCatalog(), () => new CodeView(true, [managed], ["example/shop"]));

        var frame = await readings.ReadAsync("example/shop", null, Ct);

        frame.MergeMayDeploy.Should().BeTrue("a GitOps controller watches a repository whose lines it rewrites, whatever is declared");
        frame.Reasons.Should().Contain(reason => reason.Contains("apps/shop.yaml") && reason.Contains("Flux"));
        (await readings.ReadAsync("example/other", null, Ct)).MergeMayDeploy.Should().BeFalse();
        var unread = new FrameReadings(new FixedFrames(), new EmptyApplicationCatalog(), () => new CodeView(false, [], ["example/shop"]));
        (await unread.ReadAsync("example/shop", null, Ct)).MergeMayDeploy.Should().BeNull("the code of a repository of the scope that was not read yet could hold such a line");
        (await unread.ReadAsync("example/other", null, Ct)).MergeMayDeploy.Should().BeFalse("a repository whose code is not read has nothing to wait for");
    }

    [Fact]
    public async Task The_frame_is_not_read_for_the_staging_world_and_a_forge_that_does_not_answer_in_time_leaves_it_unknown()
    {
        var read = new FixedFrames();
        var facts = new SandboxFacts(new InMemoryProblemStore(), new FakeFacts(null), new InMemoryMissionStore(), new InMemoryDossierStore(), frames: new FrameReadings(read, new EmptyApplicationCatalog()));

        var staging = await facts.FactsAsync(new FactsQuery("p-new", null, World.Staging, new MissionFrame(["example/shop"], [], "start"), null, null), Ct);

        staging.MergeMayDeploy.Should().BeNull();
        read.Read.Should().BeEmpty("nothing is merged in the staging world: the forge is not asked");

        var hanging = new SandboxFacts(new InMemoryProblemStore(), new FakeFacts(null), new InMemoryMissionStore(), new InMemoryDossierStore(), frames: new FrameReadings(new HangingFrames(), new EmptyApplicationCatalog()), forgeDeadline: TimeSpan.FromMilliseconds(50));
        var late = await hanging.FactsAsync(new FactsQuery("p-new", null, World.Git, new MissionFrame(["example/shop"], [], "start"), null, null), Ct);
        late.MergeMayDeploy.Should().BeNull();
        late.FrameReasons.Should().ContainSingle().Which.Should().Contain("did not answer in time");
    }

    // A forge that answers only when the time of the forge is up
    private sealed class HangingFrames : IRepositoryFrames
    {
        public async Task<RepositoryFrame> ReadAsync(string repository, bool mergeDeclaredNotToDeploy, bool releasedByBranch, string? changeHead, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return FixedFrames.Admitted;
        }
    }

    [Fact]
    public async Task The_facts_of_a_problem_with_no_pull_request_are_those_of_the_change_that_staging_handed_over_and_a_missing_change_is_not_a_spent_budget()
    {
        var problems = new InMemoryProblemStore();
        var entry = new PlanEntry("p-2", "example/shop", "DependencyAlert", "x", ["example/shop"], World.Release, new MissionBudget(30, 3, 50), new Validation("alice"), DateTimeOffset.UtcNow, null, null);
        problems.Save(new ProblemRun("p-2", "example/shop", ProblemState.InProgress, DateTimeOffset.UtcNow, entry, World.Git, true, null!));
        var repairs = new RepairRegistry();
        var facts = new SandboxFacts(problems, new FakeFacts(null), new InMemoryMissionStore(), new InMemoryDossierStore(), repairs: repairs);
        var query = new FactsQuery("p-2", "m1", World.Staging, new MissionFrame(["example/shop"], [], "place"), new Dossier("m1", "claim", "why", [], [], false, null, Head), null);

        var nothing = await facts.FactsAsync(query, Ct);
        nothing.BudgetAvailable.Should().BeTrue("a change that was not handed over is not a budget that ran out");
        nothing.CiGreenOnExactCommit.Should().BeNull();
        nothing.WorkerClaimMatchesFacts.Should().BeFalse();

        repairs.KeepBranch("p-2", Head, new PendingBranch("agent/p-2-abc", Head, ["package.json", ".github/workflows/ci.yml"], "files: package.json", "files: package.json as the pull request had it"));
        var made = await facts.FactsAsync(query, Ct);

        made.WorkerClaimMatchesFacts.Should().BeTrue("the dossier names the commit that the change was made from");
        made.CiGreenOnExactCommit.Should().BeTrue("at the crossing the pipeline of the pull request that will carry the change is what counts");
        (await facts.FactsAsync(query with { Repository = "example/shop" }, Ct)).CiGreenOnExactCommit.Should().BeNull("at an act nothing has run on the change, and that is not declared");
        made.HeadCommit.Should().Be(Head);
        made.ChangedPaths.Should().BeEquivalentTo("package.json", ".github/workflows/ci.yml");
        made.PullRequestReading.Should().Be("files: package.json as the pull request had it");
        (await facts.FactsAsync(query with { Dossier = new Dossier("m1", "claim", "why", [], [], false, null, new string('a', 40)) }, Ct)).WorkerClaimMatchesFacts.Should().BeFalse();
    }

    private sealed class SaysGateway(string text) : IAgentGateway
    {
        public Task<AgentReply> RunAsync(AgentRequest request, CancellationToken cancellationToken) => Task.FromResult(new AgentReply(true, text, null));
    }

    private sealed class FakeHealth : ISandboxHealth
    {
        public Task<string?> ReadAsync(string repository, IReadOnlyList<string> applicationIds, CancellationToken cancellationToken) => Task.FromResult<string?>($"GET {repository} answered 200");
    }

    [Fact]
    public async Task The_facts_after_a_merge_are_those_of_the_merge_commit_and_the_artifact_is_the_tree_that_staging_proved()
    {
        const string MergeSha = "5555555555555555555555555555555555555555";
        const string Tree = "6666666666666666666666666666666666666666";
        var problems = new InMemoryProblemStore();
        var entry = new PlanEntry("p-1", "example/shop", "dependency-update", "x", ["example/shop"], World.Release, new MissionBudget(30, 3, 50), new Validation("alice"), DateTimeOffset.UtcNow, 7, Head);
        problems.Save(new ProblemRun("p-1", "example/shop", ProblemState.InProgress, DateTimeOffset.UtcNow, entry, World.Release, true, null!));
        var missions = new InMemoryMissionStore();
        var dossiers = new InMemoryDossierStore();
        var frame = new MissionFrame(["example/shop"], [], "place");
        missions.Save(new Mission("m-staging", "p-1", "example/shop", World.Staging, "x", frame, new MissionBudget(30, 3, 50), MissionState.Accepted));
        dossiers.Save(new Dossier("m-staging", "proved", "w", [$"artifact:tree={Tree}"], [], false, null, Head));
        var merged = new PullRequestFacts(Head, "base", false, ChecksState.Passing, ["package.json"], PathsComplete: true, Merged: true, MergeSha, Tree, ChecksState.Passing, BaseRef: "main", DefaultBranch: "main");
        var dossier = new Dossier("m-git", "merged", "w", [], [], false, null, MergeSha);

        var same = await new SandboxFacts(problems, new FakeFacts(merged), missions, dossiers, new FakeHealth()).FactsAsync(new FactsQuery("p-1", "m-release", World.Release, frame, dossier, MergeSha), Ct);
        var moved = await new SandboxFacts(problems, new FakeFacts(merged with { MergeTree = new string('8', 40) }), missions, dossiers, new FakeHealth()).FactsAsync(new FactsQuery("p-1", "m-release", World.Release, frame, dossier, MergeSha), Ct);
        var open = await new SandboxFacts(problems, new FakeFacts(merged with { Merged = false, MergeCommit = null, MergeTree = null }), missions, dossiers).FactsAsync(new FactsQuery("p-1", "m-git", World.Git, frame, dossier with { Commit = Head }, Head), Ct);

        same.HeadCommit.Should().Be(MergeSha);
        same.WorkerClaimMatchesFacts.Should().BeTrue();
        same.ArtifactIsTheOneProvedInStaging.Should().BeTrue();
        same.Health.Should().Be("GET example/shop answered 200", "the control plane looks at the deployed application in the release world");
        moved.ArtifactIsTheOneProvedInStaging.Should().BeFalse("the merge is another tree than the one that was proved");
        moved.Health.Should().NotBeNull("the health is read in the release world whatever the tree says");
        open.HeadCommit.Should().Be(Head, "before the merge the commit is the head of the pull request");
        open.ArtifactIsTheOneProvedInStaging.Should().BeNull("nothing to compare before the merge");
    }

    private sealed class FakeFacts(PullRequestFacts? facts, bool answers = true) : IPullRequestFacts
    {
        public Task<PullRequestFacts?> ReadAsync(string repositoryFullName, int number, CancellationToken cancellationToken) => Task.FromResult(facts);

        public Task<(PullRequestFacts? Facts, bool Answered)> AskAsync(string repositoryFullName, int number, CancellationToken cancellationToken) => Task.FromResult((facts, answers));
    }
}
