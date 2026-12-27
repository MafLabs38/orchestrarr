using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Orchestrarr.Core.Missions;

/// <summary>
/// A GitHub Actions workflow **read as what it is, YAML, and compared before and after a change** (ADR 0057): the jobs, their steps, what may fail without failing them, when they run, the matrix they run on, the rights of their
/// token and what triggers them. A change that takes any of it away, or widens what the token may do, is refused: what a pipeline checks is not taken out of it to make it pass. What a step runs (its shell) is text and stays the
/// line-based net's (<see cref="PipelineChanges"/>). Pure.
/// </summary>
public static class WorkflowStructure
{
    private const string WriteRight = "write";
    // Triggers that run a workflow with the credentials of the base branch on what someone else wrote
    internal static readonly string[] DangerousTriggers = ["pull_request_target", "workflow_run", "issue_comment", "pull_request_review_comment"];

    // The conditions under which a step or a job still runs whenever the ones before it passed
    private static readonly string[] AlwaysRuns = ["success()", "always()", "!cancelled()"];

    // A workflow is a few hundred lines: far more than that is not read
    private const int MaxEvents = 20_000;

    private const int MaxDepth = 64;

    private static readonly string[] NeverRuns = ["false", "0", "''", "\"\"", "null"];

    // The shells the forge knows: any other value is a template of its own, which can make every step pass
    private static readonly string[] KnownShells = ["bash", "sh", "pwsh", "powershell", "python", "cmd"];

    /// <summary>Whether the path is a workflow of the forge (the only place GitHub reads them: <c>.github/workflows/*.yml</c> or <c>.yaml</c> at the root).</summary>
    public static bool IsWorkflow(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.StartsWith(".github/workflows/", StringComparison.Ordinal) && path.Count(character => character == '/') == 2
            && (path.EndsWith(".yml", StringComparison.Ordinal) || path.EndsWith(".yaml", StringComparison.Ordinal));
    }

    /// <summary>
    /// Why the workflow after the change is **made unable to fail or runs with more rights**, or null (ADR 0084): the pure cases that the code refuses whatever the reason, because they protect what is outside staging (a wider token,
    /// a trigger that runs with the base's credentials, a shell of its own, a step or a job that cannot fail). What takes less out of the pipeline for a reason a developer may have (a step, a job, a trigger or a matrix taken out,
    /// an action replaced) is <see cref="Observations"/>, said to the controller. <paramref name="before"/> is null for a new file (or one that did not read as a workflow).
    /// </summary>
    public static string? Weakening(string path, string? before, string after)
    {
        ArgumentNullException.ThrowIfNull(after);
        if (Both(path, before, after, out var previous, out var next) is { } unread)
        {
            return unread;
        }
        var reason = NewDangerousTrigger(previous, next) ?? NewShell(previous, next) ?? Widened(previous.Permissions, next.Permissions, "the workflow");
        foreach (var (name, job) in next.Jobs)
        {
            reason ??= previous.Jobs.TryGetValue(name, out var was) ? JobWeakening(name, was, job, previous, next) : NewJobWeakening(name, job, previous, next);
        }
        return reason is null ? null : $"the change weakens the pipeline '{path}': it {reason}; a step that cannot fail, a wider token or a trigger with the base's credentials is a person's decision";
    }

    /// <summary>
    /// What the change takes out of the workflow, or changes of when it runs (ADR 0084): a step or a job removed, a step that runs only sometimes, a trigger removed or its filters changed, a job that runs under another condition, a
    /// matrix narrowed, an action replaced by another. Facts that the controller reads with the lines (a developer repairing a pipeline does these things for good reasons, and a check that is mended is not a check that is weakened), never a refusal.
    /// Empty when the workflow could not be read: <see cref="Weakening"/> says it.
    /// </summary>
    public static IReadOnlyList<string> Observations(string path, string? before, string after)
    {
        ArgumentNullException.ThrowIfNull(after);
        if (Both(path, before, after, out var previous, out var next) is not null)
        {
            return [];
        }
        var found = new List<string>();
        void Add(string? what)
        {
            if (what is not null)
            {
                found.Add($"{path}: {what}");
            }
        }
        Add(LostTrigger(previous, next));
        Add(SwappedAction(previous, next));
        foreach (var (name, job) in next.Jobs)
        {
            Add(previous.Jobs.TryGetValue(name, out var was) ? JobObservation(name, was, job) : null);
        }
        foreach (var name in previous.Jobs.Keys.Where(name => !next.Jobs.ContainsKey(name)))
        {
            Add($"removes the job '{name}'");
        }
        return found;
    }

