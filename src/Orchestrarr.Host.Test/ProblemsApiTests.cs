using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Launch;
using Orchestrarr.Core.Tasks;
using Orchestrarr.Host.Tasks;

namespace Orchestrarr.Host.Test;

/// <summary>The host with the sample fleet, the sample pull requests, the sample descriptions of the applications and the powers to validate and merge.</summary>
public class TableApiFactory : AccountsApiFactory
{
    public static readonly string RunnerToken = new('t', 48);

    /// <summary>The runner says what it accepts, as the real one does when it asks for work: the table promises nothing more.</summary>
    public Task ConnectRunnerAsync(params TaskKind[] kinds)
    {
        var hello = new RunnerHello("runner-1", "1.0", kinds.Length == 0 ? [TaskKind.ValidatePullRequest, TaskKind.MergePullRequest] : kinds, ["example/*"], []);
        Services.GetRequiredService<RunnerRegistry>().Seen("runner-1", hello);
        return Task.CompletedTask;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Forge:SamplePullRequestsFile", Path.Combine(AppContext.BaseDirectory, "github-pull-requests.sample.json"));
        builder.UseSetting("Tasks:Runners:0:Name", "runner-1");
        builder.UseSetting("Tasks:Runners:0:Token", RunnerToken);
        builder.UseSetting("Applications:File", Path.Combine(AppContext.BaseDirectory, "applications.sample.json"));
        // Outside Development a grant on every repository may only validate: the repositories are named
        string[] repositories = ["example/shop", "example/web-portal", "example/reporting"];
        for (var i = 0; i < repositories.Length; i++)
        {
            builder.UseSetting($"Powers:Grants:{i}:Repository", repositories[i]);
            builder.UseSetting($"Powers:Grants:{i}:Steps:0", "validate");
            builder.UseSetting($"Powers:Grants:{i}:Steps:1", "mergePullRequests");
        }
    }
}

/// <summary>The table host with a trail that holds nothing: every write to it is refused.</summary>
public sealed class UnwritableTrailTableFactory : TableApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            var full = new InMemoryAuditLog(capacity: 0);
            services.RemoveAll<IAuditLog>();
            services.AddSingleton<IAuditLog>(full);
            services.RemoveAll<IAuditSink>();
            services.AddSingleton<IAuditSink>(full);
        });
    }
}

