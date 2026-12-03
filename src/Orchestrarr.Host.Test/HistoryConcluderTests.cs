using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.Launch;
using Orchestrarr.Core.Tasks;
using Orchestrarr.Core.WorkItems;
using Orchestrarr.Host.Decisions;
using Orchestrarr.Host.Live;
using Orchestrarr.Host.Tasks;

namespace Orchestrarr.Host.Test;

/// <summary>The table host with a clock that only the test moves, so that two readings of the sources are two moments.</summary>
public sealed class ClockedTableFactory : TableApiFactory
{
    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
        });
    }
}

/// <summary>The concluding pass ends the skips of the problems that are gone, and a read of the history writes nothing.</summary>
public sealed class HistoryConcluderTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static async Task<HttpClient> SignedIn(TableApiFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Orchestrarr-Request", "test");
        (await client.PostAsJsonAsync("/api/v1/auth/login", new { name = AccountsApiFactory.AdminName, password = AccountsApiFactory.AdminPassword }, Ct)).EnsureSuccessStatusCode();
        return client;
    }

    // The table once the pull requests are in; it gives up after five seconds rather than wait for ever
    private static async Task<JsonElement> WholeTable(HttpClient client)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var table = await client.GetFromJsonAsync<JsonElement>("/api/v1/problems", Ct);
            if (table.GetProperty("rows").EnumerateArray().All(candidate => candidate.GetProperty("kind").GetString() != "pullRequestsNotRead"))
            {
                return table;
            }
            await Task.Delay(50, Ct);
        }
        throw new TimeoutException("The pull requests of the table were not read.");
    }

    private static HistoryConcluder Concluder(TableApiFactory factory) => new(
        factory.Services.GetRequiredService<IProblemHistory>(), factory.Services.GetRequiredService<WorkItemCatalog>(), factory.Services.GetRequiredService<IApplicationCatalog>(), factory.Services.GetRequiredService<RunnerRegistry>(),
        factory.Services.GetRequiredService<RelevancePolicy>(), factory.Services.GetRequiredService<InfrastructureCatalog>(), factory.Services.GetRequiredService<IAuditSink>(), factory.Services.GetRequiredService<ILiveNotifier>(), factory.Services.GetRequiredService<TimeProvider>(), NullLogger<HistoryConcluder>.Instance);

    [Fact]
    public async Task A_skip_ends_when_its_problem_is_gone_so_that_one_that_comes_back_is_seen_and_the_line_stays_in_the_history()
    {
        using var factory = new ClockedTableFactory();
        await factory.ConnectRunnerAsync();
        using var client = await SignedIn(factory);
        var table = await WholeTable(client);
        var history = factory.Services.GetRequiredService<IProblemHistory>();
        var present = table.GetProperty("rows").EnumerateArray().First();
        history.Record(Skipped(present.GetProperty("id").GetString()!, present.GetProperty("description").GetString()!));
        history.Record(Skipped(present.GetProperty("id").GetString()!, "a text the row had before"));
        history.Record(Skipped("finding:repository:example/gone:FailingCi", "1"));

        var concluder = Concluder(factory);

        (await concluder.LapseSkipsOfGoneProblemsAsync(Ct)).Should().Be(0, "one reading that misses a problem is not enough");
        (await concluder.LapseSkipsOfGoneProblemsAsync(Ct)).Should().Be(0, "the same reading twice is still one reading");
        history.ActiveSkips().Should().HaveCount(3);
        factory.Clock.Advance(TimeSpan.FromSeconds(10));
        (await client.GetAsync("/api/v1/problems?refresh=true", Ct)).EnsureSuccessStatusCode();
        (await concluder.LapseSkipsOfGoneProblemsAsync(Ct)).Should().Be(2, "the skip of a problem that is missing from two readings ends, and so does one for a text the row no longer has");

        history.ActiveSkips().Should().ContainSingle().Which.RowId.Should().Be(present.GetProperty("id").GetString());
        var lines = (await client.GetFromJsonAsync<JsonElement>("/api/v1/problems/history?state=skipped", Ct)).GetProperty("lines").EnumerateArray().ToList();
        lines.Should().HaveCount(3);
        lines.Select(line => line.GetProperty("outcome").GetString()).Should().BeEquivalentTo("skipped", "ended", "ended");
    }

    [Fact]
    public async Task The_pass_reads_no_source_itself_so_nothing_ends_before_the_sources_were_read()
    {
        using var factory = new ClockedTableFactory();
        factory.Services.GetRequiredService<IProblemHistory>().Record(Skipped("finding:repository:example/gone:FailingCi", "1"));

        (await Concluder(factory).LapseSkipsOfGoneProblemsAsync(Ct)).Should().Be(0);

        factory.Services.GetRequiredService<WorkItemCatalog>().Peek().Should().BeNull("the pass did not read the sources");
        factory.Services.GetRequiredService<IProblemHistory>().ActiveSkips().Should().ContainSingle();
    }

    private static HistoryEntry Skipped(string row, string target) =>
        new(0, row, target, HistoryState.Skipped, "example/shop", ProblemKind.FailingCi, target, null, null, null, null, null, DateTimeOffset.UnixEpoch, "alice", null);

    [Fact]
    public void A_pull_request_is_not_missing_for_good_when_a_list_of_pull_requests_was_cut_short_or_not_read()
    {
        var gone = new ActiveSkip("pr:example/shop#99", "lodash 1.0.0 → 1.1.0");
        var alert = new ActiveSkip("finding:repository:example/shop:FailingCi", "1");
        ActiveSkip[] skips = [gone, alert];
        WorkItem Item(PullRequestsRead read) => new("repository:example/shop", "example/shop", "example/shop", [], Severity.Info, [], [], [], read);

        HistoryConcluder.MissingSkips(skips, [], [Item(new PullRequestsRead(PullRequestsStatus.Read, []))]).Should().BeEquivalentTo([gone, alert]);
        HistoryConcluder.MissingSkips(skips, [], [Item(new PullRequestsRead(PullRequestsStatus.Read, [], Truncated: true))]).Should().BeEquivalentTo([alert]);
        HistoryConcluder.MissingSkips(skips, [], [Item(PullRequestsRead.Pending)]).Should().BeEquivalentTo([alert]);
        HistoryConcluder.MissingSkips(skips, [], [Item(new PullRequestsRead(PullRequestsStatus.Failed, [], Stale: true))]).Should().BeEquivalentTo([alert]);
    }
}
