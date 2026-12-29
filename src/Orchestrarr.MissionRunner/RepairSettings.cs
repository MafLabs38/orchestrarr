using System.Globalization;
namespace Orchestrarr.MissionRunner;

/// <summary>The settings of the agent that works in the staging world (<c>MissionRunner:Repair</c>): Claude Code, free on a staging machine, in a container, under the subscription of the maintainer (ADR 0048, ADR 0076).</summary>
public sealed class RepairSettings
{
    /// <summary>A file with the token of the subscription (<c>CLAUDE_CODE_OAUTH_TOKEN</c>). It goes to the agent's container by the standard input of the connection, never in an argument, a script or a trace.</summary>
    public string? TokenFile { get; set; }

    public string Model { get; set; } = "sonnet";

    /// <summary>The Dockerfile of the free agent's image (<c>docker/agent-free/Dockerfile</c>), (ADR 0048, ADR 0076). Unset: the runner has no agent and refuses what needs one.</summary>
    public string? FreeDockerfileFile { get; set; }

    public string FreeImage { get; set; } = "orchestrarr-agent-free";

    /// <summary>Where the free agent's clone comes from: <c>{0}</c> is the repository (owner/name). Plain https, no credential in it.</summary>
    public string FreeRepositoryUrl { get; set; } = "https://github.com/{0}.git";

    public int FreeMaxTurns { get; set; } = 120;

    /// <summary>How long the free agent may work. Generous: a long troubleshooting is normal, and the machine is its own.</summary>
    public int FreeTimeoutMinutes { get; set; } = 60;

    /// <summary>
    /// How often the push credential of the free agent is asked for again while it works (ADR 0057; at the latest five minutes before it expires). The runner holds no credential that pushes: the control plane makes one for each
    /// mission, for its repository only.
    /// </summary>
    public int FreeCredentialRenewMinutes { get; set; } = 40;

    /// <summary>
    /// The address of the MCP server of the Mnemarr that keeps the agents journal (ADR 0086), **as the staging machine reaches it** (a staging machine is cut from the local network: its public name, <c>https://.../mcp</c>). The free
    /// agent is given it, so that it looks in the journal by itself for what other agents did on this application. Unset: it has no journal.
    /// </summary>
    public string? JournalMcpUrl { get; set; }

    /// <summary>A file with the key of a service account of role Reader limited to the journal source (it reads that and nothing else). It goes to the machine in a file that only the agent's container reads, and leaves with the agent.</summary>
    public string? JournalKeyFile { get; set; }

    public bool IsJournalConfigured => !string.IsNullOrWhiteSpace(JournalMcpUrl) && !string.IsNullOrWhiteSpace(JournalKeyFile);

    public bool IsFreeConfigured => !string.IsNullOrWhiteSpace(FreeDockerfileFile) && !string.IsNullOrWhiteSpace(TokenFile);

    /// <summary>The values that go into a script or a command line are checked here, so that a setting cannot carry anything but a name.</summary>
    public void Validate()
    {
        ValidateRepositoryUrl();
        ValidateFree();
    }

    /// <summary>The address of a repository on the forge: the clone, and the host that the credential's helper answers for, both come from it.</summary>
    public string RepositoryUrl(string repository) => string.Format(CultureInfo.InvariantCulture, FreeRepositoryUrl, repository);

    // On every runner: the address goes into a script on the staging machine, with a free agent or without
    private void ValidateRepositoryUrl()
    {
        if (!FreeRepositoryUrl.StartsWith("https://", StringComparison.Ordinal) || !FreeRepositoryUrl.Contains("{0}", StringComparison.Ordinal) || FreeRepositoryUrl.Contains('@', StringComparison.Ordinal) || FreeRepositoryUrl.Any(char.IsWhiteSpace) || FreeRepositoryUrl.IndexOfAny(['\'', '"', '`', '$', ';', '&', '|']) >= 0)
        {
            throw new InvalidOperationException("MissionRunner:Repair:FreeRepositoryUrl must be a plain https address with {0} for the repository and no credential.");
        }
    }

    // Checked only when configured: the free agent has a plain image name, a number of turns and a time in range, and the files that it names
    private void ValidateFree()
    {
        if (!IsFreeConfigured)
        {
            return;
        }
        if (!System.Text.RegularExpressions.Regex.IsMatch(FreeImage, "^[a-z0-9][a-z0-9._/-]{0,80}$", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(250))
            || !System.Text.RegularExpressions.Regex.IsMatch(Model, "^[A-Za-z0-9._-]{1,40}$", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(250)))
        {
            throw new InvalidOperationException("MissionRunner:Repair: the free agent's image and the model must be plain names.");
        }
        if (JournalMcpUrl is { Length: > 0 } && (!Uri.TryCreate(JournalMcpUrl, UriKind.Absolute, out var journal) || journal.Scheme != Uri.UriSchemeHttps || journal.UserInfo.Length > 0 || JournalMcpUrl.Any(char.IsWhiteSpace) || JournalMcpUrl.IndexOfAny(['\'', '"', '`', '$', ';', '&', '|']) >= 0
            || JournalKeyFile is not { Length: > 0 } || !File.Exists(JournalKeyFile)))
        {
            throw new InvalidOperationException("MissionRunner:Repair:JournalMcpUrl must be a plain https address with no credential, and JournalKeyFile must name an existing file.");
        }
        if (FreeMaxTurns is < 1 or > 1000 || FreeTimeoutMinutes is < 1 or > 600 || FreeCredentialRenewMinutes is < 5 or > 50 || !File.Exists(FreeDockerfileFile) || !File.Exists(TokenFile))
        {
            throw new InvalidOperationException("MissionRunner:Repair: the free agent's turns (1 to 1000), time (1 to 600 minutes) and renewal of its credential (5 to 50 minutes) must be in range, and its Dockerfile and the token file must exist.");
        }
    }
}