    // Reads the two sides: the refusal when one of them does not read (a pipeline that cannot be read cannot be judged, and a missing side is not compared as an empty one)
    private static string? Both(string path, string? before, string after, out Workflow previous, out Workflow next)
    {
        previous = Workflow.Empty;
        next = Workflow.Empty;
        if (Read(after) is not { } read)
        {
            return $"the pipeline '{path}' does not read as a workflow: what cannot be read cannot be judged";
        }
        next = read;
        if (before is null)
        {
            return null;
        }
        // A workflow before the change that does not read is not compared as an empty one (that would let anything be taken out of it): the change is refused, and a person reads it
        if (Read(before) is not { } old)
        {
            return $"the change weakens the pipeline '{path}': it cannot be told, since the workflow before the change does not read here (an alias, or a size or a depth that no workflow has)";
        }
        previous = old;
        return null;
    }

    // What a workflow that is created may run on: the pull requests and the pushes (and a run by hand), never an event that anyone can raise
    private static readonly string[] CreatedMayRunOn = ["push", "pull_request", "workflow_dispatch"];

    /// <summary>
    /// Why a workflow that is **created** (the pipeline of a repository that has none, ADR 0071) is not kept: it must say, at the top, that its token reads only (a block that is missing leaves the repository's default, which may write),
    /// no job may ask for more, and it runs on pull requests and pushes only. What it runs is the controller's to judge; null when it keeps to this.
    /// </summary>
    public static string? CreationRefusal(string path, string after)
    {
        ArgumentNullException.ThrowIfNull(after);
        if (Read(after) is not { } workflow)
        {
            return $"the pipeline '{path}' does not read as a workflow: what cannot be read cannot be judged";
        }
        if (workflow.Permissions is null)
        {
            return $"the pipeline '{path}' does not say what its token may do: a pipeline that is created states at the top that it reads only (permissions: contents: read)";
        }
        var wide = workflow.Permissions.Concat(workflow.Jobs.Values.SelectMany(job => job.Permissions ?? [])).FirstOrDefault(pair => pair.Value is not ("read" or "none"));
        if (wide.Key is not null)
        {
            return $"the pipeline '{path}' gives its token more than reading ({wide.Key}: {wide.Value})";
        }
        return workflow.Triggers.Keys.FirstOrDefault(trigger => !CreatedMayRunOn.Contains(trigger, StringComparer.Ordinal)) is { } other
            ? $"the pipeline '{path}' runs on '{other}': a pipeline that is created runs on pull requests and pushes only"
            : null;
    }

    private static string? NewDangerousTrigger(Workflow previous, Workflow next) =>
        next.Triggers.Keys.Where(trigger => DangerousTriggers.Contains(trigger, StringComparer.Ordinal) && !previous.Triggers.ContainsKey(trigger)).Select(trigger => $"adds the trigger '{trigger}', which runs with the base's credentials").FirstOrDefault();

    // A workflow that no longer runs where it ran checks nothing there: a trigger removed, or its filters (branches, paths, tags) changed
    private static string? LostTrigger(Workflow previous, Workflow next)
    {
        foreach (var (trigger, filters) in previous.Triggers)
        {
            if (!next.Triggers.TryGetValue(trigger, out var now))
            {
                return $"stops the workflow from running on '{trigger}'";
            }
            if (!string.Equals(filters, now, StringComparison.Ordinal))
            {
                return $"changes the filters of the trigger '{trigger}'";
            }
        }
        return null;
    }

