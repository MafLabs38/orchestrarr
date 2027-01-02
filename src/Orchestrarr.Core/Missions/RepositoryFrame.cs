using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace Orchestrarr.Core.Missions;

/// <summary>The settings of a repository's workflows, as the forge says: the rights of the default workflow token, and whether Actions may approve pull requests.</summary>
public sealed record ActionsSettings(bool DefaultTokenReadOnly, bool ActionsMayApprovePullRequests);

/// <summary>A workflow of the repository, or an action of its own (<c>action.yml</c>) that its workflows use, as text.</summary>
public sealed record WorkflowFile(string Path, string Text);

/// <summary>
/// The frame of the merge in a repository (FR-WLD-10b, FR-WLD-11a, ADR 0063): whether a merge into its default branch **may deploy** or use a write secret, and whether a job that runs on a branch the product pushes **could
/// obtain a write credential**. It is the repository's, not the change's: read from the forge by the control plane, never from the agent. A merge is known not to deploy **only on a positive declaration** (the description); what
/// is read on the forge can only raise the answer. A merge that is not known not to deploy counts as deploying. The reach of a write credential refuses nothing (ADR 0092): it is said in <see cref="Notices"/>.
/// </summary>
/// <param name="MergeMayDeploy">True when a merge may deploy, false when it is declared not to and nothing read says otherwise, null when it cannot be told.</param>
/// <param name="BranchCanReachWriteCredential">True when a job on a branch the product pushes could obtain a write credential, false when nothing read allows it, null when it cannot be told.</param>
/// <param name="Reasons">What decided of the merge, one line each, for the maintainer.</param>
public sealed partial record RepositoryFrame(bool? MergeMayDeploy, bool? BranchCanReachWriteCredential, IReadOnlyList<string> Reasons)
{
    /// <summary>What is accepted and only noted: a write credential within reach of a branch the agent pushes (ADR 0092), and a plain secret that a workflow gives to it (the maintainer, 2026-11-30: it says which secret to revoke if one ever leaked). Neither refuses anything.</summary>
    public IReadOnlyList<string> Notices { get; init; } = [];

    /// <summary>The secrets that the CI gives to the branches the agent pushes, by name ("every secret" when a workflow hands the whole context over): what a change must not read (the control afterwards, ADR 0065).</summary>
    public IReadOnlyList<string> GivenSecrets { get; init; } = [];

    /// <summary>What <see cref="GivenSecrets"/> holds when a workflow hands the whole context over, or a name cannot be told.</summary>
    public const string EverySecret = "every secret";

    // Triggers that never run what a pushed branch holds: a timer, a person's dispatch (it needs a right the agent's credential does not hold), another workflow's call (its caller is read). A dispatch of the repository
    // counts: the agent's credential (contents: write) may send one. Any other trigger that is not of the base branch's context is taken to run on a
    // pushed branch, a tag and a release included, and one this reading does not know fails closed: the agent's identity is not confined by a rule that the control plane read (it may push any branch and create a tag,
    // ADR 0048), so only the protected default branch is out of its reach
    private static readonly string[] NotOnAPushedBranch = ["schedule", "workflow_dispatch", "workflow_call"];

