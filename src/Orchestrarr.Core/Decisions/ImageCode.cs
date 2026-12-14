using Orchestrarr.Core.Fleet;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.WorkItems;

namespace Orchestrarr.Core.Decisions;

/// <summary>What the code of the scope says about the row of an image: why it has nothing to change, when it has nothing, the places that write the version and the environments when there are several.</summary>
internal sealed record CodeVerdict(CeilingReason Why, IReadOnlyList<CodeLocation>? Locations, IReadOnlyList<string>? Environments);

/// <summary>
/// Where the version of an image is written in the code of the scope (ADR 0028). Without a scope nothing is said about the code. **Only one thing stops a row here: there is
/// nothing to change** (the image is written nowhere that was read). What else is read (a pin by digest, a line that an automation rewrites, a version that differs from what
/// runs, several environments) is a fact that the agents are given, never a rule that stops them (ADR 0091).
/// </summary>
internal static class ImageCode
{
    public static CodeVerdict Of(WorkItem item, Finding finding, InfrastructureIndex? infrastructure)
    {
        if (infrastructure is not { InScope: true } || finding.Image is not { } update || ImageReference.Parse(update.Reference) is not { } reference)
        {
            return new CodeVerdict(CeilingReason.NoActionDefined, null, null);
        }
        // A repository that deploys to one environment is about the workloads of that environment, not of another one: the placements of this image, not of the whole item
        var placements = update.Placements ?? item.Placements;
        var locations = PlacesOf(infrastructure, reference, update, placements);
        if (locations.Count == 0)
        {
            // With a repository that could not be read, "written nowhere" is not known
            return new CodeVerdict(infrastructure.Problems.Count > 0 ? CeilingReason.CodeNotFullyRead : CeilingReason.NotInScope, [], null);
        }
        var environments = placements.Select(placement => placement.EnvironmentId).Concat(locations.Select(location => location.Environment).OfType<string>()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return new CodeVerdict(CeilingReason.NoActionDefined, locations, environments.Count > 1 ? environments : null);
    }

    // The same image can be written at several versions (a database of two majors): the places that write the version that runs are the ones the row is about, all of them when none does
    private static List<CodeLocation> PlacesOf(InfrastructureIndex infrastructure, ImageReference reference, ImageUpdate update, IReadOnlyList<Placement> placements)
    {
        var everywhere = infrastructure.Find(reference).Where(location => location.Environment is null || placements.Count == 0 || placements.Any(placement => placement.EnvironmentId == location.Environment)).ToList();
        var running = reference.Tag ?? update.Current;
        var exact = everywhere.Where(location => string.Equals(location.Image.Tag, running, StringComparison.OrdinalIgnoreCase)).ToList();
        return exact.Count > 0 ? exact : everywhere;
    }
}
