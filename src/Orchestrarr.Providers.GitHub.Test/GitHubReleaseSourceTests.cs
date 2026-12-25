using System.Net;
using System.Text;
using Orchestrarr.Core.Forge;

namespace Orchestrarr.Providers.GitHub.Test;

public sealed class GitHubReleaseSourceTests
{
    private sealed class Handler(Func<string, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            Paths.Add(path);
            var (status, body) = answer(path);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static GitHubReleaseSource Source(Handler handler) => GitHubReleaseSource.Create(new GitHubOptions { Token = "ghp_secret" }, handler);

    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_newest_pull_request_between_two_branches_is_read_with_its_state_and_when_it_was_merged()
    {
        var handler = new Handler(_ => (HttpStatusCode.OK, """[ { "number": 9, "state": "closed", "merged_at": "2026-12-15T12:00:00Z", "merge_commit_sha": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "head": { "sha": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" } } ]"""));

        var pull = await Source(handler).LatestPullRequestAsync("example/shop", "main", "develop", null, Ct);

        pull.Should().Be(new ReleasePullRequest(9, ReleasePullRequest.Merged, new string('a', 40), new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero), new string('b', 40)));
        handler.Paths.Should().ContainSingle().Which.Should().Contain("base=main").And.Contain("head=example%3Adevelop").And.Contain("state=all").And.Contain("per_page=1&");
    }

    [Theory]
    [InlineData("open", null, ReleasePullRequest.Open)]
    [InlineData("closed", null, ReleasePullRequest.Closed)]
    public async Task A_pull_request_that_is_not_merged_is_open_or_closed(string state, string? mergedAt, string expected)
    {
        var merged = mergedAt is null ? "null" : $"\"{mergedAt}\"";
        var handler = new Handler(_ => (HttpStatusCode.OK, $$"""[ { "number": 4, "state": "{{state}}", "merged_at": {{merged}}, "head": { "sha": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" } } ]"""));

        var pull = await Source(handler).LatestPullRequestAsync("example/shop", "main", "develop", null, Ct);

        pull!.State.Should().Be(expected);
        pull.MergedAt.Should().BeNull();
        pull.MergeCommit.Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, """[ { "number": 4, "state": "open" } ]""")]
    public async Task No_pull_request_that_can_be_read_is_none(HttpStatusCode status, string body)
    {
        (await Source(new Handler(_ => (status, body))).LatestPullRequestAsync("example/shop", "main", "develop", null, Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData("shop", "main", "develop")]
    [InlineData("example/shop", "-main", "develop")]
    [InlineData("example/shop", "main", "a b")]
    public async Task Names_that_are_not_names_are_never_put_in_a_request(string repository, string release, string integration)
    {
        var handler = new Handler(_ => (HttpStatusCode.OK, "[]"));

        (await Source(handler).LatestPullRequestAsync(repository, release, integration, null, Ct)).Should().BeNull();
        handler.Paths.Should().BeEmpty();
    }

    [Fact]
    public async Task The_release_that_the_forge_calls_the_latest_is_read_with_its_tag_and_when_it_was_published()
    {
        var handler = new Handler(_ => (HttpStatusCode.OK, """{ "tag_name": "v1.2.3", "published_at": "2026-12-15T12:05:00Z" }"""));

        var release = await Source(handler).LatestReleaseAsync("example/shop", Ct);

        release.Should().Be(new PublishedRelease("v1.2.3", new DateTimeOffset(2026, 12, 15, 12, 5, 0, TimeSpan.Zero)));
        handler.Paths.Should().ContainSingle().Which.Should().EndWith("/releases/latest");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, """{ "tag_name": "v1" }""")]
    [InlineData(HttpStatusCode.OK, """{ "tag_name": "", "published_at": "2026-12-15T12:05:00Z" }""")]
    public async Task A_repository_with_no_release_that_can_be_read_has_none(HttpStatusCode status, string body)
    {
        (await Source(new Handler(_ => (status, body))).LatestReleaseAsync("example/shop", Ct)).Should().BeNull();
    }

    [Fact]
    public async Task The_release_of_a_commit_is_the_pull_request_at_that_commit_even_when_a_later_one_exists()
    {
        var mine = new string('a', 40);
        var handler = new Handler(_ => (HttpStatusCode.OK, $$"""[ { "number": 22, "state": "closed", "merged_at": "2026-12-15T13:00:00Z", "merge_commit_sha": "{{new string('d', 40)}}", "head": { "sha": "{{new string('c', 40)}}" } }, { "number": 20, "state": "closed", "merged_at": "2026-12-15T12:00:00Z", "merge_commit_sha": "{{new string('b', 40)}}", "head": { "sha": "{{mine}}" } } ]"""));

        (await Source(handler).LatestPullRequestAsync("example/shop", "main", "develop", mine, Ct))!.Number.Should().Be(20, "a later release of the same branches does not hide the one of this commit");
        (await Source(handler).LatestPullRequestAsync("example/shop", "main", "develop", new string('e', 40), Ct))!.Number.Should().Be(22, "no pull request at that commit: the newest is what there is");
        handler.Paths.Should().AllSatisfy(path => path.Should().Contain("per_page=30"));
    }

    [Fact]
    public async Task The_status_of_a_commit_is_the_newest_one_of_its_context()
    {
        var commit = new string('a', 40);
        var handler = new Handler(_ => (HttpStatusCode.OK, """[ { "context": "ci/other", "state": "failure" }, { "context": "deploy/server-1", "state": "success", "description": "applied\nby the deployer" }, { "context": "deploy/server-1", "state": "pending" } ]"""));

        (await Source(handler).CommitStatusAsync("example/shop", commit, "deploy/server-1", Ct)).Should().Be(new CommitStatusRead("success", "applied by the deployer"), "the forge lists the newest first, and what its author wrote comes with it");
        (await Source(handler).CommitStatusAsync("example/shop", commit, "deploy/server-2", Ct)).Should().BeNull();
        handler.Paths.Should().AllSatisfy(path => path.Should().Contain($"/repos/example/shop/commits/{commit}/statuses"));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "{}")]
    [InlineData(HttpStatusCode.OK, """[ { "context": "deploy/server-1", "state": "merged" } ]""")]
    [InlineData(HttpStatusCode.OK, """[ { "context": "deploy/server-1" } ]""")]
    public async Task A_status_that_cannot_be_read_is_none(HttpStatusCode status, string body)
    {
        (await Source(new Handler(_ => (status, body))).CommitStatusAsync("example/shop", new string('a', 40), "deploy/server-1", Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData("example/shop/../x", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("example/shop", "main")]
    [InlineData("example/shop", "aaaa/../../x")]
    public async Task A_commit_that_is_not_a_commit_is_never_put_in_a_request(string repository, string commit)
    {
        var handler = new Handler(_ => (HttpStatusCode.OK, "[]"));

        (await Source(handler).CommitStatusAsync(repository, commit, "deploy/server-1", Ct)).Should().BeNull();
        handler.Paths.Should().BeEmpty();
    }

    [Fact]
    public void A_reader_needs_a_token()
    {
        var create = () => GitHubReleaseSource.Create(new GitHubOptions());

        create.Should().Throw<InvalidOperationException>();
    }
}
