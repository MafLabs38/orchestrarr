using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Launch;
using Orchestrarr.Host.Approvals;

namespace Orchestrarr.Host.Test;

/// <summary>The sample fleet in the Testing environment: no grant, which is what a production host starts as.</summary>
public sealed class NoGrantApiFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Storage:Provider", "Memory");
        builder.UseSetting(FleetSourceFactory.SampleFileKey, Path.Combine(AppContext.BaseDirectory, "portarr-maintenance.sample.json"));
        builder.ConfigureTestServices(services => services.AddTestSignIn());
    }
}

/// <summary>An identity chosen by the caller of the test, through a header: several people at once.</summary>
internal sealed class HeaderApprover : IApproverAccessor
{
    public Approver? Current(HttpContext context) =>
        context.Request.Headers.TryGetValue("X-Test-User", out var user) ? new Approver(user.ToString(), IsPerson: true, IsOperator: true, StepUpAt: null) : null;

    public string? DisplayName(HttpContext context) => Current(context)?.Subject;
}

/// <summary>An identity that the test chooses: nobody, or somebody who is not an operator.</summary>
internal sealed class FixedApprover(Approver? approver) : IApproverAccessor
{
    public Approver? Current(HttpContext context) => approver;

    public string? DisplayName(HttpContext context) => approver?.Subject;
}

public sealed class ApprovalsApiTests
{
    private const string Shop = "repository:example/shop";
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static Task<HttpResponseMessage> Stop(HttpClient client, bool engaged) =>
        client.PutAsJsonAsync("/api/v1/safety/kill-switch", new { engaged }, Ct);

    private static void Replace<T>(IServiceCollection services, T instance)
        where T : class
    {
        services.RemoveAll<T>();
        services.AddSingleton(instance);
    }

    // A trail that holds nothing: every write is refused
    private static void FullTrail(IServiceCollection services)
    {
        var full = new InMemoryAuditLog(capacity: 0);
        Replace<IAuditLog>(services, full);
        Replace<IAuditSink>(services, full);
    }

    // --- the contract

    [Fact]
    public async Task The_status_says_who_may_approve_and_whether_the_stop_is_engaged()
    {
        using var factory = new ForgeApiFactory();

        var approvals = (await Json(await factory.CreateClient().GetAsync("/api/v1/system/status", Ct))).GetProperty("approvals");

        approvals.GetProperty("operator").GetString().Should().Be("test-operator");
        approvals.GetProperty("operatorName").GetString().Should().Be("test-operator");
        approvals.GetProperty("isOperator").GetBoolean().Should().BeTrue();
        approvals.GetProperty("killSwitchEngaged").GetBoolean().Should().BeFalse();
    }

    // --- the global stop

