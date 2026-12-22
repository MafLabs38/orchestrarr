using Orchestrarr.Core.Forge;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

/// <summary>Which repositories an installation makes push credentials for (ADR 0110): one that it does not cover is a matter of its settings, never a fault of the forge to wait for.</summary>
public sealed class PushCredentialsCoverTests
{
    private sealed class Forge : IPushCredentials
    {
        public int Asked { get; private set; }

        public Task<PushCredential?> IssueAsync(string repositoryFullName, bool pipelines, CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult<PushCredential?>(null);
        }

        public Task<bool> RevokeAsync(string token, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    [Fact]
    public async Task A_repository_outside_the_lists_of_the_installation_is_not_covered_and_the_forge_is_not_asked()
    {
        var forge = new Forge();
        var guarded = new GuardedPushCredentials(forge, ["example/*"]);

        guarded.Covers("example/shop").Should().BeTrue();
        guarded.Covers("other/shop").Should().BeFalse();
        (await guarded.IssueAsync("other/shop", pipelines: false, TestContext.Current.CancellationToken)).Should().BeNull();
        forge.Asked.Should().Be(0);
    }

    [Fact]
    public void An_installation_with_no_source_of_credentials_covers_nothing_and_a_source_covers_everything_it_is_asked_for()
    {
        new NoPushCredentials().Covers("example/shop").Should().BeFalse("asking again would change nothing");
        ((IPushCredentials)new Forge()).Covers("example/shop").Should().BeTrue();
    }
}
