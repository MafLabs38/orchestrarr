using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Live;

namespace Orchestrarr.Host.Missions;

/// <summary>What the forge says of a repository, and the gateway that writes to it.</summary>
internal sealed record RepairForge(IPullRequestFacts Pulls, IDefaultBranchSource Defaults, IBranchSource Branches, IForgeActs Acts);

/// <summary>What the control plane holds of the work: the missions, the problems, the conductor and the global stop.</summary>
internal sealed record RepairWork(IMissionStore Missions, IProblemStore Problems, IDossierStore Dossiers, ProblemConductor Conductor, IStopSignal Stop);

/// <summary>The branch of an agent made into a pull request: what the gateway opens for a mission of the Git world, and what the control plane opens itself for a repair that was proved where the work stops.</summary>
internal sealed class RepairPublisher(RepairForge forge, RepairWork work, RepairRegistry repairs, MissionProgress progress, ILiveNotifier live)
{
    /// <summary>The branch the pull request is opened against, or why the audited branch cannot become one now.</summary>
    public async Task<(string? Base, string? Why)> BaseOfAsync(PlanEntry entry, PendingRepair repair, CancellationToken cancellationToken)
    {
        var repository = entry.Repositories[0];
        string baseBranch;
        if (entry.PullRequest is { } original)
        {
            if (await forge.Pulls.ReadAsync(repository, original, cancellationToken) is not { TargetsDefaultBranch: true, DefaultBranch: { } readBranch } read || !string.Equals(read.HeadSha, repair.OriginalHead, StringComparison.Ordinal))
            {
                return (null, "the pull request cannot be read, does not target the default branch, or moved since the repair was made");
            }
            baseBranch = readBranch;
        }
        else
        {
            // A change that has no pull request is made against the head of the default branch: if that moved since the runner worked, the change was not proved on the code that it would land on
            if (await forge.Defaults.ReadAsync(repository, cancellationToken) is not { } current || !string.Equals(current.HeadSha, repair.OriginalHead, StringComparison.Ordinal))
            {
                return (null, "the default branch cannot be read, or moved since the change was made: the problem goes back to staging");
            }
            baseBranch = current.Branch;
        }
        // The branch of an agent: it was audited at one commit, and the pull request is opened from that commit only (the agent may have pushed again after it said it had finished)
        if (await forge.Branches.HeadOfAsync(repository, repair.Branch.Name, cancellationToken) is not { } atNow || !string.Equals(atNow, repair.Branch.Sha, StringComparison.Ordinal))
        {
            return (null, "the branch is no longer at the commit that was audited: the problem goes back to staging");
        }
        return (baseBranch, null);
    }

    /// <summary>Opens the pull request from the audited commit, and keeps it as the one that carries the repair.</summary>
    public async Task<OpenedPullRequest> OpenAsync(string problemId, PlanEntry entry, PendingRepair repair, string baseBranch, CancellationToken cancellationToken)
    {
        var finished = repair.Branch;
        var repository = entry.Repositories[0];
        string title;
        string body;
        if (entry.IsLot)
        {
            // A lot of the bot's pull requests only is a dependency update; one that also solves problems with no pull request is maintenance
            (title, body) = (LotTitle(entry.Members!, repository), LotBody(entry.Members!, finished.Paths.Count));
        }
        else
        {
            (title, body) = entry.PullRequest is { } replaced
                ? ($"fix: repair #{replaced} so that it passes", $"Opened by Orchestrarr for pull request #{replaced}, which did not pass in staging. The change of #{replaced} is carried here with a repair made in staging by an agent ({finished.Paths.Count} file(s) changed in all), proved there.")
                : ($"fix: {Titled(entry.ProblemClass)} of {repository}", $"Opened by Orchestrarr for a problem that has no pull request ({entry.ProblemClass}). A free agent made the change ({finished.Paths.Count} file(s)) in an isolated staging machine and pushed it to a branch; the control plane read that commit on the forge and audited it before this pull request was opened.");
        }
        var opened = await forge.Acts.OpenPullRequestFromBranchAsync(repository, baseBranch, finished.Name, finished.Sha, title, WithHandOver(body, LeftOpenOf(problemId)), cancellationToken);
        if (opened.Opened && opened.HeadSha is { } head)
        {
            repairs.Opened(problemId, opened.Number, head, repair.OriginalHead);
        }
        return opened;
    }

