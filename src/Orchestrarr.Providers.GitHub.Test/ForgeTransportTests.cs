using System.Net;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using Orchestrarr.Core.Forge;

namespace Orchestrarr.Providers.GitHub.Test;

public sealed class ForgeTransportTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    // A forge that answers every address with its body and an ETag of it, 304 to a read that sends that ETag back, and the rate limit it is given
    private sealed class Forge : HttpMessageHandler
    {
        public List<string> Sent { get; } = [];
        public int Remaining { get; set; } = 4000;
        public TaskCompletionSource? Hold { get; set; }

        // The first call hangs until it is cancelled: a connection that went dead
        public bool FirstHangs { get; set; }
        public string Body { get; set; } = """{ "ok": true }""";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Sent)
            {
                Sent.Add($"{request.Method} {request.RequestUri!.PathAndQuery} {(request.Headers.TryGetValues("If-None-Match", out var tag) ? tag.Single() : "-")}");
            }
            if (Hold is { } hold)
            {
                await hold.Task.WaitAsync(cancellationToken);
            }
            if (FirstHangs && Sent.Count == 1)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            var etag = $"\"{Body.GetHashCode(StringComparison.Ordinal):x}\"";
            var response = request.Method == HttpMethod.Get && request.Headers.TryGetValues("If-None-Match", out var asked) && asked.Contains(etag)
                ? new HttpResponseMessage(HttpStatusCode.NotModified)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body, Encoding.UTF8, "application/json") };
            response.Headers.TryAddWithoutValidation("ETag", etag);
            response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", Remaining.ToString(System.Globalization.CultureInfo.InvariantCulture));
            response.Headers.TryAddWithoutValidation("X-RateLimit-Limit", "5000");
            response.Headers.TryAddWithoutValidation("X-RateLimit-Resource", request.RequestUri.AbsolutePath.EndsWith("/graphql", StringComparison.Ordinal) ? "graphql" : "core");
            response.Headers.TryAddWithoutValidation("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
            return response;
        }
    }

    private static HttpClient Client(ForgeTransport transport, ForgeCallPriority priority, Forge forge, string token = "t1")
    {
        var client = new HttpClient(transport.Handler(priority, forge)) { BaseAddress = new Uri("https://api.forge.example/") };
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [Fact]
    public async Task A_read_asked_again_is_conditional_and_an_unchanged_answer_costs_nothing_and_is_the_same()
    {
        var forge = new Forge();
        var transport = new ForgeTransport();
        var client = Client(transport, ForgeCallPriority.Display, forge);

        var first = await client.GetStringAsync("repos/o/r/pulls?state=open", Ct);
        var again = await client.GetStringAsync("repos/o/r/pulls?state=open", Ct);

        again.Should().Be(first);
        forge.Sent[0].Should().EndWith(" -");
        forge.Sent[1].Should().NotEndWith(" -", "the second read sends back the ETag of the first");
        transport.Usage().Calls.Should().ContainSingle().Which.Should().Be(new ForgeCallCount("pulls", ForgeCallPriority.Display, Full: 1, NotModified: 1, Failed: 0));
    }

    [Fact]
    public async Task What_one_credential_read_is_never_answered_to_another_and_a_changed_answer_is_read_whole()
    {
        var forge = new Forge();
        var transport = new ForgeTransport();

        await Client(transport, ForgeCallPriority.Display, forge, "t1").GetStringAsync("repos/o/r/pulls", Ct);
        await Client(transport, ForgeCallPriority.Display, forge, "t2").GetStringAsync("repos/o/r/pulls", Ct);
        forge.Body = """{ "ok": false }""";
        var changed = await Client(transport, ForgeCallPriority.Display, forge, "t1").GetStringAsync("repos/o/r/pulls", Ct);

        forge.Sent[1].Should().EndWith(" -", "another credential asks without the ETag of the first");
        changed.Should().Contain("false");
    }

    [Fact]
    public async Task The_same_read_asked_while_it_goes_on_is_sent_once_and_both_get_the_answer()
    {
        var forge = new Forge { Hold = new TaskCompletionSource() };
        var transport = new ForgeTransport();
        var client = Client(transport, ForgeCallPriority.Mission, forge);

        var one = client.GetStringAsync("repos/o/r/commits/abc1234/check-runs", Ct);
        var two = client.GetStringAsync("repos/o/r/commits/abc1234/check-runs", Ct);
        await Task.Delay(50, Ct);
        forge.Hold.SetResult();

        (await one).Should().Be(await two);
        forge.Sent.Should().ContainSingle();
        transport.Usage().Merged.Should().Be(1);
    }

    [Theory]
    [InlineData(ForgeCallPriority.Display, 900, true)]
    [InlineData(ForgeCallPriority.Display, 1100, false)]
    [InlineData(ForgeCallPriority.Mission, 200, true)]
    [InlineData(ForgeCallPriority.Mission, 300, false)]
    [InlineData(ForgeCallPriority.Act, 0, false)]
    public async Task A_read_is_held_back_before_it_is_sent_when_what_is_left_is_below_the_reserve_of_its_priority_and_an_act_never_is(ForgeCallPriority priority, int remaining, bool held)
    {
        var forge = new Forge { Remaining = remaining };
        var transport = new ForgeTransport();
        var client = Client(transport, priority, forge);
        await client.GetStringAsync("repos/o/r/branches/main", Ct);

        var again = () => client.GetStringAsync("repos/o/r/pulls", Ct);

        if (held)
        {
            await again.Should().ThrowAsync<ForgeRateLimitedException>();
            forge.Sent.Should().ContainSingle("the second read was not sent");
            transport.Usage().HeldBack.Should().Be(1);
        }
        else
        {
            await again.Should().NotThrowAsync();
        }
        transport.Usage().Limits.Should().ContainSingle().Which.Remaining.Should().Be(remaining);
    }

    [Fact]
    public async Task A_read_that_hangs_gives_up_its_place_at_its_deadline_and_the_next_one_is_sent()
    {
        var forge = new Forge { FirstHangs = true };
        var transport = new ForgeTransport(flightTimeout: TimeSpan.FromMilliseconds(200));
        var client = Client(transport, ForgeCallPriority.Display, forge);

        var first = () => client.GetStringAsync("repos/o/r/pulls", Ct);
        await first.Should().ThrowAsync<OperationCanceledException>();
        await Task.Delay(50, Ct);
        var again = await client.GetStringAsync("repos/o/r/pulls", Ct);

        again.Should().Contain("ok");
        forge.Sent.Should().HaveCount(2, "the dead read did not keep its place");
    }

    [Fact]
    public async Task The_budget_is_each_credentials_own()
    {
        var forge = new Forge { Remaining = 100 };
        var transport = new ForgeTransport();
        await Client(transport, ForgeCallPriority.Act, forge, "merge-token").GetStringAsync("repos/o/r/branches/main", Ct);

        var reader = () => Client(transport, ForgeCallPriority.Display, forge, "read-token").GetStringAsync("repos/o/r/pulls", Ct);

        await reader.Should().NotThrowAsync("the merge token being low says nothing of the reader's quota");
        transport.Usage().Limits.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_reads_of_an_act_are_never_merged_nor_answered_from_an_older_answer()
    {
        var forge = new Forge { Hold = new TaskCompletionSource() };
        var transport = new ForgeTransport();
        var client = Client(transport, ForgeCallPriority.Act, forge);

        var one = client.GetStringAsync("repos/o/r/git/ref/heads/main", Ct);
        var two = client.GetStringAsync("repos/o/r/git/ref/heads/main", Ct);
        await Task.Delay(50, Ct);
        forge.Hold.SetResult();
        await Task.WhenAll(one, two);
        await client.GetStringAsync("repos/o/r/git/ref/heads/main", Ct);

        forge.Sent.Should().HaveCount(3).And.OnlyContain(line => line.EndsWith(" -", StringComparison.Ordinal), "an act reads what it has just written, whole");
    }

    [Fact]
    public async Task An_answer_bigger_than_the_bound_is_refused_and_not_kept()
    {
        var forge = new Forge { Body = "{ \"big\": \"" + new string('x', 5000) + "\" }" };
        var transport = new ForgeTransport(maxBodyBytes: 1000);
        var client = Client(transport, ForgeCallPriority.Display, forge);

        var read = () => client.GetStringAsync("repos/o/r/git/trees/HEAD", Ct);

        await read.Should().ThrowAsync<HttpRequestException>().WithMessage("*bigger than 1000 bytes*");
    }

    [Fact]
    public async Task A_write_is_sent_as_it_is_never_kept_nor_merged()
    {
        var forge = new Forge();
        var transport = new ForgeTransport();
        var client = Client(transport, ForgeCallPriority.Act, forge);

        await client.PutAsync("repos/o/r/pulls/7/merge", new StringContent("{}"), Ct);
        await client.PutAsync("repos/o/r/pulls/7/merge", new StringContent("{}"), Ct);

        forge.Sent.Should().HaveCount(2).And.OnlyContain(line => line.EndsWith(" -", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("https://api.forge.example/repos/o/r/pulls/12/files?page=2", "pulls/files")]
    [InlineData("https://api.forge.example/repos/o/r/commits/0123456789abcdef0123456789abcdef01234567/check-runs", "commits/check-runs")]
    [InlineData("https://api.forge.example/repos/o/r/git/trees/HEAD?recursive=1", "git/trees/HEAD")]
    [InlineData("https://api.forge.example/repos/o/r", "repository")]
    [InlineData("https://api.forge.example/graphql", "graphql")]
    [InlineData("https://forge.example/api/v3/repos/o/r/compare/a1b2c3d...e4f5a6b", "compare")]
    [InlineData("https://api.forge.example/app/installations/12345/access_tokens", "app/*")]
    [InlineData("https://api.forge.example/users/someone", "users/*")]
    public void A_call_is_counted_by_the_family_of_its_address(string url, string family) =>
        ForgeTransport.FamilyOf(new Uri(url)).Should().Be(family);
}
