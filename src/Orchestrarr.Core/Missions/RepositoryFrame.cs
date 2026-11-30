using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace Orchestrarr.Core.Missions;

/// <summary>The settings of a repository's workflows, as the forge says: the rights of the default workflow token, and whether Actions may approve pull requests.</summary>
public sealed record ActionsSettings(bool DefaultTokenReadOnly, bool ActionsMayApprovePullRequests);

/// <summary>A workflow of the repository's default branch, as text.</summary>
public sealed record WorkflowFile(string Path, string Text);

/// <summary>
/// The frame of the merge in a repository (FR-WLD-10b, FR-WLD-11a, ADR 0063): whether a merge into its default branch **may deploy** or use a write secret, and whether a job that runs on the agent's branch **could obtain a
/// write credential**. It is the repository's, not the change's: read from the forge by the control plane, never from the agent. A merge is known not to deploy **only on a positive declaration** (the description); what is read
/// on the forge can only raise the answer. Unknown (null) counts as failing, and every answer says why.
/// </summary>
/// <param name="MergeMayDeploy">True when a merge may deploy, false when it is declared not to and nothing read says otherwise, null when it cannot be told.</param>
/// <param name="BranchCanReachWriteCredential">True when a job on the agent's branch could obtain a write credential, false when nothing read allows it, null when it cannot be told.</param>
/// <param name="Reasons">What decided, one line each, for the maintainer.</param>
public sealed partial record RepositoryFrame(bool? MergeMayDeploy, bool? BranchCanReachWriteCredential, IReadOnlyList<string> Reasons)
{
    // A branch of the agent: its identity writes only to this prefix (FR-WLD-10); a filter of a trigger is matched against such a name
    private const string AgentBranch = "orchestrarr/agent";

    // Triggers that run a workflow with the credentials of the base branch on what someone else wrote (the same list as the structure of a workflow)
    private static readonly string[] BaseContextTriggers = ["pull_request_target", "workflow_run", "issue_comment", "pull_request_review_comment"];

    /// <summary>The forge could not be read: nothing is known, so both count as failing.</summary>
    public static RepositoryFrame Unknown(string why) => new(null, null, [why]);

