using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

/// <summary>The controller of the staging world reads the lines of a pull request that is proved as it is, not only its title (ADR 0091).</summary>
public sealed class SandboxFactsLinesTests
{
    private static readonly string Head = new('a', 40);

    private sealed class Pulls : IPullRequestFacts
    {
        public Task<PullRequestFacts?> ReadAsync(string repositoryFullName, int number, CancellationToken cancellationToken) =>
            Task.FromResult<PullRequestFacts?>(new PullRequestFacts(Head, "base", false, ChecksState.Passing, ["Dockerfile"], PathsComplete: true, BaseRef: "main", DefaultBranch: "main"));
    }

    private sealed class Branches(BranchChange? change) : IBranchSource, IDefaultBranchSource
    {
        public Task<string?> HeadOfAsync(string repositoryFullName, string branch, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<BranchChange?> CompareAsync(string repositoryFullName, string baseBranch, string headSha, CancellationToken cancellationToken) => Task.FromResult(change);

        public Task<DefaultBranchHead?> ReadAsync(string repositoryFullName, CancellationToken cancellationToken) => Task.FromResult<DefaultBranchHead?>(new("main", "base"));
    }

    private static async Task<string?> ReadingAsync(World world, BranchChange? change)
    {
        var problems = new InMemoryProblemStore();
        var entry = new PlanEntry("p-1", "example/shop", "dependency-update", "x", ["example/shop"], World.Release, new MissionBudget(30, 3, 50), new Validation("alice"), DateTimeOffset.UtcNow, 7, Head);
        problems.Save(new ProblemRun("p-1", "example/shop", ProblemState.InProgress, DateTimeOffset.UtcNow, entry, World.Git, true, null!));
        var forge = new Branches(change);
        var facts = new SandboxFacts(problems, new Pulls(), new InMemoryMissionStore(), new InMemoryDossierStore(), branches: forge, defaults: forge);
        return (await facts.FactsAsync(new FactsQuery("p-1", "m1", world, new MissionFrame(["example/shop"], [], "place"), null, null), TestContext.Current.CancellationToken)).ChangeReading;
    }

    private static readonly BranchChange Raise = new("base", 0, 1, [new BranchFile("Dockerfile", "modified", 2, "@@ -1 +1 @@\n-FROM node:14\n+FROM node:25")], FilesComplete: true);

    [Fact]
    public async Task The_lines_of_the_pull_request_are_read_in_the_staging_world() => (await ReadingAsync(World.Staging, Raise)).Should().Contain("node:25");

    [Fact]
    public async Task A_change_the_forge_cannot_say_is_told_as_unreadable() => (await ReadingAsync(World.Staging, null)).Should().Be("it could not be read");

    private sealed class Silent(bool answered) : IPullRequestFacts
    {
        public Task<PullRequestFacts?> ReadAsync(string repositoryFullName, int number, CancellationToken cancellationToken) => Task.FromResult<PullRequestFacts?>(null);

        public Task<(PullRequestFacts? Facts, bool Answered)> AskAsync(string repositoryFullName, int number, CancellationToken cancellationToken) => Task.FromResult<(PullRequestFacts?, bool)>((null, answered));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Only_a_forge_that_gave_no_answer_is_told_as_not_read_not_one_that_has_no_such_pull_request(bool answered, bool notRead)
    {
        var problems = new InMemoryProblemStore();
        var entry = new PlanEntry("p-1", "example/shop", "dependency-update", "x", ["example/shop"], World.Release, new MissionBudget(30, 3, 50), new Validation("alice"), DateTimeOffset.UtcNow, 7, Head);
        problems.Save(new ProblemRun("p-1", "example/shop", ProblemState.InProgress, DateTimeOffset.UtcNow, entry, World.Git, true, null!));
        var facts = new SandboxFacts(problems, new Silent(answered), new InMemoryMissionStore(), new InMemoryDossierStore());

        var observed = await facts.FactsAsync(new FactsQuery("p-1", "m1", World.Git, new MissionFrame(["example/shop"], [], "place"), null, null), TestContext.Current.CancellationToken);

        observed.ForgeNotRead.Should().Be(notRead);
    }

    [Fact]
    public async Task The_later_worlds_judge_their_own_objective_and_are_not_given_the_lines_again() => (await ReadingAsync(World.Git, Raise)).Should().BeNull();
}
