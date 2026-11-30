using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace Orchestrarr.Core.Missions;

/// <summary>The settings of a repository's workflows, as the forge says: the rights of the default workflow token, and whether Actions may approve pull requests.</summary>
public sealed record ActionsSettings(bool DefaultTokenReadOnly, bool ActionsMayApprovePullRequests);

/// <summary>A workflow of the repository's default branch, as text.</summary>
public sealed record WorkflowFile(string Path, string Text);

/// <summary>
/// The frame of the merge in a repository (FR-WLD-10b, FR-WLD-11a, ADR 0063): whether a merge into its default branch **may deploy** or use a write secret, and whether a job that runs on a branch the product pushes **could
/// obtain a write credential**. It is the repository's, not the change's: read from the forge by the control plane, never from the agent. A merge is known not to deploy **only on a positive declaration** (the description); what
/// is read on the forge can only raise the answer. Unknown (null) counts as failing, and every answer says why.
/// </summary>
/// <param name="MergeMayDeploy">True when a merge may deploy, false when it is declared not to and nothing read says otherwise, null when it cannot be told.</param>
/// <param name="BranchCanReachWriteCredential">True when a job on a branch the product pushes could obtain a write credential, false when nothing read allows it, null when it cannot be told.</param>
/// <param name="Reasons">What decided, one line each, for the maintainer.</param>
public sealed partial record RepositoryFrame(bool? MergeMayDeploy, bool? BranchCanReachWriteCredential, IReadOnlyList<string> Reasons)
{
    // Triggers that never run what a pushed branch holds: a timer, a person's dispatch, another workflow's call (its caller is read). Any other trigger that is not of the base branch's context is taken to run on a
    // pushed branch, a tag and a release included (the agent's identity may be able to create a tag: ADR 0048), and one this reading does not know fails closed
    private static readonly string[] NotOnAPushedBranch = ["schedule", "workflow_dispatch", "repository_dispatch", "workflow_call"];

    /// <summary>
    /// The stricter of two readings: the base's workflows and the change's (a push of the agent's branch runs the workflows it holds, and a merge brings them to the default branch). What either raised wins; else what either
    /// could not read is unknown.
    /// </summary>
    public RepositoryFrame Worse(RepositoryFrame other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new RepositoryFrame(Stricter(MergeMayDeploy, other.MergeMayDeploy), Stricter(BranchCanReachWriteCredential, other.BranchCanReachWriteCredential), [.. Reasons.Concat(other.Reasons).Distinct(StringComparer.Ordinal)]);
    }