    // An action is mended by another version of the same action, never replaced by another one (ADR 0057 point 5): a change that takes an action out of the workflow and brings a new one in is refused (adding an action is
    // judged by the controller). Counted, not as a set: an action used twice and replaced in one place is a swap too. Only for a workflow that existed: a new workflow has nothing to swap
    private static string? SwappedAction(Workflow previous, Workflow next)
    {
        if (ReferenceEquals(previous, Workflow.Empty))
        {
            return null;
        }
        var gone = previous.Actions.Where(used => next.Actions.GetValueOrDefault(used.Key) < used.Value).Select(used => used.Key).ToList();
        var come = next.Actions.Where(used => previous.Actions.GetValueOrDefault(used.Key) < used.Value).Select(used => used.Key).ToList();
        return gone.Count > 0 && come.Count > 0 ? $"replaces the action '{gone[0]}' with '{come[0]}' (an action is mended by another version of the same action)" : null;
    }

    private static string? NewShell(Workflow previous, Workflow next) =>
        next.CustomShells.Where(shell => !previous.CustomShells.Contains(shell)).Select(shell => $"runs its steps in a shell of its own ('{shell}'), which can make every step pass").FirstOrDefault();

    private static string? JobWeakening(string name, Job was, Job job, Workflow previous, Workflow next)
    {
        if (job.CannotFailSteps > was.CannotFailSteps || (job.CannotFail && !was.CannotFail))
        {
            return $"lets a step or the job '{name}' fail without failing the pipeline";
        }
        return Widened(was.Permissions ?? previous.Permissions, job.Permissions ?? next.Permissions, $"the job '{name}'");
    }

    // What a job of the workflow does less than it did, for a reason that the controller judges
    private static string? JobObservation(string name, Job was, Job job)
    {
        if (job.Steps < was.Steps)
        {
            return $"removes {was.Steps - job.Steps} step(s) of the job '{name}'";
        }
        if (job.AlwaysRunningSteps < was.AlwaysRunningSteps)
        {
            return $"makes a step of the job '{name}' run only sometimes";
        }
        if (!string.Equals(job.Condition, was.Condition, StringComparison.Ordinal) && !RunsAlways(job.Condition))
        {
            return $"changes when the job '{name}' runs";
        }
        return job.MatrixValues < was.MatrixValues ? $"narrows the matrix of the job '{name}'" : null;
    }

    // A job that the change adds checks more; it may still not fail whatever happens, or run with more rights than the workflow gave
    private static string? NewJobWeakening(string name, Job job, Workflow previous, Workflow next)
    {
        if (job.CannotFailSteps > 0 || job.CannotFail)
        {
            return $"adds the job '{name}' with a step that may fail without failing the pipeline";
        }
        return Widened(previous.Permissions, job.Permissions ?? next.Permissions, $"the job '{name}'");
    }

    // A token is widened when a restriction that was there is taken away, or when a right is written that the restriction did not give
    private static string? Widened(Dictionary<string, string>? was, Dictionary<string, string>? now, string what)
    {
        if (was is not null && now is null)
        {
            return $"takes the restriction of the token of {what} away";
        }
        if (now is null)
        {
            return null;
        }
        // Where nothing was said, the token had the repository's default, which the test bed keeps read-only: a right to write that is now written is a wider token, whatever the default is
        if (was is null)
        {
            if (now.FirstOrDefault(pair => pair.Value == WriteRight) is not { Key: { } scope })
            {
                return null;
            }
            return scope == "*" ? $"widens the token of {what} (every right: write)" : $"widens the token of {what} ({scope}: write)";
        }
        foreach (var (scope, level) in now)
        {
            var before = was.TryGetValue(scope, out var given) ? given : was.GetValueOrDefault("*");
            if (level == WriteRight && before != WriteRight)
            {
                return $"widens the token of {what} ({scope}: write)";
            }
        }
        return null;
    }

    private sealed record Job(int Steps, int AlwaysRunningSteps, int CannotFailSteps, bool CannotFail, string? Condition, int MatrixValues, Dictionary<string, string>? Permissions);

