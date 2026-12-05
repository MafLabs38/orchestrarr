using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

/// <summary>A framework out of support is complex whatever the lead said (ADR 0062).</summary>
public sealed class PlanMarksTests
{
    private static readonly LeadPlan Simple = new([new PlannedStep(World.Staging, "raise it")], false, null, ["because"]);

    [Fact]
    public void A_framework_out_of_support_is_marked_complex_by_the_control_plane_and_a_lead_s_own_mark_is_kept()
    {
        PlanEndpoints.MarkedComplex(Simple, mustBeComplex: true).Should().Match<LeadPlan>(plan => plan.Complex && plan.ComplexReason!.Contains("marked by the control plane"));
        PlanEndpoints.MarkedComplex(Simple with { Complex = true, ComplexReason = "the lead's reason" }, mustBeComplex: true).ComplexReason.Should().Be("the lead's reason");
        PlanEndpoints.MarkedComplex(Simple, mustBeComplex: false).Should().BeSameAs(Simple);
    }

    private static ProblemRow ImageRow(string image) =>
        new("r", "w", "shop", ProblemKind.ImageUpdate, "15 to 17", null, null, null, null, null, null, null, Ceiling.NoAction, CeilingReason.None, false,
            Locations: [new CodeLocation("o/r", "Dockerfile", 1, VersionForm.DockerfileFrom, new ImageReference(image, "15", null))]);

    [Theory]
    [InlineData("postgres", true)]
    [InlineData("mariadb", true)]
    [InlineData("node", false)]
    public void The_image_of_a_database_is_complex_whatever_the_lead_said_and_any_other_image_is_left_as_the_lead_planned_it(string image, bool complex)
    {
        // CASE-12: the control plane knows from the row that the image carries data; the lead's word is not needed
        var marked = PlanEndpoints.ComplexByNature(Simple, ImageRow(image), outOfSupport: false);

        marked.Complex.Should().Be(complex);
        if (!complex)
        {
            marked.Should().BeSameAs(Simple);
        }
    }

    [Fact]
    public void A_dependency_out_of_support_stays_complex_on_an_image_that_is_not_a_database()
    {
        PlanEndpoints.ComplexByNature(Simple, ImageRow("node"), outOfSupport: true).Complex.Should().BeTrue();
    }
}