    /// <summary>The frame from what the forge says of the repository and what its description declares. Pure.</summary>
    /// <param name="defaultBranch">The branch a merge goes into.</param>
    /// <param name="settings">The settings of the workflows; null when they could not be read.</param>
    /// <param name="workflows">The workflows of the default branch; null when they could not be read.</param>
    /// <param name="mergeDeclaredNotToDeploy">The description says that a merge into the default branch does not deploy.</param>
    public static RepositoryFrame Judge(string defaultBranch, ActionsSettings? settings, IReadOnlyList<WorkflowFile>? workflows, bool mergeDeclaredNotToDeploy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultBranch);
        var reasons = new List<string>();
        bool deploys = false, deployUnknown = false, reaches = false, reachUnknown = false;
        if (!mergeDeclaredNotToDeploy)
        {
            deploys = true;
            reasons.Add("the description does not declare that a merge into the repository does not deploy (a GitOps controller may watch the branch)");
        }
        if (settings is null)
        {
            reachUnknown = true;
            reasons.Add("the settings of the repository's workflows could not be read");
        }
        else
        {
            if (!settings.DefaultTokenReadOnly)
            {
                reaches = true;
                reasons.Add("the default workflow token of the repository can write");
            }
            if (settings.ActionsMayApprovePullRequests)
            {
                reaches = true;
                reasons.Add("the repository lets Actions approve pull requests");
            }
        }
        if (workflows is null)
        {
            deployUnknown = reachUnknown = true;
            reasons.Add("the workflows of the default branch could not be read");
            workflows = [];
        }
        foreach (var workflow in workflows)
        {
            var (deploy, reach, unreadable) = Workflow(workflow, defaultBranch, reasons);
            deploys |= deploy;
            reaches |= reach;
            deployUnknown |= unreadable;
            reachUnknown |= unreadable;
        }
        return new RepositoryFrame(Answer(deploys, deployUnknown), Answer(reaches, reachUnknown), reasons);
    }

    // What one reading raised wins; else what could not be read is unknown
    private static bool? Answer(bool raised, bool unknown)
    {
        if (raised)
        {
            return true;
        }
        return unknown ? null : false;
    }

    // One workflow: whether it runs on a merge with a power that deploys, whether it hands a write credential to the agent's branch, whether it could not be read
    private static (bool Deploys, bool Reaches, bool Unreadable) Workflow(WorkflowFile workflow, string defaultBranch, List<string> reasons)
    {
        if (WorkflowStructure.Root(workflow.Text) is not { } root)
        {
            reasons.Add($"the workflow {workflow.Path} does not read: what cannot be read cannot be judged");
            return (false, false, true);
        }
        var triggers = Triggers(Child(root, "on"));
        bool deploys = false, reaches = false;
        foreach (var trigger in BaseContextTriggers.Where(triggers.ContainsKey))
        {
            reaches = true;
            reasons.Add($"the workflow {workflow.Path} runs on {trigger}, in the context of the base branch, where what the agent pushed could run with its credentials");
        }
        var powers = Powers(root, workflow.Text);
        var runsOnAgentBranch = (triggers.TryGetValue("push", out var push) && Applies(push, AgentBranch))
            || (triggers.TryGetValue("pull_request", out var pull) && Applies(pull, defaultBranch));
        if (runsOnAgentBranch && (powers.Writes || powers.Secrets))
        {
            reaches = true;
            reasons.Add($"the workflow {workflow.Path} runs on the agent's branch with {Said(powers, deploying: false)}");
        }
        if (triggers.TryGetValue("push", out var merge) && Applies(merge, defaultBranch) && (powers.Writes || powers.Secrets || powers.Environment || powers.Publishes))
        {
            deploys = true;
            reasons.Add($"the workflow {workflow.Path} runs on a push to {defaultBranch} and {Said(powers, deploying: true)}");
        }
        return (deploys, reaches, false);
    }

    private sealed record WorkflowPowers(bool Writes, bool Secrets, bool Environment, bool Publishes);

    private static string Said(WorkflowPowers powers, bool deploying)
    {
        var parts = new List<string>();
        if (powers.Writes)
        {
            parts.Add(deploying ? "asks for a write permission (an id token, packages, contents, deployments)" : "a write permission (an id token, packages, contents, deployments)");
        }
        if (powers.Secrets)
        {
            parts.Add(deploying ? "reads a secret" : "a secret");
        }
        if (deploying && powers.Environment)
        {
            parts.Add("deploys to an environment");
        }
        if (deploying && powers.Publishes)
        {
            parts.Add("publishes (an image, a package, a release, a manifest)");
        }
        return string.Join(" and ", parts);
    }

    // What the workflow can do with what it is given: write (a permission of the workflow or of a job), read a secret other than the token of the run, deploy to an environment, publish (read on the text: a step that is
    // skipped by a condition still counts, as what is written is what may run)
    private static WorkflowPowers Powers(YamlMappingNode root, string text)
    {
        var writes = GrantsWrite(Child(root, "permissions"));
        var environment = false;
        if (Child(root, "jobs") is YamlMappingNode jobs)
        {
            foreach (var job in jobs.Children.Values.OfType<YamlMappingNode>())
            {
                writes |= GrantsWrite(Child(job, "permissions"));
                environment |= Child(job, "environment") is not null;
            }
        }
        return new WorkflowPowers(writes, SecretUse().IsMatch(text), environment, Publishing().IsMatch(text));
    }

    private static bool GrantsWrite(YamlNode? permissions) => permissions switch
    {
        YamlScalarNode { Value: "write-all" } => true,
        YamlMappingNode map => map.Children.Values.OfType<YamlScalarNode>().Any(value => string.Equals(value.Value, "write", StringComparison.Ordinal)),
        _ => false,
    };

    // Each trigger with its filters (null when it has none)
    private static Dictionary<string, YamlNode?> Triggers(YamlNode? on) => on switch
    {
        YamlScalarNode { Value: { } one } => new(StringComparer.Ordinal) { [one] = null },
        YamlSequenceNode many => many.Children.OfType<YamlScalarNode>().Select(item => item.Value).OfType<string>().Distinct(StringComparer.Ordinal).ToDictionary(name => name, _ => (YamlNode?)null, StringComparer.Ordinal),
        YamlMappingNode map => map.Children.Where(pair => pair.Key is YamlScalarNode { Value: not null })
            .ToDictionary(pair => ((YamlScalarNode)pair.Key).Value!, pair => (YamlNode?)pair.Value, StringComparer.Ordinal),
        _ => new(StringComparer.Ordinal),
    };

    // Whether a push or a pull request trigger runs for this branch (for a pull request, the branch it targets). A filter of paths is not read: the change may touch them. A trigger filtered on tags only runs for no branch.
    private static bool Applies(YamlNode? filters, string branch)
    {
        if (filters is not YamlMappingNode map)
        {
            return true;
        }
        if (Child(map, "branches") is { } branches)
        {
            return Patterns(branches).Any(pattern => Glob(pattern, branch));
        }
        if (Child(map, "branches-ignore") is { } ignored)
        {
            return !Patterns(ignored).Any(pattern => Glob(pattern, branch));
        }
        return Child(map, "tags") is null && Child(map, "tags-ignore") is null;
    }

    private static IEnumerable<string> Patterns(YamlNode node) => node switch
    {
        YamlScalarNode { Value: { } one } => [one],
        YamlSequenceNode many => many.Children.OfType<YamlScalarNode>().Select(item => item.Value).OfType<string>(),
        _ => [],
    };

    // The forge's patterns of branches: * is any run of characters but a slash, ** any run; a pattern that starts with ! is a negation, which this reading takes as matching (a branch it might let through)
    private static bool Glob(string pattern, string branch)
    {
        if (pattern.StartsWith('!'))
        {
            return true;
        }
        var expression = "^" + Regex.Escape(pattern).Replace(@"\*\*", "\u0001", StringComparison.Ordinal).Replace(@"\*", "[^/]*", StringComparison.Ordinal).Replace("\u0001", ".*", StringComparison.Ordinal)
            .Replace(@"\?", ".", StringComparison.Ordinal) + "$";
        return Regex.IsMatch(branch, expression, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }

    private static YamlNode? Child(YamlNode? node, string key) =>
        node is YamlMappingNode map && map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    // A secret other than the token of the run, by name, by index, or every secret handed to a reusable workflow
    [GeneratedRegex(@"secrets\s*\.\s*(?!GITHUB_TOKEN\b)[A-Za-z_]|secrets\s*\[|secrets\s*:\s*inherit", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex SecretUse();

    // What publishes or deploys: an image, a package, a release, a manifest applied to a cluster, a GitOps tool
    [GeneratedRegex(@"docker\s+push|docker/build-push-action|\b(npm|pnpm)\s+publish|\byarn\s+(npm\s+)?publish|twine\s+upload|\bgh\s+release\b|nuget\s+push|cargo\s+publish|helm\s+push|kubectl\s+(apply|set|rollout|create)|\bflux\s|\bargocd\s|semantic-release|goreleaser|action-gh-release|deploy-pages|actions-gh-pages",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex Publishing();
}

/// <summary>Where the frame of a repository is read from: the forge, now. A source that cannot answer says so (<see cref="RepositoryFrame.Unknown"/>), never a guess.</summary>
public interface IRepositoryFrames
{
    Task<RepositoryFrame> ReadAsync(string repository, bool mergeDeclaredNotToDeploy, CancellationToken cancellationToken);
}
