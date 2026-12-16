using AwesomeAssertions;
using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions;
using Xunit;

namespace Orchestrarr.Host.Test;

public sealed class FrameReadingsTests
{
    // The description of a repository tells the reader of its frame what it declares: that a merge does not deploy, and that a release branch is named (ADR 0098)
    [Theory]
    [InlineData("app", true, "main", true, true)]
    [InlineData("app", true, null, true, false)]
    [InlineData("app", false, null, false, false)]
    [InlineData("unknown", true, "main", false, false)]
    public async Task The_declarations_of_the_description_reach_the_reader_of_the_frame(string repository, bool mergeDoesNotDeploy, string? releaseBranch, bool declared, bool released)
    {
        var frames = new FixedFrames();
        var catalog = new Catalog(new ApplicationDescription("repository:example/app", "own", "example/app", MergeDoesNotDeploy: mergeDoesNotDeploy, ReleaseBranch: releaseBranch));

        await new FrameReadings(frames, catalog).ReadAsync(repository == "app" ? "example/app" : "example/other", null, TestContext.Current.CancellationToken);

        frames.Read.Should().ContainSingle().Which.Should().Be((repository == "app" ? "example/app" : "example/other", declared && mergeDoesNotDeploy, null));
        frames.Released.Should().Equal(released);
    }

    private sealed class Catalog(ApplicationDescription description) : IApplicationCatalog
    {
        public string Version => "v";

        public ApplicationDescription? Find(string workItemId) => workItemId == description.Id ? description : null;
    }
}
