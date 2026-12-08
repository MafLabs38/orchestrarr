using System.Text;
using System.Text.Json;

namespace Orchestrarr.Core.Traces;

/// <summary>
/// What a run of the agent program printed when it is asked for its whole conversation (<c>--output-format stream-json --verbose</c>, ADR 0085): the final answer, which is what the runner used to read,
/// and a readable transcript of every message, thought, command and result, which is what a trace keeps. Lines that are not the program's JSON (its errors) are kept as they are.
/// </summary>
public sealed record AgentStream(string FinalText, string Transcript, int Turns)
{
    private const int MaxItemCharacters = 4000;

    /// <summary>What the agent program is asked for so that its whole conversation can be kept; the runner puts it in the command and the trace reads the output by it.</summary>
    public const string Flags = "--output-format stream-json --verbose";

    public static AgentStream Read(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var transcript = new StringBuilder();
        string? final = null;
        string? lastSaid = null;
        var turns = 0;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('{'))
            {
                transcript.AppendLine(line);
                continue;
            }
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                switch (Text(root, "type"))
                {
                    case "assistant":
                        turns++;
                        lastSaid = Assistant(root, transcript) ?? lastSaid;
                        break;
                    case "user":
                        Results(root, transcript);
                        break;
                    case "result":
                        final = Text(root, "result");
                        transcript.AppendLine($"[end] {Text(root, "subtype")}, {Number(root, "num_turns")} turns, {Number(root, "duration_ms")} ms");
                        break;
                }
            }
            catch (JsonException)
            {
                transcript.AppendLine(line);
            }
        }
        return new AgentStream(!string.IsNullOrEmpty(final) ? final : lastSaid ?? output.Trim(), transcript.ToString(), turns);
    }

    private static string? Assistant(JsonElement root, StringBuilder transcript)
    {
        string? said = null;
        foreach (var block in Blocks(root))
        {
            switch (Text(block, "type"))
            {
                case "text":
                    said = Text(block, "text");
                    transcript.AppendLine($"agent: {Cut(said)}");
                    break;
                case "thinking":
                    transcript.AppendLine($"thinking: {Cut(Text(block, "thinking"))}");
                    break;
                case "tool_use":
                    transcript.AppendLine($"tool {Text(block, "name")}: {Cut(block.TryGetProperty("input", out var input) ? input.GetRawText() : string.Empty)}");
                    break;
            }
        }
        return said;
    }

    private static void Results(JsonElement root, StringBuilder transcript)
    {
        foreach (var block in Blocks(root).Where(block => Text(block, "type") == "tool_result"))
        {
            transcript.AppendLine($"result: {Cut(ResultText(block))}");
        }
    }

    private static string ResultText(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var value))
        {
            return string.Empty;
        }
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Join(" ", value.EnumerateArray().Select(part => Text(part, "text")));
    }

    private static string Number(JsonElement element, string name) => element.TryGetProperty(name, out var value) ? value.ToString() : "?";

    private static IEnumerable<JsonElement> Blocks(JsonElement root) =>
        root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object && message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
            ? content.EnumerateArray().ToList()
            : [];

    private static string Text(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static string Cut(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }
        return text.Length > MaxItemCharacters ? text[..MaxItemCharacters] + $" [cut: {text.Length} characters]" : text;
    }
}
