using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>A lot found in a validation (ADR 0109): the row that gives it its identifier, and the other rows that it carries, in the order of the route.</summary>
internal sealed record LotGroup(ValidatedRow Primary, IReadOnlyList<ValidatedRow> Others)
{
    public IEnumerable<ValidatedRow> All => Others.Prepend(Primary);
}

/// <summary>
/// Which rows of a validation are done as one lot (ADR 0109, ADR 0111): **everything that makes one application evolve**, validated together on one repository: the pull requests of a dependency bot, as the maintainer saw them
/// (the head he saw is the head of the row now), and the problems that have no pull request and that a change of the code solves (an alert on a dependency, an image that is behind or under a
/// moving tag). The images that somebody else makes are a lot of their own in their repository (ADR 0117). A row alone, a row of another kind, and a pull request that has moved since it was shown keep the path they had. Pure: the same rows give the same lots.
/// </summary>
internal static class LotGrouping
{
    /// <summary>The most members that one lot carries: the answer of each is a point of the dossier, which keeps a few, and four are left for what the agent left open and for the control plane's own note.</summary>
    public const int MaxMembers = MissionRunnerEndpoints.MaxListed - 4;

    /// <summary>
    /// The rows of the validation in route order, each lot taken as one: the singles are what is planned one by one, the lots what is planned as one change. A repository with fewer than two
    /// eligible pull requests has no lot.
    /// </summary>
    public static (IReadOnlyList<ValidatedRow> Singles, IReadOnlyList<LotGroup> Lots) Group(IReadOnlyList<ValidatedRow> routed, IReadOnlyDictionary<string, ProblemRow> table)
    {
        ArgumentNullException.ThrowIfNull(routed);
        ArgumentNullException.ThrowIfNull(table);
        var byRepository = routed.Where(chosen => Eligible(chosen, table)).GroupBy(chosen => LotOf(table[chosen.Id!])).Where(group => group.Count() >= 2).ToList();
        var lots = byRepository.Select(group => new LotGroup(group.First(), [.. group.Skip(1).Take(MaxMembers - 1)])).ToList();
        var inLots = lots.SelectMany(lot => lot.All).Select(chosen => chosen.Id).ToHashSet(StringComparer.Ordinal);
        // A lot is planned in the place of its first row in the route; the rows it carries are no longer planned on their own
        return ([.. routed.Where(chosen => !inLots.Contains(chosen.Id) || lots.Any(lot => ReferenceEquals(lot.Primary, chosen)))], lots);
    }

    private static bool Eligible(ValidatedRow chosen, IReadOnlyDictionary<string, ProblemRow> table) =>
        chosen.Id is { } id && table.TryGetValue(id, out var row)
        && row.GoesUpTo != Ceiling.NoAction && (row.Source ?? row.Application) is { Length: > 0 }
        && CanBeMember(row) && (row.PullRequest is null || IsAsSeen(row, chosen));

    /// <summary>Whether a row is of the kinds that a lot carries (ADR 0111): the pull request of a dependency bot, or what makes the application evolve and has no pull request. The table reads the rows of a lot with the same rule.</summary>
    public static bool CanBeMember(ProblemRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return row.PullRequest is null ? IsChangeWithNoPullRequest(row) : row.Kind == ProblemKind.DependencyUpdate;
    }

    // A pull request is taken at the head that the maintainer saw
    private static bool IsAsSeen(ProblemRow row, ValidatedRow chosen) => !string.IsNullOrWhiteSpace(row.HeadSha) && string.Equals(row.HeadSha, chosen.HeadSha, StringComparison.Ordinal);

    // What makes the application evolve and has no pull request (ADR 0111): what the free agent already solves alone, on a clone of the default branch. The other kinds are situations of their own (an exposed secret,
    // a red pipeline, no pipeline, a backup that fails, a repository that sleeps) and keep their path, and an alert of the code scanning has no action defined yet
    private static bool IsChangeWithNoPullRequest(ProblemRow row) =>
        row.Kind is ProblemKind.DependencyAlert or ProblemKind.ImageUpdate or ProblemKind.FloatingImage;

    // The rows of one repository are one lot, but the images that somebody else makes (ADR 0117) are a lot of their own: they stop at staging, and a lot goes as far as the lowest of its rows, so
    // one of them would hold the whole evolution of the application there
    private static (string Repository, bool ImagesMadeElsewhere) LotOf(ProblemRow row) => (row.Source ?? row.Application, row.Why == CeilingReason.ImageMadeElsewhere);
}
