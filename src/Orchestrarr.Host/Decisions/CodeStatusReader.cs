using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.WorkItems;

namespace Orchestrarr.Host.Decisions;

/// <summary>What the status says about the code of the scope: read from what was read last, never by reading anything (ADR 0028).</summary>
internal static class CodeStatusReader
{
    public static CodeStatus Of(InfrastructureCatalog infrastructure, WorkItemReport? report, IApplicationCatalog applications)
    {
        var code = infrastructure.Peek();
        var warnings = report is null ? [] : ScopeChecks.UnknownEnvironments(infrastructure.Scope, report.Items.SelectMany(item => item.Placements).Select(placement => placement.EnvironmentId));
        // A description that was set aside is told in the same place as a repository that could not be read (ADR 0129)
        var refused = applications.Refused.Select(entry => new RepositoryProblem(entry.Subject, $"its description is refused, so nothing is done for it: {entry.Reason.TrimEnd('.')}"));
        return new CodeStatus([.. code.Index.Problems, .. refused], warnings, code.Error);
    }
}
