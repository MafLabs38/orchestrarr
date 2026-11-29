using System.Security.Cryptography;
using System.Text;
using Orchestrarr.Core.Forge;

namespace Orchestrarr.Providers.GitHub.Test;

public sealed class GitHubForgeEventsTests
{
    private const string Secret = "a shared secret of the events, long enough";

    private static byte[] Body(string repository = "example/shop", string action = "synchronize") => Encoding.UTF8.GetBytes($$"""{ "action": "{{action}}", "repository": { "full_name": "{{repository}}" } }""");

    private static string Sign(byte[] body, string secret = Secret) => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    [Fact]
    public void A_signed_event_of_a_kind_that_changes_a_repository_tells_its_readers()
    {
        var events = new GitHubForgeEvents(Secret);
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
        var events = new GitHubForgeEvents(Secret);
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
        var events = new GitHubForgeEvents(Secret);
        var told = new List<string>();
        events.RepositoryChanged += told.Add;

        var finished = Body(action: "completed");
        events.Receive("ping", "d-1", Sign(Body()), Body()).Should().Be(ForgeEventOutcome.Ignored);
        var ping = Encoding.UTF8.GetBytes("""{ "zen": "Keep it logically awesome.", "hook_id": 1 }""");
        events.Receive("ping", "d-0", Sign(ping), ping).Should().Be(ForgeEventOutcome.Ignored, "the ping of a new webhook has no repository: it is not a refusal");
        events.Receive("issues", "d-2", Sign(Body()), Body()).Should().Be(ForgeEventOutcome.Ignored);
        events.Receive("check_suite", "d-3", Sign(finished), finished).Should().Be(ForgeEventOutcome.Accepted);
        events.Receive("check_suite", "d-3", Sign(finished), finished).Should().Be(ForgeEventOutcome.Ignored, "the forge sends a delivery again when it was not answered in time");
        events.Receive("check_suite", "d-4", Sign(finished), finished).Should().Be(ForgeEventOutcome.Ignored, "the same body under another identifier is a replay: the identifier is not signed");

        told.Should().ContainSingle();
        events.State().LastAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData("pull_request", "synchronize", null, ForgeEventReach.TableAndWork)]
    [InlineData("pull_request", "closed", null, ForgeEventReach.TableAndWork)]
    [InlineData("pull_request", "assigned", null, ForgeEventReach.None)]
    [InlineData("check_suite", "completed", null, ForgeEventReach.TableAndWork)]
    [InlineData("check_suite", "requested", null, ForgeEventReach.None)]
    [InlineData("check_run", "completed", null, ForgeEventReach.None)]
    [InlineData("status", null, "success", ForgeEventReach.TableAndWork)]
    [InlineData("status", null, "pending", ForgeEventReach.None)]
    [InlineData("workflow_run", "completed", null, ForgeEventReach.Work)]
    [InlineData("workflow_run", "in_progress", null, ForgeEventReach.None)]
    [InlineData("push", null, null, ForgeEventReach.Work)]
    [InlineData("create", null, null, ForgeEventReach.Work)]
    [InlineData("delete", null, null, ForgeEventReach.Work)]
    [InlineData("pull_request", "opened", null, ForgeEventReach.TableAndWork)]
    [InlineData("pull_request", null, null, ForgeEventReach.None)]
    [InlineData("status", null, "failure", ForgeEventReach.TableAndWork)]
    public void An_event_reads_the_table_again_only_when_it_changes_what_the_table_shows_and_one_check_of_a_suite_never_does(string kind, string? action, string? state, ForgeEventReach reach) =>
        GitHubForgeEvents.ReachOf(kind, action, state).Should().Be(reach);

    [Fact]
    public void A_push_wakes_what_waits_and_reads_nothing_while_a_pull_request_that_moved_does_both()
    {
        var events = new GitHubForgeEvents(Secret);
        var changed = new List<string>();
        var worked = new List<string>();
        events.RepositoryChanged += changed.Add;
        events.RepositoryWorked += worked.Add;
        var push = Encoding.UTF8.GetBytes("""{ "ref": "refs/heads/agent/x", "repository": { "full_name": "example/shop" } }""");

        events.Receive("push", "d-1", Sign(push), push);
        events.Receive("pull_request", "d-2", Sign(Body()), Body());

        changed.Should().Equal("example/shop");
        worked.Should().Equal("example/shop", "example/shop");
    }

    [Theory]
    [InlineData("""{ "repository": { "full_name": "../../etc" } }""")]
    [InlineData("""{ "repository": "example/shop" }""")]
    [InlineData("""not json""")]
    public void A_signed_event_that_names_no_readable_repository_is_refused(string json)
    {
        var events = new GitHubForgeEvents(Secret);
        var body = Encoding.UTF8.GetBytes(json);

        events.Receive("push", "d-1", Sign(body), body).Should().Be(ForgeEventOutcome.Refused);
    }

    [Fact]
    public void A_short_secret_stops_the_start_and_a_delivery_without_an_identifier_is_refused()
    {
        var shortSecret = () => new GitHubForgeEvents("admin");
        shortSecret.Should().Throw<InvalidOperationException>().WithMessage("*at least 32*");

        var events = new GitHubForgeEvents(Secret);
        events.Receive("pull_request", null, Sign(Body()), Body()).Should().Be(ForgeEventOutcome.Refused);
        events.Receive(name => name switch { "X-GitHub-Event" => "pull_request", "X-GitHub-Delivery" => "d-9", "X-Hub-Signature-256" => Sign(Body()), _ => null }, Body()).Should().Be(ForgeEventOutcome.Accepted, "the headers are read by the provider");
    }

    [Fact]
    public void A_refused_copy_does_not_use_up_the_identifier_nor_the_body_of_the_real_event()
    {
        var events = new GitHubForgeEvents(Secret);

        events.Receive("pull_request", "d-1", "sha256=" + new string('0', 64), Body()).Should().Be(ForgeEventOutcome.Refused);

        events.Receive("pull_request", "d-1", Sign(Body()), Body()).Should().Be(ForgeEventOutcome.Accepted, "an unsigned copy posted first must not make the real event be ignored");
    }

    [Fact]
    public void A_signed_body_that_cannot_be_read_does_not_use_up_its_identifier_and_headers_of_another_form_are_not_plausible()
    {
        var events = new GitHubForgeEvents(Secret);
        var broken = Encoding.UTF8.GetBytes("not json");

        events.Receive("pull_request", "d-1", Sign(broken), broken).Should().Be(ForgeEventOutcome.Refused);
        events.Receive("pull_request", "d-1", Sign(Body()), Body()).Should().Be(ForgeEventOutcome.Accepted, "the redelivery of a fixed body is taken");

        events.Plausible(name => name switch { "X-GitHub-Event" => "push", "X-GitHub-Delivery" => "d-2", "X-Hub-Signature-256" => Sign(Body()), _ => null }).Should().BeTrue();
        events.Plausible(name => name switch { "X-GitHub-Event" => "push", "X-Hub-Signature-256" => Sign(Body()), _ => null }).Should().BeFalse("no identifier");
        events.Plausible(name => name switch { "X-GitHub-Event" => "push", "X-GitHub-Delivery" => "d-2", "X-Hub-Signature-256" => "sha1=00", _ => null }).Should().BeFalse("not a signature of the right form");
    }
}