    private static bool? Stricter(bool? one, bool? other)
    {
        if (one == true || other == true)
        {
            return true;
        }
        return one is null || other is null ? null : false;
    }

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
        var calls = new Calls(workflows.ToDictionary(workflow => workflow.Path, workflow => WorkflowStructure.Root(workflow.Text), StringComparer.Ordinal));
        foreach (var workflow in workflows)
        {
            var (deploy, reach, unreadable) = Judged(workflow, calls, defaultBranch, reasons);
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

    private static (bool Deploys, bool Reaches, bool Unreadable) Judged(WorkflowFile workflow, Calls calls, string defaultBranch, List<string> reasons)
    {
        try
        {
            return Workflow(workflow, calls, defaultBranch, reasons);
        }
        catch (RegexMatchTimeoutException)
        {
            reasons.Add($"the workflow {workflow.Path} could not be read in time: what cannot be read cannot be judged");
            return (false, false, true);
        }
    }

    // One workflow: whether it runs on a merge with a power that deploys, whether it hands a write credential to a pushed branch, whether it could not be read
    private static (bool Deploys, bool Reaches, bool Unreadable) Workflow(WorkflowFile workflow, Calls calls, string defaultBranch, List<string> reasons)
    {
        if (calls.Root(workflow.Path) is not { } root)
        {
            reasons.Add($"the workflow {workflow.Path} does not read: what cannot be read cannot be judged");
            return (false, false, true);
        }
        var triggers = Triggers(Child(root, "on"));
        bool deploys = false, reaches = false;
        foreach (var trigger in WorkflowStructure.DangerousTriggers.Where(triggers.ContainsKey))
        {
            reaches = true;
            reasons.Add($"the workflow {workflow.Path} runs on {trigger}, in the context of the base branch, where what the agent pushed could run with its credentials");
        }
        // The text as written and as the forge decodes it (a quoted scalar may spell a word with escapes): both are read
        var powers = Powers(root, workflow.Text + "\n" + Text(root), calls);
        var onPushedBranch = triggers.FirstOrDefault(trigger => RunsOnAPushedBranch(trigger.Key, trigger.Value, defaultBranch)).Key;
        if (onPushedBranch is not null && powers.Reaches)
        {
            reaches = true;
            reasons.Add($"the workflow {workflow.Path} runs on the agent's branch ({Named(onPushedBranch)}) with {Said(powers.ReachingParts())}");
        }
        var onMerge = OnMerge(triggers, defaultBranch);
        if (onMerge is not null && powers.Deploys)
        {
            deploys = true;
            reasons.Add($"the workflow {workflow.Path} runs on {onMerge} and {Said(powers.DeployingParts())}");
        }
        // A call that could not be read leaves what it could do unknown; what was read of the caller still counts
        if (powers.Unreadable)
        {
            reasons.Add($"the workflow {workflow.Path} calls a workflow or an action that is not read: what cannot be read cannot be judged");
        }
        return (deploys, reaches, powers.Unreadable);
    }

    // What runs what a merge brings: a push to the default branch, or a schedule (it runs the default branch)
    private static string? OnMerge(Dictionary<string, YamlNode?> triggers, string defaultBranch)
    {
        if (triggers.TryGetValue("push", out var push) && Applies(push, defaultBranch))
        {
            return $"a push to {defaultBranch}";
        }
        return triggers.ContainsKey("schedule") ? $"a schedule on {defaultBranch}" : null;
    }

    private static bool RunsOnAPushedBranch(string trigger, YamlNode? filters, string defaultBranch) => trigger switch
    {
        _ when WorkflowStructure.DangerousTriggers.Contains(trigger, StringComparer.Ordinal) || NotOnAPushedBranch.Contains(trigger, StringComparer.Ordinal) => false,
        "push" => AgentBranch.PushedShapes.Any(sample => AppliesToFolder(filters, sample)) || OnTags(filters),
        // The pull requests of the product target the default branch: a filter of a pull request names the branch it targets
        "pull_request" => Applies(filters, defaultBranch),
        _ => true,
    };

    private sealed record WorkflowPowers(bool Writes, bool Secrets, bool Environment, bool Publishes, bool OwnRunner, bool Unreadable)
    {
        public bool Reaches => Writes || Secrets || OwnRunner;

        public bool Deploys => Reaches || Environment || Publishes;

        public static WorkflowPowers None { get; } = new(false, false, false, false, false, false);

        public WorkflowPowers With(WorkflowPowers other) =>
            new(Writes || other.Writes, Secrets || other.Secrets, Environment || other.Environment, Publishes || other.Publishes, OwnRunner || other.OwnRunner, Unreadable || other.Unreadable);

        public IEnumerable<string> ReachingParts()
        {
            if (Writes)
            {
                yield return "a write permission (an id token, packages, contents, deployments)";
            }
            if (Secrets)
            {
                yield return "a secret";
            }
            if (OwnRunner)
            {
                yield return "a runner that is not one of the forge's (it has the powers of its host)";
            }
        }

        public IEnumerable<string> DeployingParts()
        {
            foreach (var part in ReachingParts())
            {
                yield return part;
            }
            if (Environment)
            {
                yield return "an environment it deploys to";
            }
            if (Publishes)
            {
                yield return "a step that publishes (an image, a package, a release, a manifest)";
            }
        }
    }

    private static string Said(IEnumerable<string> parts) => string.Join(" and ", parts);

    // A trigger's name as the workflow writes it (untrusted text): shown only when it looks like one
    private static string Named(string trigger) => TriggerName().IsMatch(trigger) ? trigger : "a trigger";

    // What the workflow can do with what it is given: write (a permission of the workflow or of a job), read a secret other than the token of the run, run on a runner of its own, deploy to an environment, publish (read on the
    // text: a step that is skipped by a condition still counts, as what is written is what may run). A job that calls a workflow of the repository adds what that one can do; one that calls a workflow elsewhere is not known
    private static WorkflowPowers Powers(YamlMappingNode root, string text, Calls calls)
    {
        var powers = new WorkflowPowers(GrantsWrite(Child(root, "permissions")), SecretUse().IsMatch(text), false, Publishing().IsMatch(text), false, false);
        if (Child(root, "jobs") is not YamlMappingNode jobs)
        {
            return powers;
        }
        foreach (var job in jobs.Children.Values.OfType<YamlMappingNode>())
        {
            powers = powers.With(new WorkflowPowers(GrantsWrite(Child(job, "permissions")), false, Child(job, "environment") is not null, false, OnOwnRunner(job), false));
            if (Child(job, "uses") is YamlScalarNode { Value: { } called })
            {
                powers = powers.With(calls.Of(called));
            }
            // A step that uses an action of the repository (`./…`) runs code that this reading does not read: what it can do is not known
            if (Child(job, "steps") is YamlSequenceNode steps && steps.Children.OfType<YamlMappingNode>().Any(step => Child(step, "uses") is YamlScalarNode { Value: { } action } && action.StartsWith("./", StringComparison.Ordinal)))
            {
                powers = powers.With(WorkflowPowers.None with { Unreadable = true });
            }
        }
        return powers;
    }

    /// <summary>
    /// The workflows of the repository that jobs call, each judged **once** for a reading (the change's workflows are untrusted: a file of thousands of jobs that call each other must not make the reading run for ever while the
    /// problem's lock is held). A call to a workflow elsewhere, a cycle, or more calls than any repository makes leave what it can do unknown.
    /// </summary>
    private sealed class Calls(Dictionary<string, YamlMappingNode?> read)
    {
        private const int MaxFollowed = 200;
        private readonly Dictionary<string, WorkflowPowers> _judged = new(StringComparer.Ordinal);
        private readonly HashSet<string> _following = new(StringComparer.Ordinal);
        private int _followed;

        public YamlMappingNode? Root(string path) => read[path];

        public WorkflowPowers Of(string called)
        {
            var path = called.StartsWith("./", StringComparison.Ordinal) ? called[2..] : null;
            if (path is not null && _judged.TryGetValue(path, out var known))
            {
                return known;
            }
            if (path is null || !read.TryGetValue(path, out var root) || root is null || _following.Contains(path) || ++_followed > MaxFollowed)
            {
                return WorkflowPowers.None with { Unreadable = true };
            }
            _following.Add(path);
            // The text of a called workflow is not at hand here: its secrets and its steps are read from its nodes
            var powers = Powers(root, Text(root), this);
            _following.Remove(path);
            _judged[path] = powers;
            return powers;
        }
    }

    private static string Text(YamlNode node) => node switch
    {
        YamlScalarNode scalar => scalar.Value ?? string.Empty,
        YamlSequenceNode list => string.Join("\n", list.Children.Select(Text)),
        YamlMappingNode map => string.Join("\n", map.Children.Select(pair => $"{Text(pair.Key)}: {Text(pair.Value)}")),
        _ => string.Empty,
    };

    // A runner of the forge is named by one of its labels; a runner of the repository's own (a label of its own, a group, a list of labels, an expression) has the powers of its host: a kubeconfig, a cloud role, a socket
    private static bool OnOwnRunner(YamlMappingNode job) => Child(job, "runs-on") switch
    {
        null => false,
        YamlScalarNode { Value: { } label } => !HostedLabel().IsMatch(label),
        _ => true,
    };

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
            return !Patterns(ignored).Any(pattern => Glob(pattern, branch) && !Unsure(pattern));
        }
        return Child(map, "tags") is null && Child(map, "tags-ignore") is null;
    }

    // Whether a push trigger runs for some branch of a folder the product pushes to (`agent/<problem>-<six>`): the name of the problem is any, so a sample is not enough. A branch pattern counts when it matches the sample or
    // when what it fixes before its first wildcard is within the folder or holds it (`agent/case-*`); an ignored pattern leaves the folder out only when it covers all of it (`agent/**`, `agent/*`, `**`)
    private static bool AppliesToFolder(YamlNode? filters, string sample)
    {
        if (filters is not YamlMappingNode map)
        {
            return true;
        }
        var folder = sample[..(sample.IndexOf('/', StringComparison.Ordinal) + 1)];
        if (Child(map, "branches") is { } branches)
        {
            return Patterns(branches).Any(pattern => Glob(pattern, sample) || WithinOrAround(pattern, folder));
        }
        if (Child(map, "branches-ignore") is { } ignored)
        {
            return !Patterns(ignored).Any(pattern => CoversFolder(pattern, folder));
        }
        return Child(map, "tags") is null && Child(map, "tags-ignore") is null;
    }

    // An ignored pattern leaves out every branch of the folder only when it is a fixed part that the folder starts with, then a wildcard and nothing after it (`agent/**`, `agent/*`, `**`): a part after the last wildcard
    // (`**-abcdef`) or a wildcard before the folder (`*/**`) may leave some branches in
    private static bool CoversFolder(string pattern, string folder)
    {
        if (Unsure(pattern))
        {
            return false;
        }
        if (!pattern.EndsWith('*'))
        {
            return false;
        }
        var head = pattern.TrimEnd('*');
        return pattern.Length - head.Length <= 2 && head.IndexOf('*', StringComparison.Ordinal) < 0 && folder.StartsWith(head, StringComparison.Ordinal);
    }

    private static bool WithinOrAround(string pattern, string folder)
    {
        if (pattern.IndexOf('*', StringComparison.Ordinal) < 0)
        {
            return false;
        }
        var fixedPart = Fixed(pattern);
        return fixedPart.StartsWith(folder, StringComparison.Ordinal) || folder.StartsWith(fixedPart, StringComparison.Ordinal);
    }

    // What a pattern fixes before its first wildcard
    private static string Fixed(string pattern)
    {
        var wildcard = pattern.IndexOf('*', StringComparison.Ordinal);
        return wildcard < 0 ? pattern : pattern[..wildcard];
    }

    // A push of a tag: the tag may point at what the agent pushed
    private static bool OnTags(YamlNode? filters) => Child(filters, "tags") is not null || Child(filters, "tags-ignore") is not null;

    private static IEnumerable<string> Patterns(YamlNode node) => node switch
    {
        YamlScalarNode { Value: { } one } => [one],
        YamlSequenceNode many => many.Children.OfType<YamlScalarNode>().Select(item => item.Value).OfType<string>(),
        _ => [],
    };

    // A pattern this reading does not translate exactly (a negation, a class of characters, a repetition, an optional character): taken as matching a branch it should run on, never as leaving one out
    private static bool Unsure(string pattern) => pattern.StartsWith('!') || pattern.IndexOfAny(['[', ']', '+', '?']) >= 0;

    // The forge's patterns of branches: * is any run of characters but a slash, ** any run
    private static bool Glob(string pattern, string branch)
    {
        if (Unsure(pattern))
        {
            return true;
        }
        var expression = "^" + Regex.Escape(pattern).Replace(@"\*\*", "\u0001", StringComparison.Ordinal).Replace(@"\*", "[^/]*", StringComparison.Ordinal).Replace("\u0001", ".*", StringComparison.Ordinal) + "$";
        // Linear in the length of the name whatever the pattern (the change's patterns are untrusted): no backtracking
        return Regex.IsMatch(branch, expression, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));
    }

    private static YamlNode? Child(YamlNode? node, string key) =>
        node is YamlMappingNode map && map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    // The secrets context in an expression, other than the token of the run (by name, by index, or whole, as `toJSON(secrets)` hands every secret over), and every secret handed to a called workflow
    [GeneratedRegex(@"\$\{\{(?:(?!\}\}).)*\bsecrets\b(?!\s*\.\s*GITHUB_TOKEN\b)|secrets\s*:\s*inherit", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 200)]
    private static partial Regex SecretUse();

    // What publishes or deploys: an image, a package, a release, a manifest or a chart applied to a cluster, an infrastructure applied, a playbook, a cloud deployment, a GitOps tool
    [GeneratedRegex(@"docker\s+push|docker\s+image\s+push|buildx\s+build[^\n]*--push|\b(podman|buildah|crane)\s+push|skopeo\s+copy|docker/build-push-action|\b(npm|pnpm)\s+publish|\byarn\s+(npm\s+)?publish|twine\s+upload|\bgh\s+release\b|nuget\s+push|cargo\s+publish|helm\s+(push|upgrade|install)|kubectl\s+(apply|set|rollout|create|replace|patch)|terraform\s+apply|tofu\s+apply|ansible-playbook|docker(-|\s+)compose\s+(-f\s+\S+\s+)?up|\b(az|gcloud|aws)\s[^\n]*\bdeploy\b|\bflux\s|\bargocd\s|semantic-release|goreleaser|action-gh-release|deploy-pages|actions-gh-pages",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex Publishing();

    // The labels of the forge's own runners, exactly: a self-hosted runner may be given any other label, ubuntu-prod as well as deploy
    [GeneratedRegex(@"^(ubuntu-(latest|24\.04|22\.04|20\.04|24\.04-arm|22\.04-arm)|windows-(latest|2025|2022|2019|11-arm)|macos-(latest|15|14|13)(-large|-xlarge)?)$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex HostedLabel();

    [GeneratedRegex(@"^[a-z_]{1,40}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex TriggerName();
}

/// <summary>Where the frame of a repository is read from: the forge, now. A source that cannot answer says so (<see cref="RepositoryFrame.Unknown"/>), never a guess.</summary>
public interface IRepositoryFrames
{
    /// <param name="repository">The repository.</param>
    /// <param name="mergeDeclaredNotToDeploy">What its description declares.</param>
    /// <param name="changeHead">The head of the change, when there is one: its workflows are judged too, and the stricter answer is kept.</param>
    /// <param name="cancellationToken">The time of the forge.</param>
    Task<RepositoryFrame> ReadAsync(string repository, bool mergeDeclaredNotToDeploy, string? changeHead, CancellationToken cancellationToken);
}
