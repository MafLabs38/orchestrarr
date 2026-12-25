using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Orchestrarr.Core.Machines;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.Tasks;

namespace Orchestrarr.MissionRunner;

/// <summary>The runner's side of the mission routes of the control plane. It only connects out: it asks, it reports, it never listens.</summary>
/// <summary>Where a staging runner gets the push credential of its free agent (ADR 0057): the act gateway of the control plane, asked again before the credential expires.</summary>
public interface IPushCredentialSource
{
    Task<PushCredentialResponse> PushCredentialAsync(string missionId, CancellationToken cancellationToken);

    /// <summary>The control plane revokes on the forge what it made for the mission: every credential when the agent is done, or, with <paramref name="keepLatest"/>, the ones that the newest replaces once it is placed.</summary>
    Task ReleasePushCredentialAsync(string missionId, bool keepLatest, CancellationToken cancellationToken);

    /// <summary>What the control plane's policy says of the branch that the agent pushed (ADR 0081): the reason in words, or null when it can be read as it is (or when this source does not check).</summary>
    Task<string?> BranchRefusalAsync(string missionId, string branch, string commit, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
}

public interface IMissionControlPlane
{
    /// <summary>The mission of the given world whose mandate names this runner, if there is one.</summary>
    Task<ClaimedMission?> ClaimAsync(string world, CancellationToken cancellationToken);

    /// <summary>
    /// The same, for a world that works on a lab machine (ADR 0047): the mission is offered only with a lease on that machine, which must be Idle.
    /// </summary>
    Task<ClaimedMission?> ClaimAsync(string world, string? machine, CancellationToken cancellationToken);

    /// <summary>The state of a machine that this runner works on, or null when the control plane does not know it.</summary>
    Task<MachineStateInfo?> MachineStateAsync(string machine, CancellationToken cancellationToken);

    /// <summary>A sign of life while the machine is held: the lease goes on. False when the control plane says that the mission no longer holds the machine (the lease expired or was given back): the work must stop.</summary>
    Task<bool> MachineHeartbeatAsync(string machine, string missionId, CancellationToken cancellationToken);

    /// <summary>The mission is over: the machine is given back (Finished, to be restored and qualified).</summary>
    Task MachineReleaseAsync(string machine, string missionId, string? reason, CancellationToken cancellationToken);

    /// <summary>The restore and the checks of a machine begin.</summary>
    Task MachineQualifyingAsync(string machine, CancellationToken cancellationToken);

    /// <summary>The checks that were made on the machine: Idle if all passed, Down with why if one failed.</summary>
    Task MachineQualifiedAsync(string machine, IReadOnlyList<MachineCheck> checks, CancellationToken cancellationToken);

    /// <summary>Asks the act gateway to merge the pull request of the mission: the control plane checks the facts itself and merges with its own credential.</summary>
    Task<MissionActResponse> MergeAsync(string missionId, CancellationToken cancellationToken);

    /// <summary>Asks the act gateway whether the commit that the controller accepted may be deployed now.</summary>
    Task<MissionActResponse> DeployAsync(string missionId, CancellationToken cancellationToken);

    /// <summary>Asks the act gateway to release the commit that the controller accepted by the forge (ADR 0098): the pull request into the release branch is opened and merged by the control plane, with its own credential.</summary>
    Task<MissionActResponse> ReleaseAsync(string missionId, CancellationToken cancellationToken);

    /// <summary>Where the release stands, as the control plane reads it from the forge and from Portarr (ADR 0098).</summary>
    Task<MissionReleaseResponse> ReleaseStateAsync(string missionId, CancellationToken cancellationToken);

    /// <summary>Whether the source of the problem still reports it, read again by the control plane (ADR 0101). A control plane that cannot be reached says nothing: unknown.</summary>
    Task<MissionSourceResponse> SourceAsync(string missionId, CancellationToken cancellationToken);

    /// <summary>Asks the gateway to close the pull requests of a bot that the released lot carried and that are still open (ADR 0123). What is closed is the control plane's to decide; an answer that does not come changes nothing.</summary>
    Task CloseCarriedAsync(string missionId, CancellationToken cancellationToken);