    private sealed record Workflow(Dictionary<string, string> Triggers, Dictionary<string, string>? Permissions, Dictionary<string, Job> Jobs, HashSet<string> CustomShells, Dictionary<string, int> Actions)
    {
        public static Workflow Empty { get; } = new([], null, [], [], []);
    }

    /// <summary>Whether a file read with the workflows is an action of the repository (an <c>action.yml</c> that is not in the folder of the workflows).</summary>
    internal static bool IsAction(string path) => !IsWorkflow(path) && path[(path.LastIndexOf('/') + 1)..] is ("action.yml" or "action.yaml");

    /// <summary>
    /// The folders of the actions of the repository (<c>uses: ./folder</c>) that a workflow or an action names in its steps, as written, without the <c>./</c>. Only a plain path of the repository is given back as a folder to
    /// read; any other shape is kept as it is, and no file will be found for it.
    /// </summary>
    public static IReadOnlyList<string> LocalActions(string text)
    {
        var root = Root(text);
        return Yaml.Child(root, "jobs") is YamlMappingNode jobs
            ? [.. jobs.Children.Values.SelectMany(job => LocalActions(Yaml.Child(job, "steps"))).Distinct(StringComparer.Ordinal)]
            : LocalActions(Yaml.Child(Yaml.Child(root, "runs"), "steps"));
    }

    internal static IReadOnlyList<string> LocalActions(YamlNode? steps) => steps is not YamlSequenceNode list ? [] :
        [.. list.Children.Select(step => Yaml.Child(step, "uses")).OfType<YamlScalarNode>().Select(uses => uses.Value ?? string.Empty)
            .Where(uses => uses.StartsWith("./", StringComparison.Ordinal)).Select(uses => uses[2..].TrimEnd('/')).Distinct(StringComparer.Ordinal)];

    /// <summary>The files that may hold the action of a folder, in the order the forge looks for them; none for a folder that is not a plain path (it could climb out of the repository, or change what is asked of the forge).</summary>
    public static IReadOnlyList<string> ActionFiles(string folder) =>
        ChangePolicy.IsPlainPath(folder) ? [$"{folder}/action.yml", $"{folder}/action.yaml"] : [];

    /// <summary>
    /// The root of a workflow read as YAML, **bounded**: a text with an alias, more events or a deeper nesting than any workflow has is not read (null), nor one whose root is not a mapping. What does not read
    /// as YAML is null too, never an exception.
    /// </summary>
    internal static YamlMappingNode? Root(string text)
    {
        try
        {
            // An alias makes the graph share nodes, and a few lines of them can make a walk of it explode: a workflow that uses one is not read here (a person reads it)
            using var walked = new StringReader(text);
            var events = new YamlDotNet.Core.Parser(walked);
            var count = 0;
            var depth = 0;
            while (events.MoveNext())
            {
                depth += events.Current switch
                {
                    YamlDotNet.Core.Events.MappingStart or YamlDotNet.Core.Events.SequenceStart => 1,
                    YamlDotNet.Core.Events.MappingEnd or YamlDotNet.Core.Events.SequenceEnd => -1,
                    _ => 0,
                };
                // Nor is one nested deeper than any workflow, which a recursive reading could not walk, nor one with an explicit tag (a key tagged `!!str` would not be found by its name here, and the forge reads it)
                if (events.Current is YamlDotNet.Core.Events.AnchorAlias || events.Current is YamlDotNet.Core.Events.NodeEvent { Tag.IsEmpty: false } || ++count > MaxEvents || depth > MaxDepth)
                {
                    return null;
                }
            }
            var stream = new YamlStream();
            using var loaded = new StringReader(text);
            stream.Load(loaded);
            return stream.Documents.Count == 0 ? null : stream.Documents[0].RootNode as YamlMappingNode;
        }
        catch (Exception failure) when (failure is YamlException or ArgumentException or InvalidOperationException or InvalidCastException)
        {
            // A duplicate key, an alias that points nowhere: what does not read is not a workflow
            return null;
        }
    }

