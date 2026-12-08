using System.Text.RegularExpressions;
using Orchestrarr.Core.Decisions;

namespace Orchestrarr.Core.Missions;

/// <summary>
/// When a change may touch the pipelines, and what it may never do to them (ADR 0055 point 7, as built after the reviews of 2026-11-27). Changing a pipeline is maintenance, but a pipeline is also what judges a change: so (1) only the operations
/// whose object is the pipeline may touch it (a red pipeline, a pull request that raises a tool of the pipeline); every other operation has the pipelines in the frame of its mission, as before; and (2) a change that may touch them
/// never **weakens** them: no step that cannot fail, no job switched off, no wider token, no trigger that runs with the base's credentials, no new secret read. Code, not a prompt, holds that line.
/// </summary>
public static partial class PipelineChanges
{
    /// <summary>How a red pipeline is repaired, said once for the lead's plan and for the fix of a merge that turned the integration branch red (one text, so that the two never drift).</summary>
    public const string RepairRules = "A pipeline is repaired by the fix that a good developer makes: a test that fails only some of the time is made deterministic (a seed, a fixed value, no dependence on chance or on time), never retried until it passes; a check or a smoke test is never weakened to pass (what it checked, it still checks: the application is fixed, or what it needs is given to it in the pipeline); and a step that needs a secret that is not set is left as it is and said in the last answer (a new read of a secret is a person's decision).";

    /// <summary>The pipeline files of the forges and of the CI services: GitHub, GitLab, Gitea, Forgejo, Woodpecker, Drone, CircleCI, Jenkins, Azure Pipelines, Travis, Bitbucket.</summary>
    public static readonly IReadOnlyList<string> Paths =
    [
        ".github/**", "**/.github/**", ".gitlab-ci.yml", ".gitlab/**", ".gitea/**", ".forgejo/**", ".woodpecker/**", ".woodpecker.yml", ".drone.yml",
        ".circleci/**", "**/Jenkinsfile*", "azure-pipelines*.yml", "**/.travis.yml", "**/bitbucket-pipelines.yml",
    ];

    /// <summary>Whether this operation is about the pipeline itself: a red pipeline, a pull request that raises a tool of the pipeline, or the base image whose runtime the pipeline follows (ADR 0054's nature). The kind and the nature are what the control plane read of the row, never an agent's word.</summary>
    public static bool MayChange(PlanEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Brief is { Kind: nameof(ProblemKind.FailingCi) or nameof(ProblemKind.NoPipeline) } or { Nature: nameof(ProblemNature.PipelineToolUpdate) or nameof(ProblemNature.BaseImageUpdate) };
    }

    /// <summary>Whether this operation creates the pipeline of a repository that has none (CASE-17): its change is new files only, a workflow and the configuration of a linter, and nothing else.</summary>
    public static bool CreatesPipeline(PlanEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Brief is { Kind: nameof(ProblemKind.NoPipeline) };
    }

    /// <summary>
    /// The only files that the creation of a pipeline may carry: a workflow of the forge, and the **declarative** configuration that a linter needs so that its default rules apply (a file that is not code: a configuration written in JavaScript runs in the pipeline and is not offered; a file that does not exist yet: the change is added files, see
    /// <see cref="ChangePolicy.Refusal"/>). The agent chooses the content; the policy chooses where it may write.
    /// </summary>
    public static readonly IReadOnlyList<string> NewPipelinePaths =
    [
        ".github/workflows/*.yml", ".github/workflows/*.yaml",
        ".eslintrc", ".eslintrc.json", ".eslintrc.yml",
        ".flake8", "ruff.toml", ".ruff.toml", ".golangci.yml", ".golangci.yaml", ".rubocop.yml",
    ];

    /// <summary>The paths that the frame of this operation's missions forbids beyond the floor: the pipelines, unless the operation is about them.</summary>
    public static IReadOnlyList<string> ForbiddenFor(PlanEntry entry) => MayChange(entry) ? [] : Paths;

    /// <summary>Whether a path is a pipeline file.</summary>
    public static bool IsPipeline(string path) => PathPatterns.AnyMatches(Paths, [path]);

    /// <summary>
    /// Why a change of a pipeline file weakens it, or null (ADR 0055, ADR 0057, ADR 0084). **The pure cases only**: a GitHub workflow is **read as YAML and compared with the file before it** (<see cref="WorkflowStructure.Weakening"/>:
    /// a step or a job that cannot fail, a wider token, a trigger with the base's credentials), and the lines it adds are read for the one thing that only text says (a shell command made to succeed, a secret read), in a pipeline
    /// file of any forge. What a change takes out of a pipeline is <see cref="Observations"/>, read by the controller.
    /// </summary>
    public static string? Guard(string path, string? before, string after, IReadOnlyList<string> addedLines)
    {
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(addedLines);
        return (WorkflowStructure.IsWorkflow(path) ? WorkflowStructure.Weakening(path, before, after) : null) ?? Matched(path, addedLines);
    }

    /// <summary>What a change takes out of a pipeline or changes of when it runs, as facts for the controller (ADR 0084): a workflow is read as YAML, a pipeline file of another forge is only said to be changed.</summary>
    public static IReadOnlyList<string> Observations(string path, string? before, string? after)
    {
        if (!WorkflowStructure.IsWorkflow(path))
        {
            return [$"{path}: a pipeline file of another forge than GitHub is changed (it is not read as structure, only for what its added lines run)"];
        }
        return after is null ? [] : WorkflowStructure.Observations(path, before, after);
    }

    private static string? Matched(string path, IEnumerable<string> addedLines)
    {
        foreach (var line in addedLines)
        {
            if (ShellWeakens().Match(line) is { Success: true } found)
            {
                return $"the change weakens the pipeline '{path}' ({found.Value.Trim()}): a pipeline is what judges a change, so a step that cannot fail, a job switched off, a wider token, a trigger with the base's credentials or a new secret is a person's decision";
            }
        }
        return null;
    }

    // What only the text of a step says: a command made to succeed whatever happens, the errors of a shell switched off, a secret that a job reads. The only text net of a pipeline
    private const string ShellNet = @"\|\|\s*(true|:|exit\s+0)\b|^\s*-?\s*run:\s*(true|:|exit\s+0)\s*$|\bset\s+\+e\b|\bsecrets\s*[.\[]|toJSON\(\s*secrets|secrets:\s*inherit";

    [GeneratedRegex(ShellNet, RegexOptions.IgnoreCase | RegexOptions.Multiline, 250)]
    private static partial Regex ShellWeakens();
}
