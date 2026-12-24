using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Orchestrarr.Core.Decisions;

namespace Orchestrarr.Core.Missions;

/// <summary>
/// Makes the plan entry of a problem that the maintainer ticked (FUNCTIONAL 5.2): what the problem is, the one repository, how far it may go, the budget, and, when it is a pull request, the pull request and
/// the head commit that the maintainer saw. A row with no repository is no problem that can be started.
/// </summary>
public static partial class PlanEntryFactory
{
    // The sentence of the objective is read by the controller as the control plane's own. A pull request's title is text of the forge, so it stays out of it:
    // only what the control plane parsed from it (package, from, to) is a statement of its own, and it is still checked to be plain characters.
    [GeneratedRegex(@"^[A-Za-z0-9@/._\-]{1,100} [A-Za-z0-9.+_\-]{1,50} → [A-Za-z0-9.+_\-]{1,50}\z", RegexOptions.CultureInvariant, 250)]
    private static partial Regex PlainChange();

    private static string Described(ProblemRow row) => row.ParsedChange is { } change && PlainChange().IsMatch(change) ? change : "a change described by the forge";

    // The description of an image row is the reference as the fleet reports it, and the version it could move to: stated only when it is plain characters
    [GeneratedRegex(@"^[A-Za-z0-9@/._:\-]{1,200}(?: → [A-Za-z0-9.+_\-]{1,100})?\z", RegexOptions.CultureInvariant, 250)]
    private static partial Regex PlainImage();

    // A member of a lot that has no pull request: the image it is about (two images of one repository are two members, told apart by it), or the kind of its row and how many findings it counts, which the control plane states itself
    private static string DescribedWithNoPullRequest(ProblemRow row) =>
        row.Kind is ProblemKind.ImageUpdate or ProblemKind.FloatingImage && PlainImage().IsMatch(row.Description) ? $"{ImageWord}{row.Description}" : Counted(row);

    private static string Counted(ProblemRow row) =>
        row.Count is > 0 and var count ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{count}{FindingsWord}{row.Kind}") : $"a problem of kind {row.Kind}";

    /// <summary>Whether a member of a lot was made for the change that a row shows now: a pull request that its bot has rewritten for another version is another change. A row whose change was not parsed is described the same way for every change, and is taken for the one it was.</summary>
    public static bool IsTheChangeOf(LotMember member, ProblemRow row)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(row);
        // A member that has no pull request is its row: the number of findings it counts may move while the lot works on it
        return member.PullRequest is null ? row.PullRequest is null : string.Equals(member.Description, Described(row), StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether a row is the one that a member with no pull request was made for, when the table is read again later (ADR 0111). The identifier of an image row changes with the number of images that the repository
    /// has behind (it names the image only when there are several), so an image is found again by its reference; a member whose image cannot be told is found by its kind, which errs on the side of "still reported".
    /// </summary>
    public static bool IsStillTheRowOf(LotMember member, ProblemRow row)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(row);
        if (member.PullRequest is not null || row.PullRequest is not null || !string.Equals(member.Kind, row.Kind.ToString(), StringComparison.Ordinal))
        {
            return false;
        }
        if (string.Equals(member.RowId, row.Id, StringComparison.Ordinal))
        {
            return true;
        }
        if (row.Kind is not (ProblemKind.ImageUpdate or ProblemKind.FloatingImage))
        {
            return false;
        }
        var named = $":{member.Kind}:";
        var at = member.RowId.IndexOf(named, StringComparison.Ordinal);
        var described = member.Description.StartsWith(ImageWord, StringComparison.Ordinal) ? member.Description[ImageWord.Length..] : null;
        var image = at >= 0 ? member.RowId[(at + named.Length)..] : ImageOf(described);
        return image is null || string.Equals(image, ImageOf(row.Description), StringComparison.Ordinal);
    }

    /// <summary>How many findings a member with no pull request counted when the lot was made (its description states it); null when it states none.</summary>
    public static int? CountOf(LotMember member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var space = member.Description.IndexOf(' ', StringComparison.Ordinal);
        return member.PullRequest is null && space > 0 && member.Description[space..].StartsWith(FindingsWord, StringComparison.Ordinal)
            && int.TryParse(member.Description[..space], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var count) ? count : null;
    }

    private const string ImageWord = "image ";
    private const string FindingsWord = " finding(s) of kind ";

    // The reference of an image in the description of its row ("reference → version", or the reference alone)
    private static string? ImageOf(string? description) => description?.Split(" → ")[0];

