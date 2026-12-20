using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// The health of a released application, read by the control plane itself for the controller (never the worker's word): for a repository whose description names a release branch, what Portarr says of the application in production
/// (ADR 0098); for the others, what the test bed's own reader says, if there is one.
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

    public async Task<string?> ReadAsync(string repository, CancellationToken cancellationToken)
    {
        if (applications.Find($"repository:{repository}")?.ReleaseBranch is null)
        {
            return lab is null ? null : await lab.ReadAsync(repository, cancellationToken);
        }
        if (await production.ReadAsync(repository, cancellationToken) is not { } view)
        {
            return $"{Unreadable} {repository}, so what runs in production is not known";
        }
        var running = view.Images.Count == 0 ? "no image it can see" : string.Join(", ", view.Images);
        return $"{Shows}{view.AppId} as {view.Status} in production, running {running}, read by the control plane";
    }
}
