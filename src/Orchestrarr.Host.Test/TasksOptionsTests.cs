using Orchestrarr.Host.Tasks;

namespace Orchestrarr.Host.Test;

/// <summary>A wrong <c>Tasks</c> setting stops the host at its start (ADR 0017).</summary>
public sealed class TasksOptionsTests
{
    private static readonly string Token = new('a', 40);

    private static TasksSettings Validate(TasksOptions options) => options.Validate();

    [Fact]
    public void One_runner_with_a_long_enough_token_is_accepted()
    {
        var settings = Validate(new TasksOptions { Runners = [new RunnerTokenOptions { Name = "runner-1", Token = Token }] });

        settings.Runners.Should().ContainSingle().Which.Name.Should().Be("runner-1");
    }

    [Fact]
    public void A_short_token_stops_the_host()
    {
        var options = new TasksOptions { Runners = [new RunnerTokenOptions { Name = "runner-1", Token = "short" }] };

        options.Invoking(Validate).Should().Throw<InvalidOperationException>().WithMessage("*32 characters*");
    }
}
