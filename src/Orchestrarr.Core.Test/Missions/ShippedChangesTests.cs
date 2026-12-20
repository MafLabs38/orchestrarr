using NSubstitute;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

/// <summary>A change ships nothing only when it touches the pipeline alone or the development dependencies alone (ADR 0108): anything else that publishes no release is a failure.</summary>
public sealed class ShippedChangesTests
{
    private const string Before = """{"name":"shop","dependencies":{"react":"18.3.1"},"devDependencies":{"vitest":"3.0.0"}}""";

    private static PullRequestFacts Facts(params string[] paths) => new("head", "base", false, ChecksState.Passing, paths, true);

    private static IBranchSource Branches(string? before, string? after, string path = "frontend/package.json")
    {
        var branches = Substitute.For<IBranchSource>();
        branches.FileAtAsync("example/shop", "base", path, Arg.Any<CancellationToken>()).Returns(before is null ? null : new FileAt(true, before));
        branches.FileAtAsync("example/shop", "head", path, Arg.Any<CancellationToken>()).Returns(after is null ? null : new FileAt(true, after));
        return branches;
    }

    private static Task<string?> Why(IBranchSource branches, PullRequestFacts facts) => ShippedChanges.WhyNothingAsync(branches, "example/shop", facts, TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_bump_of_a_development_dependency_and_its_lock_file_ships_nothing()
    {
        var after = Before.Replace("3.0.0", "4.0.0", StringComparison.Ordinal);

        (await Why(Branches(Before, after), Facts("frontend/package.json", "frontend/yarn.lock"))).Should().Be(ShippedChanges.DevelopmentOnly);
    }

    [Fact]
    public async Task A_change_of_the_pipeline_alone_ships_nothing_without_reading_a_file()
    {
        var branches = Substitute.For<IBranchSource>();

        (await Why(branches, Facts(".github/workflows/ci.yml"))).Should().Be(ShippedChanges.PipelineOnly);
        await branches.DidNotReceiveWithAnyArgs().FileAtAsync(default!, default!, default!, TestContext.Current.CancellationToken);
    }

    [Theory]
    // A runtime dependency changed with the development ones: it ships
    [InlineData("""{"name":"shop","dependencies":{"react":"19.0.0"},"devDependencies":{"vitest":"4.0.0"}}""")]
    // A script or any other field changed: it ships
    [InlineData("""{"name":"shop","dependencies":{"react":"18.3.1"},"devDependencies":{"vitest":"3.0.0"},"scripts":{"start":"node x"}}""")]
    // A manifest that cannot be read or parsed: it ships
    [InlineData(null)]
    [InlineData("not json")]
    public async Task A_manifest_that_changes_more_than_its_development_dependencies_ships(string? after) =>
        (await Why(Branches(Before, after), Facts("frontend/package.json", "frontend/yarn.lock"))).Should().BeNull();

    [Theory]
    // A lock file refreshed with no manifest, code with the manifest, a change not read in full
    [InlineData(true, "frontend/yarn.lock")]
    [InlineData(true, "frontend/package.json", "frontend/src/app.ts")]
    [InlineData(false, "frontend/package.json")]
    public async Task Other_changes_ship(bool complete, params string[] paths)
    {
        var after = Before.Replace("3.0.0", "4.0.0", StringComparison.Ordinal);

        (await Why(Branches(Before, after), Facts(paths) with { PathsComplete = complete })).Should().BeNull();
    }
}
