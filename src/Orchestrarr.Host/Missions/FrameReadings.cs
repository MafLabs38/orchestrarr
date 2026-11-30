using Orchestrarr.Core.Applications;
using Orchestrarr.Core.Infrastructure;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// The frame of the merge of a repository, read from the forge each time the facts are checked (at admission, at the crossing and at the act, ADR 0063), with what its description declares: a merge is known not to deploy
/// only when the description of the repository says <c>promote.mergeDeploys: false</c>. What decided travels with the facts (their reasons), never through a state kept here.
/// </summary>
internal sealed class FrameReadings(IRepositoryFrames frames, IApplicationCatalog applications, Func<IReadOnlyList<CodeLocation>>? locations = null)
{
    public async Task<RepositoryFrame> ReadAsync(string repository, string? changeHead, CancellationToken cancellationToken)
    {
        var frame = await frames.ReadAsync(repository, applications.Find($"repository:{repository}")?.MergeDoesNotDeploy == true, changeHead, cancellationToken);
        // What the product already read of the repository's code can only raise the answer: a line that a GitOps controller rewrites (a Flux marker) says that a controller watches it
        var managed = locations?.Invoke().FirstOrDefault(location => location.Managed is not null && string.Equals(location.Repository, repository, StringComparison.Ordinal));
        return managed is null ? frame : frame.Worse(new RepositoryFrame(true, false, [$"{managed.Path} holds a line that {managed.Managed} rewrites: a GitOps controller watches the repository"]));
    }
}

/// <summary>A control plane with no reader of the forge: the frame is unknown, so it counts as failing.</summary>
internal sealed class NoRepositoryFrames : IRepositoryFrames
{
    public Task<RepositoryFrame> ReadAsync(string repository, bool mergeDeclaredNotToDeploy, string? changeHead, CancellationToken cancellationToken) => Task.FromResult(RepositoryFrame.Unknown("no reader of the forge is configured"));
}