    /// <summary>Asks the act gateway to open the pull request that carries the repair of the staging world, if there is one: it makes the branch and the commit itself. <c>Opened</c> false with no refusal: there was nothing to open.</summary>
    Task<MissionPullRequestResponse> OpenPullRequestAsync(string missionId, CancellationToken cancellationToken);

    /// <summary>The pipeline of the commit that the mission works on, as the control plane reads it from the forge.</summary>
    Task<MissionPipelineResponse> PipelineAsync(string missionId, CancellationToken cancellationToken);

    /// <summary>Says that the work starts: false when the control plane refuses (the mandate expired, the mission is not the runner's any more).</summary>
    Task<bool> StartedAsync(string missionId, CancellationToken cancellationToken);

    Task ProgressAsync(string missionId, string line, CancellationToken cancellationToken);

    /// <summary>A step of the work begins (<c>begin</c>) or ends (<c>end</c>, with its outcome): the control plane stamps the time (ADR 0100).</summary>
    Task StepAsync(string missionId, string step, string state, string? outcome, CancellationToken cancellationToken);

    Task<bool> HandOverAsync(string missionId, MissionHandOver dossier, CancellationToken cancellationToken);

    /// <summary>Whether the global stop is engaged: read while a mission runs, so that the stop reaches the work that is going on.</summary>
    Task<bool> StopEngagedAsync(CancellationToken cancellationToken);
}

public sealed class MissionControlPlane : IMissionControlPlane, IPushCredentialSource
{
    private const string NoAnswer = "the control plane gave no answer";

    // A hand-over and an act make the control plane read the forge and have the controller judge: they take as long as that takes (a lot of pull requests is checked one by one). What watches the work answers at once, or not at all
    private static readonly TimeSpan JudgedAnswer = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http;

    /// <summary>How long the heartbeat and the reading of the global stop wait: what watches the work answers at once, or not at all.</summary>
    internal TimeSpan QuickAnswer { get; init; } = TimeSpan.FromSeconds(30);
    private readonly MissionRunnerOptions _options;

    public MissionControlPlane(HttpClient http, MissionRunnerOptions options)
    {
        _http = http;
        _options = options;
        var url = options.ControlPlaneUrl ?? throw new InvalidOperationException("MissionRunner:ControlPlaneUrl is required.");
        // The token travels in a header, so plain HTTP is accepted only inside the machine or the local network (as for the Runner of tasks)
        if (url.Scheme != Uri.UriSchemeHttps && !IsPrivate(url))
        {
            throw new InvalidOperationException("MissionRunner:ControlPlaneUrl must be https, except on the local network.");
        }
        _http.BaseAddress = url;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.TokenValue());
        _http.Timeout = JudgedAnswer;
    }

    public Task<ClaimedMission?> ClaimAsync(string world, CancellationToken cancellationToken) => ClaimAsync(world, null, cancellationToken);

    public async Task<ClaimedMission?> ClaimAsync(string world, string? machine, CancellationToken cancellationToken)
    {
        // The runner says what it accepts and the world it serves: a mission of another world is not even offered (it would block those behind it)
        var hello = new RunnerHello(_options.Name, typeof(MissionControlPlane).Assembly.GetName().Version?.ToString() ?? "0", _options.Repositories, FreeAgent: _options.Repair.IsFreeConfigured, Lanes: _options.LanesByWorld());
        using var response = await _http.PostAsJsonAsync($"/api/v1/runner/missions/claim?world={Uri.EscapeDataString(world)}{(machine is null ? string.Empty : $"&machine={Uri.EscapeDataString(machine)}")}", new ClaimRequest(hello), RunnerWire.Json, cancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<MissionClaimResponse>(MissionWire.Json, cancellationToken))?.Mission;
    }

    public async Task<MachineStateInfo?> MachineStateAsync(string machine, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync($"/api/v1/runner/machines/{Uri.EscapeDataString(machine)}", cancellationToken);
        return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<MachineStateInfo>(MissionWire.Json, cancellationToken) : null;
    }

