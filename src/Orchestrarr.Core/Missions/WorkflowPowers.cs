using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace Orchestrarr.Core.Missions;

/// <summary>
/// What a workflow can do with what it is given (ADR 0063): write (a permission of the workflow or of a job), run on a runner of the repository's own, deploy to an environment, publish; and the secrets it reads other than the
/// token of the run, which are noted and not counted as a power (the maintainer, 2026-11-30: the risk of a plain secret, such as an analysis token, reaching a pushed branch is accepted and controlled afterwards). Read on the text as written and as decoded: a step skipped by a condition still counts, as what is written is what may run. A workflow of another repository, an action of the repository, a cycle of calls are
/// not read: <see cref="Unreadable"/>.
/// </summary>
internal sealed partial record WorkflowPowers(bool Writes, bool Secrets, bool Environment, bool Publishes, bool OwnRunner, bool Unreadable)
{
    private const string PermissionsKey = "permissions";

    private const string OnOwnRunnerText = "a runner that is not one of the forge's (it has the powers of its host)";

    private const string EnvironmentText = "an environment it deploys to";

    /// <summary>The secrets the workflow reads, by name ("every secret" when it hands the whole context over).</summary>
    public IReadOnlyList<string> SecretNames { get; init; } = [];

    public bool Reaches => Writes || OwnRunner;

    public bool Deploys => Reaches || Environment || Publishes;

    /// <summary>A step that applies something to a cluster, an infrastructure or a site (not a build or a published artifact).</summary>
    public bool Applies { get; init; }

    /// <summary>A write permission that deploys on its own: an id token (a cloud role), deployments, pages, actions (it runs other workflows), or every right.</summary>
    public bool WritesToDeploy { get; init; }

    /// <summary>
    /// What still deploys in a repository released by a branch (ADR 0098), where building and publishing an artifact from the default branch is its integration: an environment, a runner of the repository's own,
    /// a step that applies to a cluster or an infrastructure, a write permission that deploys.
    /// </summary>
    public bool DeploysBeyondIntegration => Environment || OwnRunner || Applies || WritesToDeploy;

    /// <summary>Whether a run on a merge deploys: in a repository released by a branch only what goes beyond its integration does.</summary>
    public bool DeploysIn(bool releasedByBranch) => releasedByBranch ? DeploysBeyondIntegration : Deploys;

    /// <summary>What makes it deploy, in words, as <see cref="DeploysIn"/> judges it.</summary>
    public IEnumerable<string> DeployingPartsIn(bool releasedByBranch) => releasedByBranch ? ApplyingParts() : DeployingParts();

    public static WorkflowPowers None { get; } = new(false, false, false, false, false, false);

