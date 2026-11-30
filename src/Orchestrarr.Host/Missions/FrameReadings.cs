using System.Collections.Concurrent;
using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// The frame of the merge of a repository, read from the forge each time the facts are checked (at admission, at the crossing and at the act, ADR 0063), with what its description declares: a merge is known not to deploy
/// only when the description of the repository says <c>promote.mergeDeploys: false</c>. The last reading of each repository is kept so that a refusal can say what decided it.
/// </summary>
internal sealed class FrameReadings(IRepositoryFrames frames, IApplicationCatalog applications)
{
    private readonly ConcurrentDictionary<string, RepositoryFrame> _last = new(StringComparer.Ordinal);

    public async Task<RepositoryFrame> ReadAsync(string repository, CancellationToken cancellationToken)
    {
        var declared = applications.Find($"repository:{repository}")?.MergeDoesNotDeploy == true;
        var frame = await frames.ReadAsync(repository, declared, cancellationToken);
        _last[repository] = frame;
        return frame;
    }

    /// <summary>What decided the last reading of the repository's frame, one line each; empty when it was never read.</summary>
    public IReadOnlyList<string> LastReasons(string repository) => _last.TryGetValue(repository, out var frame) ? frame.Reasons : [];
}

/// <summary>A control plane with no reader of the forge: the frame is unknown, so it counts as failing.</summary>
internal sealed class NoRepositoryFrames : IRepositoryFrames
{
    public Task<RepositoryFrame> ReadAsync(string repository, bool mergeDeclaredNotToDeploy, CancellationToken cancellationToken) => Task.FromResult(RepositoryFrame.Unknown("no reader of the forge is configured"));
}
