using System.Text.Json;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Providers.Portarr;

/// <summary>
/// What runs in production for an application, as Portarr says it (ADR 0098): the status of the application and the images of its workloads, read from <c>GET api/v1/apps/{id}</c>. The application is the one named like the repository
/// (the convention that the grants already use). Read-only, and only what is needed is read from the answer.
/// </summary>
public sealed class PortarrProductionView : IProductionView
{
    private readonly HttpClient _http;
    private readonly string? _apiKey;

    internal PortarrProductionView(HttpClient http, string? apiKey)
    {
        _http = http;
        _apiKey = apiKey;
    }

    /// <summary>Redirects are never followed: the key goes to the configured address only. <paramref name="handler"/> replaces the network in tests.</summary>
    public static PortarrProductionView Create(PortarrOptions options, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.BaseUrl is null)
        {
            throw new InvalidOperationException("Portarr:BaseUrl is not set.");
        }
        handler ??= new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2) };
        return new PortarrProductionView(new HttpClient(handler) { BaseAddress = options.BaseUrl, Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds), MaxResponseContentBufferSize = options.MaxResponseBytes }, options.ApiKey);
    }

    public async Task<ProductionView?> ReadAsync(string repository, CancellationToken cancellationToken)
    {
        var name = repository[(repository.IndexOf('/', StringComparison.Ordinal) + 1)..].ToLowerInvariant();
        if (name.Length == 0 || name.All(letter => letter == '.') || name.Any(letter => !(char.IsAsciiLetterOrDigit(letter) || letter is '-' or '_' or '.')))
        {
            return null;
        }
        using var app = await GetJsonAsync($"api/v1/apps/{Uri.EscapeDataString(name)}", cancellationToken);
        if (app is null || Read(name, app.RootElement) is not { } read)
        {
            return null;
        }
        // The sheet of an application says which workloads it has, not their image: the image is in the list of the workloads, found by environment and name (read once, and only when a workload of the sheet has none)
        return read with { Images = [.. read.Images, .. await ImagesOfListedAsync(app.RootElement, cancellationToken)] };
    }

    // One read of Portarr, with the key and without following a redirect: what cannot be read is nothing, never an exception
    private async Task<JsonDocument?> GetJsonAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (!string.IsNullOrEmpty(_apiKey))
            {
                request.Headers.Add(PortarrFleetSource.ApiKeyHeader, _apiKey);
            }
            using var response = await _http.SendAsync(request, cancellationToken);
            return response.IsSuccessStatusCode ? await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken) : null;
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException || failure is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static string? TextOf(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    // The images of the workloads of the sheet that carry none, read from the list of the workloads of Portarr (api/v1/workloads) by environment and name; what cannot be read is no image, as before
    private async Task<List<string>> ImagesOfListedAsync(JsonElement app, CancellationToken cancellationToken)
    {
        var found = new List<string>();
        if (!app.TryGetProperty("workloads", out var sheet) || sheet.ValueKind != JsonValueKind.Array)
        {
            return found;
        }
        var wanted = sheet.EnumerateArray().Where(workload => TextOf(workload, "image") is null && TextOf(workload, "name") is not null)
            .Select(workload => (Environment: TextOf(workload, "environmentId") ?? string.Empty, Name: TextOf(workload, "name")!)).ToHashSet();
        if (wanted.Count == 0)
        {
            return found;
        }
        using var list = await GetJsonAsync("api/v1/workloads", cancellationToken);
        if (list is null || list.RootElement.ValueKind != JsonValueKind.Array)
        {
            return found;
        }
        foreach (var item in list.RootElement.EnumerateArray())
        {
            if (TextOf(item, "name") is { } workloadName && wanted.Contains((TextOf(item, "environmentId") ?? string.Empty, workloadName)) && TextOf(item, "image") is { } reference)
            {
                found.Add(reference);
            }
        }
        return found;
    }

    // The status is a word in an object (<c>status.status</c>); the images are those of the workloads that were found. Anything else is left alone.
    internal static ProductionView? Read(string appId, JsonElement app)
    {
        string? status = null;
        if (app.TryGetProperty("status", out var state))
        {
            // Portarr says it as an object ({ status, reason }); a plain word is read too
            if (state.ValueKind == JsonValueKind.String)
            {
                status = state.GetString();
            }
            else if (state.ValueKind == JsonValueKind.Object && state.TryGetProperty("status", out var word))
            {
                status = word.GetString();
            }
        }
        if (status is null)
        {
            return null;
        }
        var images = new List<string>();
        if (app.TryGetProperty("workloads", out var workloads) && workloads.ValueKind == JsonValueKind.Array)
        {
            images.AddRange(workloads.EnumerateArray().Select(workload => TextOf(workload, "image")).OfType<string>());
        }
        return new ProductionView(appId, status, images, ReadCheck(app));
    }

    // The HTTP check that Portarr runs on the public address (check.status, check.reason, check.lastAt): none when the application has none
    private static ProductionCheck? ReadCheck(JsonElement app)
    {
        if (!app.TryGetProperty("check", out var check) || check.ValueKind != JsonValueKind.Object || TextOf(check, "status") is not { } word)
        {
            return null;
        }
        DateTimeOffset? at = TextOf(check, "lastAt") is { } text && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
        return new ProductionCheck(word, TextOf(check, "reason"), at);
    }
}
