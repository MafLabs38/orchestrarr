using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>A lot found in a validation (ADR 0109): the row that gives it its identifier, and the other rows that it carries, in the order of the route.</summary>
internal sealed record LotGroup(ValidatedRow Primary, IReadOnlyList<ValidatedRow> Others)
{
    public IEnumerable<ValidatedRow> All => Others.Prepend(Primary);
}

/// <summary>
/// Which rows of a validation are done as one lot (ADR 0109): the pull requests of a dependency bot that were validated together on one repository, as the maintainer saw them (the head he saw is the head of the row now). A
/// pull request alone, a row that is not a bot's pull request, and a pull request that has moved since it was shown keep the path they had. Pure: the same rows give the same lots.
/// </summary>
internal static class LotGrouping
{
    /// <summary>The most pull requests that one lot carries: the answer of each is a point of the dossier, which keeps a few, and four are left for what the agent left open and for the control plane's own note.</summary>
    public const int MaxMembers = MissionRunnerEndpoints.MaxListed - 4;

    /// <summary>
    /// The rows of the validation in route order, each lot taken as one: the singles are what is planned one by one, the lots what is planned as one change. A repository with fewer than two
    /// eligible pull requests has no lot.
    /// </summary>
    public static (IReadOnlyList<ValidatedRow> Singles, IReadOnlyList<LotGroup> Lots) Group(IReadOnlyList<ValidatedRow> routed, IReadOnlyDictionary<string, ProblemRow> table)
    {
        ArgumentNullException.ThrowIfNull(routed);
        ArgumentNullException.ThrowIfNull(table);
        var byRepository = routed.Where(chosen => Eligible(chosen, table)).GroupBy(chosen => RepositoryOf(table[chosen.Id!]), StringComparer.Ordinal).Where(group => group.Count() >= 2).ToList();
        var lots = byRepository.Select(group => new LotGroup(group.First(), [.. group.Skip(1).Take(MaxMembers - 1)])).ToList();
        var inLots = lots.SelectMany(lot => lot.All).Select(chosen => chosen.Id).ToHashSet(StringComparer.Ordinal);
        // A lot is planned in the place of its first row in the route; the rows it carries are no longer planned on their own
        return ([.. routed.Where(chosen => !inLots.Contains(chosen.Id) || lots.Any(lot => ReferenceEquals(lot.Primary, chosen)))], lots);
    }

    private static bool Eligible(ValidatedRow chosen, IReadOnlyDictionary<string, ProblemRow> table) =>
        chosen.Id is { } id && table.TryGetValue(id, out var row)
        && row.Kind == ProblemKind.DependencyUpdate && row.PullRequest is not null && !string.IsNullOrWhiteSpace(row.HeadSha)
        && string.Equals(row.HeadSha, chosen.HeadSha, StringComparison.Ordinal) && row.GoesUpTo != Ceiling.NoAction && (row.Source ?? row.Application) is { Length: > 0 };

    private static string RepositoryOf(ProblemRow row) => row.Source ?? row.Application;
}
