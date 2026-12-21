using NSubstitute;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

/// <summary>A change ships nothing only when it touches the pipeline, the development dependencies, or both and nothing else (ADR 0108, ADR 0109): anything else that publishes no release is a failure.</summary>
public sealed class ShippedChangesTests
{
    private const string Before = """{"name":"shop","dependencies":{"react":"18.3.1"},"devDependencies":{"vitest":"3.0.0"}}""";

    private static readonly ProblemBrief Update = new(nameof(ProblemKind.DependencyUpdate), "example/shop", "Bump vitest", true);

    private static PullRequestFacts Facts(params string[] paths) => new("head", "base", false, ChecksState.Passing, paths, true);

    private static IBranchSource Branches(string? before, string? after, string path = "frontend/package.json")
    {
        var branches = Substitute.For<IBranchSource>();
        branches.FileAtAsync("example/shop", "base", path, Arg.Any<CancellationToken>()).Returns(before is null ? null : new FileAt(true, before));
        branches.FileAtAsync("example/shop", "head", path, Arg.Any<CancellationToken>()).Returns(after is null ? null : new FileAt(true, after));
        return branches;
    }

    private static Task<string?> Why(IBranchSource branches, PullRequestFacts facts) => ShippedChanges.WhyNothingAsync(branches, "example/shop", facts, Update, TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_bump_of_a_development_dependency_and_its_lock_file_ships_nothing()
    {
        var after = Before.Replace("3.0.0", "4.0.0", StringComparison.Ordinal);

        var branches = Branches(Before, after);

        (await Why(branches, Facts("frontend/package.json", "frontend/yarn.lock"))).Should().Be(ShippedChanges.DevelopmentOnly);
        // Both versions are read: the same text read twice would prove nothing
        await branches.Received(1).FileAtAsync("example/shop", "base", "frontend/package.json", Arg.Any<CancellationToken>());
        await branches.Received(1).FileAtAsync("example/shop", "head", "frontend/package.json", Arg.Any<CancellationToken>());
    }

    [Theory]
    // An update with a severity, an alert, a red pipeline, a problem whose brief is not known (no kind)
    [InlineData(nameof(ProblemKind.DependencyUpdate), "High")]
    [InlineData(nameof(ProblemKind.DependencyAlert), null)]
    [InlineData(nameof(ProblemKind.FailingCi), null)]
    [InlineData(null, null)]
    public async Task Only_a_plain_dependency_update_ships_nothing_through_its_development_dependencies(string? kind, string? severity)
    {
        var brief = kind is null ? null : Update with { Kind = kind, Severity = severity };
        var branches = Branches(Before, Before.Replace("3.0.0", "4.0.0", StringComparison.Ordinal));
        var ct = TestContext.Current.CancellationToken;

        (await ShippedChanges.WhyNothingAsync(branches, "example/shop", Facts("frontend/package.json", "frontend/yarn.lock"), brief, ct)).Should().BeNull();
        // The same for a workflow beside the development dependencies of a lot: only a plain update lets them ship nothing
        (await ShippedChanges.WhyNothingAsync(branches, "example/shop", Facts(".github/workflows/ci.yml", "frontend/package.json", "frontend/yarn.lock"), brief, ct)).Should().BeNull();
        // A change of the pipeline alone still ships nothing, whatever the problem
        (await ShippedChanges.WhyNothingAsync(branches, "example/shop", Facts(".github/workflows/ci.yml"), brief, ct)).Should().Be(ShippedChanges.PipelineOnly);
    }

    [Theory]
    // The manifest is new, or cannot be parsed at the base: it ships
    [InlineData(null)]
    [InlineData("not json")]
    public async Task A_manifest_that_cannot_be_read_at_its_base_ships(string? before) =>
        (await Why(Branches(before, Before), Facts("frontend/package.json", "frontend/yarn.lock"))).Should().BeNull();

    [Theory]
    [InlineData("package-lock.json")]
    [InlineData("npm-shrinkwrap.json")]
    [InlineData("pnpm-lock.yaml")]
    public async Task Each_npm_lock_file_goes_with_its_manifest(string lockFile)
    {
        var after = Before.Replace("3.0.0", "4.0.0", StringComparison.Ordinal);

        (await Why(Branches(Before, after), Facts("frontend/package.json", $"frontend/{lockFile}"))).Should().Be(ShippedChanges.DevelopmentOnly);
    }

    [Fact]
    public async Task Two_manifests_ship_when_one_of_them_changes_more_than_its_development_dependencies()
    {
        var branches = Branches(Before, Before.Replace("3.0.0", "4.0.0", StringComparison.Ordinal));
        branches.FileAtAsync("example/shop", "base", "package.json", Arg.Any<CancellationToken>()).Returns(new FileAt(true, Before));
        branches.FileAtAsync("example/shop", "head", "package.json", Arg.Any<CancellationToken>()).Returns(new FileAt(true, Before.Replace("18.3.1", "19.0.0", StringComparison.Ordinal)));

        (await Why(branches, Facts("frontend/package.json", "package.json", "yarn.lock"))).Should().BeNull();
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
    // Another field that decides what runs changed (overrides, optional dependencies, the version): it ships
    [InlineData("""{"name":"shop","dependencies":{"react":"18.3.1"},"devDependencies":{"vitest":"3.0.0"},"overrides":{"lodash":"4.17.21"}}""")]
    [InlineData("""{"name":"shop","dependencies":{"react":"18.3.1"},"devDependencies":{"vitest":"3.0.0"},"optionalDependencies":{"fsevents":"2.3.3"}}""")]
    [InlineData("""{"name":"shop","version":"2.0.0","dependencies":{"react":"18.3.1"},"devDependencies":{"vitest":"3.0.0"}}""")]
    // A manifest that is not an object, or has a key twice: it ships, never throws
    [InlineData("[]")]
    [InlineData("""{"name":"shop","name":"other"}""")]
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
    [InlineData(true)]
    // A lock file refreshed beside a workflow, with no manifest
    [InlineData(true, ".github/workflows/ci.yml", "frontend/yarn.lock")]
    // A lock file of another folder than the manifest
    [InlineData(true, "tools/package.json", "yarn.lock")]
    public async Task Other_changes_ship(bool complete, params string[] paths)
    {
        var after = Before.Replace("3.0.0", "4.0.0", StringComparison.Ordinal);

        (await Why(Branches(Before, after), Facts(paths) with { PathsComplete = complete })).Should().BeNull();
    }

    [Fact]
    public async Task A_pipeline_file_beside_a_development_dependency_ships_nothing()
    {
        // A lot of bot updates carries a workflow and a development dependency in one pull request: neither ships, so the two together do not
        var after = Before.Replace("3.0.0", "4.0.0", StringComparison.Ordinal);

        var why = await Why(Branches(Before, after), Facts(".github/workflows/codeql.yml", "frontend/package.json", "frontend/yarn.lock"));

        why.Should().Be(ShippedChanges.PipelineAndDevelopment);
    }

    [Fact]
    public async Task A_pipeline_file_beside_a_change_that_ships_still_ships()
    {
        var after = Before.Replace("\"react\":\"18.3.1\"", "\"react\":\"19.0.0\"", StringComparison.Ordinal);

        (await Why(Branches(Before, after), Facts(".github/workflows/codeql.yml", "frontend/package.json", "frontend/yarn.lock"))).Should().BeNull();
        (await Why(Branches(Before, Before.Replace("3.0.0", "4.0.0", StringComparison.Ordinal)), Facts(".github/workflows/codeql.yml", "frontend/src/app.ts"))).Should().BeNull();
    }
}
