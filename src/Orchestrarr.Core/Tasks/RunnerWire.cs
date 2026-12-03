using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orchestrarr.Core.Tasks;

/// <summary>What a runner tells the control plane each time it asks for work: who it is, the repositories it serves and its lanes. For the screen of its state. <c>Lanes</c>: for a runner of missions, how many missions it works on at once in each world (the capacity of its workshops).</summary>
public sealed record RunnerHello(string Name, string Version, IReadOnlyList<string> Repositories, bool FreeAgent = false, IReadOnlyDictionary<string, int>? Lanes = null);

public sealed record ClaimRequest(RunnerHello Hello);

/// <summary>Whether the global stop is engaged: what a runner reads while it runs, so that the stop reaches a task that is going on.</summary>
public sealed record StopStatus(bool Engaged);

/// <summary>The one way both ends write and read JSON: camel-case names, enums as words.</summary>
public static class RunnerWire
{
    public static JsonSerializerOptions Json { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
