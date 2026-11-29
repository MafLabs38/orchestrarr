using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orchestrarr.Core.Tasks;
using Orchestrarr.Host.Live;
using Orchestrarr.Host.Tasks;
using Orchestrarr.Core.Approvals;

namespace Orchestrarr.Host.Test;

/// <summary>When the host tells the screens that something changed, and when it must not (ADR 0025).</summary>
public sealed class LivePublishTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Recorder : ILiveNotifier
    {
        public ConcurrentQueue<(string Topic, string? Id)> Published { get; } = new();

        public void Publish(string topic, string? id = null) => Published.Enqueue((topic, id));

        public string[] Topics => [.. Published.Select(item => item.Topic).Distinct().Order()];

        // A topic told in the background (a reading of the fleet): waited for, bounded by the test's token and ten seconds
        public async Task Told(string topic, CancellationToken cancellationToken)
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bounded.CancelAfter(TimeSpan.FromSeconds(10));
            while (!Topics.Contains(topic))
            {
                await Task.Yield();
                await Task.Delay(20, bounded.Token);
            }
        }
    }

    private static async Task<int> Pass(string method, string path, int status)
    {
        var recorder = new Recorder();
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        var middleware = new LiveChangeMiddleware(http =>
        {
            http.Response.StatusCode = status;
            return Task.CompletedTask;
        }, recorder);

        await middleware.InvokeAsync(context);

        return recorder.Published.Count;
    }

    [Theory]
    [InlineData("PUT", "/api/v1/safety/kill-switch", 200, 4)]
    [InlineData("POST", "/api/v1/approvals", 201, 4)]
    [InlineData("POST", "/api/v1/accounts/", 201, 5)]
    [InlineData("PUT", "/api/v1/options/x", 200, 4 + 1)]
    [InlineData("POST", "/api/v1/problems/skip", 200, 4 + 1)]
    [InlineData("POST", "/api/v1/problems/unskip", 204, 4 + 1)]
    public async Task A_write_that_succeeded_announces_what_it_touches(string method, string path, int status, int expected)
    {
        (await Pass(method, path, status)).Should().Be(expected);
    }

    [Theory]
    [InlineData("GET", "/api/v1/runs", 200)]
    [InlineData("HEAD", "/api/v1/runs", 200)]
    [InlineData("OPTIONS", "/api/v1/runs", 204)]
    [InlineData("POST", "/api/v1/approvals", 409)]
    [InlineData("POST", "/api/v1/approvals", 403)]
    [InlineData("POST", "/api/v1/auth/login", 200)]
    [InlineData("POST", "/api/v1/auth/logout", 204)]
    [InlineData("POST", "/api/v1/runner/claim", 200)]
    [InlineData("POST", "/api/v1/live/negotiate", 200)]
    [InlineData("POST", "/health", 200)]
    public async Task A_read_a_refused_write_the_sign_in_the_runners_and_the_channel_itself_announce_nothing(string method, string path, int status)
    {
        (await Pass(method, path, status)).Should().Be(0);
    }

    [Fact]
    public async Task The_host_announces_a_change_made_through_the_api_and_nothing_for_a_read_or_a_refusal()
    {
        var recorder = new Recorder();
        using var factory = new ForgeApiFactory { ServiceOverrides = services => { services.RemoveAll<ILiveNotifier>(); services.AddSingleton<ILiveNotifier>(recorder); } };
        var client = factory.CreateClient();
        // The first reading of the fleet tells the table and the status that carries its exposed secrets (ADR 0061): it is done first
        await client.GetAsync("/api/v1/work-items", Ct);
        await recorder.Told(LiveTopics.Status, Ct);
        recorder.Published.Clear();

        await client.GetAsync("/api/v1/safety", Ct);
        await client.PostAsJsonAsync("/api/v1/approvals", new { workItemId = "repository:nope", steps = new[] { "validate" }, pullRequests = Array.Empty<object>() }, Ct);
        // A read and a refused write change nothing (the table may be told again: its reading has nothing new for the status)
        recorder.Topics.Should().NotContain([LiveTopics.Approvals, LiveTopics.Audit, LiveTopics.Runs, LiveTopics.Status]);
        recorder.Published.Clear();
        var stopped = await client.PutAsJsonAsync("/api/v1/safety/kill-switch", new { engaged = true }, Ct);

        stopped.StatusCode.Should().Be(HttpStatusCode.OK);
        recorder.Topics.Should().Equal(LiveTopics.Approvals, LiveTopics.Audit, LiveTopics.Runs, LiveTopics.Status);
    }

    [Fact]
    public async Task A_reading_of_the_fleet_tells_the_table_and_the_status_whose_bell_names_the_exposed_secrets()
    {
        var recorder = new Recorder();
        using var factory = new ForgeApiFactory { ServiceOverrides = services => { services.RemoveAll<ILiveNotifier>(); services.AddSingleton<ILiveNotifier>(recorder); } };

        await factory.CreateClient().GetAsync("/api/v1/work-items", Ct);
        await recorder.Told(LiveTopics.Status, Ct);

        recorder.Topics.Should().Contain([LiveTopics.Problems, LiveTopics.Status], "the status carries the exposed secrets of the last reading (ADR 0061)");
    }

    [Fact]
    public async Task The_table_is_still_served_from_the_forge_alone_when_the_results_of_the_workshop_cannot_be_read()
    {
        var queue = Substitute.For<IBatchQueue>();
        queue.TaskResults(Arg.Any<int>()).Returns(_ => throw new StorageUnavailableException("the file cannot be read", new IOException()));
        using var factory = new ForgeApiFactory { ServiceOverrides = services => { services.RemoveAll<IBatchQueue>(); services.AddSingleton(queue); } };

        var response = await factory.CreateClient().GetAsync("/api/v1/problems", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var rows = (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct)).GetProperty("rows").EnumerateArray().ToList();
        rows.Should().NotBeEmpty().And.OnlyContain(row => row.GetProperty("workshop").GetString() == "unknown", "with no result, the workshop has said nothing of any commit");
    }

    private static RunnerHello Hello(string version = "1", params string[] repositories) =>
        new("runner-1", version, [TaskKind.ValidatePullRequest], repositories.Length == 0 ? ["example/*"] : repositories, [], true);

    [Fact]
    public void The_registry_announces_a_runner_that_appears_comes_back_or_changes_and_not_every_call_it_makes()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 11, 12, 0, 0, TimeSpan.Zero));
        var registry = new RunnerRegistry(time);
        var announced = 0;
        registry.Changed += () => announced++;

        registry.Seen("runner-1", Hello());
        announced.Should().Be(1, "it appeared");
        time.Advance(TimeSpan.FromSeconds(3));
        registry.Seen("runner-1", Hello());
        time.Advance(TimeSpan.FromSeconds(3));
        registry.Seen("runner-1", Hello());
        announced.Should().Be(1, "a runner asks every few seconds: the same description is not news");

        registry.Seen("runner-1", Hello(repositories: "example/other"));
        announced.Should().Be(2, "what it accepts changed");
        time.Advance(RunnerRegistry.ConnectedFor + TimeSpan.FromSeconds(1));
        registry.Seen("runner-1", Hello(repositories: "example/other"));
        announced.Should().Be(3, "it came back after a silence");
    }

    [Fact]
    public void The_registry_knows_how_many_missions_the_connected_runners_work_on_at_once_in_a_world_and_announces_a_change_of_it()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero));
        var registry = new RunnerRegistry(time);
        var announced = 0;
        registry.Changed += () => announced++;
        var lanes = new Dictionary<string, int> { ["Staging"] = 2, ["Git"] = 3 };

        registry.Seen("runner-1", Hello() with { Lanes = lanes });
        registry.Seen("runner-1", Hello() with { Lanes = new Dictionary<string, int>(lanes) });

        announced.Should().Be(1, "the same lanes are not news");
        registry.LanesOf("Git").Should().Be(3);
        registry.LanesOf("staging").Should().Be(2, "a world is matched whatever its case");
        registry.LanesOf("Release").Should().Be(0, "a world that the runners did not speak of has no limit");
        registry.Seen("runner-1", Hello() with { Lanes = new Dictionary<string, int> { ["Staging"] = 2, ["Git"] = 1 } });
        announced.Should().Be(2, "the capacity changed");
        time.Advance(RunnerRegistry.ConnectedFor + TimeSpan.FromSeconds(1));
        registry.LanesOf("Git").Should().Be(0, "a runner that is gone has no lanes");
    }

    [Fact]
    public void The_lanes_of_several_connected_runners_add_up_and_a_runner_that_said_none_adds_nothing()
    {
        var registry = new RunnerRegistry(new FakeTimeProvider(new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero)));

        registry.Seen("runner-1", Hello() with { Lanes = new Dictionary<string, int> { ["Git"] = 3 } });
        registry.Seen("runner-2", Hello() with { Name = "runner-2", Lanes = new Dictionary<string, int> { ["Git"] = 2 } });
        registry.Seen("runner-3", Hello() with { Name = "runner-3" });

        registry.LanesOf("Git").Should().Be(5);
    }

    [Fact]
    public void A_runner_that_is_working_stays_connected_by_any_call_it_makes_and_one_never_seen_is_not_made_known()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 11, 12, 0, 0, TimeSpan.Zero));
        var registry = new RunnerRegistry(time);
        var announced = 0;
        registry.Changed += () => announced++;

        registry.Touch("nobody");
        registry.Snapshot().Should().BeEmpty("a runner has to say what it accepts before it is known");
        registry.Seen("runner-1", Hello());
        time.Advance(TimeSpan.FromSeconds(25));
        registry.Touch("runner-1");
        time.Advance(TimeSpan.FromSeconds(25));

        registry.Snapshot().Single().Connected.Should().BeTrue("its last call is 25 seconds old, though it asked for work 50 seconds ago");
        announced.Should().Be(1);
        time.Advance(RunnerRegistry.ConnectedFor + TimeSpan.FromSeconds(1));
        registry.Snapshot().Single().Connected.Should().BeFalse();
        registry.Touch("runner-1");
        announced.Should().Be(2, "it came back after a silence");
    }

    [Fact]
    public void The_hello_of_a_runner_says_whether_it_has_a_free_agent_and_a_change_of_it_is_news()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 11, 12, 0, 0, TimeSpan.Zero));
        var registry = new RunnerRegistry(time);
        var announced = 0;
        registry.Changed += () => announced++;

        registry.Seen("runner-1", Hello());
        registry.Snapshot().Single().FreeAgent.Should().BeFalse("a runner that does not say it has one has none");
        registry.Seen("runner-1", Hello() with { FreeAgent = true });

        registry.Snapshot().Single().FreeAgent.Should().BeTrue();
        announced.Should().Be(2, "what a runner can do changed");
    }
}
