using System.Net;
using System.Text;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Providers.GitHub.Test;

public sealed class GitHubRepositoryFramesTests
{
    private const string Head = "1111111111111111111111111111111111111111";
    private const string Blob = "3333333333333333333333333333333333333333";
    private readonly Dictionary<string, string> _routes = new(StringComparer.Ordinal);
    private readonly List<string> _asked = [];
    private readonly Dictionary<string, string> _byRef = new(StringComparer.Ordinal);

    private IRepositoryFrames Frames() => GitHubPullRequestFacts.Create(new GitHubOptions { Token = "ghp_secret" }, new Handler(_routes, _asked, _byRef));

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private void Serve(string workflow, string settings = """{ "default_workflow_permissions": "read", "can_approve_pull_request_reviews": false }""")
    {
        _routes["/repos/example/app"] = """{ "default_branch": "main" }""";
        _routes["/repos/example/app/branches/main"] = $$"""{ "commit": { "sha": "{{Head}}" } }""";
        _routes["/repos/example/app/actions/permissions/workflow"] = settings;
        _routes["/repos/example/app/contents/.github/workflows"] = $$"""
            [ { "type": "file", "path": ".github/workflows/ci.yml", "sha": "{{Blob}}" }, { "type": "file", "path": ".github/workflows/README.md", "sha": "{{Blob}}" } ]
            """;
        _routes[$"/repos/example/app/git/blobs/{Blob}"] = $$"""{ "encoding": "base64", "content": "{{Base64(workflow)}}" }""";
    }

    [Fact]
    public async Task The_frame_is_read_from_the_default_branch_its_settings_and_its_workflows()
    {
        Serve("on: [push, pull_request]\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n      - run: npm test\n");

        var frame = await Frames().ReadAsync("example/app", mergeDeclaredNotToDeploy: true, false, null, TestContext.Current.CancellationToken);

        frame.MergeMayDeploy.Should().BeFalse();
        frame.BranchCanReachWriteCredential.Should().BeFalse();
        _asked.Should().Contain($"/repos/example/app/contents/.github/workflows?ref={Head}", "the workflows are those of the head that a merge goes onto");
    }