    /// <summary>The identifier of a problem: stable for a row (the same row is the same problem), plain text, short.</summary>
    public static string ProblemIdOf(string rowId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rowId);
        return "p-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rowId)))[..12].ToLowerInvariant();
    }

    /// <summary>The identifier of a lot (ADR 0109): its own, made from its first row but never the problem of that row, so that the first pull request, when the agent drops it, is still a problem of its own.</summary>
    public static string LotIdOf(string firstRowId) => ProblemIdOf("lot:" + firstRowId);

    /// <summary>Null when the row names no repository (a problem is on exactly one, ADR 0041) or no application.</summary>
    public static PlanEntry? From(ProblemRow row, string approver, DateTimeOffset at, World maxWorld, MissionBudget budget)
    {
        ArgumentNullException.ThrowIfNull(row);
        var repository = row.Source ?? row.Application;
        if (!OrderValidation(repository))
        {
            return null;
        }
        var application = row.ApplicationId ?? repository[(repository.IndexOf('/', StringComparison.Ordinal) + 1)..];
        var objective = row.PullRequest is { } number
            ? $"Prove pull request #{number} of {repository} ({Described(row)}) in staging: build it and run its tests there. Merging and releasing are the work of the next worlds. If it does not pass as it is, a free agent works on the staging machine as a developer would (the code, a dependency, the build, the container, or the machine itself, for example a service that the checks need), and the control plane judges what it pushed or what it left in place."
            : $"Solve the problem of kind {row.Kind} of {repository}.";
        return new PlanEntry(ProblemIdOf(row.Id), application, row.Kind.ToString(), objective, [repository], maxWorld, budget, new Validation(approver), at, row.PullRequest, row.HeadSha);
    }

    /// <summary>
    /// The plan entry of a lot (ADR 0109): the pull requests of a dependency bot on one repository that were validated together, done as one change in staging, one branch, one pull request. The lot has an identifier of its own, made from its first row
    /// (the route puts the first to do first), no pull request of its own, and the rows as its members. Null when a row names no repository or a head, when the rows are not all pull requests of one repository, or when there are fewer than two.
    /// </summary>
    public static PlanEntry? FromLot(IReadOnlyList<ProblemRow> rows, string approver, DateTimeOffset at, World maxWorld, MissionBudget budget)
    {
        ArgumentNullException.ThrowIfNull(rows);
        // A pull request is a member at the head that the maintainer saw; a row with no pull request has no head
        if (rows.Count < 2 || rows.Any(row => row.PullRequest is not null && string.IsNullOrWhiteSpace(row.HeadSha)))
        {
            return null;
        }
        var repository = rows[0].Source ?? rows[0].Application;
        if (!OrderValidation(repository) || rows.Any(row => !string.Equals(row.Source ?? row.Application, repository, StringComparison.Ordinal)) || rows.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != rows.Count)
        {
            return null;
        }
        var application = rows[0].ApplicationId ?? repository[(repository.IndexOf('/', StringComparison.Ordinal) + 1)..];
        var items = 0;
        var members = rows.Select(row => row.PullRequest is { } number
            ? new LotMember(row.Id, number, row.HeadSha, Described(row), row.Kind.ToString(), ApplicationId: row.ApplicationId)
            : new LotMember(row.Id, null, null, DescribedWithNoPullRequest(row), row.Kind.ToString(), ++items, row.ApplicationId)).ToList();
        var pullRequests = members.Where(member => member.PullRequest is not null).Select(member => member.Label).ToList();
        const string Then = "then build it and run its tests and its image there. Merging and releasing are the work of the next worlds.";
        var bring = pullRequests.Count == 0 ? string.Empty : $"bring the pull requests {string.Join(", ", pullRequests)} into one branch, one commit for each, ";
        var objective = items == 0
            ? $"Do the {rows.Count} dependency updates of {repository} that the maintainer validated together as one change in staging: {bring}{Then}"
            : $"Do the {rows.Count} changes of {repository} that the maintainer validated together as one change in staging: {bring}solve the {items} problem(s) that have no pull request (the members named {LotMember.ItemPrefix}1 and up), one commit for each, {Then}";
        return new PlanEntry(LotIdOf(rows[0].Id), application, KindOfLot(rows).ToString(), objective, [repository], maxWorld, budget, new Validation(approver), at, PullRequest: null, HeadSha: null, Members: members);
    }

    // What a lot is said to be, whatever the order in which its rows were ticked: a dependency update when it holds pull requests of the bot only, else the kind of its first member with no pull request in this
    // order. A lot that solves an alert or moves an image is never taken for a plain dependency update (ADR 0108 point 2: it must reach a release)
    private static readonly ProblemKind[] KindsOfItems = [ProblemKind.DependencyAlert, ProblemKind.ImageUpdate, ProblemKind.FloatingImage];

    /// <summary>The kind of a lot, from all its rows (ADR 0111).</summary>
    public static ProblemKind KindOfLot(IReadOnlyList<ProblemRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var items = rows.Where(row => row.PullRequest is null).Select(row => row.Kind).ToHashSet();
        return items.Count == 0 ? rows[0].Kind : KindsOfItems.Where(items.Contains).DefaultIfEmpty(rows.First(row => row.PullRequest is null).Kind).First();
    }

    private static bool OrderValidation(string repository) => Orchestrarr.Core.Launch.OrderValidation.IsRepositoryName(repository);
}
