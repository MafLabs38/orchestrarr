using Orchestrarr.Core.Applications;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;

namespace Orchestrarr.Providers.GitHub.Test;

/// <summary>A push credential is an installation token of the agents' App, for one repository, with the permission on the workflows only when it is asked for, and handed out only when the forge granted exactly that (ADR 0057).</summary>
public sealed class GitHubAppPushCredentialsTests : IDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private readonly RSA _key = RSA.Create(2048);
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.Zero));

    public void Dispose() => _key.Dispose();

    private sealed class Forge(string? granted, bool guarded = true, bool mainExists = true, bool mainGuarded = true, bool failRules = false, bool productionGuarded = false, string integrationRules = "update,deletion", string? mainRules = null) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Authorization, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (failRules && path.Contains("/rules/", StringComparison.Ordinal))
            {
                Requests.Add((request.Method, path, request.Headers.Authorization?.Parameter, string.Empty));
                throw new HttpRequestException("the forge did not answer");
            }
            Requests.Add((request.Method, path, request.Headers.Authorization?.Parameter, request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
            var body = path switch
            {
                "/repos/example/shop/installation" => """{ "id": 4242 }""",
                "/app/installations/4242/access_tokens" when granted is not null => $$"""{ "token": "ghs_the_token", "expires_at": "2026-11-27T10:00:00Z", "permissions": {{granted}} }""",
                "/repos/example/shop" => """{ "default_branch": "develop" }""",
                "/repos/example/shop/rules/branches/develop" => guarded ? $"[ {string.Join(", ", integrationRules.Split(',').Select(type => $$"""{ "type": "{{type}}" }"""))} ]" : """[ { "type": "pull_request" }, { "type": "deletion" } ]""",
                "/repos/example/shop/branches/main" when mainExists => """{ "name": "main" }""",
                "/repos/example/shop/rules/branches/main" when mainRules is not null => $"[ {string.Join(", ", mainRules.Split(',').Select(type => $$"""{ "type": "{{type}}" }"""))} ]",
                "/repos/example/shop/rules/branches/main" => mainGuarded ? """[ { "type": "update" }, { "type": "deletion" } ]""" : """[ { "type": "update" } ]""",
                "/repos/example/shop/branches/production" => """{ "name": "production" }""",
                "/repos/example/shop/rules/branches/production" => productionGuarded ? """[ { "type": "update" }, { "type": "deletion" } ]""" : """[ { "type": "deletion" } ]""",
                "/installation/token" => "{}",
                _ => null,
            };
            return body is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private GitHubAppPushCredentials Credentials(Forge forge, bool mergeDoesNotDeploy = false) =>
        GitHubAppPushCredentials.Create(new GitHubOptions(), "Iv23example", _key.ExportRSAPrivateKeyPem(), forge, _time, described: repository => new ApplicationDescription($"repository:{repository}", "own", repository, MergeDoesNotDeploy: mergeDoesNotDeploy));

    [Fact]
    public async Task A_credential_is_asked_for_one_repository_with_the_permissions_of_the_operation_under_an_assertion_signed_by_the_app()
    {
        var forge = new Forge("""{ "contents": "write", "metadata": "read" }""");
        using var credentials = Credentials(forge);

        var issued = await credentials.IssueAsync("example/shop", pipelines: false, Ct);

        issued.Should().NotBeNull();
        issued.Token.Should().Be("ghs_the_token");
        issued.ExpiresAt.Should().Be(new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero));
        issued.Permissions.Should().Equal("contents:write");
        var asked = forge.Requests.Single(request => request.Path.EndsWith("/access_tokens", StringComparison.Ordinal));
        using var body = JsonDocument.Parse(asked.Body);
        body.RootElement.GetProperty("repositories").EnumerateArray().Select(name => name.GetString()).Should().Equal("shop");
        body.RootElement.GetProperty("permissions").EnumerateObject().Select(permission => $"{permission.Name}:{permission.Value.GetString()}").Should().Equal("contents:write");

        var parts = asked.Authorization!.Split('.');
        parts.Should().HaveCount(3);
        _key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).Should().BeTrue("the assertion is signed with the App's key");
        using var payload = JsonDocument.Parse(FromBase64Url(parts[1]));
        payload.RootElement.GetProperty("iss").GetString().Should().Be("Iv23example");
        (payload.RootElement.GetProperty("exp").GetInt64() - _time.GetUtcNow().ToUnixTimeSeconds()).Should().BeLessThanOrEqualTo(600, "the forge refuses an assertion valid more than ten minutes");
    }

    [Fact]
    public async Task The_permission_on_the_workflows_is_asked_only_when_the_operation_justifies_it()
    {
        var forge = new Forge("""{ "contents": "write", "workflows": "write", "metadata": "read" }""");
        using var credentials = Credentials(forge);

        var issued = await credentials.IssueAsync("example/shop", pipelines: true, Ct);

        issued!.Permissions.Should().Equal("contents:write", "workflows:write");
        forge.Requests.Single(request => request.Path.EndsWith("/access_tokens", StringComparison.Ordinal)).Body.Should().Contain("\"workflows\":\"write\"");
    }

    [Theory]
    [InlineData("""{ "contents": "write", "workflows": "write", "metadata": "read" }""")]
    [InlineData("""{ "contents": "write", "administration": "write" }""")]
    [InlineData("""{ "contents": "read" }""")]
    public async Task A_token_that_may_do_more_or_less_than_what_was_asked_is_not_handed_out(string granted)
    {
        using var credentials = Credentials(new Forge(granted));

        (await credentials.IssueAsync("example/shop", pipelines: false, Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData("example/elsewhere")]
    [InlineData("not a repository")]
    public async Task No_credential_is_made_for_a_repository_the_app_is_not_on_or_a_name_that_is_not_one(string repository)
    {
        var forge = new Forge("""{ "contents": "write" }""");
        using var credentials = Credentials(forge);

        (await credentials.IssueAsync(repository, pipelines: false, Ct)).Should().BeNull();
        forge.Requests.Should().NotContain(request => request.Path.EndsWith("/access_tokens", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_credential_is_revoked_with_itself_and_one_that_is_no_longer_valid_counts_as_revoked()
    {
        var forge = new Forge("""{ "contents": "write" }""");
        using var credentials = Credentials(forge);

        (await credentials.RevokeAsync("ghs_the_token", Ct)).Should().BeTrue();
        var request = forge.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Delete);
        request.Path.Should().Be("/installation/token");
        request.Authorization.Should().Be("ghs_the_token", "the token revokes itself; the App's key is not needed");
    }

    [Fact]
    public async Task No_credential_is_handed_out_where_the_forge_does_not_keep_it_from_merging_and_the_one_made_is_revoked()
    {
        var forge = new Forge("""{ "contents": "write" }""", guarded: false);
        using var credentials = Credentials(forge);

        (await credentials.IssueAsync("example/shop", pipelines: false, Ct)).Should().BeNull("a token that writes contents could merge a pull request through the API on a default branch that any writer may update");
        using (var unguardedMain = Credentials(new Forge("""{ "contents": "write" }""", mainGuarded: false)))
        {
            (await unguardedMain.IssueAsync("example/shop", pipelines: false, Ct)).Should().BeNull("a release pull request into main could be merged as well");
        }
        using (var noMain = Credentials(new Forge("""{ "contents": "write" }""", mainExists: false, mainGuarded: false)))
        {
            (await noMain.IssueAsync("example/shop", pipelines: false, Ct)).Should().NotBeNull("a repository with no main has only its default branch to guard");
        }
        forge.Requests.Should().Contain(request => request.Method == HttpMethod.Delete && request.Path == "/installation/token" && request.Authorization == "ghs_the_token");
    }

    // ADR 0118: an integration branch whose merge is declared not to deploy may take pull requests only, so that its admin merges with the ordinary button
    [Fact]
    public async Task An_integration_branch_whose_merge_does_not_deploy_may_take_pull_requests_only()
    {
        using var credentials = Credentials(new Forge("""{ "contents": "write" }""", integrationRules: "pull_request,deletion"), mergeDoesNotDeploy: true);

        (await credentials.IssueAsync("example/shop", pipelines: false, Ct)).Should().NotBeNull();
    }

    [Theory]
    [InlineData("pull_request,deletion", false, "its merge may deploy: only the update rule keeps the token from merging")]
    [InlineData("pull_request", true, "the branch could be deleted")]
    [InlineData("non_fast_forward,deletion", true, "the token could push to the branch")]
    public async Task No_credential_is_handed_out_where_the_integration_branch_is_not_kept_from_the_token(string rules, bool mergeDoesNotDeploy, string because)
    {
        using var credentials = Credentials(new Forge("""{ "contents": "write" }""", integrationRules: rules), mergeDoesNotDeploy);

        (await credentials.IssueAsync("example/shop", pipelines: false, Ct)).Should().BeNull(because);
    }

    [Fact]
    public async Task The_branches_that_deploy_keep_the_update_rule_whatever_the_description_says()
    {
        // main takes pull requests only and cannot be deleted: declaring that a merge does not deploy relaxes the integration branch, never main
        using var credentials = Credentials(new Forge("""{ "contents": "write" }""", integrationRules: "pull_request,deletion", mainRules: "pull_request,deletion"), mergeDoesNotDeploy: true);

        (await credentials.IssueAsync("example/shop", pipelines: false, Ct)).Should().BeNull();
    }

    [Fact]
    public async Task The_release_branch_that_the_description_declares_is_guarded_whatever_its_name()
    {
        GitHubAppPushCredentials Declared(Forge forge) => GitHubAppPushCredentials.Create(new GitHubOptions(), "Iv23example", _key.ExportRSAPrivateKeyPem(), forge, _time, described: repository => repository == "example/shop" ? new ApplicationDescription($"repository:{repository}", "own", repository, MergeDoesNotDeploy: true, ReleaseBranch: "production") : null);

        using (var open = Declared(new Forge("""{ "contents": "write" }""")))
        {
            (await open.IssueAsync("example/shop", pipelines: false, Ct)).Should().BeNull("the agent could push to the branch that deploys, and nothing would have seen it");
        }
        using (var guarded = Declared(new Forge("""{ "contents": "write" }""", productionGuarded: true)))
        {
            (await guarded.IssueAsync("example/shop", pipelines: false, Ct)).Should().NotBeNull();
        }
    }

    [Fact]
    public async Task A_token_made_and_then_not_checked_because_the_forge_failed_is_revoked()
    {
        var forge = new Forge("""{ "contents": "write" }""", failRules: true);
        using var credentials = Credentials(forge);

        (await credentials.IssueAsync("example/shop", pipelines: false, Ct)).Should().BeNull();
        forge.Requests.Should().Contain(request => request.Method == HttpMethod.Delete && request.Path == "/installation/token", "a token that is live is never left behind by an error");
    }

    [Fact]
    public void A_key_that_is_not_a_pem_rsa_key_is_refused_at_start() =>
        FluentActions.Invoking(() => GitHubAppPushCredentials.Create(new GitHubOptions(), "Iv23example", "not a key")).Should().Throw<InvalidOperationException>();

    private static byte[] FromBase64Url(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '='));
    }
}