    public WorkflowPowers With(WorkflowPowers other) =>
        new(Writes || other.Writes, Secrets || other.Secrets, Environment || other.Environment, Publishes || other.Publishes, OwnRunner || other.OwnRunner, Unreadable || other.Unreadable)
        {
            SecretNames = [.. SecretNames.Concat(other.SecretNames).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            Applies = Applies || other.Applies,
            WritesToDeploy = WritesToDeploy || other.WritesToDeploy,
        };

    public IEnumerable<string> ReachingParts()
    {
        if (Writes)
        {
            yield return "a write permission (an id token, packages, contents, deployments)";
        }
        if (OwnRunner)
        {
            yield return OnOwnRunnerText;
        }
    }

    public IEnumerable<string> ApplyingParts()
    {
        if (OwnRunner)
        {
            yield return OnOwnRunnerText;
        }
        if (Environment)
        {
            yield return EnvironmentText;
        }
        if (Applies)
        {
            yield return "a step that applies to a cluster, an infrastructure or a site";
        }
        if (WritesToDeploy)
        {
            yield return "a write permission that deploys (an id token, deployments, pages, actions)";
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
            yield return EnvironmentText;
        }
        if (Publishes)
        {
            yield return "a step that publishes (an image, a package, a release, a manifest)";
        }
    }

    /// <summary>The powers of a workflow: its own, its jobs', and those of the workflows of the repository that its jobs call (through <paramref name="calls"/>).</summary>
    public static WorkflowPowers Of(YamlMappingNode root, string written, WorkflowCalls calls)
    {
        // The text as written and as the forge decodes it (a quoted scalar may spell a word with escapes): both are read. For the secrets and the commands, the lines of comment are taken out of the text as written only: the decoded one
        // holds no comment of the YAML, and a line that starts with '#' inside a block is content, where the forge still fills in an expression
        var decoded = Yaml.Text(root);
        var code = CommentLine().Replace(written, string.Empty) + "\n" + decoded;
        // A command that publishes or applies is looked for in the code too, not in the comments: a comment that names a GitOps controller applies nothing (ADR 0112)
        var secrets = SecretUse().IsMatch(code);
        var powers = new WorkflowPowers(GrantsWrite(Yaml.Child(root, PermissionsKey)), secrets, false, Publishing().IsMatch(code), false, false)
        {
            SecretNames = secrets ? Names(code) : [],
            Applies = Applying().IsMatch(code),
            WritesToDeploy = GrantsDeployingWrite(Yaml.Child(root, PermissionsKey)),
        };
        if (Yaml.Child(root, "jobs") is not YamlMappingNode jobs)
        {
            return powers;
        }
        foreach (var job in jobs.Children.Values.OfType<YamlMappingNode>())
        {
            powers = powers.With(new WorkflowPowers(GrantsWrite(Yaml.Child(job, PermissionsKey)), false, Yaml.Child(job, "environment") is not null, false, OnOwnRunner(job), false) { WritesToDeploy = GrantsDeployingWrite(Yaml.Child(job, PermissionsKey)) });
            if (Yaml.Child(job, "uses") is YamlScalarNode { Value: { } called })
            {
                powers = powers.With(calls.Of(called));
            }
            powers = powers.With(OfSteps(Yaml.Child(job, "steps"), calls));
        }
        return powers;
    }

    /// <summary>
    /// The powers of an action of the repository (its <c>action.yml</c>): what its steps publish or apply, and those of the actions of the repository that they use in turn. It has no permission, no runner and no secret of its own:
    /// they are its caller's. Only a composite action is read, its steps being in the file; one that runs a program or a container of the repository is not known.
    /// </summary>
    public static WorkflowPowers OfAction(YamlMappingNode root, WorkflowCalls calls)
    {
        if (Yaml.Child(root, "runs") is not YamlMappingNode runs || Yaml.Child(runs, "using") is not YamlScalarNode { Value: "composite" })
        {
            return None with { Unreadable = true };
        }
        var steps = Yaml.Child(runs, "steps");
        var code = steps is null ? string.Empty : Yaml.Text(steps);
        return (None with { Publishes = Publishing().IsMatch(code), Applies = Applying().IsMatch(code) }).With(OfSteps(steps, calls));
    }

    // The actions of the repository (`./…`) that the steps use; one that is not at hand leaves what it can do unknown
    private static WorkflowPowers OfSteps(YamlNode? steps, WorkflowCalls calls) =>
        WorkflowStructure.LocalActions(steps).Aggregate(None, (powers, action) => powers.With(calls.OfAction(action)));

    /// <summary>Whether a job of the workflow runs with the default token of the repository: neither it nor the workflow declares permissions.</summary>
    public static bool TakesDefaultToken(YamlMappingNode root) =>
        Yaml.Child(root, PermissionsKey) is null && Yaml.Child(root, "jobs") is YamlMappingNode jobs && jobs.Children.Values.OfType<YamlMappingNode>().Any(job => Yaml.Child(job, PermissionsKey) is null);

    // The secrets named in the text; the whole context handed over (or a name this reading cannot tell) is "every secret"
    private static IReadOnlyList<string> Names(string text)
    {
        var names = SecretName().Matches(text).Select(match => match.Groups[1].Value).Where(name => !string.Equals(name, "GITHUB_TOKEN", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return names.Count == 0 ? [RepositoryFrame.EverySecret] : names;
    }

    // A runner of the forge is named by one of its labels; a runner of the repository's own (a label of its own, a group, a list of labels, an expression) has the powers of its host: a kubeconfig, a cloud role, a socket
    // An expression made of nothing but keys of the job's own matrix, quoted labels and the operators `&&`, `||`, `==`, `!=`, `!` and parentheses is worked out for the values it can give, the way the forge does (an "and" gives its left value when
    // that one is false, else its right one; an "or" gives its left value when that one is true, else its right one; a comparison or a negation gives true or false): it is the forge's runner only when every value it can give is a label of the forge. Any other shape (a function, another
    // context, a matrix that is itself an expression, a key the matrix does not give) stays an unknown: `${{ matrix.os }}` with no matrix could name any runner
    private static bool OnOwnRunner(YamlMappingNode job) => Yaml.Child(job, "runs-on") switch
    {
        null => false,
        YamlScalarNode { Value: { } label } when HostedLabel().IsMatch(label) => false,
        YamlScalarNode { Value: { } label } => ValuesOf(job, label) is not { Count: > 0 } values || !values.All(value => HostedLabel().IsMatch(value)),
        _ => true,
    };

    // A value an expression can give: whether it is a boolean (the result of a comparison or a negation: `true` or `false`) or a text, which the forge types as it reads it (a quoted `'false'` is true, a `0` or a `null` of a matrix is false) and which is taken here as possibly true and possibly false
    private readonly record struct Value(string Text, bool Typed);

    // More tokens than any `runs-on` has: the reading below recurses once per parenthesis or negation, and the expression comes from a branch that is not trusted
    private const int MaxExpressionTokens = 64;

    private static HashSet<string>? ValuesOf(YamlMappingNode job, string text)
    {
        if (ExpressionBody().Match(text) is not { Success: true } body)
        {
            return null;
        }
        var tokens = new List<(string Kind, string Text)>();
        var rest = body.Groups[1].Value.Trim();
        while (rest.Length > 0)
        {
            if (tokens.Count >= MaxExpressionTokens || ExpressionToken().Match(rest) is not { Success: true } token)
            {
                return null;
            }
            if (token.Groups["key"].Success)
            {
                tokens.Add(("key", token.Groups["key"].Value));
            }
            else if (token.Groups["text"].Success)
            {
                tokens.Add(("text", token.Groups["text"].Value.Replace("''", "'", StringComparison.Ordinal)));
            }
            else
            {
                tokens.Add(("op", token.Value));
            }
            rest = rest[token.Length..].TrimStart();
        }
        var at = 0;
        var values = Or(job, tokens, ref at);
        return values is not null && at == tokens.Count ? values.Select(value => value.Text).ToHashSet(StringComparer.Ordinal) : null;
    }

    private static readonly Value[] Boolean = [new("true", true), new("false", true)];

    private static bool CanBeTrue(Value value) => !value.Typed || value.Text is not ("false" or "");

    private static bool CanBeFalse(Value value) => !value.Typed || value.Text is "false" or "";

    // or := and ('||' and)*   : an operand that is not the last gives its values that can be true
    private static HashSet<Value>? Or(YamlMappingNode job, List<(string Kind, string Text)> tokens, ref int at)
    {
        var left = And(job, tokens, ref at);
        var result = new HashSet<Value>();
        while (left is not null && at < tokens.Count && tokens[at] is ("op", "||"))
        {
            at++;
            result.UnionWith(left.Where(CanBeTrue));
            left = And(job, tokens, ref at);
        }
        if (left is null)
        {
            return null;
        }
        result.UnionWith(left);
        return result;
    }

    // and := compare ('&&' compare)*   : an operand that is not the last gives its values that can be false
    private static HashSet<Value>? And(YamlMappingNode job, List<(string Kind, string Text)> tokens, ref int at)
    {
        var left = Compare(job, tokens, ref at);
        var result = new HashSet<Value>();
        while (left is not null && at < tokens.Count && tokens[at] is ("op", "&&"))
        {
            at++;
            result.UnionWith(left.Where(CanBeFalse));
            left = Compare(job, tokens, ref at);
        }
        if (left is null)
        {
            return null;
        }
        result.UnionWith(left);
        return result;
    }

    // compare := unary (('==' | '!=') unary)?   : a comparison gives true or false
    private static HashSet<Value>? Compare(YamlMappingNode job, List<(string Kind, string Text)> tokens, ref int at)
    {
        var left = Unary(job, tokens, ref at);
        if (left is not null && at < tokens.Count && tokens[at] is ("op", "==" or "!="))
        {
            at++;
            return Unary(job, tokens, ref at) is null ? null : [.. Boolean];
        }
        return left;
    }

    // unary := '!' unary | '(' or ')' | key | text   : a negation gives true or false
    private static HashSet<Value>? Unary(YamlMappingNode job, List<(string Kind, string Text)> tokens, ref int at)
    {
        if (at >= tokens.Count)
        {
            return null;
        }
        var (kind, text) = tokens[at++];
        switch (kind, text)
        {
            case ("op", "!"):
                return Unary(job, tokens, ref at) is null ? null : [.. Boolean];
            case ("op", "("):
                var inner = Or(job, tokens, ref at);
                if (inner is null || at >= tokens.Count || tokens[at] is not ("op", ")"))
                {
                    return null;
                }
                at++;
                return inner;
            case ("key", _):
                return MatrixValues(job, text) is { } values ? [.. values.Select(value => new Value(value, false))] : null;
            case ("text", _):
                return [new Value(text, false)];
            default:
                return null;
        }
    }

    // The values a key of the matrix takes (its list and the `include` entries that set it), or null when some are not written out (an expression, a nested value)
    private static List<string>? MatrixValues(YamlMappingNode job, string key)
    {
        if (Yaml.Child(Yaml.Child(job, "strategy"), "matrix") is not YamlMappingNode matrix)
        {
            return null;
        }
        var values = new List<string>();
        if (Yaml.Child(matrix, key) is { } listed)
        {
            if (listed is not YamlSequenceNode { Children: var items } || items.Any(item => item is not YamlScalarNode { Value: not null }))
            {
                return null;
            }
            values.AddRange(items.Cast<YamlScalarNode>().Select(item => item.Value!));
        }
        return AddIncluded(Yaml.Child(matrix, "include"), key, values) ? values : null;
    }

    // The values that the `include` entries of a matrix set for a key; false when an entry is not written out (an expression, a nested value)
    private static bool AddIncluded(YamlNode? include, string key, List<string> values)
    {
        switch (include)
        {
            case null:
                return true;
            case YamlSequenceNode included:
                foreach (var entry in included.Children)
                {
                    if (entry is not YamlMappingNode mapping)
                    {
                        return false;
                    }
                    if (Yaml.Child(mapping, key) is not { } set)
                    {
                        continue;
                    }
                    if (set is not YamlScalarNode { Value: { } one })
                    {
                        return false;
                    }
                    values.Add(one);
                }
                return true;
            default:
                return false;
        }
    }

    [GeneratedRegex(@"^\$\{\{(.*)\}\}$", RegexOptions.CultureInvariant | RegexOptions.Singleline, matchTimeoutMilliseconds: 100)]
    private static partial Regex ExpressionBody();

    [GeneratedRegex(@"^(?:matrix\.(?<key>[A-Za-z_][A-Za-z0-9_-]*)(?![A-Za-z0-9_.-])|'(?<text>(?:[^']|'')*)'|&&|\|\||==|!=|!|\(|\))", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex ExpressionToken();

    private static readonly string[] DeployingScopes = ["id-token", "deployments", "pages", "actions"];

    private static bool GrantsDeployingWrite(YamlNode? permissions) => permissions switch
    {
        YamlScalarNode { Value: "write-all" } => true,
        YamlMappingNode map => map.Children.Any(scope => scope.Key is YamlScalarNode { Value: { } name } && DeployingScopes.Contains(name, StringComparer.Ordinal)
            && scope.Value is YamlScalarNode { Value: "write" }),
        _ => false,
    };

    private static bool GrantsWrite(YamlNode? permissions) => permissions switch
    {
        YamlScalarNode { Value: "write-all" } => true,
        YamlMappingNode map => map.Children.Values.OfType<YamlScalarNode>().Any(value => string.Equals(value.Value, "write", StringComparison.Ordinal)),
        _ => false,
    };

    [GeneratedRegex(@"^[ \t]*#.*$", RegexOptions.CultureInvariant | RegexOptions.Multiline, matchTimeoutMilliseconds: 200)]
    private static partial Regex CommentLine();

    // The secrets context used anywhere in the text, other than the token of the run (by name, by index, or whole, as `toJSON(secrets)` hands every secret over), and every secret handed to a called workflow. Not bound to
    // the braces of an expression: a quoted `}}` inside one does not end it for the forge
    // Every mention of the context counts but the token of the run named alone (`secrets || github`, `secrets.*`, `secrets,` hand it over as well): a word in a name counts too, on the safe side; a line of comment does not (see CommentLine)
    [GeneratedRegex(@"\bsecrets\b(?!\s*\.\s*GITHUB_TOKEN\b)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex SecretUse();

    // By name, the name follows the dot at once: "no secrets. Without it" is a sentence, not a secret named Without
    [GeneratedRegex(@"\bsecrets\s*(?:\.|\[\s*['""])([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex SecretName();

    // What builds and publishes an artifact: an image, a package, a release, and the stack that a test starts on the runner (a repository released by a branch does this on its default branch, ADR 0098)
    private const string BuildingPattern = @"docker\s+push|docker\s+image\s+push|buildx\s+build[^\n]*--push|\b(podman|buildah|crane)\s+push|skopeo\s+copy|docker/build-push-action|\b(npm|pnpm)\s+publish|\byarn\s+(npm\s+)?publish|twine\s+upload|\bgh\s+release\b|nuget\s+push|cargo\s+publish|helm\s+push|docker(-|\s+)compose\s+(-f\s+\S+\s+)?up|semantic-release|goreleaser|action-gh-release";

    // What applies something to a cluster, an infrastructure, a site or a remote host, on a runner of the forge as well: any Docker host or context (a local one is not told from a remote one: that counts), an SSH command to a host.
    // A playbook run with `--syntax-check` is only read: the option counts only for its own command (same line, before any `;`, `&`, `|` or `#`)
    private const string ApplyingPattern = @"helm\s+(upgrade|install)|kubectl\s+(apply|set|rollout|create|replace|patch)|terraform\s+apply|tofu\s+apply|ansible-playbook(?![^\n;&|#]*\s--syntax-check\b)|\b(az|gcloud|aws)\s[^\n]*\bdeploy\b|\bflux\s|\bargocd\s|deploy-pages|actions-gh-pages|\bDOCKER_HOST\b|\bDOCKER_CONTEXT\b|\bdocker\s+(-H|--host|--context)\b|\bdocker\s+context\s+use\b|\bssh\s[^\n]*\b(docker|systemctl|kubectl|helm)\b|appleboy/ssh-action";

    // What publishes or deploys: both
    [GeneratedRegex(BuildingPattern + "|" + ApplyingPattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex Publishing();

    [GeneratedRegex(ApplyingPattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex Applying();

    // The labels of the forge's own runners, exactly: a self-hosted runner may be given any other label, ubuntu-prod as well as deploy
    [GeneratedRegex(@"^(ubuntu-(latest|24\.04|22\.04|20\.04|24\.04-arm|22\.04-arm)|windows-(latest|2025|2022|2019|11-arm)|macos-(latest|15|14|13)(-large|-xlarge)?)$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex HostedLabel();
}

/// <summary>
/// The workflows of the repository that jobs call and the actions of the repository that steps use, each judged **once** for a reading (the change's workflows are untrusted: a file of thousands of jobs that call each other must not make the reading run for ever while the
/// problem's lock is held). A call to a workflow elsewhere, a cycle, or more calls than any repository makes leave what it can do unknown.
/// </summary>
internal sealed class WorkflowCalls(Dictionary<string, YamlMappingNode?> read)
{
    private const int MaxFollowed = 200;
    private readonly Dictionary<string, WorkflowPowers> _judged = new(StringComparer.Ordinal);
    private readonly HashSet<string> _following = new(StringComparer.Ordinal);
    private int _followed;

    public YamlMappingNode? Root(string path) => read[path];

    public WorkflowPowers Of(string called) =>
        // The text of a called workflow is not at hand here: its secrets and its steps are read from its nodes
        Once(called.StartsWith("./", StringComparison.Ordinal) ? called[2..] : null, root => WorkflowPowers.Of(root, string.Empty, this));

    /// <summary>What an action of the repository can do, by the folder that a step names.</summary>
    public WorkflowPowers OfAction(string folder) =>
        Once(WorkflowStructure.ActionFiles(folder).FirstOrDefault(read.ContainsKey), root => WorkflowPowers.OfAction(root, this));

    private WorkflowPowers Once(string? path, Func<YamlMappingNode, WorkflowPowers> judge)
    {
        if (path is not null && _judged.TryGetValue(path, out var known))
        {
            return known;
        }
        if (path is null || !read.TryGetValue(path, out var root) || root is null || _following.Contains(path) || ++_followed > MaxFollowed)
        {
            return WorkflowPowers.None with { Unreadable = true };
        }
        _following.Add(path);
        var powers = judge(root);
        _following.Remove(path);
        _judged[path] = powers;
        return powers;
    }
}

/// <summary>What the readings of a workflow share of its YAML tree.</summary>
internal static class Yaml
{
    public static YamlNode? Child(YamlNode? node, string key) =>
        node is YamlMappingNode map && map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    // The values of the tree as the forge decodes them, one per line
    public static string Text(YamlNode node) => node switch
    {
        YamlScalarNode scalar => scalar.Value ?? string.Empty,
        YamlSequenceNode list => string.Join("\n", list.Children.Select(Text)),
        YamlMappingNode map => string.Join("\n", map.Children.Select(pair => $"{Text(pair.Key)}: {Text(pair.Value)}")),
        _ => string.Empty,
    };

    public static IEnumerable<string> Scalars(YamlNode? node) => node switch
    {
        YamlScalarNode { Value: { } one } => [one],
        YamlSequenceNode many => many.Children.OfType<YamlScalarNode>().Select(item => item.Value).OfType<string>(),
        _ => [],
    };
}