    [Fact]
    public async Task The_release_branch_that_the_description_names_reaches_the_judgement_of_the_workflows()
    {
        Serve("on:\n  push:\n    branches: [main]\njobs:\n  image:\n    runs-on: ubuntu-latest\n    permissions:\n      packages: write\n    steps:\n      - uses: docker/build-push-action@v7\n");

        (await Frames().ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken)).MergeMayDeploy.Should().BeTrue();
        (await Frames().ReadAsync("example/app", true, true, null, TestContext.Current.CancellationToken)).MergeMayDeploy.Should().BeFalse("what the default branch builds and publishes is the integration of a repository released by a branch");
    }

    [Fact]
    public async Task The_runners_that_the_operator_accepts_reach_the_judgement_of_the_workflows_with_whatever_token_reads()
    {
        Serve("on:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: self-hosted\n    steps:\n      - run: make\n");
        var accepting = new GitHubOptions { Token = "ghp_secret", OwnRunnersAccepted = true };
        IRepositoryFrames accepted = GitHubPullRequestFacts.Create(accepting.WithToken("ghp_other"), new Handler(_routes, _asked, _byRef));

        (await Frames().ReadAsync("example/app", true, true, null, TestContext.Current.CancellationToken)).MergeMayDeploy.Should().BeTrue("nothing is accepted by default");
        (await accepted.ReadAsync("example/app", true, true, null, TestContext.Current.CancellationToken)).MergeMayDeploy.Should().BeFalse("the setting travels with the options, whatever the token");
    }

    [Fact]
    public async Task A_workflow_of_the_base_context_and_a_setting_of_the_repository_are_read()
    {
        Serve("on: pull_request_target\njobs: {}\n", """{ "default_workflow_permissions": "write", "can_approve_pull_request_reviews": true }""");

        var frame = await Frames().ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken);

        frame.BranchCanReachWriteCredential.Should().BeTrue();
        frame.Notices.Should().Contain(reason => reason.Contains("ci.yml") && reason.Contains("pull_request_target"))
            .And.Contain(reason => reason.Contains("can write")).And.Contain(reason => reason.Contains("approve"));
    }

    [Fact]
    public async Task A_repository_with_no_workflow_has_nothing_that_raises_the_answer()
    {
        Serve("on: push\n");
        _routes.Remove("/repos/example/app/contents/.github/workflows");

        var frame = await Frames().ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken);

        frame.MergeMayDeploy.Should().BeFalse();
        frame.BranchCanReachWriteCredential.Should().BeFalse();
    }

    [Fact]
    public async Task Settings_that_cannot_be_read_leave_the_agents_branch_unknown()
    {
        Serve("on: push\n");
        _routes.Remove("/repos/example/app/actions/permissions/workflow");

        var frame = await Frames().ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken);

        frame.BranchCanReachWriteCredential.Should().BeNull();
        frame.MergeMayDeploy.Should().BeFalse("the workflows were read");
    }

    [Theory]
    [InlineData("blob")]
    [InlineData("listing")]
    [InlineData("large")]
    public async Task Workflows_that_cannot_be_read_leave_both_unknown(string what)
    {
        Serve("on: push\n");
        switch (what)
        {
            case "blob":
                _routes.Remove($"/repos/example/app/git/blobs/{Blob}");
                break;
            case "listing":
                _routes["/repos/example/app/contents/.github/workflows"] = """{ "message": "not a listing" }""";
                break;
            default:
                _routes["/repos/example/app/contents/.github/workflows"] = $$"""[ { "type": "file", "path": ".github/workflows/ci.yml", "sha": "{{Blob}}", "size": 9000000 } ]""";
                break;
        }

        var frame = await Frames().ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken);

        frame.MergeMayDeploy.Should().BeNull();
        frame.BranchCanReachWriteCredential.Should().BeNull();
    }

    [Fact]
    public async Task The_workflows_of_the_change_are_judged_with_those_of_the_base()
    {
        const string Change = "5555555555555555555555555555555555555555";
        const string Publish = "6666666666666666666666666666666666666666";
        Serve("on: [push, pull_request]\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n      - run: npm test\n");
        _routes["/repos/example/app/contents/.github/workflows"] = $$"""[ { "type": "file", "path": ".github/workflows/ci.yml", "sha": "{{Blob}}" } ]""";
        // The handler serves a listing by its path: the change's own listing is told apart by its ref
        _byRef[Change] = $$"""[ { "type": "file", "path": ".github/workflows/ci.yml", "sha": "{{Blob}}" }, { "type": "file", "path": ".github/workflows/release.yml", "sha": "{{Publish}}" } ]""";
        _routes[$"/repos/example/app/git/blobs/{Publish}"] = $$"""{ "encoding": "base64", "content": "{{Base64("on:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n      - run: docker push example/app\n")}}" }""";

        var frame = await Frames().ReadAsync("example/app", true, false, Change, TestContext.Current.CancellationToken);

        frame.MergeMayDeploy.Should().BeTrue("the change brings a workflow that publishes on a merge");
        frame.Reasons.Should().Contain(reason => reason.Contains("the change's workflow .github/workflows/release.yml"));
        (await Frames().ReadAsync("example/app", true, false, "not a commit", TestContext.Current.CancellationToken)).MergeMayDeploy.Should().BeNull("a change whose workflows cannot be read is unknown");
        (await Frames().ReadAsync("example/app", true, false, "7777777777777777777777777777777777777777", TestContext.Current.CancellationToken)).MergeMayDeploy
            .Should().BeNull("a commit the forge does not find is not a change with no workflow, when the base has some");
    }

    [Theory]
    [InlineData("file", false)]
    [InlineData("symlink", null)]
    public async Task The_actions_of_the_repository_that_the_workflows_use_are_read_at_the_same_commit(string type, bool? mayDeploy)
    {
        const string Image = "6666666666666666666666666666666666666666";
        const string Smoke = "7777777777777777777777777777777777777777";
        Serve("on: push\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n      - uses: ./.github/actions/image\n");
        _routes["/repos/example/app/contents/.github/actions/image/action.yml"] = $$"""{ "type": "file", "sha": "{{Image}}" }""";
        _routes[$"/repos/example/app/git/blobs/{Image}"] = $$"""{ "encoding": "base64", "content": "{{Base64("runs:\n  using: composite\n  steps:\n    - uses: ./smoke\n")}}" }""";
        // The second name that the forge accepts, for an action that the first one uses
        _routes["/repos/example/app/contents/smoke/action.yaml"] = $$"""{ "type": "{{type}}", "sha": "{{Smoke}}" }""";
        _routes[$"/repos/example/app/git/blobs/{Smoke}"] = $$"""{ "encoding": "base64", "content": "{{Base64("runs:\n  using: composite\n  steps:\n    - run: ./smoke.sh\n")}}" }""";

        var frame = await Frames().ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken);

        frame.MergeMayDeploy.Should().Be(mayDeploy);
        _asked.Should().Contain($"/repos/example/app/contents/smoke/action.yaml?ref={Head}");
    }

    [Fact]
    public async Task A_workflow_that_a_step_names_as_an_action_is_not_known_and_breaks_nothing()
    {
        Serve("on: push\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n      - uses: ./.github/workflows\n");
        _routes["/repos/example/app/contents/.github/workflows"] = $$"""[ { "type": "file", "path": ".github/workflows/action.yml", "sha": "{{Blob}}" } ]""";
        _routes["/repos/example/app/contents/.github/workflows/action.yml"] = $$"""{ "type": "file", "sha": "{{Blob}}" }""";

        var frame = await Frames().ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken);

        frame.MergeMayDeploy.Should().BeNull();
        frame.Reasons.Should().ContainSingle().Which.Should().Contain("not read");
    }

    [Fact]
    public async Task More_actions_than_a_repository_has_are_not_all_asked_for()
    {
        Serve("on: push\njobs:\n  a:\n    runs-on: ubuntu-latest\n    steps:\n" + string.Concat(Enumerable.Range(0, 300).Select(n => $"      - uses: ./actions/a{n}\n")));

        var frame = await Frames().ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken);

        frame.MergeMayDeploy.Should().BeNull();
        _asked.Count(path => path.Contains("/contents/actions/", StringComparison.Ordinal)).Should().Be(100, "fifty folders, each with the two names that the forge accepts");
    }

    [Fact]
    public async Task A_repository_whose_default_branch_cannot_be_read_is_unknown()
    {
        Serve("on: push\n");
        _routes.Remove("/repos/example/app");

        var frame = await Frames().ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken);

        frame.MergeMayDeploy.Should().BeNull();
        frame.NotRead.Should().BeFalse("the forge answered: there is nothing there, and reading again would not change it");
        frame.Reasons.Should().ContainSingle().Which.Should().Contain("default branch");
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "0", true)]
    [InlineData(HttpStatusCode.TooManyRequests, "0", true)]
    [InlineData(HttpStatusCode.BadGateway, "4000", true)]
    [InlineData(HttpStatusCode.Forbidden, "4000", false)]
    public async Task Only_a_forge_that_gives_no_answer_leaves_a_frame_to_read_again_not_one_that_says_no(HttpStatusCode status, string remaining, bool notRead)
    {
        Serve("on: push\n");
        IRepositoryFrames frames = GitHubPullRequestFacts.Create(new GitHubOptions { Token = "ghp_secret" }, new Silent(status, remaining));

        var frame = await frames.ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken);

        frame.NotRead.Should().Be(notRead);
    }

    private sealed class Silent(HttpStatusCode status, string remaining) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent("{}") };
            response.Headers.Add("X-RateLimit-Remaining", remaining);
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task A_name_that_is_not_a_repository_is_not_asked_for()
    {
        (await Frames().ReadAsync("not a name", true, false, null, TestContext.Current.CancellationToken)).MergeMayDeploy.Should().BeNull();
        _asked.Should().BeEmpty();
    }

    [Fact]
    public async Task More_workflows_than_a_repository_has_are_not_read()
    {
        Serve("on: push\n");
        _routes["/repos/example/app/contents/.github/workflows"] = "[" + string.Join(",", Enumerable.Range(0, 51).Select(n => $$"""{ "type": "file", "path": ".github/workflows/w{{n}}.yml", "sha": "{{Blob}}" }""")) + "]";

        (await Frames().ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken)).MergeMayDeploy.Should().BeNull();
    }

    [Fact]
    public async Task A_file_of_the_folder_that_is_not_a_workflow_is_not_read()
    {
        const string Readme = "4444444444444444444444444444444444444444";
        Serve("on: push\n");
        _routes["/repos/example/app/contents/.github/workflows"] = $$"""
            [ { "type": "file", "path": ".github/workflows/ci.yml", "sha": "{{Blob}}" }, { "type": "file", "path": ".github/workflows/README.md", "sha": "{{Readme}}" },
              { "type": "dir", "path": ".github/workflows/shared", "sha": "{{Readme}}" } ]
            """;

        var frame = await Frames().ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken);

        frame.MergeMayDeploy.Should().BeFalse("the README has no readable blob and is not a workflow: it does not make the frame unknown");
        _asked.Should().NotContain(path => path.Contains(Readme, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_workflow_that_is_not_a_plain_file_is_not_known()
    {
        Serve("on: push\n");
        _routes["/repos/example/app/contents/.github/workflows"] = $$"""[ { "type": "symlink", "path": ".github/workflows/ci.yml", "sha": "{{Blob}}" } ]""";

        (await Frames().ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken)).MergeMayDeploy.Should().BeNull();
    }

    [Fact]
    public async Task The_cache_of_the_workflows_is_bounded_in_size()
    {
        // Seventeen workflows of about half a megabyte each pass the bound of eight million characters: the cache is cleared, so a second reading asks the forge again
        Serve("on: push\n");
        var big = "on: push\n" + string.Concat(Enumerable.Repeat("# a comment that makes the file large\n", 13_000));
        var listing = new List<string>();
        for (var n = 0; n < 17; n++)
        {
            var blob = n.ToString("x", System.Globalization.CultureInfo.InvariantCulture).PadLeft(40, '9');
            listing.Add($$"""{ "type": "file", "path": ".github/workflows/w{{n}}.yml", "sha": "{{blob}}" }""");
            _routes[$"/repos/example/app/git/blobs/{blob}"] = $$"""{ "encoding": "base64", "content": "{{Base64(big + n)}}" }""";
        }
        _routes["/repos/example/app/contents/.github/workflows"] = "[" + string.Join(",", listing) + "]";
        var frames = Frames();

        await frames.ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken);
        var first = _asked.Count(path => path.Contains("/git/blobs/", StringComparison.Ordinal));
        await frames.ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken);

        first.Should().Be(17);
        _asked.Count(path => path.Contains("/git/blobs/", StringComparison.Ordinal)).Should().BeGreaterThan(17, "what passed the bound was cleared and is read again");
    }

    [Fact]
    public async Task A_forge_that_fails_is_unknown_and_says_so()
    {
        var frames = GitHubPullRequestFacts.Create(new GitHubOptions { Token = "ghp_secret" }, new Failing());

        var frame = await frames.ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken);

        frame.MergeMayDeploy.Should().BeNull();
        frame.BranchCanReachWriteCredential.Should().BeNull();
    }

    [Fact]
    public async Task A_workflow_is_read_once_by_the_id_of_its_content()
    {
        Serve("on: push\n");
        var frames = Frames();

        await frames.ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken);
        await frames.ReadAsync("example/app", true, false, null, TestContext.Current.CancellationToken);

        _asked.Count(path => path.Contains("/git/blobs/", StringComparison.Ordinal)).Should().Be(1);
    }

    private sealed class Failing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new HttpRequestException("the forge is down");
    }

    private sealed class Handler(Dictionary<string, string> routes, List<string> asked, Dictionary<string, string> byRef) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (asked)
            {
                asked.Add(path + request.RequestUri.Query);
            }
            var reference = request.RequestUri.Query.StartsWith("?ref=", StringComparison.Ordinal) ? request.RequestUri.Query[5..] : null;
            if (reference is not null && byRef.TryGetValue(reference, out var listing))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(listing, Encoding.UTF8, "application/json") });
            }
            // A commit the forge does not know: not found, as the forge answers
            if (reference is not null && !string.Equals(reference, Head, StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            return Task.FromResult(routes.TryGetValue(path, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