    public async Task<bool> MachineHeartbeatAsync(string machine, string missionId, CancellationToken cancellationToken)
    {
        using var quick = Quick(cancellationToken);
        using var response = await _http.PostAsJsonAsync($"/api/v1/runner/machines/{Uri.EscapeDataString(machine)}/heartbeat", new { missionId }, MissionWire.Json, quick.Token);
        // "No such machine of yours" is an answer, not a network error: the work must not go on as if it were still the holder
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<MachineOk>(MissionWire.Json, cancellationToken))?.Ok ?? false;
    }

    public async Task MachineReleaseAsync(string machine, string missionId, string? reason, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync($"/api/v1/runner/machines/{Uri.EscapeDataString(machine)}/release", new { missionId, reason }, MissionWire.Json, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task MachineQualifyingAsync(string machine, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsync($"/api/v1/runner/machines/{Uri.EscapeDataString(machine)}/qualifying", content: null, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task MachineQualifiedAsync(string machine, IReadOnlyList<MachineCheck> checks, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync($"/api/v1/runner/machines/{Uri.EscapeDataString(machine)}/qualification",
            new { checks = checks.Select(check => new { name = check.Name, passed = check.Passed, detail = check.Detail }) }, MissionWire.Json, cancellationToken);
        response.EnsureSuccessStatusCode();
        // The control plane takes the report only from a machine that is being qualified: a report that it refused is said, not lost
        if ((await response.Content.ReadFromJsonAsync<MachineOk>(MissionWire.Json, cancellationToken))?.Ok != true)
        {
            throw new InvalidOperationException($"the control plane did not take the qualification of {machine}");
        }
    }

    public async Task<bool> StartedAsync(string missionId, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsync($"/api/v1/runner/missions/{Uri.EscapeDataString(missionId)}/started", content: null, cancellationToken);
        return response.IsSuccessStatusCode;
    }

    // A line that is refused, or that cannot be sent (a control plane that restarts, a network that blinks), is lost, not a reason to stop the work: the hand-over says what was done
    public Task ProgressAsync(string missionId, string line, CancellationToken cancellationToken) =>
        PostOrLoseAsync($"/api/v1/runner/missions/{Uri.EscapeDataString(missionId)}/progress", new MissionProgressRequest(line), cancellationToken);

    public async Task StepAsync(string missionId, string step, string state, string? outcome, CancellationToken cancellationToken)
    {
        // A step that is refused is lost, not a reason to stop the work (StepReport drops one that cannot be sent)
        using var response = await _http.PostAsJsonAsync($"/api/v1/runner/missions/{Uri.EscapeDataString(missionId)}/steps", new MissionStepRequest(step, state, outcome), MissionWire.Json, cancellationToken);
    }

    private async Task PostOrLoseAsync<T>(string path, T body, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.PostAsJsonAsync(path, body, MissionWire.Json, cancellationToken);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // Lost: the stop of the runner, which cancels the token, still ends the work
        }
    }

    public async Task<bool> HandOverAsync(string missionId, MissionHandOver dossier, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync($"/api/v1/runner/missions/{Uri.EscapeDataString(missionId)}/handover", dossier, MissionWire.Json, cancellationToken);
        return response.IsSuccessStatusCode;
    }

    private CancellationTokenSource Quick(CancellationToken cancellationToken)
    {
        var quick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        quick.CancelAfter(QuickAnswer);
        return quick;
    }

    public Task<MissionActResponse> MergeAsync(string missionId, CancellationToken cancellationToken) => PostActAsync(missionId, "merge", cancellationToken);

    public Task<MissionActResponse> DeployAsync(string missionId, CancellationToken cancellationToken) => PostActAsync(missionId, "deploy", cancellationToken);

    public Task<MissionActResponse> ReleaseAsync(string missionId, CancellationToken cancellationToken) => PostActAsync(missionId, "release", cancellationToken);

    public async Task CloseCarriedAsync(string missionId, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.PostAsync($"/api/v1/runner/missions/{Uri.EscapeDataString(missionId)}/acts/close-carried", content: null, cancellationToken);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // Nothing is lost: the source is read again, and says what is still open
        }
    }

    public async Task<MissionSourceResponse> SourceAsync(string missionId, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.GetAsync($"/api/v1/runner/missions/{Uri.EscapeDataString(missionId)}/source", cancellationToken);
            return response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync<MissionSourceResponse>(MissionWire.Json, cancellationToken) ?? new MissionSourceResponse(MissionSourceState.Unknown, NoAnswer)
                : new MissionSourceResponse(MissionSourceState.Unknown, $"the control plane answered {(int)response.StatusCode}");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException && !cancellationToken.IsCancellationRequested)
        {
            return new MissionSourceResponse(MissionSourceState.Unknown, "the control plane could not be reached");
        }
    }

    public async Task<MissionReleaseResponse> ReleaseStateAsync(string missionId, CancellationToken cancellationToken)
    {
        // The release is already merged when this is asked: a control plane that restarts or a network that blinks is a wait, not the loss of the mission (the forge, not this process, holds the truth)
        try
        {
            using var response = await _http.GetAsync($"/api/v1/runner/missions/{Uri.EscapeDataString(missionId)}/release", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new MissionReleaseResponse(MissionReleaseState.Waiting, $"the control plane answered {(int)response.StatusCode}, asking again", null);
            }
            return await response.Content.ReadFromJsonAsync<MissionReleaseResponse>(MissionWire.Json, cancellationToken) ?? new MissionReleaseResponse(MissionReleaseState.Waiting, NoAnswer, null);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new MissionReleaseResponse(MissionReleaseState.Waiting, "the control plane could not be reached, asking again", null);
        }
    }

    private async Task<MissionActResponse> PostActAsync(string missionId, string act, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsync($"/api/v1/runner/missions/{Uri.EscapeDataString(missionId)}/acts/{act}", content: null, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<MissionActResponse>(MissionWire.Json, cancellationToken) ?? new MissionActResponse(false, NoAnswer, [], Retry: false, null);
    }

    public async Task<MissionPullRequestResponse> OpenPullRequestAsync(string missionId, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsync($"/api/v1/runner/missions/{Uri.EscapeDataString(missionId)}/acts/open-pull-request", content: null, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<MissionPullRequestResponse>(MissionWire.Json, cancellationToken) ?? new MissionPullRequestResponse(false, 0, null, NoAnswer);
    }

    public async Task<PushCredentialResponse> PushCredentialAsync(string missionId, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsync($"/api/v1/runner/missions/{Uri.EscapeDataString(missionId)}/acts/push-credential", content: null, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PushCredentialResponse>(MissionWire.Json, cancellationToken) ?? new PushCredentialResponse(false, NoAnswer, null, null, []);
    }

    public async Task<string?> BranchRefusalAsync(string missionId, string branch, string commit, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync($"/api/v1/runner/missions/{Uri.EscapeDataString(missionId)}/branch-check", new BranchCheckRequest(branch, commit), MissionWire.Json, cancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<BranchCheckResponse>(MissionWire.Json, cancellationToken))?.Refusal;
    }

    public async Task ReleasePushCredentialAsync(string missionId, bool keepLatest, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsync($"/api/v1/runner/missions/{Uri.EscapeDataString(missionId)}/acts/push-credential/release{(keepLatest ? "?keepLatest=true" : string.Empty)}", content: null, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task<MissionPipelineResponse> PipelineAsync(string missionId, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync($"/api/v1/runner/missions/{Uri.EscapeDataString(missionId)}/pipeline", cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<MissionPipelineResponse>(MissionWire.Json, cancellationToken) ?? new MissionPipelineResponse("unknown", null);
    }

    public async Task<bool> StopEngagedAsync(CancellationToken cancellationToken)
    {
        using var quick = Quick(cancellationToken);
        using var response = await _http.GetAsync("/api/v1/runner/stop", quick.Token);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<StopStatus>(RunnerWire.Json, cancellationToken))?.Engaged ?? true;
    }

    private static bool IsPrivate(Uri url)
    {
        if (url.IsLoopback)
        {
            return true;
        }
        return IPAddress.TryParse(url.Host, out var address) && (address.GetAddressBytes() is [10, ..] or [192, 168, ..] or [172, >= 16 and <= 31, ..]);
    }
}

/// <summary>What the control plane says of a machine of this runner: its state, its role, and the mission that holds it.</summary>
public sealed record MachineStateInfo(string State, string Role, string? MissionId);

internal sealed record MachineOk(bool Ok);