    /// <summary>
    /// A problem that ends in staging (its plan, or its powers, stop there) has no Git world to open the pull request: the control plane opens it, for the maintainer to merge. Opening a pull request merges and deploys
    /// nothing. Only what the controller accepted is opened, and never while the global stop is engaged.
    /// </summary>
    public async Task PublishProvedAsync(string missionId, CancellationToken cancellationToken)
    {
        if (work.Missions.Get(missionId) is not { World: World.Staging, State: MissionState.Accepted } mission
            || work.Problems.Get(mission.ProblemId) is not { State: ProblemState.Closed, Entry.Repositories.Count: 1 } run
            || repairs.FixOf(mission.ProblemId) is not null || repairs.PendingOf(mission.ProblemId) is not { } repair)
        {
            return;
        }
        var (baseBranch, why) = await ReadyAsync(missionId, run, repair, cancellationToken);
        if (baseBranch is null)
        {
            progress.Add(missionId, $"the pull request was not opened: {why ?? "the branch cannot be read"} (the branch {repair.Branch.Name} is kept)");
            live.Publish(LiveTopics.Missions, missionId);
            return;
        }
        var opened = await OpenAsync(mission.ProblemId, run.Entry, repair, baseBranch, cancellationToken);
        var performed = opened.Opened ? $"{run.Entry.Repositories[0]}#{opened.Number} opened for the change proved in staging, head {opened.HeadSha}" : $"{run.Entry.Repositories[0]}: the forge refused the pull request: {opened.Error}";
        progress.Add(missionId, opened.Opened ? $"opened pull request #{opened.Number}: proved in staging, the merge is yours" : $"the forge refused the pull request: {opened.Error}");
        if (!await work.Conductor.RecordActPerformedAsync(missionId, GatedAct.OpenPullRequest, performed, cancellationToken))
        {
            progress.Add(missionId, "the audit trail could not be written after the pull request");
        }
        live.Publish(LiveTopics.Missions, missionId);
        live.Publish(LiveTopics.Status);
    }

    // The branch to open against when the pull request may be opened now, else why not. The only record of an act that no mandate covers is written before it is tried, and the stop is read again after it: the reads
    // of the forge and the record took their time
    private async Task<(string? Base, string? Why)> ReadyAsync(string missionId, ProblemRun run, PendingRepair repair, CancellationToken cancellationToken)
    {
        const string stopped = "the global stop is engaged";
        if (work.Stop.Engaged)
        {
            return (null, stopped);
        }
        var (baseBranch, why) = await BaseOfAsync(run.Entry, repair, cancellationToken);
        if (baseBranch is null)
        {
            return (null, why);
        }
        if (!await work.Conductor.RecordActIntendedAsync(missionId, GatedAct.OpenPullRequest, $"{run.Entry.Repositories[0]}: opening a pull request from {repair.Branch.Name} at {repair.Branch.Sha}", cancellationToken))
        {
            return (null, "the audit trail cannot be written");
        }
        return work.Stop.Engaged ? (null, stopped) : (baseBranch, null);
    }

    // The title of the pull request of a lot: a dependency update when it holds pull requests of the bot only, maintenance when it also solves problems with no pull request (ADR 0111)
    internal static string LotTitle(IReadOnlyList<LotMember> members, string repository) =>
        members.All(member => member.PullRequest is not null) ? $"fix(deps): update {members.Count} dependencies of {repository}" : $"fix: {members.Count} maintenance changes of {repository}";

