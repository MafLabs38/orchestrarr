using System.Security.Cryptography;
using System.Text;
using Orchestrarr.Core.Forge;

namespace Orchestrarr.Core.Test;

public sealed class ForgeEventsTests
{
    private const string Secret = "a shared secret";

    private static byte[] Body(string repository = "example/shop") => Encoding.UTF8.GetBytes($$"""{ "action": "synchronize", "repository": { "full_name": "{{repository}}" } }""");

    private static string Sign(byte[] body, string secret = Secret) => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    [Fact]
    public void A_signed_event_of_a_kind_that_changes_a_repository_tells_its_readers()
    {
        var events = new ForgeEvents(Secret);
        var told = new List<string>();
        events.RepositoryChanged += told.Add;

        var outcome = events.Receive("pull_request", "d-1", Sign(Body()), Body());

        outcome.Should().Be(ForgeEventOutcome.Accepted);
        told.Should().Equal("example/shop");
        events.State().Accepted.Should().Be(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sha256=00")]
    [InlineData("sha1=0123")]
    [InlineData("sha256=zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public void An_event_that_is_not_signed_with_the_secret_is_refused_and_tells_nobody(string? signature)
    {
        var events = new ForgeEvents(Secret);
        var told = new List<string>();
        events.RepositoryChanged += told.Add;

        events.Receive("pull_request", "d-1", signature, Body()).Should().Be(ForgeEventOutcome.Refused);
        events.Receive("pull_request", "d-2", Sign(Body(), "another secret"), Body()).Should().Be(ForgeEventOutcome.Refused);
        events.Receive("pull_request", "d-3", Sign(Body()), Body("example/other")).Should().Be(ForgeEventOutcome.Refused, "the signature is of the body as it came, not of another");

        told.Should().BeEmpty();
        events.State().Refused.Should().Be(3);
    }

    [Fact]
    public void A_ping_an_event_of_another_kind_and_a_delivery_sent_again_are_ignored()
    {
        var events = new ForgeEvents(Secret);
        var told = new List<string>();
        events.RepositoryChanged += told.Add;

        events.Receive("ping", "d-1", Sign(Body()), Body()).Should().Be(ForgeEventOutcome.Ignored);
        events.Receive("issues", "d-2", Sign(Body()), Body()).Should().Be(ForgeEventOutcome.Ignored);
        events.Receive("check_run", "d-3", Sign(Body()), Body()).Should().Be(ForgeEventOutcome.Accepted);
        events.Receive("check_run", "d-3", Sign(Body()), Body()).Should().Be(ForgeEventOutcome.Ignored, "the forge sends a delivery again when it was not answered in time");

        told.Should().ContainSingle();
        events.State().LastAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData("""{ "repository": { "full_name": "../../etc" } }""")]
    [InlineData("""{ "repository": "example/shop" }""")]
    [InlineData("""not json""")]
    public void A_signed_event_that_names_no_readable_repository_is_refused(string json)
    {
        var events = new ForgeEvents(Secret);
        var body = Encoding.UTF8.GetBytes(json);

        events.Receive("push", "d-1", Sign(body), body).Should().Be(ForgeEventOutcome.Refused);
    }
}