public sealed class ProblemsApiTests
{
    private const string Header = "X-Orchestrarr-Request";
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static async Task<HttpClient> SignedIn(TableApiFactory factory, string role)
    {
        using var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Add(Header, "test");
        (await admin.PostAsJsonAsync("/api/v1/auth/login", new { name = AccountsApiFactory.AdminName, password = AccountsApiFactory.AdminPassword }, Ct)).EnsureSuccessStatusCode();
        var name = $"{role.ToLowerInvariant()}-{Guid.NewGuid().ToString("N")[..8]}";
        var password = $"password of {name}";
        (await admin.PostAsJsonAsync("/api/v1/accounts", new { name, role, password }, Ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(Header, "test");
        (await client.PostAsJsonAsync("/api/v1/auth/login", new { name, password }, Ct)).EnsureSuccessStatusCode();
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    // The table is read once the pull requests of the sample forge are in
    private static async Task<JsonElement> Table(HttpClient client)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var table = await Json(await client.GetAsync("/api/v1/problems", Ct));
            if (table.GetProperty("rows").EnumerateArray().All(row => row.GetProperty("kind").GetString() != "pullRequestsNotRead"))
            {
                return table;
            }
            await Task.Delay(100, Ct);
        }
        throw new InvalidOperationException("The pull requests were never read.");
    }

    private static JsonElement Row(JsonElement table, string id) => table.GetProperty("rows").EnumerateArray().Single(row => row.GetProperty("id").GetString() == id);

    [Fact]
    public async Task The_table_says_how_far_each_problem_goes_and_why_it_stops()
    {
        using var factory = new TableApiFactory();
        await factory.ConnectRunnerAsync();
        using var reader = await SignedIn(factory, "Reader");

        var table = await Table(reader);

        table.GetProperty("descriptionsVersion").GetString().Should().HaveLength(12);
        Row(table, "pr:example/shop#2").GetProperty("goesUpTo").GetString().Should().Be("production");
        Row(table, "pr:example/shop#2").GetProperty("canStopBeforeProduction").GetBoolean().Should().BeTrue();
        var failing = Row(table, "pr:example/shop#1");
        failing.GetProperty("goesUpTo").GetString().Should().Be("qualification");
        failing.GetProperty("why").GetString().Should().Be("checksFailing");
        var major = Row(table, "pr:example/shop#3");
        major.GetProperty("goesUpTo").GetString().Should().Be("mergeIntoDevelop");
        major.GetProperty("why").GetString().Should().Be("updateClassStopsBeforeProduction");
        Row(table, "pr:example/reporting#3").GetProperty("why").GetString().Should().Be("noDescription");
        table.GetProperty("rows").EnumerateArray().Where(row => row.GetProperty("kind").GetString() == "exposedSecret").Should().OnlyContain(row => row.GetProperty("goesUpTo").GetString() == "noAction");
    }

    private static object Skipped(JsonElement table, string id) => new { id, description = Row(table, id).GetProperty("description").GetString() };

    [Fact]
    public async Task A_row_set_aside_leaves_the_table_and_the_history_keeps_it_until_it_is_taken_back()
    {
        using var factory = new TableApiFactory();
        await factory.ConnectRunnerAsync();
        using var operatorClient = await SignedIn(factory, "Operator");
        var table = await Table(operatorClient);

        var skip = await operatorClient.PostAsJsonAsync("/api/v1/problems/skip", new { rows = new[] { Skipped(table, "pr:example/shop#3") }, reason = "major, not now" }, Ct);

        skip.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = await Table(operatorClient);
        after.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("id").GetString()).Should().NotContain("pr:example/shop#3");
        after.GetProperty("skipped").GetInt32().Should().Be(1);
        var historyAnswer = await operatorClient.GetAsync("/api/v1/problems/history?state=skipped", Ct);
        historyAnswer.StatusCode.Should().Be(HttpStatusCode.OK, await historyAnswer.Content.ReadAsStringAsync(Ct));
        var history = await Json(historyAnswer);
        var line = history.GetProperty("lines").EnumerateArray().Single();
        line.GetProperty("state").GetString().Should().Be("skipped");
        line.GetProperty("outcome").GetString().Should().Be("skipped");
        line.GetProperty("reason").GetString().Should().Be("major, not now");
        line.GetProperty("application").GetString().Should().Be("example/shop");

        (await operatorClient.PostAsJsonAsync("/api/v1/problems/unskip", new { id = line.GetProperty("id").GetInt64() }, Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await Table(operatorClient)).GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("id").GetString()).Should().Contain("pr:example/shop#3");
        (await Json(await operatorClient.GetAsync("/api/v1/problems/history", Ct))).GetProperty("lines").GetArrayLength().Should().Be(0);
        (await operatorClient.PostAsJsonAsync("/api/v1/problems/unskip", new { id = line.GetProperty("id").GetInt64() }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_skip_of_too_many_rows_or_with_too_long_a_reason_is_refused_and_sets_nothing_aside()
    {
        using var factory = new TableApiFactory();
        await factory.ConnectRunnerAsync();
        using var operatorClient = await SignedIn(factory, "Operator");
        var table = await Table(operatorClient);
        var row = Skipped(table, "pr:example/shop#3");

        var tooMany = await operatorClient.PostAsJsonAsync("/api/v1/problems/skip", new { rows = Enumerable.Repeat(row, 201).ToArray(), reason = "x" }, Ct);
        var tooLong = await operatorClient.PostAsJsonAsync("/api/v1/problems/skip", new { rows = new[] { row }, reason = new string('x', 301) }, Ct);

        tooMany.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        tooLong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Table(operatorClient)).GetProperty("skipped").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task A_skip_is_for_what_the_operator_saw_and_only_an_operator_can_make_it()
    {
        using var factory = new TableApiFactory();
        await factory.ConnectRunnerAsync();
        using var operatorClient = await SignedIn(factory, "Operator");
        using var reader = await SignedIn(factory, "Reader");
        var table = await Table(operatorClient);

        (await operatorClient.PostAsJsonAsync("/api/v1/problems/skip", new { rows = new[] { new { id = "pr:example/shop#3", description = "something else" } } }, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await operatorClient.PostAsJsonAsync("/api/v1/problems/skip", new { rows = new[] { new { id = "pr:example/gone#9", description = "x" } } }, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await operatorClient.PostAsJsonAsync("/api/v1/problems/skip", new { rows = Array.Empty<object>() }, Ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await reader.PostAsJsonAsync("/api/v1/problems/skip", new { rows = new[] { Skipped(table, "pr:example/shop#3") } }, Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await reader.GetAsync("/api/v1/problems/history", Ct)).StatusCode.Should().Be(HttpStatusCode.OK, "reading the history needs only the right to read");
        (await Table(operatorClient)).GetProperty("skipped").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task A_danger_is_not_set_aside_and_the_same_row_twice_is_one_skip()
    {
        using var factory = new TableApiFactory();
        await factory.ConnectRunnerAsync();
        using var operatorClient = await SignedIn(factory, "Operator");
        var table = await Table(operatorClient);
        var rows = table.GetProperty("rows").EnumerateArray().ToList();
        var danger = rows.First(row => row.TryGetProperty("severity", out var severity) && severity.GetString() == "danger").GetProperty("id").GetString()!;
        var shop = Skipped(table, "pr:example/shop#3");

        var refused = await operatorClient.PostAsJsonAsync("/api/v1/problems/skip", new { rows = new[] { Skipped(table, danger) } }, Ct);
        var twice = await operatorClient.PostAsJsonAsync("/api/v1/problems/skip", new { rows = new[] { shop, shop } }, Ct);

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Json(refused)).GetProperty("error").GetString().Should().Be("danger");
        (await Json(twice)).GetProperty("skipped").GetInt32().Should().Be(1);
        (await Json(await operatorClient.GetAsync("/api/v1/problems/history?state=skipped", Ct))).GetProperty("lines").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task A_skip_that_cannot_be_traced_is_not_made()
    {
        using var factory = new UnwritableTrailTableFactory();
        await factory.ConnectRunnerAsync();
        using var operatorClient = await SignedIn(factory, "Operator");
        var table = await Table(operatorClient);

        var skip = await operatorClient.PostAsJsonAsync("/api/v1/problems/skip", new { rows = new[] { Skipped(table, "pr:example/shop#3") } }, Ct);

        skip.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await Json(skip)).GetProperty("error").GetString().Should().Be("auditUnavailable");
        (await Table(operatorClient)).GetProperty("skipped").GetInt32().Should().Be(0);
        (await Json(await operatorClient.GetAsync("/api/v1/problems/history", Ct))).GetProperty("lines").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_skip_and_taking_it_back_are_written_to_the_trail()
    {
        using var factory = new TableApiFactory();
        await factory.ConnectRunnerAsync();
        using var operatorClient = await SignedIn(factory, "Operator");
        var table = await Table(operatorClient);
        (await operatorClient.PostAsJsonAsync("/api/v1/problems/skip", new { rows = new[] { Skipped(table, "pr:example/shop#3") } }, Ct)).EnsureSuccessStatusCode();
        var line = (await Json(await operatorClient.GetAsync("/api/v1/problems/history?state=skipped", Ct))).GetProperty("lines").EnumerateArray().Single();
        (await operatorClient.PostAsJsonAsync("/api/v1/problems/unskip", new { id = line.GetProperty("id").GetInt64() }, Ct)).EnsureSuccessStatusCode();

        using var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Add(Header, "test");
        (await admin.PostAsJsonAsync("/api/v1/auth/login", new { name = AccountsApiFactory.AdminName, password = AccountsApiFactory.AdminPassword }, Ct)).EnsureSuccessStatusCode();
        var trail = await Json(await admin.GetAsync("/api/v1/audit?limit=50", Ct));

        trail.GetRawText().Should().Contain("problem.skipped").And.Contain("problem.unskipped");
    }

    [Fact]
    public async Task Nobody_signed_out_reads_the_history_or_sets_a_row_aside_and_a_reader_cannot_take_a_skip_back()
    {
        using var factory = new TableApiFactory();
        await factory.ConnectRunnerAsync();
        using var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Add("X-Orchestrarr-Request", "test");
        using var reader = await SignedIn(factory, "Reader");

        (await anonymous.GetAsync("/api/v1/problems/history", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsJsonAsync("/api/v1/problems/skip", new { rows = Array.Empty<object>() }, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsJsonAsync("/api/v1/problems/unskip", new { id = 1 }, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await reader.PostAsJsonAsync("/api/v1/problems/unskip", new { id = 1 }, Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("state=7")]
    [InlineData("state=nonsense")]
    public async Task A_state_that_is_not_one_of_the_two_is_refused_and_the_page_size_is_bounded(string query)
    {
        using var factory = new TableApiFactory();
        await factory.ConnectRunnerAsync();
        using var reader = await SignedIn(factory, "Reader");

        (await reader.GetAsync($"/api/v1/problems/history?{query}", Ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await reader.GetAsync("/api/v1/problems/history?limit=0", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await reader.GetAsync("/api/v1/problems/history?limit=100000", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task With_no_runner_connected_nothing_can_be_done_and_the_table_says_why()
    {
        using var factory = new TableApiFactory();
        using var reader = await SignedIn(factory, "Reader");

        var table = await Table(reader);

        foreach (var id in new[] { "pr:example/shop#2", "pr:example/web-portal#1" })
        {
            Row(table, id).GetProperty("goesUpTo").GetString().Should().Be("noAction");
            Row(table, id).GetProperty("why").GetString().Should().Be("noRunner");
        }
        // The screen of the decisions shows none of them: the bell tells them, with why (the maintainer, 2026-11-26)
        var status = await (await reader.GetAsync("/api/v1/system/status", TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        status.GetProperty("notActionable").EnumerateArray().Select(left => left.GetProperty("why").GetString()).Should().Contain("noRunner");
    }

    [Fact]
    public async Task A_runner_that_only_validates_keeps_every_row_at_the_qualification()
    {
        using var factory = new TableApiFactory();
        await factory.ConnectRunnerAsync(TaskKind.ValidatePullRequest);
        using var reader = await SignedIn(factory, "Reader");

        var table = await Table(reader);

        Row(table, "pr:example/shop#2").GetProperty("goesUpTo").GetString().Should().Be("qualification");
        Row(table, "pr:example/shop#2").GetProperty("why").GetString().Should().Be("noRunner");
    }

}
