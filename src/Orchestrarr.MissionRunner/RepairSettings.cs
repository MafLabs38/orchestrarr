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

    public bool IsFreeConfigured => !string.IsNullOrWhiteSpace(FreeDockerfileFile) && !string.IsNullOrWhiteSpace(TokenFile);

    /// <summary>The values that go into a script or a command line are checked here, so that a setting cannot carry anything but a name.</summary>
    public void Validate()
    {
        ValidateFree();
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
        if (!FreeRepositoryUrl.StartsWith("https://", StringComparison.Ordinal) || !FreeRepositoryUrl.Contains("{0}", StringComparison.Ordinal) || FreeRepositoryUrl.Contains('@', StringComparison.Ordinal) || FreeRepositoryUrl.Any(char.IsWhiteSpace) || FreeRepositoryUrl.IndexOfAny(['\'', '"', '`', '$', ';', '&', '|']) >= 0)
        {
            throw new InvalidOperationException("MissionRunner:Repair:FreeRepositoryUrl must be a plain https address with {0} for the repository and no credential.");
        }
        if (FreeMaxTurns is < 1 or > 1000 || FreeTimeoutMinutes is < 1 or > 600 || FreeCredentialRenewMinutes is < 5 or > 50 || !File.Exists(FreeDockerfileFile) || !File.Exists(TokenFile))
        {
            throw new InvalidOperationException("MissionRunner:Repair: the free agent's turns (1 to 1000), time (1 to 600 minutes) and renewal of its credential (5 to 50 minutes) must be in range, and its Dockerfile and the token file must exist.");
        }
    }
}
