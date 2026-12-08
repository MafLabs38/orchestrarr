using Orchestrarr.Core.Traces;

namespace Orchestrarr.Core.Test.Traces;

public sealed class AgentStreamTests
{
    private const string Stream = """
        {"type":"system","subtype":"init"}
        {"type":"assistant","message":{"content":[{"type":"thinking","thinking":"the tests need a cache"},{"type":"text","text":"I will start Redis."},{"type":"tool_use","name":"Bash","input":{"command":"docker run -d redis:7"}}]}}
        {"type":"user","message":{"content":[{"type":"tool_result","content":"abc123"}]}}
        {"type":"assistant","message":{"content":[{"type":"text","text":"Redis runs."}]}}
        {"type":"result","subtype":"success","result":"Done: Redis started, tests pass.","num_turns":2,"duration_ms":4500}
        """;

    [Fact]
    public void The_final_text_is_the_result_of_the_program()
    {
        AgentStream.Read(Stream).FinalText.Should().Be("Done: Redis started, tests pass.");
    }

    [Fact]
    public void The_transcript_holds_the_thoughts_the_commands_and_their_results()
    {
        var stream = AgentStream.Read(Stream);

        stream.Turns.Should().Be(2);
        stream.Transcript.Should().Contain("thinking: the tests need a cache").And.Contain("agent: I will start Redis.")
            .And.Contain("tool Bash: {\"command\":\"docker run -d redis:7\"}").And.Contain("result: abc123").And.Contain("[end] success, 2 turns, 4500 ms");
    }

    [Fact]
    public void Without_a_result_the_last_thing_the_agent_said_is_the_final_text()
    {
        var cut = string.Join('\n', Stream.Split('\n').Take(4));

        AgentStream.Read(cut).FinalText.Should().Be("Redis runs.");
    }

    [Fact]
    public void Plain_text_and_broken_lines_are_kept_as_they_are()
    {
        var stream = AgentStream.Read("it printed this\n{\"type\":\"assistant\", broken");

        stream.Transcript.Should().Contain("it printed this").And.Contain("{\"type\":\"assistant\", broken");
        stream.FinalText.Should().Contain("it printed this");
    }

    [Fact]
    public void A_long_result_is_cut_and_says_how_long_it_was()
    {
        var line = "{\"type\":\"user\",\"message\":{\"content\":[{\"type\":\"tool_result\",\"content\":\"" + new string('x', 9000) + "\"}]}}";

        AgentStream.Read(line).Transcript.Should().Contain("[cut: 9000 characters]");
    }

    [Fact]
    public void A_result_with_no_text_leaves_what_the_agent_said_last()
    {
        var stream = AgentStream.Read("{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"I ran out of turns\"}]}}\n{\"type\":\"result\",\"subtype\":\"error_max_turns\",\"num_turns\":50}");

        stream.FinalText.Should().Be("I ran out of turns");
    }
}
