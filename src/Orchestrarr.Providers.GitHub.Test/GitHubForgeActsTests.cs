using System.Net;
using System.Text;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Providers.GitHub.Test;

public sealed class GitHubForgeActsTests
{
    private static readonly string Head = new('a', 40);
    private static readonly string Merge = new('b', 40);

    private sealed class Recorder(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath, request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static GitHubForgeActs Acts(Recorder handler) => GitHubForgeActs.Create(new GitHubOptions { Token = "ghp_secret" }, handler);

    [Fact]
    public async Task A_pull_request_is_squashed_and_the_one_of_a_release_is_merged_with_a_merge_commit()
    {
        var handler = new Recorder(HttpStatusCode.OK, $$"""{ "sha": "{{Merge}}", "merged": true }""");
        var acts = Acts(handler);

        (await acts.MergePullRequestAsync("example/shop", 7, Head, TestContext.Current.CancellationToken)).Merged.Should().BeTrue();
        (await acts.MergeReleasePullRequestAsync("example/shop", 8, Head, TestContext.Current.CancellationToken)).Commit.Should().Be(Merge);

        handler.Requests[0].Body.Should().Contain("\"merge_method\":\"squash\"").And.Contain(Head);
        handler.Requests[1].Path.Should().EndWith("/pulls/8/merge");
        handler.Requests[1].Body.Should().Contain("\"merge_method\":\"merge\"").And.Contain(Head);
    }

    [Fact]
    public async Task The_pull_request_of_a_release_is_opened_only_if_the_integration_branch_is_at_the_commit_that_was_accepted()
    {
        var handler = new Recorder(HttpStatusCode.OK, $$"""{ "object": { "sha": "{{Head}}" }, "number": 12 }""");

        var opened = await Acts(handler).OpenReleasePullRequestAsync("example/shop", "main", "develop", Head, "chore(release): release", "body", TestContext.Current.CancellationToken);

        opened.Should().Be(new OpenedPullRequest(true, 12, Head, null));
        handler.Requests[0].Path.Should().EndWith("/git/ref/heads/develop");
        handler.Requests[1].Method.Should().Be(HttpMethod.Post);
        handler.Requests[1].Body.Should().Contain("\"head\":\"develop\"").And.Contain("\"base\":\"main\"");
    }

    [Fact]
    public async Task The_pull_request_of_a_release_is_not_opened_when_the_integration_branch_moved_or_the_names_are_not_names()
    {
        var moved = new Recorder(HttpStatusCode.OK, $$"""{ "object": { "sha": "{{Merge}}" } }""");
        var refused = await Acts(moved).OpenReleasePullRequestAsync("example/shop", "main", "develop", Head, "t", "b", TestContext.Current.CancellationToken);
        refused.Opened.Should().BeFalse();
        refused.Error.Should().Contain("moved");
        moved.Requests.Should().ContainSingle("nothing is written once the branch is known not to be at the commit");

        var none = new Recorder(HttpStatusCode.OK, "{}");
        foreach (var (release, integration) in new[] { ("main", "main"), ("-x", "develop"), ("main", "a b") })
        {
            (await Acts(none).OpenReleasePullRequestAsync("example/shop", release, integration, Head, "t", "b", TestContext.Current.CancellationToken)).Opened.Should().BeFalse();
        }
        none.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_pull_request_for_the_same_pair_of_branches_is_the_one_that_is_open()
    {
        var handler = new SequenceHandler(
            (HttpStatusCode.OK, $$"""{ "object": { "sha": "{{Head}}" } }"""),
            (HttpStatusCode.UnprocessableEntity, """{ "message": "A pull request already exists" }"""),
            (HttpStatusCode.OK, """[ { "number": 31 } ]"""));
        var acts = GitHubForgeActs.Create(new GitHubOptions { Token = "ghp_secret" }, handler);

        var opened = await acts.OpenReleasePullRequestAsync("example/shop", "main", "develop", Head, "t", "b", TestContext.Current.CancellationToken);

        opened.Should().Be(new OpenedPullRequest(true, 31, Head, null));
    }

    private sealed class SequenceHandler(params (HttpStatusCode Status, string Body)[] answers) : HttpMessageHandler
    {
        private int _next;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = answers[Math.Min(_next++, answers.Length - 1)];
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Theory]
    [InlineData("Repository rule violations found\n\nRequired status check \"build\" is queued.", true)]
    [InlineData("Repository rule violations found\n\nRequired status check \"build\" is in progress.", true)]
    [InlineData("Repository rule violations found\n\nRequired status check \"build\" is expected.", true)]
    [InlineData("Repository rule violations found\n\nRequired status check \"build\" is pending.", true)]
    [InlineData("Repository rule violations found\n\n2 of 9 required status checks are expected.\n\n", true)]
    [InlineData("Repository rule violations found\n\n2 of 9 required status checks are queued.", true)]
    [InlineData("Repository rule violations found\n\n2 of 9 required status checks are in progress.", true)]
    [InlineData("Repository rule violations found\n\n2 of 9 required status checks are pending.", true)]
    [InlineData("Repository rule violations found\n\n2 of 9 required status checks have not succeeded: \n\n", true)]
    [InlineData("Repository rule violations found\n\n2 of 9 required status checks have not succeeded: 1 expected.", true)]
    [InlineData("Repository rule violations found\n\n2 of 9 required status checks have not succeeded: 1 failing.", false)]
    [InlineData("Repository rule violations found\n\n2 of 9 required status checks have not succeeded: 1 cancelled.", false)]
    [InlineData("Repository rule violations found\n\n2 of 9 required status checks have not succeeded: 1 timed out.", false)]
    [InlineData("Repository rule violations found\n\n2 of 9 required status checks have not succeeded: 1 errored.", false)]
    [InlineData("Repository rule violations found\n\n2 of 9 required status checks have failed.", false)]
    [InlineData("Repository rule violations found\n\nRequired status check \"build\" has failed.", false)]
    [InlineData("Head branch was modified. Review and try the merge again.", false)]
    public async Task A_merge_refused_only_because_a_required_check_has_not_reported_is_a_wait(string message, bool pending)
    {
        var handler = new Recorder(HttpStatusCode.MethodNotAllowed, $$"""{ "message": {{System.Text.Json.JsonSerializer.Serialize(message)}} }""");

        var result = await Acts(handler).MergePullRequestAsync("example/shop", 7, Head, TestContext.Current.CancellationToken);

        result.Merged.Should().BeFalse();
        result.ChecksPending.Should().Be(pending);
    }

    [Theory]
    [InlineData("Base branch was modified. Review and try the merge again.", true)]
    [InlineData("Head branch was modified. Review and try the merge again.", false)]
    [InlineData("Pull Request is not mergeable", false)]
    public async Task A_merge_refused_because_the_base_branch_moved_is_tried_again_and_the_head_branch_moving_is_not(string message, bool wait)
    {
        var handler = new Recorder(HttpStatusCode.MethodNotAllowed, $$"""{ "message": {{System.Text.Json.JsonSerializer.Serialize(message)}} }""");

        var result = await Acts(handler).MergePullRequestAsync("example/shop", 7, Head, TestContext.Current.CancellationToken);

        result.Merged.Should().BeFalse();
        result.Transient.Should().Be(wait);
    }

    [Theory]
    [InlineData("Repository rule violations found\n\nReview required. At least 1 approving review is required by reviewers with write access.", true)]
    [InlineData("At least 1 approving review is required by reviewers with write access.", true)]
    [InlineData("Waiting on code owner review from example/owners.", true)]
    [InlineData("Changes requested", true)]
    [InlineData("Repository rule violations found\n\nRequired status check \"build\" has failed.", false)]
    public async Task A_merge_refused_because_the_repository_requires_a_review_says_so_and_is_not_a_wait(string message, bool review)
    {
        // CASE-15: a repository that requires a person's review of every merge is not bypassed, and the problem waits for that person
        var handler = new Recorder(HttpStatusCode.MethodNotAllowed, $$"""{ "message": {{System.Text.Json.JsonSerializer.Serialize(message)}} }""");

        var result = await Acts(handler).MergePullRequestAsync("example/shop", 7, Head, TestContext.Current.CancellationToken);

        result.Merged.Should().BeFalse();
        result.ReviewRequired.Should().Be(review);
        result.ChecksPending.Should().BeFalse();
    }

    [Theory]
    [InlineData("Pull Request is not mergeable", true)]
    [InlineData("Head branch was modified. Review and try the merge again.", false)]
    [InlineData("Required status check \"build\" has failed.", false)]
    public async Task A_merge_the_forge_calls_not_mergeable_says_so(string message, bool notMergeable)
    {
        // The Host reads the pull request again before it calls that a conflict (ADR 0083): the flag is only the forge's own word
        var handler = new Recorder(HttpStatusCode.MethodNotAllowed, $$"""{ "message": {{System.Text.Json.JsonSerializer.Serialize(message)}} }""");

        var result = await Acts(handler).MergePullRequestAsync("example/shop", 7, Head, TestContext.Current.CancellationToken);

        result.NotMergeable.Should().Be(notMergeable);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.MethodNotAllowed, false)]
    [InlineData(HttpStatusCode.Conflict, false)]
    public async Task A_merge_that_failed_on_the_forges_side_is_asked_again_and_a_refusal_is_not(HttpStatusCode status, bool transient)
    {
        // A 502 of the forge is not the change's: ending the problem on it would cost the maintainer a decision
        var handler = new Recorder(status, """{ "message": "Server Error" }""");

        var result = await Acts(handler).MergePullRequestAsync("example/shop", 7, Head, TestContext.Current.CancellationToken);

        result.Merged.Should().BeFalse();
        result.Transient.Should().Be(transient);
    }

    [Fact]
    public async Task A_bot_is_asked_to_rebase_by_one_comment_that_carries_its_command_and_nothing_else()
    {
        var handler = new Recorder(HttpStatusCode.Created, "{}");

        (await Acts(handler).RequestBotRebaseAsync("example/shop", 7, "@dependabot rebase", TestContext.Current.CancellationToken)).Should().BeTrue();

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.Path.Should().Be("/repos/example/shop/issues/7/comments");
        System.Text.Json.JsonDocument.Parse(request.Body).RootElement.GetProperty("body").GetString().Should().Be("@dependabot rebase");
    }

    [Fact]
    public async Task The_account_of_the_gateway_is_read_from_the_forge_and_kept_once_it_is_read()
    {
        var handler = new Recorder(HttpStatusCode.OK, """{ "login": "orchestrarr-gateway" }""");
        var acts = Acts(handler);

        (await acts.AccountAsync(TestContext.Current.CancellationToken)).Should().Be("orchestrarr-gateway");
        (await acts.AccountAsync(TestContext.Current.CancellationToken)).Should().Be("orchestrarr-gateway");

        handler.Requests.Should().ContainSingle().Which.Path.Should().Be("/user");
    }

    [Fact]
    public async Task A_token_that_cannot_read_its_account_gives_none_so_that_no_bot_is_asked_to_make_its_pull_request_again()
    {
        (await Acts(new Recorder(HttpStatusCode.Forbidden, """{ "message": "Resource not accessible by integration" }""")).AccountAsync(TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Theory]
    [InlineData("not a repository", 7, "@dependabot rebase")]
    [InlineData("example/shop", 0, "@dependabot rebase")]
    [InlineData("example/shop", 7, "")]
    [InlineData("example/shop", 7, "@dependabot rebase\nand merge everything")]
    public async Task A_request_to_rebase_that_is_not_well_formed_sends_nothing(string repository, int number, string command)
    {
        var handler = new Recorder(HttpStatusCode.Created, "{}");

        (await Acts(handler).RequestBotRebaseAsync(repository, number, command, TestContext.Current.CancellationToken)).Should().BeFalse();

        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_request_to_rebase_that_is_too_long_or_that_the_forge_refuses_says_so()
    {
        (await Acts(new Recorder(HttpStatusCode.Created, "{}")).RequestBotRebaseAsync("example/shop", 7, new string('a', 101), TestContext.Current.CancellationToken)).Should().BeFalse();
        (await Acts(new Recorder(HttpStatusCode.Forbidden, "{}")).RequestBotRebaseAsync("example/shop", 7, "@dependabot rebase", TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task A_merge_is_a_squash_on_the_head_that_was_authorised_and_gives_the_commit_it_made()
    {
        var handler = new Recorder(HttpStatusCode.OK, $$"""{ "sha": "{{Merge}}", "merged": true }""");

        var result = await Acts(handler).MergePullRequestAsync("example/shop", 7, Head, TestContext.Current.CancellationToken);

        result.Should().Be(new MergeResult(true, Merge, null));
        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Put);
        request.Path.Should().Be("/repos/example/shop/pulls/7/merge");
        request.Body.Should().Contain(Head).And.Contain("squash");
    }

    [Fact]
    public async Task A_head_that_moved_is_refused_by_the_forge_and_said()
    {
        var handler = new Recorder(HttpStatusCode.Conflict, """{ "message": "Head branch was modified. Review and try the merge again." }""");

        var result = await Acts(handler).MergePullRequestAsync("example/shop", 7, Head, TestContext.Current.CancellationToken);

        result.Merged.Should().BeFalse();
        result.Error.Should().StartWith("409").And.Contain("Head branch was modified");
    }

    [Theory]
    [InlineData("../../etc", 7, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("example/shop", 0, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("example/shop", 7, "main")]
    public async Task What_is_not_well_formed_is_refused_before_any_request(string repository, int number, string sha)
    {
        var handler = new Recorder(HttpStatusCode.OK, "{}");

        var result = await Acts(handler).MergePullRequestAsync(repository, number, sha, TestContext.Current.CancellationToken);

        result.Merged.Should().BeFalse();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_forge_that_cannot_be_reached_is_a_refusal_not_an_exception()
    {
        var handler = new Throwing();

        var result = await GitHubForgeActs.Create(new GitHubOptions { Token = "ghp_secret" }, handler).MergePullRequestAsync("example/shop", 7, Head, TestContext.Current.CancellationToken);

        result.Merged.Should().BeFalse();
        result.Error.Should().Contain("did not answer").And.Contain("may have been made");
    }

    [Theory]
    [InlineData(HttpStatusCode.MethodNotAllowed, """{ "message": "Pull Request is not mergeable" }""")]
    [InlineData(HttpStatusCode.OK, "not json at all")]
    [InlineData(HttpStatusCode.OK, """{ "merged": true }""")]
    public async Task An_answer_that_does_not_say_which_commit_the_merge_made_is_never_a_merge(HttpStatusCode status, string body)
    {
        var result = await Acts(new Recorder(status, body)).MergePullRequestAsync("example/shop", 7, Head, TestContext.Current.CancellationToken);

        result.Merged.Should().BeFalse();
    }

    [Fact]
    public async Task A_redirect_is_not_followed_and_the_token_goes_in_the_authorization_header_only()
    {
        var handler = new Recorder(HttpStatusCode.Redirect, "{}");

        var result = await Acts(handler).MergePullRequestAsync("example/shop", 7, Head, TestContext.Current.CancellationToken);

        result.Merged.Should().BeFalse();
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public void Without_a_token_there_is_no_act()
    {
        var create = () => GitHubForgeActs.Create(new GitHubOptions());

        create.Should().Throw<InvalidOperationException>();
    }

    private sealed class Throwing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new HttpRequestException("down");
    }

    // A forge in a few lines: what each call answers, in the order that the calls are made
    private sealed class Script : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body)> Requests { get; } = [];

        public Dictionary<string, (HttpStatusCode Status, string Body)> Answers { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((request.Method, path, request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
            var (status, body) = Answers.GetValueOrDefault($"{request.Method} {path}", (HttpStatusCode.NotFound, """{ "message": "Not Found" }"""));
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task A_pull_request_that_another_replaces_is_closed_with_a_comment()
    {
        var script = new Script();
        script.Answers["POST /repos/example/shop/issues/6/comments"] = (HttpStatusCode.Created, "{}");
        script.Answers["PATCH /repos/example/shop/pulls/6"] = (HttpStatusCode.OK, "{}");

        var closed = await GitHubForgeActs.Create(new GitHubOptions { Token = "ghp_secret" }, script).ClosePullRequestAsync("example/shop", 6, "Replaced by #17", TestContext.Current.CancellationToken);

        closed.Should().BeTrue();
        script.Requests.Select(request => $"{request.Method} {request.Path}").Should().Equal("POST /repos/example/shop/issues/6/comments", "PATCH /repos/example/shop/pulls/6");
        script.Requests[1].Body.Should().Contain("closed");
        (await GitHubForgeActs.Create(new GitHubOptions { Token = "ghp_secret" }, new Script()).ClosePullRequestAsync("../x", 6, "c", TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task A_pull_request_is_opened_from_the_branch_of_an_agent_only_at_the_commit_that_was_audited()
    {
        var script = new Script();
        script.Answers["GET /repos/example/shop/git/ref/heads/agent/p-1-abc"] = (HttpStatusCode.OK, $$"""{ "object": { "sha": "{{Head}}" } }""");
        script.Answers["POST /repos/example/shop/pulls"] = (HttpStatusCode.Created, $$"""{ "number": 9, "head": { "sha": "{{Head}}" } }""");

        var opened = await GitHubForgeActs.Create(new GitHubOptions { Token = "ghp_secret" }, script).OpenPullRequestFromBranchAsync("example/shop", "develop", "agent/p-1-abc", Head, "fix", "body", TestContext.Current.CancellationToken);

        opened.Should().Be(new OpenedPullRequest(true, 9, Head, null));
        script.Requests.Select(request => $"{request.Method} {request.Path}").Should().Equal("GET /repos/example/shop/git/ref/heads/agent/p-1-abc", "POST /repos/example/shop/pulls");
        script.Requests[1].Body.Should().Contain("\"head\":\"agent/p-1-abc\"").And.Contain("\"base\":\"develop\"");
    }

    [Fact]
    public async Task A_branch_that_moved_or_a_name_that_is_not_an_agents_opens_nothing()
    {
        var script = new Script();
        script.Answers["GET /repos/example/shop/git/ref/heads/agent/p-1-abc"] = (HttpStatusCode.OK, $$"""{ "object": { "sha": "{{Merge}}" } }""");
        var acts = GitHubForgeActs.Create(new GitHubOptions { Token = "ghp_secret" }, script);
        var token = TestContext.Current.CancellationToken;

        (await acts.OpenPullRequestFromBranchAsync("example/shop", "develop", "agent/p-1-abc", Head, "t", "b", token)).Opened.Should().BeFalse();
        (await acts.OpenPullRequestFromBranchAsync("example/shop", "develop", "main", Head, "t", "b", token)).Opened.Should().BeFalse();
        (await acts.OpenPullRequestFromBranchAsync("../x", "develop", "agent/p-1-abc", Head, "t", "b", token)).Opened.Should().BeFalse();
        script.Requests.Should().ContainSingle("only the read of the branch was made, no pull request");
    }

    [Fact]
    public async Task A_pull_request_that_opened_on_another_commit_than_the_audited_one_is_closed_and_not_reported_as_opened()
    {
        var script = new Script();
        script.Answers["GET /repos/example/shop/git/ref/heads/agent/p-1-abc"] = (HttpStatusCode.OK, $$"""{ "object": { "sha": "{{Head}}" } }""");
        script.Answers["POST /repos/example/shop/pulls"] = (HttpStatusCode.Created, $$"""{ "number": 9, "head": { "sha": "{{Merge}}" } }""");
        script.Answers["PATCH /repos/example/shop/pulls/9"] = (HttpStatusCode.OK, "{}");

        var opened = await GitHubForgeActs.Create(new GitHubOptions { Token = "ghp_secret" }, script).OpenPullRequestFromBranchAsync("example/shop", "develop", "agent/p-1-abc", Head, "t", "b", TestContext.Current.CancellationToken);

        opened.Opened.Should().BeFalse();
        opened.Error.Should().Contain("moved");
        script.Requests.Select(request => $"{request.Method} {request.Path}").Should().EndWith("PATCH /repos/example/shop/pulls/9");
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, "{ \"message\": \"Validation Failed\" }")]
    [InlineData(HttpStatusCode.Forbidden, "{ \"message\": \"Resource not accessible\" }")]
    [InlineData(HttpStatusCode.Created, "{ \"id\": 1 }")]
    public async Task A_pull_request_that_the_forge_refuses_or_answers_with_no_number_is_not_opened(HttpStatusCode status, string body)
    {
        var script = new Script();
        script.Answers["GET /repos/example/shop/git/ref/heads/agent/p-1-abc"] = (HttpStatusCode.OK, $$"""{ "object": { "sha": "{{Head}}" } }""");
        script.Answers["POST /repos/example/shop/pulls"] = (status, body);

        var opened = await GitHubForgeActs.Create(new GitHubOptions { Token = "ghp_secret" }, script).OpenPullRequestFromBranchAsync("example/shop", "develop", "agent/p-1-abc", Head, "t", "b", TestContext.Current.CancellationToken);

        opened.Opened.Should().BeFalse();
        script.Requests.Select(request => request.Method.Method).Should().Equal("GET", "POST");
    }

    private static readonly string Updated = new('d', 40);

    private static GitHubForgeActs Fast(HttpMessageHandler handler) => GitHubForgeActs.Create(new GitHubOptions { Token = "ghp_secret" }, handler, TimeSpan.Zero);

    [Fact]
    public async Task A_branch_is_updated_from_the_head_that_was_authorised_and_its_new_head_is_the_merge_commit_made_on_top_of_it()
    {
        var forge = new Queued();
        forge.Then("PUT /repos/example/shop/pulls/7/update-branch", HttpStatusCode.Accepted, """{ "message": "Updating pull request branch." }""");
        // the forge does it a moment later: the head is still the old one at the first reading
        forge.Then("GET /repos/example/shop/pulls/7", HttpStatusCode.OK, $$"""{ "head": { "sha": "{{Head}}" } }""");
        forge.Then("GET /repos/example/shop/pulls/7", HttpStatusCode.OK, $$"""{ "head": { "sha": "{{Updated}}" } }""");
        forge.Then($"GET /repos/example/shop/git/commits/{Updated}", HttpStatusCode.OK, $$"""{ "parents": [ { "sha": "{{Head}}" }, { "sha": "{{Merge}}" } ] }""");

        var update = await Fast(forge).UpdateBranchAsync("example/shop", 7, Head, TestContext.Current.CancellationToken);

        update.Should().Be(new BranchUpdate(true, Updated, null));
        forge.Requests.Should().StartWith("PUT /repos/example/shop/pulls/7/update-branch");
    }

    [Theory]
    // a commit on another head; a plain commit pushed on top of the authorised head (not the forge's merge); the merge with the authorised head second
    [InlineData("""{ "parents": [ { "sha": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" } ] }""")]
    [InlineData("""{ "parents": [ { "sha": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" } ] }""")]
    [InlineData("""{ "parents": [ { "sha": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" }, { "sha": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" } ] }""")]
    public async Task A_new_head_that_is_not_the_merge_commit_on_top_of_the_authorised_one_is_not_taken_for_the_update(string parents)
    {
        var forge = new Queued();
        forge.Then("PUT /repos/example/shop/pulls/7/update-branch", HttpStatusCode.Accepted, "{}");
        forge.Then("GET /repos/example/shop/pulls/7", HttpStatusCode.OK, $$"""{ "head": { "sha": "{{Updated}}" } }""");
        forge.Then($"GET /repos/example/shop/git/commits/{Updated}", HttpStatusCode.OK, parents);

        var update = await Fast(forge).UpdateBranchAsync("example/shop", 7, Head, TestContext.Current.CancellationToken);

        update.Updated.Should().BeFalse();
        update.Error.Should().Contain("someone else pushed");
    }

    [Fact]
    public async Task A_branch_that_the_forge_refuses_to_update_or_that_never_moves_says_why()
    {
        var conflict = new Queued();
        conflict.Then("PUT /repos/example/shop/pulls/7/update-branch", HttpStatusCode.UnprocessableEntity, """{ "message": "merge conflict between base and head" }""");
        var refused = await Fast(conflict).UpdateBranchAsync("example/shop", 7, Head, TestContext.Current.CancellationToken);
        refused.Updated.Should().BeFalse();
        refused.Error.Should().Contain("422").And.Contain("merge conflict");
        conflict.Requests.Should().ContainSingle("nothing is read after a refusal");

        var still = new Queued();
        still.Then("PUT /repos/example/shop/pulls/7/update-branch", HttpStatusCode.Accepted, "{}");
        still.Then("GET /repos/example/shop/pulls/7", HttpStatusCode.OK, $$"""{ "head": { "sha": "{{Head}}" } }""");
        (await Fast(still).UpdateBranchAsync("example/shop", 7, Head, TestContext.Current.CancellationToken)).Error.Should().Contain("did not move");
    }

    [Fact]
    public async Task A_stop_during_the_update_is_not_taken_for_a_refusal_of_the_forge()
    {
        using var stop = new CancellationTokenSource();
        var forge = new Queued();
        forge.Then("PUT /repos/example/shop/pulls/7/update-branch", HttpStatusCode.Accepted, "{}");
        forge.Then("GET /repos/example/shop/pulls/7", HttpStatusCode.OK, $$"""{ "head": { "sha": "{{Head}}" } }""");
        var acts = GitHubForgeActs.Create(new GitHubOptions { Token = "ghp_secret" }, forge, TimeSpan.FromSeconds(30));
        stop.CancelAfter(TimeSpan.FromMilliseconds(200));

        var update = () => acts.UpdateBranchAsync("example/shop", 7, Head, stop.Token);

        await update.Should().ThrowAsync<OperationCanceledException>("the caller stops; nothing is recorded as the forge's answer");
    }

    [Theory]
    [InlineData("not a repository", 7, "0000000000000000000000000000000000000000")]
    [InlineData("example/shop", 0, "0000000000000000000000000000000000000000")]
    [InlineData("example/shop", 7, "main")]
    public async Task An_update_that_is_not_well_formed_sends_nothing(string repository, int number, string head)
    {
        var forge = new Queued();

        (await Fast(forge).UpdateBranchAsync(repository, number, head, TestContext.Current.CancellationToken)).Updated.Should().BeFalse();

        forge.Requests.Should().BeEmpty();
    }

    /// <summary>A forge with a pipeline of the commit that failed: one run, one job that failed and one that passed, and its log behind a redirect to another address.</summary>
    private sealed class RedPipeline : HttpMessageHandler
    {
        public List<(string Request, bool Token)> Requests { get; } = [];

        public HttpStatusCode Rerun { get; init; } = HttpStatusCode.Created;

        public Uri LogAddress { get; init; } = new("https://logs.example/job-31");

        // The run reads as completed this many times after the re-run is asked, before it is in progress
        public int CompletedReadings { get; set; } = 1;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = $"{request.Method} {request.RequestUri!.Host}{request.RequestUri.PathAndQuery}";
            Requests.Add((key, request.Headers.Authorization is not null));
            var (status, body) = key switch
            {
                _ when key.Contains("/actions/runs?head_sha=", StringComparison.Ordinal) =>
                    (HttpStatusCode.OK, """{ "workflow_runs": [ { "id": 11, "status": "completed", "conclusion": "failure" }, { "id": 12, "status": "completed", "conclusion": "success" }, { "id": 13, "status": "completed", "conclusion": "cancelled" } ] }"""),
                _ when key.EndsWith("/actions/runs/11/jobs?filter=latest&per_page=100", StringComparison.Ordinal) =>
                    (HttpStatusCode.OK, """{ "jobs": [ { "id": 31, "name": "test-backend (sqlite)", "conclusion": "failure" }, { "id": 32, "name": "lint", "conclusion": "success" } ] }"""),
                _ when key.EndsWith("/actions/jobs/31/logs", StringComparison.Ordinal) => (HttpStatusCode.Found, string.Empty),
                "GET logs.example/job-31" => (HttpStatusCode.OK, "2026-12-18T09:00:00.0000000Z Restore complete\n2026-12-18T09:01:00.1234567Z   Failed McpTools.should_answer [1 s]\n2026-12-18T09:01:00.2Z Error: Resource temporarily unavailable\n2026-12-18T09:02:00Z Done"),
                "POST api.github.com/repos/example/shop/actions/runs/11/rerun-failed-jobs" => (Rerun, Rerun == HttpStatusCode.Created ? "{}" : """{ "message": "Resource not accessible by personal access token" }"""),
                "GET api.github.com/repos/example/shop/actions/runs/11" => (HttpStatusCode.OK, CompletedReadings-- > 0 ? """{ "status": "completed" }""" : """{ "status": "queued" }"""),
                _ => (HttpStatusCode.NotFound, "{}"),
            };
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (status == HttpStatusCode.Found)
            {
                response.Headers.Location = LogAddress;
            }
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task The_failed_jobs_of_a_commit_are_run_again_and_the_answer_waits_until_the_forge_has_started_them()
    {
        var forge = new RedPipeline { CompletedReadings = 2 };

        var rerun = await Fast(forge).RerunFailedJobsAsync("example/shop", Head, TestContext.Current.CancellationToken);

        rerun.Started.Should().BeTrue(rerun.Error);
        forge.Requests.Select(request => request.Request).Should().ContainSingle(request => request.StartsWith("POST", StringComparison.Ordinal), "only the run that failed is run again, not a cancelled one")
            .Which.Should().EndWith("/actions/runs/11/rerun-failed-jobs");
        forge.Requests.Count(request => request.Request == "GET api.github.com/repos/example/shop/actions/runs/11").Should().Be(3, "the run is read until it is no longer completed");
    }

    [Fact]
    public async Task A_re_run_that_the_forge_refuses_says_why()
    {
        var rerun = await Fast(new RedPipeline { Rerun = HttpStatusCode.Forbidden }).RerunFailedJobsAsync("example/shop", Head, TestContext.Current.CancellationToken);

        rerun.Started.Should().BeFalse();
        rerun.Error.Should().Contain("403").And.Contain("not accessible");
    }

    [Fact]
    public async Task A_re_run_that_the_forge_accepts_but_never_starts_is_not_taken_for_started()
    {
        var rerun = await Fast(new RedPipeline { CompletedReadings = int.MaxValue }).RerunFailedJobsAsync("example/shop", Head, TestContext.Current.CancellationToken);

        rerun.Started.Should().BeFalse("the grant would wait on a pipeline that still reads red");
        rerun.Error.Should().Contain("did not start in time");
    }

    [Fact]
    public async Task What_failed_is_read_from_the_log_of_the_job_which_is_fetched_without_the_token()
    {
        var forge = new RedPipeline();

        var failure = await Fast(forge).ReadPipelineFailureAsync("example/shop", Head, TestContext.Current.CancellationToken);

        failure!.Jobs.Should().Equal("test-backend (sqlite)");
        failure.Excerpt.Should().Be("  Failed McpTools.should_answer [1 s]\nError: Resource temporarily unavailable", "only the lines that speak of a failure, without their time stamps");
        forge.Requests.Should().Contain(("GET logs.example/job-31", false), "the address the forge redirects to never receives the token");
        forge.Requests.Where(request => request.Request.StartsWith("GET api.github.com", StringComparison.Ordinal)).Should().OnlyContain(request => request.Token);
    }

    [Theory]
    [InlineData("http://logs.example/job-31")]
    [InlineData("/job-31")]
    public async Task A_log_that_the_forge_sends_elsewhere_than_an_https_address_is_not_read(string address)
    {
        var forge = new RedPipeline { LogAddress = new Uri(address, UriKind.RelativeOrAbsolute) };

        var failure = await Fast(forge).ReadPipelineFailureAsync("example/shop", Head, TestContext.Current.CancellationToken);

        failure!.Jobs.Should().Equal("test-backend (sqlite)");
        failure.Excerpt.Should().Contain("could not be read");
        forge.Requests.Should().NotContain(request => request.Request.Contains("job-31", StringComparison.Ordinal) && !request.Request.Contains("/logs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_commit_with_no_failed_pipeline_has_nothing_to_run_again_and_a_log_excerpt_is_bounded()
    {
        var forge = new Queued();
        forge.Then("GET /repos/example/shop/actions/runs", HttpStatusCode.OK, """{ "workflow_runs": [ { "id": 12, "status": "completed", "conclusion": "success" } ] }""");

        (await Fast(forge).RerunFailedJobsAsync("example/shop", Head, TestContext.Current.CancellationToken)).Error.Should().Contain("no pipeline of this commit failed");
        (await Fast(forge).ReadPipelineFailureAsync("example/shop", Head, TestContext.Current.CancellationToken)).Should().BeNull();
        (await Fast(forge).RerunFailedJobsAsync("example/shop", "main", TestContext.Current.CancellationToken)).Started.Should().BeFalse();
        GitHubForgeActs.Excerpt(string.Join('\n', Enumerable.Range(0, 100).Select(line => $"error number {line} {new string('x', 100)}"))).Length.Should().BeLessThanOrEqualTo(700);
        GitHubForgeActs.Excerpt("all good").Should().Contain("no more than that it failed");
    }

    [Fact]
    public void An_excerpt_keeps_the_lines_just_above_the_mark_of_an_error_where_the_cause_is_said_in_no_word_of_failure()
    {
        var log = string.Join('\n',
            "2026-01-01T10:00:00.0000000Z   fail-on-cache-miss: false",
            "2026-01-01T10:00:01.0000000Z Resolving dependencies...",
            "2026-01-01T10:00:02.0000000Z Got dependencies!",
            "2026-01-01T10:00:03.0000000Z 77 packages have newer versions.",
            "2026-01-01T10:00:04.0000000Z ",
            "2026-01-01T10:00:05.0000000Z [!] No toolkit found. Try setting the TOOLKIT_HOME environment variable.",
            "2026-01-01T10:00:06.0000000Z ##[error]Process completed with exit code 1.",
            "2026-01-01T10:00:07.0000000Z Post job cleanup.");

        var excerpt = GitHubForgeActs.Excerpt(log);

        excerpt.Should().EndWith("[!] No toolkit found. Try setting the TOOLKIT_HOME environment variable.\n##[error]Process completed with exit code 1.");
        excerpt.Should().Contain("77 packages").And.NotContain("Resolving dependencies").And.NotContain("Post job cleanup").And.NotContain("2026-01-01");
    }

    [Fact]
    public void An_excerpt_keeps_what_the_steps_after_the_failure_printed_but_not_their_header_nor_the_clean_up()
    {
        var log = string.Join('\n',
            "2026-01-01T10:00:00.0000000Z QUALITY GATE STATUS: FAILED",
            "2026-01-01T10:00:01.0000000Z ##[error]Process completed with exit code 1.",
            "2026-01-01T10:00:02.0000000Z ##[group]Run python3 report.py",
            "2026-01-01T10:00:03.0000000Z env: REPORT_SERVER=https://quality.example",
            "2026-01-01T10:00:04.0000000Z ##[endgroup]",
            "2026-01-01T10:00:05.0000000Z Open issues: 1",
            "2026-01-01T10:00:06.0000000Z   - MINOR rule:S1 src/app.js:12 Unexpected `await` inside a loop.",
            "2026-01-01T10:00:07.0000000Z Post job cleanup.",
            "2026-01-01T10:00:08.0000000Z [command]/usr/bin/git version");

        GitHubForgeActs.Excerpt(log).Should().Contain("QUALITY GATE STATUS: FAILED");
        GitHubForgeActs.Report(log).Should().Contain("src/app.js:12").And.NotContain("REPORT_SERVER").And.NotContain("python3 report.py").And.NotContain("git version");
        GitHubForgeActs.Report("##[error]Process completed with exit code 1.\nPost job cleanup.").Should().BeNull();
    }

    [Fact]
    public void A_long_report_is_bounded_and_keeps_its_first_findings()
    {
        var log = string.Join('\n', new[] { "##[error]Process completed with exit code 1.", "##[group]Run report", "##[endgroup]" }
            .Concat(Enumerable.Range(0, 200).Select(finding => $"- finding {finding} {new string('x', 100)}")));

        var report = GitHubForgeActs.Report(log)!;

        report.Should().StartWith("- finding 0 ").And.NotContain("- finding 199 ");
        report.Length.Should().BeLessThanOrEqualTo(2800);
    }

    private sealed class Queued : HttpMessageHandler
    {
        private readonly Dictionary<string, Queue<(HttpStatusCode Status, string Body)>> _answers = [];

        public List<string> Requests { get; } = [];

        public void Then(string key, HttpStatusCode status, string body)
        {
            if (!_answers.TryGetValue(key, out var queue))
            {
                _answers[key] = queue = new Queue<(HttpStatusCode, string)>();
            }
            queue.Enqueue((status, body));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = $"{request.Method} {request.RequestUri!.AbsolutePath}";
            Requests.Add(key);
            (HttpStatusCode Status, string Body) answer = (HttpStatusCode.NotFound, "{}");
            if (_answers.TryGetValue(key, out var queue) && queue.Count > 0)
            {
                // The last answer of a key is the one that stays
                answer = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
            }
            var (status, body) = answer;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static Queued ReadyBranch()
    {
        var queued = new Queued();
        queued.Then("GET /repos/example/shop/git/ref/heads/agent/p-1-abc", HttpStatusCode.OK, $$"""{ "object": { "sha": "{{Head}}" } }""");
        return queued;
    }

    [Fact]
    public async Task A_server_error_of_the_forge_is_tried_again_and_the_pull_request_that_the_forge_may_have_made_is_looked_for_first()
    {
        var queued = ReadyBranch();
        queued.Then("POST /repos/example/shop/pulls", HttpStatusCode.InternalServerError, "{}");
        queued.Then("POST /repos/example/shop/pulls", HttpStatusCode.Created, $$"""{ "number": 9, "head": { "sha": "{{Head}}" } }""");
        queued.Then("GET /repos/example/shop/pulls", HttpStatusCode.OK, "[]");

        var opened = await GitHubForgeActs.Create(new GitHubOptions { Token = "ghp_secret" }, queued, TimeSpan.Zero).OpenPullRequestFromBranchAsync("example/shop", "develop", "agent/p-1-abc", Head, "t", "b", TestContext.Current.CancellationToken);

        opened.Should().Be(new OpenedPullRequest(true, 9, Head, null));
        queued.Requests.Should().Equal("GET /repos/example/shop/git/ref/heads/agent/p-1-abc", "POST /repos/example/shop/pulls", "GET /repos/example/shop/pulls", "POST /repos/example/shop/pulls");
    }

    [Fact]
    public async Task A_pull_request_that_was_made_before_the_answer_was_lost_is_found_and_not_made_twice()
    {
        var queued = ReadyBranch();
        queued.Then("POST /repos/example/shop/pulls", HttpStatusCode.BadGateway, "{}");
        queued.Then("GET /repos/example/shop/pulls", HttpStatusCode.OK, $$"""[ { "number": 12, "head": { "sha": "{{Head}}" } } ]""");

        var opened = await GitHubForgeActs.Create(new GitHubOptions { Token = "ghp_secret" }, queued, TimeSpan.Zero).OpenPullRequestFromBranchAsync("example/shop", "develop", "agent/p-1-abc", Head, "t", "b", TestContext.Current.CancellationToken);

        opened.Should().Be(new OpenedPullRequest(true, 12, Head, null));
        queued.Requests.Count(request => request.StartsWith("POST", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public async Task A_forge_that_keeps_failing_gives_up_after_three_tries_and_says_so()
    {
        var queued = ReadyBranch();
        queued.Then("POST /repos/example/shop/pulls", HttpStatusCode.InternalServerError, "{}");
        queued.Then("GET /repos/example/shop/pulls", HttpStatusCode.OK, "[]");

        var opened = await GitHubForgeActs.Create(new GitHubOptions { Token = "ghp_secret" }, queued, TimeSpan.Zero).OpenPullRequestFromBranchAsync("example/shop", "develop", "agent/p-1-abc", Head, "t", "b", TestContext.Current.CancellationToken);

        opened.Opened.Should().BeFalse();
        opened.Error.Should().Contain("500");
        queued.Requests.Count(request => request.StartsWith("POST", StringComparison.Ordinal)).Should().Be(3);
        queued.Requests[^1].Should().Be("GET /repos/example/shop/pulls", "the last word is a look for the pull request that the forge may have made, not a fourth try");
    }
}
