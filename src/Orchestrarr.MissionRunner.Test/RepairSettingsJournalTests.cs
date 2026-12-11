using AwesomeAssertions;

namespace Orchestrarr.MissionRunner.Test;

public sealed class RepairSettingsJournalTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("orchestrarr-journal-settings-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private RepairSettings Settings(string? url, bool keyExists = true)
    {
        var dockerfile = Path.Combine(_folder, "Dockerfile");
        var token = Path.Combine(_folder, "token");
        var key = Path.Combine(_folder, "key");
        File.WriteAllText(dockerfile, "FROM node");
        File.WriteAllText(token, "t");
        if (keyExists)
        {
            File.WriteAllText(key, "k");
        }
        return new RepairSettings { FreeDockerfileFile = dockerfile, TokenFile = token, JournalMcpUrl = url, JournalKeyFile = key };
    }

    [Fact]
    public void A_plain_https_address_and_an_existing_key_file_are_accepted()
    {
        var settings = Settings("https://memory.example/mcp");

        settings.Invoking(value => value.Validate()).Should().NotThrow();
        settings.IsJournalConfigured.Should().BeTrue();
    }

    [Theory]
    [InlineData("http://memory.example/mcp")]
    [InlineData("https://user:pass@memory.example/mcp")]
    [InlineData("https://memory.example/mcp;rm")]
    [InlineData("memory.example/mcp")]
    public void An_address_that_is_not_plain_https_with_no_credential_is_refused_at_start(string url)
    {
        Settings(url).Invoking(value => value.Validate()).Should().Throw<InvalidOperationException>().WithMessage("*JournalMcpUrl*");
    }

    [Fact]
    public void A_journal_address_with_no_key_file_is_refused_at_start()
    {
        Settings("https://memory.example/mcp", keyExists: false).Invoking(value => value.Validate()).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void No_journal_is_no_setting_to_check()
    {
        var settings = Settings(null);

        settings.Invoking(value => value.Validate()).Should().NotThrow();
        settings.IsJournalConfigured.Should().BeFalse();
    }
}
