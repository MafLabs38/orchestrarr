namespace Orchestrarr.Core.Decisions;

/// <summary>
/// What the table takes from the operator's settings (ADR 0027, ADR 0091): how long without a push, with a red build, makes a repository dormant.
/// </summary>
public sealed record RelevancePolicy(int DormantAfterDays, bool ActOnProblems = false)
{
    // ActOnProblems: a row that is not a pull request (a dependency alert) can be ticked. Only a host that can start such a problem sets it (today the development test bed, ADR 0048): elsewhere the row is shown and has no action.
    public static RelevancePolicy Default { get; } = new(120);
}
