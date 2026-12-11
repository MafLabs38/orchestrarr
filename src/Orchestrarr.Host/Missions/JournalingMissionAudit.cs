using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Orchestrarr.Core.Journal;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>Settings of the agents journal (<c>Journal</c> section, ADR 0086). Off unless all three are set: a deployment needs nothing from it.</summary>
public sealed class JournalOptions
{
    public const string SectionName = "Journal";

    /// <summary>Address of the Mnemarr that keeps the journal. Use https, or a private network: the key is sent in a header.</summary>
    public Uri? BaseUrl { get; set; }

    /// <summary>The identifier of the source of kind agents journal, as Mnemarr lists it.</summary>
    public Guid? SourceId { get; set; }

    /// <summary>The key of the service account that writes the journal (role Assistant, limited to that source). Never in a file that is committed: <c>Journal__ApiKey</c> or a secret store.</summary>
    public string? ApiKey { get; set; }

    public int TimeoutSeconds { get; set; } = 8;

    public bool IsConfigured => BaseUrl is not null && SourceId is not null && !string.IsNullOrWhiteSpace(ApiKey);
}

/// <summary>Sends a note to the journal of Mnemarr: created, or added to when the mission already has one (the same mission accepted and then ended).</summary>
internal sealed class MnemarrJournal(HttpClient http, JournalOptions options, ILogger<MnemarrJournal> log) : IMissionJournal
{
    public async ValueTask WriteAsync(JournalNote note, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
            var path = string.Join('/', note.Path.Split('/').Select(Uri.EscapeDataString));
            using var create = Request(HttpMethod.Post, $"api/v1/notes/{options.SourceId}/{path}", new { content = note.Text });
            using var created = await http.SendAsync(create, timeout.Token);
            if (created.StatusCode == HttpStatusCode.Conflict)
            {
                // The mission already has its note: what follows is added to it, whatever its version
                using var append = Request(HttpMethod.Post, $"api/v1/notes/{options.SourceId}/append", new { path = note.Path, text = Environment.NewLine + note.Body });
                using var appended = await http.SendAsync(append, timeout.Token);
                _ = appended.EnsureSuccessStatusCode();
                return;
            }
            _ = created.EnsureSuccessStatusCode();
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            // Lost for this mission, never a failure of the work
            log.LogWarning(failure, "The journal note of a mission could not be written");
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string path, object body)
    {
        var request = new HttpRequestMessage(method, new Uri(options.BaseUrl!, path)) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        return request;
    }
}

/// <summary>
/// The audit trail of the missions, and a note for the agents journal each time a mission is accepted or ends (ADR 0086). It decorates the audit instead of the conductor: the code that decides is not changed,
/// and every path that ends a mission already says so here. A note that cannot be written never changes what the trail answers.
/// </summary>
internal sealed class JournalingMissionAudit(IMissionAudit inner, IMissionStore missions, IProblemStore problems, IDossierStore dossiers, IMissionJournal journal, TimeProvider time, ILogger<JournalingMissionAudit> log) : IMissionAudit
{
    public async ValueTask<bool> RecordAsync(string eventName, string subject, string? detail, CancellationToken cancellationToken)
    {
        var written = await inner.RecordAsync(eventName, subject, detail, cancellationToken);
        if (written && eventName is MissionAuditEvents.MissionAccepted or MissionAuditEvents.MissionEnded)
        {
            try
            {
                if (missions.Get(subject) is { } mission)
                {
                    var outcome = eventName == MissionAuditEvents.MissionAccepted ? "accepted" : "ended";
                    var note = MissionNote.Of(mission, problems.Get(mission.ProblemId), dossiers.Get(mission.Id), outcome, detail, time.GetUtcNow());
                    if (note is not null)
                    {
                        await journal.WriteAsync(note, cancellationToken);
                    }
                }
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                // A record, never a step: whatever goes wrong with the note, the trail answers what it wrote
                log.LogWarning(failure, "The journal note of a mission could not be made");
            }
        }
        return written;
    }
}