    private static Workflow? Read(string text)
    {
        try
        {
            if (Root(text) is not { } root)
            {
                return null;
            }
            var jobs = new Dictionary<string, Job>(StringComparer.Ordinal);
            if (Child(root, "jobs") is YamlMappingNode jobNodes)
            {
                foreach (var (key, value) in jobNodes.Children)
                {
                    if (key is YamlScalarNode { Value: { } name } && value is YamlMappingNode job)
                    {
                        jobs[name] = JobOf(job);
                    }
                }
            }
            var shells = new HashSet<string>(StringComparer.Ordinal);
            CollectShells(root, shells);
            var actions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            CollectActions(root, actions);
            return new Workflow(TriggersOf(Child(root, "on")), PermissionsOf(Child(root, "permissions")), jobs, shells, actions);
        }
        catch (Exception failure) when (failure is YamlException or ArgumentException or InvalidOperationException or InvalidCastException)
        {
            // A duplicate key, an alias that points nowhere, a node of an unexpected kind: what does not read is not a workflow, and the change is refused, never let through by an exception
            return null;
        }
    }

    private static Job JobOf(YamlMappingNode job)
    {
        var steps = Child(job, "steps") is YamlSequenceNode sequence ? sequence.Children.OfType<YamlMappingNode>().ToList() : [];
        // A job that calls a reusable workflow is one step that runs it
        var count = steps.Count + (Child(job, "uses") is YamlScalarNode ? 1 : 0);
        var always = steps.Count(step => RunsAlways(Scalar(Child(step, "if")))) + (Child(job, "uses") is YamlScalarNode ? 1 : 0);
        var cannotFail = steps.Count(step => MayPassAnyway(Child(step, "continue-on-error")));
        return new Job(count, always, cannotFail, MayPassAnyway(Child(job, "continue-on-error")), Normalised(Scalar(Child(job, "if"))), MatrixSize(Child(Child(job, "strategy"), "matrix")), PermissionsOf(Child(job, "permissions")));
    }

    // Each trigger with its filters, written in one canonical text (empty when it has none)
    private static Dictionary<string, string> TriggersOf(YamlNode? node) => node switch
    {
        YamlScalarNode { Value: { } one } => new(StringComparer.Ordinal) { [one] = string.Empty },
        YamlSequenceNode many => many.Children.OfType<YamlScalarNode>().Select(item => item.Value).OfType<string>().Distinct(StringComparer.Ordinal).ToDictionary(name => name, _ => string.Empty, StringComparer.Ordinal),
        YamlMappingNode map => map.Children.Where(pair => pair.Key is YamlScalarNode { Value: not null })
            .ToDictionary(pair => ((YamlScalarNode)pair.Key).Value!, pair => Canonical(pair.Value), StringComparer.Ordinal),
        _ => new(StringComparer.Ordinal),
    };

    private static string Canonical(YamlNode node) => node switch
    {
        YamlScalarNode scalar => scalar.Value ?? string.Empty,
        YamlSequenceNode list => "[" + string.Join(",", list.Children.Select(Canonical)) + "]",
        YamlMappingNode map => "{" + string.Join(",", map.Children.OrderBy(pair => (pair.Key as YamlScalarNode)?.Value, StringComparer.Ordinal).Select(pair => $"{Canonical(pair.Key)}:{Canonical(pair.Value)}")) + "}",
        _ => string.Empty,
    };

    // Every action a step or a job uses, without its version (`owner/name`, a local action or an image as written), with how many times
    private static void CollectActions(YamlNode node, Dictionary<string, int> found)
    {
        switch (node)
        {
            case YamlMappingNode map:
                foreach (var (key, value) in map.Children)
                {
                    if (key is YamlScalarNode { Value: "uses" } && value is YamlScalarNode { Value: { } used })
                    {
                        var name = used.Split('@')[0].Trim();
                        found[name] = found.GetValueOrDefault(name) + 1;
                    }
                    else
                    {
                        CollectActions(value, found);
                    }
                }
                break;
            case YamlSequenceNode list:
                foreach (var item in list.Children)
                {
                    CollectActions(item, found);
                }
                break;
        }
    }

