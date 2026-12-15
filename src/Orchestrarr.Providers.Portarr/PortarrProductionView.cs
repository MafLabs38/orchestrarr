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
            return Read(name, app.RootElement);
        }
        catch (Exception failure) when (failure is HttpRequestException or JsonException || failure is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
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
