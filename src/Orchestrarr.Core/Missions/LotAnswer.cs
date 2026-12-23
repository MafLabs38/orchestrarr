using System.Globalization;
using System.Text.RegularExpressions;

namespace Orchestrarr.Core.Missions;

/// <summary>
/// What the agent of a lot says of each member it was given (ADR 0109, ADR 0111): one line for each, <c>Lot kept: #12</c> (it is in the branch, as a commit of its own) or <c>Lot dropped: #14: why</c> (it is not, and why); a member
/// that has no pull request is named <c>item-2</c>. The words are the agent's, so they are only read here: the control plane asks that every member be answered once, and what is not a member is never taken for one.
/// </summary>
public sealed partial record LotAnswer(IReadOnlyList<string> Kept, IReadOnlyDictionary<string, string> Dropped)
{
    public const string KeptPrefix = "Lot kept:";
    public const string DroppedPrefix = "Lot dropped:";

    /// <summary>Whether a line of the agent's answer is one of these (what the runner keeps of the answer to hand over).</summary>
    public static bool IsLine(string line) => line.StartsWith(KeptPrefix, StringComparison.OrdinalIgnoreCase) || line.StartsWith(DroppedPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the lines of an answer that say what became of a pull request; any other line is ignored. A pull request said both ways is refused by <see cref="Refusal"/>.</summary>
    public static LotAnswer Parse(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var kept = new List<string>();
        var dropped = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines.Select(line => line.TrimStart('-', '*', ' ')))
        {
            if (!IsLine(line) || Named().Match(line) is not { Success: true } found || !int.TryParse(found.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var read))
            {
                continue;
            }
            // Written again from what was read, so that `#012` and `ITEM-2` name what `#12` and `item-2` name
            var number = string.Create(CultureInfo.InvariantCulture, $"{(found.Groups[1].Value == "#" ? "#" : LotMember.ItemPrefix)}{read}");
            if (line.StartsWith(KeptPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (!kept.Contains(number))
                {
                    kept.Add(number);
                }
            }
            else
            {
                dropped[number] = line[(found.Index + found.Length)..].TrimStart(' ', ':', '-').Trim();
            }
        }
        return new LotAnswer(kept, dropped);
    }

    /// <summary>
    /// Why this answer does not say what became of the lot, or null when it does: each member is either kept or dropped, no pull request that is not a member is named, and at least one is kept (a lot that keeps nothing is no change).
    /// </summary>
    public string? Refusal(IReadOnlyList<LotMember> members)
    {
        ArgumentNullException.ThrowIfNull(members);
        var numbers = members.Select(member => member.Label).ToHashSet(StringComparer.Ordinal);
        var both = Kept.Where(Dropped.ContainsKey).ToList();
        if (both.Count > 0)
        {
            return $"the answer says both that {string.Join(", ", both)} is kept and that it is dropped";
        }
        var missing = members.Where(member => !Kept.Contains(member.Label) && !Dropped.ContainsKey(member.Label)).Select(member => member.Label).ToList();
        if (missing.Count > 0)
        {
            return $"the lot is not answered: say for each member, in a line of its own and under the name it was given, `Lot kept: #<number>` or `Lot dropped: #<number>: <why>` (`item-<n>` for one that has no pull request); missing: {string.Join(", ", missing)}";
        }
        if (Kept.Concat(Dropped.Keys).Any(number => !numbers.Contains(number)))
        {
            return "the answer names something that is not in the lot";
        }
        return Kept.Count == 0 ? "the lot keeps nothing: every member was dropped" : null;
    }

    /// <summary>The members that the answer keeps, in the order of the lot; the lot as it is after the answer.</summary>
    public IReadOnlyList<LotMember> KeptOf(IReadOnlyList<LotMember> members) => [.. members.Where(member => Kept.Contains(member.Label))];

    [GeneratedRegex("^(?:Lot kept|Lot dropped):\\s*(#|item-)(\\d{1,9})", RegexOptions.IgnoreCase, 250)]
    private static partial Regex Named();
}
