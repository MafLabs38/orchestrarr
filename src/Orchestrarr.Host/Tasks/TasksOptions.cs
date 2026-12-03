using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Orchestrarr.Core.Tasks;
using Orchestrarr.Host.Approvals;
using Orchestrarr.Host.Storage;

namespace Orchestrarr.Host.Tasks;

/// <summary>A token that one runner presents. It is a secret: it comes from the environment or a secret file, never from a committed setting.</summary>
public sealed class RunnerTokenOptions
{
    public string Name { get; set; } = string.Empty;

    public string Token { get; set; } = string.Empty;
}

/// <summary>What the host reads about the tasks and the runners (ADR 0017).</summary>
public sealed partial class TasksOptions
{
    public const string SectionName = "Tasks";

    /// <summary>
    /// Whether approving needs the code of the second factor, which the runner checks. Unset: yes. Only the tests of the control plane
    /// alone, which have no runner behind them, turn it off.
    /// </summary>
    public bool? RequireSecondFactor { get; set; }

    /// <summary>The runners that may ask for work, each with a token of its own. None: the routes of the runner are not there.</summary>
    public List<RunnerTokenOptions> Runners { get; set; } = [];

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$", RegexOptions.None, matchTimeoutMilliseconds: 200)]
    private static partial Regex NameShape();

    /// <summary>Checked when the host starts: a token that is too short, or two runners with one name, stops the host.</summary>
    public TasksSettings Validate()
    {
        var credentials = new List<RunnerCredential>();
        foreach (var runner in Runners)
        {
            if (!NameShape().IsMatch(runner.Name) || credentials.Exists(known => known.Name == runner.Name))
            {
                throw new InvalidOperationException("Tasks:Runners: each runner needs a distinct name (letters, digits and . _ -).");
            }
            if (runner.Token.Length < 32)
            {
                throw new InvalidOperationException($"Tasks:Runners:{runner.Name}: the token must be at least 32 characters (openssl rand -hex 32).");
            }
            credentials.Add(new RunnerCredential(runner.Name, SHA256.HashData(Encoding.UTF8.GetBytes(runner.Token))));
        }

        return new TasksSettings(
            new TaskOptions { RequireSecondFactor = RequireSecondFactor ?? true },
            credentials);
    }
}

public sealed record RunnerCredential(string Name, byte[] TokenHash);

/// <summary>The settings once checked.</summary>
public sealed record TasksSettings(TaskOptions Options, IReadOnlyList<RunnerCredential> Runners);