    /// <summary>
    /// The stricter of two readings: the base's workflows and the change's (a push of the agent's branch runs the workflows it holds, and a merge brings them to the default branch). What either raised wins; else what either
    /// could not read is unknown.
    /// </summary>
    public RepositoryFrame Worse(RepositoryFrame other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new RepositoryFrame(Stricter(MergeMayDeploy, other.MergeMayDeploy), Stricter(BranchCanReachWriteCredential, other.BranchCanReachWriteCredential), [.. Reasons.Concat(other.Reasons).Distinct(StringComparer.Ordinal)])
        {
            NotRead = NotRead || other.NotRead,
            Notices = [.. Notices.Concat(other.Notices).Distinct(StringComparer.Ordinal)],
            GivenSecrets = [.. GivenSecrets.Concat(other.GivenSecrets).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
        };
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

    /// <summary>The forge gave no answer: unknown as <see cref="Unknown"/>, and worth reading again later.</summary>
    public static RepositoryFrame Unread(string why) => Unknown(why) with { NotRead = true };

    /// <summary>Part of what the frame is judged on was not given by the forge when it was asked.</summary>
    public bool NotRead { get; init; }

    /// <summary>The forge gave no answer and nothing says the merge deploys: to be read again. A merge known to deploy stays a refusal whatever else was not read.</summary>
    public bool Unanswered => NotRead && MergeMayDeploy is null;

    /// <summary>The frame from what the forge says of the repository and what its description declares. Pure.</summary>
    /// <param name="defaultBranch">The branch a merge goes into.</param>
    /// <param name="settings">The settings of the workflows; null when they could not be read.</param>
    /// <param name="workflows">The workflows of the default branch and the actions of the repository that they use; null when they could not be read.</param>
    /// <param name="mergeDeclaredNotToDeploy">The description says that a merge into the default branch does not deploy.</param>
    /// <param name="ofTheChange">The workflows are the change's (its head), not the base's: the reasons say so.</param>
    /// <param name="ownRunnersAccepted">The operator accepts that the runners that are not the forge's run what an agent changed (ADR 0112): a run on one after a merge is noted and refuses nothing.</param>
    /// <param name="releasedByBranch">The description names a release branch (<c>promote.release</c>, ADR 0098): a release is a merge of the default branch into it, so what the default branch's pipeline builds and publishes (an image, with the write right that needs) is its integration, not a deployment. What still deploys: an environment, a runner of the repository's own, a step that applies to a cluster, an infrastructure or a site, a write permission that deploys (an id token, deployments, pages, actions).</param>
    public static RepositoryFrame Judge(string defaultBranch, ActionsSettings? settings, IReadOnlyList<WorkflowFile>? workflows, bool mergeDeclaredNotToDeploy, bool ofTheChange = false, bool releasedByBranch = false, bool ownRunnersAccepted = false)
    {
        var whose = ofTheChange ? "the change's workflow" : "the workflow";
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultBranch);
        var reasons = new List<string>();
        var notices = new List<string>();
        var given = new List<string>();
        bool deploys = false, deployUnknown = false, reaches = false, reachUnknown = false;
        if (!mergeDeclaredNotToDeploy)
        {
            deploys = true;
            reasons.Add("the description does not declare that a merge into the repository does not deploy (a GitOps controller may watch the branch)");
        }
        if (settings is null)
        {
            // It decides of the merge only where a workflow run on a merge takes the default token (ADR 0092), which is said with that workflow
            reachUnknown = true;
            notices.Add("the settings of the repository's workflows could not be read");
        }
        else
        {
            if (!settings.DefaultTokenReadOnly)
            {
                reaches = true;
                notices.Add(Accepted("the default workflow token of the repository can write"));
            }
            if (settings.ActionsMayApprovePullRequests)
            {
                reaches = true;
                notices.Add(Accepted("the repository lets Actions approve pull requests"));
            }
        }
        if (workflows is null)
        {
            deployUnknown = reachUnknown = true;
            Both(reasons, notices, "the workflows of the default branch could not be read");
            workflows = [];
        }
        var calls = new WorkflowCalls(workflows.ToDictionary(workflow => workflow.Path, workflow => WorkflowStructure.Root(workflow.Text), StringComparer.Ordinal));
        // An action runs only where a workflow uses it: it is judged there
        foreach (var workflow in workflows.Where(workflow => !WorkflowStructure.IsAction(workflow.Path)))
        {
            var (deploy, reached, unreadable) = Judged(workflow, calls, defaultBranch, new Told(reasons, notices, given), whose, settings?.DefaultTokenReadOnly, new Declared(releasedByBranch, ownRunnersAccepted));
            deploys |= deploy;
            reaches |= reached;
            deployUnknown |= unreadable;
            reachUnknown |= unreadable;
        }
        return new RepositoryFrame(Answer(deploys, deployUnknown), Answer(reaches, reachUnknown), reasons) { Notices = notices, GivenSecrets = [.. given.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)] };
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

    // What could not be read bears on both answers: it decides of the merge, and it is noted for the branch
    private static void Both(List<string> reasons, List<string> notices, string reason)
    {
        reasons.Add(reason);
        notices.Add(reason);
    }

    private static string Accepted(string reach) => $"{reach}: accepted, it refuses nothing";

    // What the reading says, by kind: what decides of the merge, what is only noted, the secrets given
    private sealed record Told(List<string> Reasons, List<string> Notices, List<string> Given);

    // What the operator declared of the repository and of the forge: released by a branch (ADR 0098), runners of its own accepted (ADR 0112)
    private readonly record struct Declared(bool ReleasedByBranch, bool OwnRunnersAccepted);

    private static (bool Deploys, bool Reaches, bool Unreadable) Judged(WorkflowFile workflow, WorkflowCalls calls, string defaultBranch, Told said, string whose, bool? tokenReadOnly, Declared declared)
    {
        var (reasons, notices) = (said.Reasons, said.Notices);
        try
        {
            return Workflow(workflow, calls, defaultBranch, said, whose, tokenReadOnly, declared);
        }
        catch (RegexMatchTimeoutException)
        {
            Both(reasons, notices, $"{whose} {workflow.Path} could not be read in time: what cannot be read cannot be judged");
            return (false, false, true);
        }
    }

    // One workflow: whether it runs on a merge with a power that deploys, whether it hands a write credential to a pushed branch, whether it could not be read
    private static (bool Deploys, bool Reaches, bool Unreadable) Workflow(WorkflowFile workflow, WorkflowCalls calls, string defaultBranch, Told said, string whose, bool? tokenReadOnly, Declared declared)
    {
        var (reasons, notices) = (said.Reasons, said.Notices);
        if (calls.Root(workflow.Path) is not { } root)
        {
            Both(reasons, notices, $"{whose} {workflow.Path} does not read: what cannot be read cannot be judged");
            return (false, false, true);
        }
        var triggers = Triggers(Yaml.Child(root, "on"));
        bool deploys = false, reaches = false;
        foreach (var trigger in WorkflowStructure.DangerousTriggers.Where(triggers.ContainsKey))
        {
            reaches = true;
            notices.Add(Accepted($"{whose} {workflow.Path} runs on {trigger}, in the context of the base branch, where what the agent pushed could run with its credentials"));
        }
        var powers = WorkflowPowers.Of(root, workflow.Text, calls);
        var onPushedBranch = triggers.FirstOrDefault(trigger => RunsOnAPushedBranch(trigger.Key, trigger.Value, defaultBranch)).Key;
        if (onPushedBranch is not null && powers.Reaches)
        {
            reaches = true;
            notices.Add(Accepted($"{whose} {workflow.Path} runs on the agent's branch ({Named(onPushedBranch)}) with {Said(powers.ReachingParts())}"));
        }
        // A trigger of the base branch's context runs with every secret of the repository, and may run what the agent pushed: the control afterwards looks for them too (ADR 0065, ADR 0092)
        var secretsOn = onPushedBranch ?? WorkflowStructure.DangerousTriggers.FirstOrDefault(triggers.ContainsKey);
        if (secretsOn is not null && powers.Secrets)
        {
            said.Notices.Add($"{whose} {workflow.Path} gives {string.Join(", ", powers.SecretNames)} to the branches the agent pushes ({Named(secretsOn)}): accepted, revoke it if it ever leaked");
            said.Given.AddRange(powers.SecretNames);
        }
        var onMerge = OnMerge(triggers, defaultBranch);
        // A repository released by a branch (ADR 0098) integrates in its default branch and deploys from the release branch, so what the pipeline of its default branch builds and publishes does not deploy
        // A runner of the operator's own that the operator accepts (ADR 0112) is noted and is no reason: what else the workflow does on a merge is judged as on a runner of the forge
        var judged = WithoutAcceptedRunner(powers, declared, onMerge is null ? null : $"{whose} {workflow.Path} runs on {onMerge}", notices);
        var deploying = judged.DeploysIn(declared.ReleasedByBranch);
        if (onMerge is not null && deploying)
        {
            deploys = true;
            reasons.Add($"{whose} {workflow.Path} runs on {onMerge} and {Said(judged.DeployingPartsIn(declared.ReleasedByBranch))}");
        }
        // A job that declares no permissions runs with the default token of the repository: where that token can write, or could not be read, its run on a merge is judged the same way
        var defaultTokenUnknown = false;
        if (onMerge is not null && !deploying && tokenReadOnly is not true && WorkflowPowers.TakesDefaultToken(root))
        {
            deploys |= tokenReadOnly is false;
            defaultTokenUnknown = tokenReadOnly is null;
            reasons.Add($"{whose} {workflow.Path} runs on {onMerge} with the repository's default token, which {(tokenReadOnly is false ? "can write" : "could not be read")}");
        }
        // A call that could not be read leaves what it could do unknown; what was read of the caller still counts
        if (powers.Unreadable)
        {
            Both(reasons, notices, $"{whose} {workflow.Path} calls a workflow or an action that is not read: what cannot be read cannot be judged");
        }
        return (deploys, reaches, powers.Unreadable || defaultTokenUnknown);
    }

    // The powers as they are judged on a merge: without the runner of the operator's own when the operator accepts it (ADR 0112), which is then noted when the workflow runs on a merge
    private static WorkflowPowers WithoutAcceptedRunner(WorkflowPowers powers, Declared declared, string? runsOnMerge, List<string> notices)
    {
        if (!declared.OwnRunnersAccepted || !powers.OwnRunner)
        {
            return powers;
        }
        if (runsOnMerge is not null)
        {
            notices.Add(Accepted($"{runsOnMerge} on a runner that is not one of the forge's, which the operator accepts"));
        }
        return powers with { OwnRunner = false };
    }

    // What runs what a merge brings: a push to the default branch, a pull request closed into it (a merge closes it, and the run is on the merge's commit), or a schedule (it runs the default branch)
    private static string? OnMerge(Dictionary<string, YamlNode?> triggers, string defaultBranch)
    {
        if (triggers.TryGetValue("push", out var push) && BranchFilters.Applies(push, defaultBranch))
        {
            return $"a push to {defaultBranch}";
        }
        string[] onClose = ["pull_request", "pull_request_target"];
        foreach (var name in onClose)
        {
            if (triggers.TryGetValue(name, out var filters) && BranchFilters.OnClose(filters) && BranchFilters.Applies(filters, defaultBranch))
            {
                return $"a pull request closed into {defaultBranch}";
            }
        }
        return triggers.ContainsKey("schedule") ? $"a schedule on {defaultBranch}" : null;
    }

    // A pull request counts whatever the branch it targets: the agent may push to the head of any open pull request
    private static bool RunsOnAPushedBranch(string trigger, YamlNode? filters, string defaultBranch) => trigger switch
    {
        _ when WorkflowStructure.DangerousTriggers.Contains(trigger, StringComparer.Ordinal) || NotOnAPushedBranch.Contains(trigger, StringComparer.Ordinal) => false,
        // A push anywhere but the protected default branch, named whole
        "push" => !BranchFilters.OnlyFor(filters, defaultBranch),
        _ => true,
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

    private static string Said(IEnumerable<string> parts) => string.Join(" and ", parts);

    // A trigger's name as the workflow writes it (untrusted text): shown only when it looks like one
    private static string Named(string trigger) => TriggerName().IsMatch(trigger) ? trigger : "a trigger";

    [GeneratedRegex(@"^[a-z_]{1,40}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex TriggerName();
}

/// <summary>Where the frame of a repository is read from: the forge, now. A source that cannot answer says so (<see cref="RepositoryFrame.Unknown"/>), never a guess.</summary>
public interface IRepositoryFrames
{
    /// <summary>The frame of a repository as the forge has it now.</summary>
    /// <param name="repository">The repository.</param>
    /// <param name="mergeDeclaredNotToDeploy">What its description declares.</param>
    /// <param name="releasedByBranch">Its description names a release branch (ADR 0098).</param>
    /// <param name="changeHead">The head of the change, when there is one: its workflows are judged too, and the stricter answer is kept.</param>
    /// <param name="cancellationToken">The time of the forge.</param>
    Task<RepositoryFrame> ReadAsync(string repository, bool mergeDeclaredNotToDeploy, bool releasedByBranch, string? changeHead, CancellationToken cancellationToken);
}