    [Fact]
    public async Task The_kill_switch_says_so_in_the_status_and_in_the_safety_route()
    {
        using var factory = new ForgeApiFactory();
        var client = factory.CreateClient();

        (await Stop(client, true)).StatusCode.Should().Be(HttpStatusCode.OK);
        var status = (await Json(await client.GetAsync("/api/v1/system/status", Ct))).GetProperty("approvals");

        status.GetProperty("killSwitchEngaged").GetBoolean().Should().BeTrue();
        (await Json(await client.GetAsync("/api/v1/safety", Ct))).GetProperty("killSwitchEngaged").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Releasing_the_kill_switch_is_traced_with_the_engagement()
    {
        using var factory = new ForgeApiFactory();
        var client = factory.CreateClient();
        await Stop(client, true);
        await Stop(client, false);

        (await Json(await client.GetAsync("/api/v1/audit", Ct))).EnumerateArray().Select(e => e.GetProperty("event").GetString())
            .Should().Contain(["killswitch.engaged", "killswitch.released"]);
        (await Json(await client.GetAsync("/api/v1/safety", Ct))).GetProperty("killSwitchEngaged").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task The_stop_works_even_when_the_trail_cannot_be_written()
    {
        using var factory = new ForgeApiFactory { ServiceOverrides = FullTrail };
        var client = factory.CreateClient();

        var response = await Stop(client, true);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(response)).GetProperty("killSwitchEngaged").GetBoolean().Should().BeTrue();
        (await Json(await client.GetAsync("/api/v1/audit", Ct))).EnumerateArray().Should().BeEmpty();
    }

    // --- the powers

    [Fact]
    public async Task The_plan_says_which_steps_are_granted()
    {
        using var factory = new ForgeApiFactory();

        var item = await Json(await factory.CreateClient().GetAsync($"/api/v1/work-items/{Shop}", Ct));

        item.GetProperty("plan").EnumerateArray().Where(s => s.GetProperty("environmentId").ValueKind == JsonValueKind.Null)
            .Should().OnlyContain(s => s.GetProperty("granted").GetBoolean());
    }

    [Theory]
    [InlineData("example/shop")]
    [InlineData("*")]
    public async Task A_grant_of_the_configuration_makes_exactly_its_steps_granted(string repository)
    {
        using var factory = new ForgeApiFactory
        {
            EnvironmentName = "Testing",
            Settings = new Dictionary<string, string?> { ["Powers:Grants:0:Repository"] = repository, ["Powers:Grants:0:Steps:0"] = "validate" },
        };

        var plan = (await Json(await factory.CreateClient().GetAsync($"/api/v1/work-items/{Shop}", Ct))).GetProperty("plan").EnumerateArray().ToList();

        plan.Single(s => s.GetProperty("kind").GetString() == "validate").GetProperty("granted").GetBoolean().Should().BeTrue();
        plan.Single(s => s.GetProperty("kind").GetString() == "mergePullRequests").GetProperty("granted").GetBoolean().Should().BeFalse();
    }

    [Theory]
    [InlineData("example/shop", "bogus")]
    [InlineData("not-a-repository", "validate")]
    [InlineData("", "validate")]
    [InlineData("*", "mergePullRequests")]
    public void A_grant_that_makes_no_sense_or_is_too_wide_stops_the_host_from_starting(string repository, string step)
    {
        using var factory = new ForgeApiFactory
        {
            EnvironmentName = "Testing",
            Settings = new Dictionary<string, string?> { ["Powers:Grants:0:Repository"] = repository, ["Powers:Grants:0:Steps:0"] = step },
        };

        var start = () => factory.CreateClient();

        start.Should().Throw<Exception>().Which.ToString().Should().Contain("Powers:Grants");
    }

    // --- who may call

    [Fact]
    public async Task The_trail_numbers_its_entries_from_the_oldest_and_the_numbers_do_not_move()
    {
        using var factory = new ForgeApiFactory();
        var client = factory.CreateClient();
        await Stop(client, true);
        await Stop(client, false);

        static int[] Ids(JsonElement trail) => [.. trail.EnumerateArray().Select(entry => entry.GetProperty("id").GetInt32())];
        var before = Ids(await Json(await client.GetAsync("/api/v1/audit", Ct)));
        await Stop(client, true);
        var after = Ids(await Json(await client.GetAsync("/api/v1/audit", Ct)));

        before.Should().Equal(2, 1);
        after.Should().Equal(3, 2, 1);
    }

    [Theory]
    [InlineData("Approvals:QueueCapacity", "0")]
    [InlineData("Approvals:QueueCapacity", "-1")]
    [InlineData("Approvals:AuditCapacity", "0")]
    [InlineData("Approvals:ApprovalsLimit", "0")]
    [InlineData("Approvals:ApprovalsWindowMinutes", "0")]
    public void A_capacity_of_zero_or_less_stops_the_host_from_starting(string key, string value)
    {
        using var factory = new ForgeApiFactory { Settings = new Dictionary<string, string?> { [key] = value } };

        var start = () => factory.CreateClient();

        start.Should().Throw<InvalidOperationException>().WithMessage("*greater than zero*");
    }

    [Fact]
    public void A_trail_of_one_place_stops_the_host_from_starting_because_that_place_is_the_stops()
    {
        using var factory = new ForgeApiFactory { Settings = new Dictionary<string, string?> { ["Approvals:AuditCapacity"] = "1" } };

        var start = () => factory.CreateClient();

        start.Should().Throw<InvalidOperationException>().WithMessage("*at least 2*");
    }
}