    /// <summary>
    /// The body of the pull request of a lot (ADR 0109): the pull requests of the bot that it carries, one commit for each, as the control plane read them (never the text of the forge), so that a person can see what is in it (the branch holds a commit for each, and the forge squashes them when the pull request is merged).
    /// </summary>
    internal static string LotBody(IReadOnlyList<LotMember> members, int files)
    {
        var withNone = members.Count(member => member.PullRequest is null);
        var what = withNone == 0
            ? $"{members.Count} dependency pull request(s) of a bot"
            : $"{members.Count} changes ({members.Count - withNone} pull request(s) of a dependency bot, and {withNone} problem(s) that have no pull request, named item-<n>)";
        var text = new System.Text.StringBuilder($"Opened by Orchestrarr for a lot of {what}, validated together and proved together in staging by an agent ({files} file(s) changed in all). The branch holds one commit for each, ending with the number of its pull request or the name of its item; the forge squashes them when this one is merged.")
            .AppendLine().AppendLine().AppendLine("### In this lot").AppendLine();
        foreach (var member in members)
        {
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $"- {member.Label}: `{member.Description}`").AppendLine();
        }
        return text.ToString();
    }

    /// <summary>What the free agent of staging said it left open (the points of its dossier that start with "Left open:"): what it could not fix, and why. Empty when nothing was handed over.</summary>
    private IReadOnlyList<string> LeftOpenOf(string problemId) => LeftOpenOf(work.Missions, work.Dossiers, problemId);

    /// <summary>The same reading, for whoever holds the stores: one rule says what staging left open.</summary>
    internal static IReadOnlyList<string> LeftOpenOf(IMissionStore missions, IDossierStore dossiers, string problemId) =>
        missions.ForProblem(problemId).Where(mission => mission.World == World.Staging).Select(mission => dossiers.Get(mission.Id)).LastOrDefault(dossier => dossier is not null)?.OpenPoints
            .Where(point => point.StartsWith(LeftOpenPrefix, StringComparison.OrdinalIgnoreCase)).ToList() ?? [];

    internal const string LeftOpenPrefix = "Left open:";
    private const int MaxPointLength = 600;

    /// <summary>
    /// The body of the pull request, with what the agent could not do: a change that fixes part of a problem is delivered with a note for the person who takes the rest. The points are written by an agent that read
    /// untrusted text (masked for secrets before they were kept; their number is bounded when the dossier is stored): each is shown as inert text, in a code span on one line, so that it can neither notify a
    /// person, nor link, nor look like a statement of the control plane.
    /// </summary>
    internal static string WithHandOver(string body, IReadOnlyList<string> leftOpen)
    {
        var points = leftOpen.Select(Inert).Where(point => point.Length > 0).ToList();
        if (points.Count == 0)
        {
            return body;
        }
        var text = new System.Text.StringBuilder(body).AppendLine().AppendLine().AppendLine("### Left for a person")
            .AppendLine().AppendLine("The agent said that this is still open: this pull request does not close the problem. What remains is not changed here.").AppendLine();
        foreach (var point in points)
        {
            text.Append("- ").AppendLine(point);
        }
        return text.ToString();
    }

    private static string Inert(string point)
    {
        var line = string.Join(' ', point.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Replace('`', '\'');
        if (line.Length == 0)
        {
            return string.Empty;
        }
        return $"`{(line.Length > MaxPointLength ? line[..MaxPointLength] + "…" : line)}`";
    }

    // The class of a problem as a few words for a title ("DependencyAlert" is "dependency alert"): plain letters only, whatever the problem carries
    private static string Titled(string problemClass)
    {
        var words = new System.Text.StringBuilder();
        var previousIsLetter = false;
        foreach (var letter in problemClass)
        {
            if (!char.IsLetter(letter))
            {
                previousIsLetter = false;
                continue;
            }
            // A word starts after a character that is not a letter, or on a capital that follows a letter
            if (words.Length > 0 && (!previousIsLetter || char.IsUpper(letter)))
            {
                words.Append(' ');
            }
            words.Append(char.ToLowerInvariant(letter));
            previousIsLetter = true;
        }
        return words.Length == 0 ? "a problem" : words.ToString();
    }
}
