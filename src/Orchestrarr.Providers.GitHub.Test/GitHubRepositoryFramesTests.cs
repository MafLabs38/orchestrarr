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

    private IRepositoryFrames Frames() => GitHubPullRequestFacts.Create(new GitHubOptions { Token = "ghp_secret" }, new Handler(_routes, _asked));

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
        Serve("on: [push, pull_request]\njobs:\n  a:\n    runs-on: x\n    steps:\n      - run: npm test\n");

        var frame = await Frames().ReadAsync("example/app", mergeDeclaredNotToDeploy: true, TestContext.Current.CancellationToken);

        frame.MergeMayDeploy.Should().BeFalse();
        frame.BranchCanReachWriteCredential.Should().BeFalse();
        _asked.Should().Contain($"/repos/example/app/contents/.github/workflows?ref={Head}", "the workflows are those of the head that a merge goes onto");
    }

    [Fact]
    public async Task A_workflow_of_the_base_context_and_a_setting_of_the_repository_are_read()
    {
        Serve("on: pull_request_target\njobs: {}\n", """{ "default_workflow_permissions": "write", "can_approve_pull_request_reviews": true }""");

        var frame = await Frames().ReadAsync("example/app", true, TestContext.Current.CancellationToken);

        frame.BranchCanReachWriteCredential.Should().BeTrue();
        frame.Reasons.Should().Contain(reason => reason.Contains("ci.yml") && reason.Contains("pull_request_target"))
            .And.Contain(reason => reason.Contains("can write")).And.Contain(reason => reason.Contains("approve"));
    }

    [Fact]
    public async Task A_repository_with_no_workflow_has_nothing_that_raises_the_answer()
    {
        Serve("on: push\n");
        _routes.Remove("/repos/example/app/contents/.github/workflows");

        var frame = await Frames().ReadAsync("example/app", true, TestContext.Current.CancellationToken);

        frame.MergeMayDeploy.Should().BeFalse();
        frame.BranchCanReachWriteCredential.Should().BeFalse();
    }

    [Fact]
    public async Task What_the_forge_does_not_answer_is_unknown()
    {
        Serve("on: push\n");
        _routes.Remove("/repos/example/app/actions/permissions/workflow");
        (await Frames().ReadAsync("example/app", true, TestContext.Current.CancellationToken)).BranchCanReachWriteCredential.Should().BeNull();

        Serve("on: push\n");
        _routes.Remove($"/repos/example/app/git/blobs/{Blob}");
        var unread = await Frames().ReadAsync("example/app", true, TestContext.Current.CancellationToken);
        unread.MergeMayDeploy.Should().BeNull("a workflow that could not be read could deploy");

        _routes.Remove("/repos/example/app");
        (await Frames().ReadAsync("example/app", true, TestContext.Current.CancellationToken)).Reasons.Should().ContainSingle().Which.Should().Contain("default branch");
        (await Frames().ReadAsync("not a name", true, TestContext.Current.CancellationToken)).MergeMayDeploy.Should().BeNull();
    }

    [Fact]
    public async Task A_workflow_is_read_once_by_the_id_of_its_content()
    {
        Serve("on: push\n");
        var frames = Frames();

        await frames.ReadAsync("example/app", true, TestContext.Current.CancellationToken);
        await frames.ReadAsync("example/app", true, TestContext.Current.CancellationToken);

        _asked.Count(path => path.Contains("/git/blobs/", StringComparison.Ordinal)).Should().Be(1);
    }

    private sealed class Handler(Dictionary<string, string> routes, List<string> asked) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (asked)
            {
                asked.Add(path + request.RequestUri.Query);
            }
            return Task.FromResult(routes.TryGetValue(path, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
