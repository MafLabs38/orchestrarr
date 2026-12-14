using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

/// <summary>What the host wires by default is what decides whether a real mandate can be issued: these tests are on the wiring, not on the test doubles of the conductor tests.</summary>
public sealed class MissionsWiringTests
{
    private sealed class ProductionFactory : AccountsApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseEnvironment("Production");
        }

        protected override string CookieSecurity => "SameAsRequest";
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task The_host_says_at_start_which_sources_are_not_wired_and_says_nothing_when_they_all_are()
    {
        var inert = new ListLogger<MissionsNotWiredNotice>();
        await new MissionsNotWiredNotice(new ConservativeFacts(), new NoApprovals(), inert).StartAsync(TestContext.Current.CancellationToken);

        inert.Warnings.Should().ContainSingle().Which.Should().Contain("facts").And.Contain("approval");

        var wired = new ListLogger<MissionsNotWiredNotice>();
        await new MissionsNotWiredNotice(Substitute.For<IFactsSource>(), Substitute.For<IApprovalSource>(), wired).StartAsync(TestContext.Current.CancellationToken);

        wired.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task The_demo_routes_do_not_exist_in_a_deployment_whatever_the_user()
    {
        using var factory = new ProductionFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Orchestrarr-Request", "test");
        (await client.PostAsJsonAsync("/api/v1/auth/login", new { name = AccountsApiFactory.AdminName, password = AccountsApiFactory.AdminPassword }, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        // Signed in as the administrator, who holds every permission: the route is not there
        (await client.PostAsync("/api/v1/dev/missions/demo", null, TestContext.Current.CancellationToken)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsync("/api/v1/dev/controller/decide", null, TestContext.Current.CancellationToken)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        factory.Services.GetServices<Microsoft.AspNetCore.Routing.EndpointDataSource>().SelectMany(source => source.Endpoints).OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Select(route => route.RoutePattern.RawText).Should().NotContain(text => text != null && text.Contains("/dev/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_demo_routes_need_a_session_even_where_they_exist()
    {
        using var factory = new AccountsApiFactory();
        using var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Add("X-Orchestrarr-Request", "test");

        (await anonymous.PostAsync("/api/v1/dev/missions/demo", null, TestContext.Current.CancellationToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync("/api/v1/dev/controller/decide", null, TestContext.Current.CancellationToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_missions_api_only_reads()
    {
        using var factory = new AccountsApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Orchestrarr-Request", "test");
        (await client.PostAsJsonAsync("/api/v1/auth/login", new { name = AccountsApiFactory.AdminName, password = AccountsApiFactory.AdminPassword }, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        foreach (var path in new[] { "/api/v1/missions", "/api/v1/missions/any" })
        {
            foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete, HttpMethod.Patch })
            {
                using var request = new HttpRequestMessage(method, path);
                using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
                response.StatusCode.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed);
            }
        }
    }

    [Fact]
    public async Task The_production_wiring_issues_no_mandate_because_no_approval_is_given_and_no_fact_is_known()
    {
        using var factory = new ProductionFactory();
        factory.Services.GetRequiredService<IApprovalSource>().Should().BeOfType<NoApprovals>();
        factory.Services.GetRequiredService<IFactsSource>().Should().BeOfType<ConservativeFacts>();
        factory.Services.GetRequiredService<IGrantSource>().MaxWorldFor("any-application").Should().BeNull("an application that is not listed has no power");
        factory.Services.GetRequiredService<IApprovalSource>().For(new PlanEntry("p1", "shop", "class", "Replace", ["example/shop"], World.Release, new MissionBudget(20, 3, 50), new Validation("alice"), DateTimeOffset.UnixEpoch)).Should().BeNull();

        var facts = await factory.Services.GetRequiredService<IFactsSource>().FactsAsync(new FactsQuery("p1", null, World.Git, new MissionFrame(["example/shop"], [], "Git:shop"), null, "abc"), TestContext.Current.CancellationToken);

        facts.DiffIsClean.Should().BeNull();
        facts.CiGreenOnExactCommit.Should().BeNull();
        facts.ArtifactIsTheOneProvedInStaging.Should().BeNull();
        facts.WorkerClaimMatchesFacts.Should().BeFalse();
        facts.BudgetAvailable.Should().BeFalse();
    }
}
