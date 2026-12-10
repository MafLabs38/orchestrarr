using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orchestrarr.Core.Journal;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

public class JournalingMissionAuditTests
{
    private static readonly Mission Ended = new("m1", "p1", "shop", World.Staging, "Fix the alert", new MissionFrame(["example/shop"], [], "slot-1"), new MissionBudget(20, 3, 50), MissionState.Ended);

    private sealed class Journal : IMissionJournal
    {
        public List<JournalNote> Notes { get; } = [];

        public ValueTask WriteAsync(JournalNote note, CancellationToken cancellationToken)
        {
            Notes.Add(note);
            return ValueTask.CompletedTask;
        }
    }

    private static (JournalingMissionAudit Audit, Journal Journal, IMissionAudit Inner) Build(bool trailWrites = true)
    {
        var inner = Substitute.For<IMissionAudit>();
        _ = inner.RecordAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(trailWrites));
        var missions = Substitute.For<IMissionStore>();
        _ = missions.Get("m1").Returns(Ended);
        var journal = new Journal();
        return (new JournalingMissionAudit(inner, missions, Substitute.For<IProblemStore>(), Substitute.For<IDossierStore>(), journal, TimeProvider.System), journal, inner);
    }

    [Theory]
    [InlineData(MissionAuditEvents.MissionAccepted, "accepted")]
    [InlineData(MissionAuditEvents.MissionEnded, "ended")]
    public async Task A_mission_that_is_accepted_or_ends_leaves_a_note(string eventName, string outcome)
    {
        var (audit, journal, inner) = Build();

        (await audit.RecordAsync(eventName, "m1", "why", CancellationToken.None)).Should().BeTrue();

        journal.Notes.Should().ContainSingle().Which.Text.Should().Contain($"outcome: {outcome}");
        await inner.Received(1).RecordAsync(eventName, "m1", "why", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(MissionAuditEvents.MandateIssued)]
    [InlineData(MissionAuditEvents.ControllerDecided)]
    [InlineData(MissionAuditEvents.MissionHandedOver)]
    public async Task Any_other_event_is_only_recorded(string eventName)
    {
        var (audit, journal, _) = Build();

        _ = await audit.RecordAsync(eventName, "m1", "why", CancellationToken.None);

        journal.Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_trail_that_could_not_be_written_says_so_and_leaves_no_note()
    {
        var (audit, journal, _) = Build(trailWrites: false);

        (await audit.RecordAsync(MissionAuditEvents.MissionEnded, "m1", "why", CancellationToken.None)).Should().BeFalse();

        journal.Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_mission_the_store_does_not_know_leaves_no_note()
    {
        var (audit, journal, _) = Build();

        _ = await audit.RecordAsync(MissionAuditEvents.MissionEnded, "unknown", "why", CancellationToken.None);

        journal.Notes.Should().BeEmpty();
    }
}

public class MnemarrJournalTests
{
    private static readonly JournalNote Note = new("shop/m1.md", "---\nrepository: example/shop\n---\n\n# Staging: ended\n\nbody\n", "example/shop");

    private sealed class Recorder(params HttpStatusCode[] answers) : HttpMessageHandler
    {
        private int _next;

        public List<(HttpMethod Method, string Path, string? Authorization, string Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add((request.Method, request.RequestUri!.AbsolutePath, request.Headers.Authorization?.ToString(), await request.Content!.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(answers[Math.Min(_next++, answers.Length - 1)]);
        }
    }

    private static readonly Guid Source = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static MnemarrJournal Journal(Recorder handler) =>
        new(new HttpClient(handler), new JournalOptions { BaseUrl = new Uri("https://mnemarr.example/"), SourceId = Source, ApiKey = "key-1" }, NullLogger<MnemarrJournal>.Instance);

    [Fact]
    public async Task A_note_is_created_with_the_key_of_the_service_account()
    {
        var handler = new Recorder(HttpStatusCode.Created);

        await Journal(handler).WriteAsync(Note, CancellationToken.None);

        var call = handler.Calls.Should().ContainSingle().Subject;
        call.Method.Should().Be(HttpMethod.Post);
        call.Path.Should().Be($"/api/v1/notes/{Source}/shop/m1.md");
        call.Authorization.Should().Be("Bearer key-1");
        JsonDocument.Parse(call.Body).RootElement.GetProperty("content").GetString().Should().Be(Note.Text);
    }

    [Fact]
    public async Task A_mission_that_already_has_its_note_is_added_to_without_its_front_matter()
    {
        var handler = new Recorder(HttpStatusCode.Conflict, HttpStatusCode.OK);

        await Journal(handler).WriteAsync(Note, CancellationToken.None);

        handler.Calls.Should().HaveCount(2);
        handler.Calls[1].Path.Should().Be($"/api/v1/notes/{Source}/append");
        var body = JsonDocument.Parse(handler.Calls[1].Body).RootElement;
        body.GetProperty("path").GetString().Should().Be("shop/m1.md");
        body.GetProperty("text").GetString().Should().Contain("# Staging: ended").And.NotContain("repository: example/shop");
    }

    [Fact]
    public async Task A_journal_that_refuses_or_cannot_be_reached_never_fails_the_work()
    {
        await Journal(new Recorder(HttpStatusCode.InternalServerError)).Invoking(journal => journal.WriteAsync(Note, CancellationToken.None).AsTask()).Should().NotThrowAsync();
        await Journal(new Recorder(HttpStatusCode.Forbidden)).Invoking(journal => journal.WriteAsync(Note, CancellationToken.None).AsTask()).Should().NotThrowAsync();
    }
}
