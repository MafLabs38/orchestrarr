using Orchestrarr.Core.Decisions;

namespace Orchestrarr.Core.Missions;

/// <summary>What a push credential may do for an operation, and why, in words that go to the audit trail (ADR 0057).</summary>
public sealed record PushGrant(bool Pipelines, string Justification);

/// <summary>
/// **The permission to change a pipeline** (ADR 0057, revised by the maintainer on 2026-12-19): a free agent pushes its branch with a credential that the control plane makes for its mission, and that credential carries the
/// permission on the pipeline files unless the frame of the mission forbids them (a path that the maintainer's settings forbid). Whatever the operation: a change touches its pipeline when it needs to (a dependency that needs a newer
/// runtime in the pipeline, for example), like a developer's; what it does there is guarded by the policy (a weakened check is refused) and read by the controller. Pure.
/// </summary>
public static class PushGrants
{
    // The folder of the forge's workflows: a credential that may write one may write them all
    private const string WorkflowFolder = ".github/workflows/";

    public static PushGrant For(PlanEntry entry, MissionFrame frame)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.ForbiddenPaths.Any(ForbidsAWorkflow))
        {
            return new PushGrant(false, "the frame of the mission forbids the pipeline files: the credential cannot change a workflow");
        }
        var about = entry.Brief?.Kind switch
        {
            nameof(ProblemKind.FailingCi) => "a red pipeline",
            nameof(ProblemKind.NoPipeline) => "a pipeline to create",
            _ => $"a {entry.Brief?.Nature ?? "change"}",
        };
        return new PushGrant(true, $"the change may touch its pipeline when it needs to ({about}), and the frame of the mission leaves the pipeline files open");
    }

    /// <summary>
    /// Whether a forbidden pattern can match a workflow, so that a frame with it gets no permission on the workflows (one rule, decided on the pattern): it names the folder of the workflows; or it matches a workflow whatever its name
    /// (<c>**</c>, <c>**/*.yml</c>, <c>.github/**</c>); or it reaches into the forge's folder through a wildcard (<c>.github/*/ci.yml</c>, <c>.github/work*/**</c>), which may be that folder.
    /// </summary>
    internal static bool ForbidsAWorkflow(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (pattern.Contains(WorkflowFolder.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) || PathPatterns.AnyMatches([pattern], [$"{WorkflowFolder}any.yml", $"{WorkflowFolder}any.yaml"]))
        {
            return true;
        }
        // The file the pattern names, put in the workflows' folder (a wildcard read as a letter): a workflow if it is one, such as `**/release.yml`
        var segments = pattern.Split('/');
        var named = segments[^1].Replace('*', 'x').Replace('?', 'x');
        if ((named.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || named.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)) && PathPatterns.AnyMatches([pattern], [WorkflowFolder + named]))
        {
            return true;
        }
        return segments.Length >= 2 && string.Equals(segments[0], ".github", StringComparison.OrdinalIgnoreCase) && segments[1].IndexOfAny(['*', '?']) >= 0;
    }
}
