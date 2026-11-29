using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;

namespace Orchestrarr.Host.Test;

public sealed class ForgeEventsApiFactory : AccountsApiFactory
{
    public const string Secret = "the secret of the events of the forge, long enough";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("GitHub:WebhookSecret", Secret);
    }
}

public sealed class ForgeEventsApiTests(ForgeEventsApiFactory factory) : IClassFixture<ForgeEventsApiFactory>
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static HttpRequestMessage Event(byte[] body, string? signature, string kind = "pull_request")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/forge/events") { Content = new ByteArrayContent(body) };
        request.Headers.Add("X-GitHub-Event", kind);
        request.Headers.Add("X-GitHub-Delivery", Guid.NewGuid().ToString());
        if (signature is not null)
        {
            request.Headers.Add("X-Hub-Signature-256", signature);
        }
        return request;
    }

    private static string Sign(byte[] body) => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(ForgeEventsApiFactory.Secret), body));

    [Fact]
    public async Task An_event_signed_with_the_secret_is_taken_with_no_session_and_one_that_is_not_is_refused()
    {
        var client = factory.CreateClient();
        var body = Encoding.UTF8.GetBytes("""{ "repository": { "full_name": "example/shop" } }""");

        (await client.SendAsync(Event(body, Sign(body)), Ct)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await client.SendAsync(Event(body, "sha256=" + new string('0', 64)), Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.SendAsync(Event(body, null), Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_body_bigger_than_an_event_is_not_read()
    {
        var client = factory.CreateClient();
        var body = new byte[Orchestrarr.Providers.GitHub.GitHubForgeEvents.MaxBody + 1];

        (await client.SendAsync(Event(body, Sign(body)), Ct)).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }
}

public sealed class ForgeUsageApiTests(AccountsApiFactory factory) : IClassFixture<AccountsApiFactory>
{
    [Fact]
    public async Task The_use_of_the_forge_is_read_by_a_person_signed_in_and_never_names_a_credential()
    {
        var anonymous = await factory.CreateClient().GetAsync("/api/v1/forge/usage", TestContext.Current.CancellationToken);
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(Orchestrarr.Host.Accounts.RequestIntegrityMiddleware.HeaderName, "test");
        (await client.PostAsJsonAsync("/api/v1/auth/login", new { name = AccountsApiFactory.AdminName, password = AccountsApiFactory.AdminPassword }, TestContext.Current.CancellationToken)).StatusCode.Should().Be(HttpStatusCode.OK);
        var answer = await client.GetAsync("/api/v1/forge/usage", TestContext.Current.CancellationToken);
        var body = await answer.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        answer.StatusCode.Should().Be(HttpStatusCode.OK);
        body.Should().Contain("\"calls\"").And.Contain("\"limits\"").And.NotContain("Bearer");
    }
}

public sealed class NoForgeEventsApiTests(AccountsApiFactory factory) : IClassFixture<AccountsApiFactory>
{
    [Fact]
    public async Task Without_a_secret_there_is_no_route_for_the_events()
    {
        var events = await factory.CreateClient().PostAsync("/api/v1/forge/events", new StringContent("{}"), TestContext.Current.CancellationToken);

        events.StatusCode.Should().NotBe(HttpStatusCode.Accepted, "nothing takes an event");
        factory.Services.GetService(typeof(Orchestrarr.Core.Forge.IForgeEvents)).Should().BeNull("without a secret the events are not received at all");
    }
}
