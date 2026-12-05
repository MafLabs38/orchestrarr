using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

/// <summary>The order of a lot's route (ADR 0055): what the others run on first, then the security problems, then the updates.</summary>
public sealed class RouteRankTests
{
    [Theory]
    [InlineData(ProblemKind.FailingCi, ProblemNature.FailingPipeline, RouteRank.Pipeline)]
    [InlineData(ProblemKind.NoPipeline, ProblemNature.MissingPipeline, RouteRank.Pipeline)]
    [InlineData(ProblemKind.ImageUpdate, ProblemNature.BaseImageUpdate, RouteRank.Runtime)]
    [InlineData(ProblemKind.ImageUpdate, ProblemNature.DatabaseUpdate, RouteRank.Other)]
    [InlineData(ProblemKind.DependencyAlert, ProblemNature.SecurityAlert, RouteRank.Alert)]
    [InlineData(ProblemKind.ExposedSecret, ProblemNature.Other, RouteRank.Alert)]
    [InlineData(ProblemKind.DependencyUpdate, ProblemNature.LibraryUpdate, RouteRank.Update)]
    [InlineData(ProblemKind.FloatingImage, ProblemNature.FloatingImage, RouteRank.Other)]
    public void A_kind_has_its_place_in_the_route(ProblemKind kind, ProblemNature nature, int rank) => RouteRank.Of(kind, nature).Should().Be(rank);
}
