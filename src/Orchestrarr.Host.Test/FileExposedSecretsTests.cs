using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

/// <summary>Where the lab planted a credential (CASE-13): the kind and the place are read, never a value, and the findings about dependencies do not list it.</summary>
public sealed class FileExposedSecretsTests : IDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"findings-{Guid.NewGuid():N}.json");

    public void Dispose() => File.Delete(_path);

    [Fact]
    public async Task A_planted_credential_is_read_as_its_kind_and_place_and_its_value_is_never_read()
    {
        await File.WriteAllTextAsync(_path, """{"example/shop":[{"kind":"secret","type":"generic token","path":"app.py","line":7,"value":"never-read-1234"},{"kind":"advisory","package":"lodash"}]}""", Ct);

        var secrets = await new FileExposedSecrets(_path).ReadAsync("example/shop", Ct);
        var dependencies = await new FileDependencyFindings(_path).ReadAsync("example/shop", Ct);

        secrets.Should().ContainSingle().Which.Text.Should().Be("secret: generic token committed in app.py line 7; its value is not given and is never needed");
        secrets.Single().Text.Should().NotContain("never-read");
        dependencies.Should().ContainSingle().Which.Package.Should().Be("lodash");
    }

    [Fact]
    public async Task A_missing_file_another_repository_and_a_place_not_said_are_told_as_they_are()
    {
        (await new FileExposedSecrets(_path).ReadAsync("example/shop", Ct)).Should().BeEmpty();

        await File.WriteAllTextAsync(_path, """{"example/shop":[{"kind":"secret"}]}""", Ct);

        (await new FileExposedSecrets(_path).ReadAsync("example/other", Ct)).Should().BeEmpty();
        (await new FileExposedSecrets(_path).ReadAsync("example/shop", Ct)).Single().Text.Should().Be("secret: a credential committed in a place the scanner did not say; its value is not given and is never needed");
    }
}
