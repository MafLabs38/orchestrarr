using Orchestrarr.Core.Forge;
using Orchestrarr.Providers.GitHub;

namespace Orchestrarr.Host;

/// <summary>
/// Chooses the forge from the configuration: GitHub when <c>GitHub:Token</c> is set, else the sample file of
/// <c>Forge:SamplePullRequestsFile</c> (relative to the content root), else a source that reads nothing.
/// </summary>
internal static class PullRequestSourceFactory
{
    public const string SampleFileKey = "Forge:SamplePullRequestsFile";

    public static IPullRequestSource Create(IConfiguration configuration, string contentRoot, TimeProvider time, ForgeTransport? transport = null)
    {
        var options = configuration.GetSection(GitHubOptions.SectionName).Get<GitHubOptions>() ?? new GitHubOptions();
        if (!string.IsNullOrWhiteSpace(options.Token))
        {
            return GitHubPullRequestSource.Create(options, time, transport?.Handler(ForgeCallPriority.Display));
        }

        var sample = configuration[SampleFileKey];
        return string.IsNullOrWhiteSpace(sample) ? new NoPullRequestSource() : new SamplePullRequestSource(Path.GetFullPath(sample, contentRoot));
    }

    /// <summary>The web site of the forge that <see cref="Create"/> connects, ending with a slash, from the configuration only; none when no forge is connected or the address is not https.</summary>
    public static string? WebUrlOf(IConfiguration configuration)
    {
        var options = configuration.GetSection(GitHubOptions.SectionName).Get<GitHubOptions>() ?? new GitHubOptions();
        var web = options.WebUrl ?? new GitHubOptions().WebUrl;
        return string.IsNullOrWhiteSpace(options.Token) || !web.IsAbsoluteUri || web.Scheme != Uri.UriSchemeHttps ? null : web.AbsoluteUri.TrimEnd('/') + "/";
    }
}
