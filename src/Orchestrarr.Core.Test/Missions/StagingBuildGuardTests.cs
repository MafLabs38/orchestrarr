using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.Settings;

namespace Orchestrarr.Core.Test.Missions;

/// <summary>The option that keeps out of staging what it cannot compile (ADR 0126).</summary>
public sealed class StagingBuildGuardTests
{
    private static readonly ApplicationCatalog Declared = ApplicationCatalog.Parse("""
        { "applications": [
          { "id": "phone", "kind": "own", "source": { "repository": "o/mobile", "path": "apps/mobile" }, "platform": "Android" },
          { "id": "desk", "kind": "own", "source": "o/desktop", "platform": "windows" } ] }
        """);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryOptionStore _store = new();
    private readonly IRepositoryBuilds _builds = Substitute.For<IRepositoryBuilds>();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private StagingBuildGuard Guard(bool on = true, IOptionStore? store = null)
    {
        _ = _store.TrySet(OptionIds.RefuseAndroidBuilds, on, _time.GetUtcNow(), "root");
        return new StagingBuildGuard(store ?? _store, Declared, _builds, _time);
    }

    private void Gradle(string repository, bool? answer) => _builds.UsesGradleAsync(repository, Arg.Any<CancellationToken>()).Returns(answer);

    [Theory]
    [InlineData("build.gradle", true)]
    [InlineData("mobile/android/app/build.gradle.kts", true)]
    [InlineData("android/settings.gradle", true)]
    [InlineData("settings.gradle.kts", true)]
    [InlineData("docs/build.gradle.md", false)]
    [InlineData("rebuild.gradle", false)]
    [InlineData("package.json", false)]
    public void A_gradle_build_is_known_by_its_files_wherever_they_are(string path, bool expected)
    {
        GradleBuild.IsBuildFile(path).Should().Be(expected);
    }

    [Fact]
    public void The_description_says_which_repositories_are_built_for_android()
    {
        Declared.DeclaresAndroid("o/mobile").Should().BeTrue("whatever the case of the word");
        Declared.DeclaresAndroid("o/desktop").Should().BeFalse();
    }

    [Fact]
    public async Task While_the_option_is_off_nothing_is_kept_out_and_nothing_is_read()
    {
        var guard = Guard(on: false);

        await guard.LearnAsync(["o/app"], Ct);

        guard.Refuses("o/mobile").Should().BeFalse();
        (await guard.WhyRefusedAsync("o/mobile", Ct)).Should().BeNull();
        await _builds.DidNotReceive().UsesGradleAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_repository_that_the_description_builds_for_android_is_refused_without_reading_it()
    {
        var guard = Guard();

        await guard.LearnAsync(["o/mobile"], Ct);

        guard.Refuses("o/mobile").Should().BeTrue();
        (await guard.WhyRefusedAsync("o/mobile", Ct)).Should().Contain("Android");
        await _builds.DidNotReceive().UsesGradleAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_repository_that_holds_a_gradle_build_is_refused_and_one_that_does_not_is_not()
    {
        Gradle("o/app", true);
        Gradle("o/web", false);
        var guard = Guard();
        guard.Refuses("o/app").Should().BeFalse("nothing is read yet");

        await guard.LearnAsync(["o/app", "o/web", "o/app"], Ct);

        guard.Refuses("o/app").Should().BeTrue();
        guard.Refuses("o/web").Should().BeFalse();
        (await guard.WhyRefusedAsync("o/app", Ct)).Should().Contain("Gradle");
        (await guard.WhyRefusedAsync("o/web", Ct)).Should().BeNull();
        await _builds.Received(1).UsesGradleAsync("o/app", Arg.Any<CancellationToken>());

        // What was read is read again after a while: a repository can gain or lose a build
        _time.Advance(TimeSpan.FromMinutes(11));
        Gradle("o/web", true);
        await guard.LearnAsync(["o/web"], Ct);
        guard.Refuses("o/web").Should().BeTrue();
    }

    [Fact]
    public async Task Nothing_is_kept_out_on_a_guess_and_a_failed_reading_is_tried_again_soon()
    {
        Gradle("o/app", null);
        var guard = Guard();

        (await guard.WhyRefusedAsync("o/app", Ct)).Should().BeNull("a fault of the forge never puts a problem aside");
        await guard.LearnAsync(["o/app"], Ct);
        await _builds.Received(1).UsesGradleAsync("o/app", Arg.Any<CancellationToken>());

        _time.Advance(TimeSpan.FromMinutes(2));
        Gradle("o/app", true);
        (await guard.WhyRefusedAsync("o/app", Ct)).Should().Contain("Gradle");

        // What was read before stands while the forge cannot answer
        _time.Advance(TimeSpan.FromMinutes(11));
        Gradle("o/app", null);
        (await guard.WhyRefusedAsync("o/app", Ct)).Should().Contain("Gradle");
        guard.Refuses("o/app").Should().BeTrue();
    }

    [Fact]
    public void A_store_that_cannot_be_read_leaves_the_option_at_its_default()
    {
        var store = Substitute.For<IOptionStore>();
        store.Get(Arg.Any<string>()).Returns(_ => throw new StorageUnavailableException());

        Guard(store: store).Enabled.Should().BeFalse();
    }
}
