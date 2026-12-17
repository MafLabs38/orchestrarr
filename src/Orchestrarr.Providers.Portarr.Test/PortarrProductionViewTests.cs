using System.Net;
using System.Text;

namespace Orchestrarr.Providers.Portarr.Test;

public sealed class PortarrProductionViewTests
{
    private static readonly Uri BaseUrl = new("http://portarr.example:8484");

    private sealed class Handler(HttpStatusCode status, string body, string? workloadsBody = null) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var answer = request.RequestUri!.AbsolutePath == "/api/v1/workloads" && workloadsBody is not null ? workloadsBody : body;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") });
        }
    }

    private const string Geminarr = """
        { "id": "geminarr", "name": "Geminarr", "status": { "status": "Healthy", "reason": "Running, healthcheck passing" },
          "workloads": [ { "environmentId": "k3s", "name": "geminarr-f689dcfcd-pqxz6", "image": "ghcr.io/example/geminarr:0.2.4", "state": "running" }, { "name": "no-image" } ] }
        """;

    [Fact]
    public async Task The_application_named_like_the_repository_is_read_with_its_status_and_the_images_of_its_workloads()
    {
        var handler = new Handler(HttpStatusCode.OK, Geminarr);
        var view = PortarrProductionView.Create(new PortarrOptions { BaseUrl = BaseUrl, ApiKey = "key-1" }, handler);

        var read = await view.ReadAsync("Example/Geminarr", TestContext.Current.CancellationToken);

        read.Should().NotBeNull();
        read.AppId.Should().Be("geminarr");
        read.Status.Should().Be("Healthy");
        read.Images.Should().Equal("ghcr.io/example/geminarr:0.2.4");
        handler.Requests[0].RequestUri!.AbsolutePath.Should().Be("/api/v1/apps/geminarr");
        handler.Requests[0].Headers.GetValues("X-Api-Key").Should().Equal("key-1");
    }

    [Fact]
    public async Task The_http_check_that_Portarr_runs_on_the_address_of_the_application_is_read_with_what_it_saw_and_when()
    {
        var sheet = """{ "id": "geminarr", "status": { "status": "Healthy" }, "workloads": [], "check": { "target": "https://geminarr.example/", "status": "Healthy", "reason": "HTTP 302 in 28 ms", "lastAt": "2026-12-17T16:56:20.3280556+00:00", "statusCode": 302 } }""";
        var view = PortarrProductionView.Create(new PortarrOptions { BaseUrl = BaseUrl, ApiKey = "key-1" }, new Handler(HttpStatusCode.OK, sheet));

        var read = await view.ReadAsync("example/geminarr", TestContext.Current.CancellationToken);

        read!.Check.Should().Be(new Orchestrarr.Core.Missions.ProductionCheck("Healthy", "HTTP 302 in 28 ms", new DateTimeOffset(2026, 12, 17, 16, 56, 20, TimeSpan.Zero).AddTicks(3280556)));
    }

    [Fact]
    public async Task An_application_with_no_http_check_has_none()
    {
        var view = PortarrProductionView.Create(new PortarrOptions { BaseUrl = BaseUrl, ApiKey = "key-1" }, new Handler(HttpStatusCode.OK, Geminarr));

        (await view.ReadAsync("example/geminarr", TestContext.Current.CancellationToken))!.Check.Should().BeNull();
    }

    [Fact]
    public async Task The_image_of_a_workload_that_its_sheet_does_not_carry_is_read_from_the_list_of_workloads_by_environment_and_name()
    {
        // The real sheet of an application names its workloads and their status, and no image; the list of workloads holds the image
        var sheet = """{ "id": "geminarr", "status": { "status": "Healthy" }, "workloads": [ { "environmentId": "k3s", "name": "geminarr-54b785fcdc-f9vv9", "state": "running" } ] }""";
        var list = """[ { "environmentId": "berlin", "name": "geminarr-54b785fcdc-f9vv9", "image": "Proxmox LXC" }, { "environmentId": "k3s", "name": "geminarr-54b785fcdc-f9vv9", "image": "ghcr.io/example/geminarr:0.2.5" }, { "environmentId": "k3s", "name": "other", "image": "ghcr.io/example/other:1" } ]""";
        var handler = new Handler(HttpStatusCode.OK, sheet, list);
        var view = PortarrProductionView.Create(new PortarrOptions { BaseUrl = BaseUrl, ApiKey = "key-1" }, handler);

        var read = await view.ReadAsync("example/geminarr", TestContext.Current.CancellationToken);

        read!.Images.Should().Equal("ghcr.io/example/geminarr:0.2.5");
        handler.Requests.Select(request => request.RequestUri!.AbsolutePath).Should().Equal("/api/v1/apps/geminarr", "/api/v1/workloads");
        handler.Requests[1].Headers.GetValues("X-Api-Key").Should().Equal("key-1");
    }

    [Fact]
    public async Task A_sheet_whose_workloads_all_carry_an_image_makes_no_second_request()
    {
        var sheet = """{ "status": { "status": "Healthy" }, "workloads": [ { "environmentId": "k3s", "name": "a", "image": "ghcr.io/example/a:1" } ] }""";
        var handler = new Handler(HttpStatusCode.OK, sheet);
        var view = PortarrProductionView.Create(new PortarrOptions { BaseUrl = BaseUrl }, handler);

        (await view.ReadAsync("example/a", TestContext.Current.CancellationToken))!.Images.Should().Equal("ghcr.io/example/a:1");
        handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{ "not": "a list" }""")]
    [InlineData("""[ { "environmentId": 7, "name": { "x": 1 }, "image": ["no"] } ]""")]
    public async Task A_list_of_workloads_that_cannot_be_read_leaves_the_status_and_no_image(string list)
    {
        var sheet = """{ "status": { "status": "Healthy" }, "workloads": [ { "environmentId": "k3s", "name": "geminarr-1" } ] }""";
        var view = PortarrProductionView.Create(new PortarrOptions { BaseUrl = BaseUrl }, new Handler(HttpStatusCode.OK, sheet, list));

        var read = await view.ReadAsync("example/geminarr", TestContext.Current.CancellationToken);

        read!.Status.Should().Be("Healthy");
        read.Images.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.InternalServerError, "oops")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, """{ "id": "geminarr" }""")]
    public async Task An_application_that_is_not_known_or_cannot_be_read_is_not_a_view_of_production(HttpStatusCode status, string body)
    {
        var view = PortarrProductionView.Create(new PortarrOptions { BaseUrl = BaseUrl }, new Handler(status, body));

        (await view.ReadAsync("example/geminarr", TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Theory]
    [InlineData("example/")]
    [InlineData("example/a b")]
    [InlineData("example/../admin")]
    [InlineData("example/..")]
    public async Task A_repository_name_that_is_not_a_plain_name_is_never_put_in_a_path(string repository)
    {
        var handler = new Handler(HttpStatusCode.OK, Geminarr);
        var view = PortarrProductionView.Create(new PortarrOptions { BaseUrl = BaseUrl }, handler);

        (await view.ReadAsync(repository, TestContext.Current.CancellationToken)).Should().BeNull();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_status_that_is_a_plain_word_is_read_too()
    {
        var view = PortarrProductionView.Create(new PortarrOptions { BaseUrl = BaseUrl }, new Handler(HttpStatusCode.OK, """{ "status": "Warning", "workloads": [] }"""));

        var read = await view.ReadAsync("example/geminarr", TestContext.Current.CancellationToken);

        read!.Status.Should().Be("Warning");
        read.Images.Should().BeEmpty();
    }

    [Fact]
    public void A_view_needs_the_address_of_a_portarr()
    {
        var create = () => PortarrProductionView.Create(new PortarrOptions());

        create.Should().Throw<InvalidOperationException>();
    }
}
