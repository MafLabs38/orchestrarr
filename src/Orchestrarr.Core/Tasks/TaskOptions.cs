namespace Orchestrarr.Core.Tasks;

public sealed record TaskOptions
{
    /// <summary>Whether an approval needs the code of the second factor. Off only for a sandbox.</summary>
    public bool RequireSecondFactor { get; init; } = true;
}
