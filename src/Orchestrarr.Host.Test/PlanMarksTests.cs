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
}
