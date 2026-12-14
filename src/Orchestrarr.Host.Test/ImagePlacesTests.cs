using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

public sealed class ImagePlacesTests
{
    private static CodeLocation Place(int line, string image, string repository = "o/r", string? managed = null, string? environment = null) =>
        new(repository, "docker-compose.yml", line, VersionForm.ImageLine, ImageReference.Parse(image)!, managed, environment);

    private static ProblemRow Row(CodeLocation[] places, string[]? environments = null) =>
        new("row", "item", "shop", ProblemKind.ImageUpdate, "nginx:1.14 → 1.15", null, null, null, null, null, null, null, Ceiling.Production, CeilingReason.None, true, Locations: places, Environments: environments);

    [Fact]
    public void The_lead_is_told_the_file_the_line_and_the_reference_as_written()
    {
        PlanEndpoints.ImageFacts(Row([Place(3, "nginx:1.14"), Place(9, "redis")]), "o/r").Should().Equal("image written in docker-compose.yml line 3 as nginx:1.14", "image written in docker-compose.yml line 9 as redis");
    }

    [Fact]
    public void Only_the_places_of_the_repository_of_the_problem_are_told()
    {
        PlanEndpoints.ImageFacts(Row([Place(3, "nginx:1.14", "O/R"), Place(4, "nginx:1.14", "o/infra")]), "o/r").Should().Equal("image written in docker-compose.yml line 3 as nginx:1.14");
    }

    [Fact]
    public void What_was_read_of_a_place_is_told_with_it_a_pin_an_environment_an_automation()
    {
        var pinned = $"nginx:1.14@sha256:{new string('a', 64)}";

        PlanEndpoints.ImageFacts(Row([Place(3, pinned, environment: "qual"), Place(5, "nginx:1.14", managed: "Flux")]), "o/r").Should().Equal(
            "image written in docker-compose.yml line 3 as nginx:1.14, pinned by a digest, environment qual",
            "image written in docker-compose.yml line 5 as nginx:1.14, a line that Flux rewrites");
    }

    [Fact]
    public void The_environments_are_told_when_the_image_runs_in_several()
    {
        PlanEndpoints.ImageFacts(Row([Place(3, "nginx:1.14")], ["production", "staging"]), "o/r")[^1].Should().Be("the image runs in several environments: production, staging");
    }

    [Fact]
    public void Only_the_first_few_places_are_told_in_the_order_they_were_read()
    {
        var told = PlanEndpoints.ImageFacts(Row([.. Enumerable.Range(1, 30).Select(line => Place(line, "nginx:1"))]), "o/r");

        told.Should().HaveCount(10);
        told[0].Should().Contain("line 1 ");
        told[^1].Should().Contain("line 10 ");
    }
}
