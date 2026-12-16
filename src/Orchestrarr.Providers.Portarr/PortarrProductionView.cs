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
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"api/v1/apps/{Uri.EscapeDataString(name)}");
            if (!string.IsNullOrEmpty(_apiKey))
            {
                request.Headers.Add(PortarrFleetSource.ApiKeyHeader, _apiKey);
            }
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }
            using var app = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            var read = Read(name, app.RootElement);
            // The sheet of an application says which workloads it has, not their image: the image is in the list of the workloads, found by environment and name (read once, and only when a workload of the sheet has none)
            return read is null || !HasWorkloadWithoutImage(app.RootElement) ? read : read with { Images = [.. read.Images, .. await ImagesOfListedAsync(app.RootElement, cancellationToken)] };
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException || failure is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static bool HasWorkloadWithoutImage(JsonElement app) =>
        app.TryGetProperty("workloads", out var workloads) && workloads.ValueKind == JsonValueKind.Array
        && workloads.EnumerateArray().Any(workload => !(workload.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.String && image.GetString() is { Length: > 0 }));

    // The images of the workloads of the sheet that carry none, read from the list of the workloads of Portarr (api/v1/workloads) by environment and name; what cannot be read is no image, as before
    private async Task<List<string>> ImagesOfListedAsync(JsonElement app, CancellationToken cancellationToken)
    {
        var wanted = new HashSet<(string Environment, string Name)>();
        foreach (var workload in app.GetProperty("workloads").EnumerateArray())
        {
            var hasImage = workload.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.String && image.GetString() is { Length: > 0 };
            if (!hasImage && workload.TryGetProperty("name", out var name) && name.GetString() is { Length: > 0 } workloadName)
            {
                _ = wanted.Add((workload.TryGetProperty("environmentId", out var environment) ? environment.GetString() ?? string.Empty : string.Empty, workloadName));
            }
        }
        var found = new List<string>();
        if (wanted.Count == 0)
        {
            return found;
        }
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "api/v1/workloads");
            if (!string.IsNullOrEmpty(_apiKey))
            {
                request.Headers.Add(PortarrFleetSource.ApiKeyHeader, _apiKey);
            }
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return found;
            }
            using var list = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            if (list.RootElement.ValueKind != JsonValueKind.Array)
            {
                return found;
            }
            foreach (var item in list.RootElement.EnumerateArray())
            {
                var key = (item.TryGetProperty("environmentId", out var environment) ? environment.GetString() ?? string.Empty : string.Empty, item.TryGetProperty("name", out var name) ? name.GetString() ?? string.Empty : string.Empty);
                if (wanted.Contains(key) && item.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.String && image.GetString() is { Length: > 0 } reference)
                {
                    found.Add(reference);
                }
            }
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException || failure is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return found;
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
            foreach (var workload in workloads.EnumerateArray())
            {
                if (workload.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.String && image.GetString() is { Length: > 0 } reference)
                {
                    images.Add(reference);
                }
            }
        }
        return new ProductionView(appId, status, images);
    }
}
