using System.Net;
using System.Text;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Providers.GitHub.Test;

/// <summary>Whether Gradle builds a repository, read from its tree (ADR 0126).</summary>
public sealed class GitHubRepositoryBuildsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IRepositoryBuilds Builds(string? tree) => GitHubPullRequestFacts.Create(new GitHubOptions { Token = "ghp_secret" }, new Handler(tree));

    [Theory]
    [InlineData("""{ "tree": [ { "type": "blob", "path": "mobile/android/build.gradle.kts" } ] }""", true)]
    [InlineData("""{ "tree": [ { "type": "blob", "path": "package.json" }, { "type": "tree", "path": "build.gradle" } ] }""", false)]
    [InlineData("""{ "truncated": true, "tree": [ { "type": "blob", "path": "settings.gradle" } ] }""", true)]
    public async Task The_tree_of_the_default_branch_says_whether_gradle_builds_the_repository(string tree, bool expected)
    {
        (await Builds(tree).UsesGradleAsync("example/app", Ct)).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{ "truncated": true, "tree": [] }""")]
    [InlineData("""{ "message": "no tree here" }""")]
    [InlineData("not json")]
    public async Task What_cannot_be_read_says_nothing(string? tree)
    {
        (await Builds(tree).UsesGradleAsync("example/app", Ct)).Should().BeNull();
    }

    [Fact]
    public async Task A_name_that_is_not_a_repository_is_not_asked_of_the_forge()
    {
        (await Builds("""{ "tree": [] }""").UsesGradleAsync("jellyfin", Ct)).Should().BeNull();
    }

    private sealed class Handler(string? tree) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(tree is not null && request.RequestUri!.PathAndQuery == "/repos/example/app/git/trees/HEAD?recursive=1"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(tree, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