    // Every `shell` of the workflow (its defaults, a job's defaults, a step) that is not a shell the forge knows
    private static void CollectShells(YamlNode node, HashSet<string> found)
    {
        switch (node)
        {
            case YamlMappingNode map:
                foreach (var (key, value) in map.Children)
                {
                    if (key is YamlScalarNode { Value: "shell" } && value is YamlScalarNode { Value: { } shell } && !KnownShells.Contains(shell.Trim(), StringComparer.Ordinal))
                    {
                        _ = found.Add(shell.Trim());
                    }
                    CollectShells(value, found);
                }
                break;
            case YamlSequenceNode list:
                foreach (var item in list.Children)
                {
                    CollectShells(item, found);
                }
                break;
        }
    }

    private static Dictionary<string, string>? PermissionsOf(YamlNode? node) => node switch
    {
        YamlScalarNode { Value: "write-all" } => new(StringComparer.Ordinal) { ["*"] = WriteRight },
        YamlScalarNode { Value: "read-all" } => new(StringComparer.Ordinal) { ["*"] = "read" },
        // A word that is neither of the two is not a way of reading only: it counts as what it says (a typo or `write`), so that a check of a created workflow does not take it for a token that is stated
        YamlScalarNode { Value: { Length: > 0 } other } => new(StringComparer.Ordinal) { ["*"] = other },
        YamlScalarNode => new(StringComparer.Ordinal),
        YamlMappingNode map => map.Children.Where(pair => pair.Key is YamlScalarNode && pair.Value is YamlScalarNode)
            .ToDictionary(pair => ((YamlScalarNode)pair.Key).Value ?? string.Empty, pair => ((YamlScalarNode)pair.Value).Value ?? string.Empty, StringComparer.Ordinal),
        _ => null,
    };

    // How many runs the matrix makes: the product of the lengths of its axes (a value that is not a list is one), plus the entries it includes, less the ones it excludes
    private static int MatrixSize(YamlNode? node)
    {
        if (node is not YamlMappingNode matrix)
        {
            return 0;
        }
        long product = 1;
        var included = 0;
        var excluded = 0;
        foreach (var (key, value) in matrix.Children)
        {
            var size = value is YamlSequenceNode list ? list.Children.Count : 1;
            switch ((key as YamlScalarNode)?.Value)
            {
                case "include":
                    included += size;
                    break;
                case "exclude":
                    excluded += size;
                    break;
                default:
                    // Saturated, never wrapped: a guard that compares sizes must not read a huge matrix as a small one
                    product = Math.Min(product * size, int.MaxValue);
                    break;
            }
        }
        return (int)Math.Clamp(product + included - excluded, int.MinValue, int.MaxValue);
    }

    private static bool MayPassAnyway(YamlNode? node) => node is not null && !string.Equals(Normalised(Scalar(node)), "false", StringComparison.Ordinal);

    private static bool RunsAlways(string? condition) => Normalised(condition) is not { } normal || AlwaysRuns.Contains(normal, StringComparer.Ordinal);

    // A condition as the forge evaluates it: the expression marks and the spaces do not count; a constant that never holds is said as such, so that any spelling of it reads the same
    private static string? Normalised(string? condition)
    {
        if (condition is null)
        {
            return null;
        }
        var text = condition.Trim();
        if (text.StartsWith("${{", StringComparison.Ordinal) && text.EndsWith("}}", StringComparison.Ordinal))
        {
            text = text[3..^2];
        }
        text = string.Concat(text.Where(character => !char.IsWhiteSpace(character))).ToLowerInvariant();
        return NeverRuns.Contains(text, StringComparer.Ordinal) ? "false" : text;
    }

    // A value that is not a plain scalar (a mapping, a list) is something, never nothing
    private static string? Scalar(YamlNode? node) => node switch
    {
        YamlScalarNode scalar => scalar.Value,
        null => null,
        _ => "expression",
    };

    private static YamlNode? Child(YamlNode? node, string key) =>
        node is YamlMappingNode map && map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;
}
