using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Test;

/// <summary>A frame of the merge that does not read the forge: the one given, and what each reading was told of the description.</summary>
internal sealed class FixedFrames(RepositoryFrame? frame = null) : IRepositoryFrames
{
    /// <summary>A repository whose merge is declared not to deploy and whose workflows hand nothing to the agent's branch.</summary>
    public static RepositoryFrame Admitted { get; } = new(false, false, []);

    public List<(string Repository, bool Declared, string? ChangeHead)> Read { get; } = [];

    public Task<RepositoryFrame> ReadAsync(string repository, bool mergeDeclaredNotToDeploy, string? changeHead, CancellationToken cancellationToken)
    {
        lock (Read)
        {
            Read.Add((repository, mergeDeclaredNotToDeploy, changeHead));
        }
        return Task.FromResult(frame ?? Admitted);
    }
}
