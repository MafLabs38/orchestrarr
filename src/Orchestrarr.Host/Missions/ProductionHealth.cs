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

    /// <summary>Whether a problem is filed under the name of its repository (a problem about its pipeline or a tool of its own): where a deployer applies the release branch (ADR 0122), such a name is read in production
    /// like any other, and only one that Portarr does not show is taken as no application that runs.</summary>
    public static bool IsTheRepositoryItself(string repository, string applicationId) =>
        string.Equals(applicationId, repository, StringComparison.Ordinal) || string.Equals(applicationId, repository[(repository.IndexOf('/', StringComparison.Ordinal) + 1)..], StringComparison.Ordinal);

    public async Task<string?> ReadAsync(string repository, IReadOnlyList<string> applicationIds, CancellationToken cancellationToken)
    {
        var description = applications.Find($"repository:{repository}");
        if (description?.ReleasedOnTheForge != true)
        {
            return lab is null ? null : await lab.ReadAsync(repository, applicationIds, cancellationToken);
        }
        // Released through its release branch, the application is the one that the repository builds, or the ones that its description names (ADR 0125); where the merge is the release (ADR 0119), the applications of the problem are what the repository deploys
        var deployer = description.DeployStatus is not null;
        var healthy = new List<string>();
        var others = new List<string>();
        foreach (var name in description.MergeIsTheRelease || deployer ? applicationIds : description.ReleasedApplications ?? [repository])
        {
            var view = await production.ReadAsync(name, cancellationToken);
            // A problem about the repository itself, where a deployer applies it, has no application to read
            if (view is null && !(deployer && IsTheRepositoryItself(repository, name)))
            {
                return $"{Unreadable} {name}, so what runs in production is not known";
            }
            Sort(view, healthy, others);
        }
        // One application that is not healthy is what the reading says: the ones that are healthy do not hide it. Where a deployer applies the repository and no application was read, no word
        var read = others.Count > 0 ? others : healthy;
        return deployer && read.Count == 0 ? null : string.Join("; ", read);
    }

    private static void Sort(ProductionView? view, List<string> healthy, List<string> others)
    {
        if (view is not null)
        {
            (string.Equals(view.Status, "Healthy", StringComparison.OrdinalIgnoreCase) ? healthy : others).Add(Said(view));
        }
    }

    private static string Said(ProductionView view) =>
        $"{Shows}{view.AppId} as {view.Status} in production, running {(view.Images.Count == 0 ? "no image it can see" : string.Join(", ", view.Images))}, read by the control plane";
}
