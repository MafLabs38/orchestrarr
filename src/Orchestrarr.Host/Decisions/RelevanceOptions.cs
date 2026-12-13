using Orchestrarr.Core.Decisions;

namespace Orchestrarr.Host.Decisions;

/// <summary>
/// The <c>Relevance</c> section: what the table takes from the operator's settings (ADR 0027, ADR 0091). It has the default of <see cref="RelevancePolicy.Default"/>.
/// </summary>
public sealed class RelevanceOptions
{
    public const string SectionName = "Relevance";

    /// <summary>How many days without a push, with a red build, make a repository dormant (7 to 3650).</summary>
    public int? DormantAfterDays { get; set; }

    public RelevancePolicy ToPolicy()
    {
        var days = DormantAfterDays ?? RelevancePolicy.Default.DormantAfterDays;
        if (days is < 7 or > 3650)
        {
            throw new InvalidOperationException("Relevance:DormantAfterDays must be 7 to 3650.");
        }
        return new RelevancePolicy(days);
    }
}
