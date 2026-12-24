using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// The health of a released application, read by the control plane itself for the controller (never the worker's word): for a repository whose description names a release branch, what Portarr says of the application in production
/// (ADR 0098); for a repository whose merge is its release, what Portarr says of each application of the problem (ADR 0119), as for one whose release branch a deployer applies (ADR 0122); for the others, what the test bed's own reader says, if there is one.
/// </summary>
internal sealed class ProductionHealth(ISandboxHealth? lab, IApplicationCatalog applications, IProductionView production) : ISandboxHealth
{
    /// <summary>How the reading starts when Portarr could not be read: what runs in production is not known, which is not a failure of the release (ADR 0104).</summary>
    public const string Unreadable = "Portarr could not be read for";

    /// <summary>Whether a reading of the health says that Portarr could not be read.</summary>
    public static bool IsUnreadable(string? health) => health?.StartsWith(Unreadable, StringComparison.Ordinal) == true;

    private const string Shows = "Portarr shows ";

    /// <summary>Whether a reading says that the application runs and is not healthy (yet): right after a deployment, what was released may still be starting, and when it is Portarr itself, it reads itself while it restarts.</summary>
    public static bool IsNotHealthy(string? health) => health?.StartsWith(Shows, StringComparison.Ordinal) == true && !health.Contains(" as Healthy in production", StringComparison.OrdinalIgnoreCase);

    /// <summary>The applications of a problem that run somewhere: a problem that is about the repository itself (its pipeline, a tool of its own) is filed under the name of the repository, which is no application that Portarr shows.</summary>
    public static IReadOnlyList<string> ThatRun(string repository, IReadOnlyList<string> applicationIds) =>
        [.. applicationIds.Where(id => !string.Equals(id, repository, StringComparison.Ordinal) && !string.Equals(id, repository[(repository.IndexOf('/', StringComparison.Ordinal) + 1)..], StringComparison.Ordinal))];

    private static IReadOnlyList<string> Read(ApplicationDescription description, string repository, IReadOnlyList<string> applicationIds)
    {
        if (description.DeployStatus is not null)
        {
            return ThatRun(repository, applicationIds);
        }
        return description.MergeIsTheRelease ? applicationIds : [repository];
    }

    public async Task<string?> ReadAsync(string repository, IReadOnlyList<string> applicationIds, CancellationToken cancellationToken)
    {
        var description = applications.Find($"repository:{repository}");
        if (description?.ReleasedOnTheForge != true)
        {
            return lab is null ? null : await lab.ReadAsync(repository, applicationIds, cancellationToken);
        }
        // Released through its release branch, the application is the one that the repository builds; where the merge is the release (ADR 0119), the applications of the problem are what the repository deploys
        var healthy = new List<string>();
        var others = new List<string>();
        foreach (var name in Read(description, repository, applicationIds))
        {
            if (await production.ReadAsync(name, cancellationToken) is not { } view)
            {
                return $"{Unreadable} {name}, so what runs in production is not known";
            }
            var running = view.Images.Count == 0 ? "no image it can see" : string.Join(", ", view.Images);
            (string.Equals(view.Status, "Healthy", StringComparison.OrdinalIgnoreCase) ? healthy : others).Add($"{Shows}{view.AppId} as {view.Status} in production, running {running}, read by the control plane");
        }
        // One application that is not healthy is what the reading says: the ones that are healthy do not hide it. No application to read: no word
        if (others.Count + healthy.Count == 0)
        {
            return null;
        }
        return string.Join("; ", others.Count > 0 ? others : healthy);
    }
}
