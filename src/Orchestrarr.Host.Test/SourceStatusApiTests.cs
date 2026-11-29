using System.Net.Http.Json;
using System.Text.Json;

namespace Orchestrarr.Host.Test;

public sealed class SourceStatusApiTests
{
    [Fact]
    public async Task With_no_source_configured_the_status_says_so_and_there_is_nothing_to_decide()
    {
        using var factory = new UnconfiguredApiFactory();
        var client = factory.CreateClient();

        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/system/status", TestContext.Current.CancellationToken);
        var report = await client.GetFromJsonAsync<JsonElement>("/api/v1/work-items", TestContext.Current.CancellationToken);

        status.GetProperty("source").GetProperty("kind").GetString().Should().Be("none");
        status.GetProperty("source").GetProperty("configured").GetBoolean().Should().BeFalse();
        report.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task The_status_names_the_repositories_with_an_exposed_secret_once_the_fleet_is_read_and_nothing_more()
    {
        using var factory = new SampleApiFactory();
        var client = factory.CreateClient();

        var before = await client.GetFromJsonAsync<JsonElement>("/api/v1/system/status", TestContext.Current.CancellationToken);
        await client.GetFromJsonAsync<JsonElement>("/api/v1/work-items", TestContext.Current.CancellationToken);
        var after = await client.GetFromJsonAsync<JsonElement>("/api/v1/system/status", TestContext.Current.CancellationToken);

        before.GetProperty("exposedSecrets").GetArrayLength().Should().Be(0, "the status never reads the fleet itself");
        after.GetProperty("exposedSecrets").EnumerateArray().Select(name => name.GetString()).Should().Contain("example/auth-service", "the sample counts a secret there").And.BeInAscendingOrder(StringComparer.Ordinal).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task A_source_that_is_down_gives_a_code_and_never_the_text_of_the_failure()
    {
        using var factory = new FailingApiFactory();
        var client = factory.CreateClient();

        // The status says what the last read found: it needs one
        var reportText = await client.GetStringAsync("/api/v1/work-items", TestContext.Current.CancellationToken);
        var statusText = await client.GetStringAsync("/api/v1/system/status", TestContext.Current.CancellationToken);

        using var status = JsonDocument.Parse(statusText);
        status.RootElement.GetProperty("source").GetProperty("error").GetString().Should().Be("unreachable");
        JsonDocument.Parse(reportText).RootElement.GetProperty("error").GetString().Should().Be("unreachable");
        (statusText + reportText).Should().NotContain("internal-portarr").And.NotContain("8484");
    }
}
