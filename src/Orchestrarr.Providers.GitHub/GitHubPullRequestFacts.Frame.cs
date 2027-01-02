using System.Collections.Concurrent;
using System.Text.Json;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Providers.GitHub;

/// <summary>
/// The frame of the merge in a repository, read now from GitHub (ADR 0063): the default branch and its head, the settings of its workflows (the rights of the default token, whether Actions may approve pull requests) and the
/// workflows of that head. What cannot be read is unknown, never a guess; the workflows are read by the commit of their content, so a head that did not change them costs no more than the listing.
/// </summary>
public sealed partial class GitHubPullRequestFacts : IRepositoryFrames
{
    // A repository has a few workflows: far more than that is not read (the frame is then unknown)
    private const int MaxWorkflows = 50;

    // A workflow is a few kilobytes: a far larger file is not read (the frame is then unknown)
    private const long MaxWorkflowBytes = 512 * 1024;

    // The text of a workflow by the id of its content (a blob never changes): bounded in number and in size, cleared when it is full
    private const int MaxBlobs = 500;

    private const long MaxCachedCharacters = 8 * 1024 * 1024;

    private long _cachedCharacters;

    private readonly ConcurrentDictionary<string, string> _blobs = new(StringComparer.Ordinal);

    public async Task<RepositoryFrame> ReadAsync(string repository, bool mergeDeclaredNotToDeploy, bool releasedByBranch, string? changeHead, CancellationToken cancellationToken)
    {
        if (!RepositoryName().IsMatch(repository))
        {
            return RepositoryFrame.Unknown("the repository's name is not one the forge knows");
        }
        try
        {
            if (await HeadAsync(repository, cancellationToken) is not { } head)
            {
                return RepositoryFrame.Unknown("the default branch of the repository could not be read");
            }
            var settings = await SettingsAsync(repository, cancellationToken);
            var based = await WorkflowsAsync(repository, head.HeadSha, absentIsNone: true, cancellationToken);
            var frame = RepositoryFrame.Judge(head.Branch, settings, based, mergeDeclaredNotToDeploy, releasedByBranch: releasedByBranch, ownRunnersAccepted: _ownRunnersAccepted);
            // The change's own workflows run on its branch and come in with its merge: judged as well, the stricter answer kept
            if (changeHead is null || string.Equals(changeHead, head.HeadSha, StringComparison.Ordinal))
            {
                return frame;
            }
            // The forge answers "not found" for a commit it does not know as well as for a folder that is not there: at the change's head it means no workflow only when the base has none either
            if (!Sha().IsMatch(changeHead) || await WorkflowsAsync(repository, changeHead, absentIsNone: based is { Count: 0 }, cancellationToken) is not { } change)
            {
                return frame.Worse(RepositoryFrame.Unknown("the workflows of the change could not be read"));
            }
            return frame.Worse(RepositoryFrame.Judge(head.Branch, settings, change, mergeDeclaredNotToDeploy, ofTheChange: true, releasedByBranch: releasedByBranch, ownRunnersAccepted: _ownRunnersAccepted));
        }
        catch (Exception failure) when (failure is HttpRequestException || (failure is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return RepositoryFrame.Unread("the forge did not answer");
        }
        catch (Exception failure) when (failure is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return RepositoryFrame.Unknown("the answer of the forge could not be read");
        }
    }

    private async Task<ActionsSettings?> SettingsAsync(string repository, CancellationToken cancellationToken)
    {
        using var settings = await GetAsync($"repos/{repository}/actions/permissions/workflow", cancellationToken);
        return settings is not null && settings.RootElement.TryGetProperty("default_workflow_permissions", out var token) && token.GetString() is { } rights
            && settings.RootElement.TryGetProperty("can_approve_pull_request_reviews", out var approve) && approve.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? new ActionsSettings(string.Equals(rights, "read", StringComparison.Ordinal), approve.GetBoolean())
            : null;
    }

    // The workflows of the commit: none when the folder is not there and that is taken as an answer, null when they could not all be read
    private async Task<IReadOnlyList<WorkflowFile>?> WorkflowsAsync(string repository, string sha, bool absentIsNone, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(new Uri($"repos/{repository}/contents/.github/workflows?ref={sha}", UriKind.Relative), cancellationToken);
        ThrowIfNoAnswer(response);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return absentIsNone ? [] : null;
        }
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }
        using var listing = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        if (listing.RootElement.ValueKind != JsonValueKind.Array || listing.RootElement.GetArrayLength() > MaxWorkflows)
        {
            return null;
        }
        var found = new List<WorkflowFile>();
        foreach (var entry in listing.RootElement.EnumerateArray())
        {
            var path = entry.GetProperty("path").GetString() ?? string.Empty;
            if (!WorkflowStructure.IsWorkflow(path))
            {
                continue;
            }
            // One workflow that cannot be read leaves the whole reading unknown: what cannot be read cannot be judged
            if (await PlainFileAsync(repository, entry, cancellationToken) is not { } text)
            {
                return null;
            }
            found.Add(new WorkflowFile(path, text));
        }
        await AddActionsAsync(found, repository, sha, cancellationToken);
        return found;
    }

    // The actions of the repository that the workflows use, and those that these use in turn. One that cannot be read is left out: the judgement then says that what it can do is not known
    private async Task AddActionsAsync(List<WorkflowFile> found, string repository, string sha, CancellationToken cancellationToken)
    {
        var asked = new HashSet<string>(StringComparer.Ordinal);
        var waiting = new Queue<string>(found.SelectMany(workflow => WorkflowStructure.LocalActions(workflow.Text)));
        while (waiting.TryDequeue(out var folder) && asked.Count < MaxWorkflows)
        {
            if (!asked.Add(folder))
            {
                continue;
            }
            // A workflow may be named as an action (`uses: ./.github/workflows` with an action.yml there): it is read already
            foreach (var path in WorkflowStructure.ActionFiles(folder).Where(path => !WorkflowStructure.IsWorkflow(path)))
            {
                if (await FileAsync(repository, path, sha, cancellationToken) is { } text)
                {
                    found.Add(new WorkflowFile(path, text));
                    foreach (var next in WorkflowStructure.LocalActions(text))
                    {
                        waiting.Enqueue(next);
                    }
                    break;
                }
            }
        }
    }

    // The text of a file of the commit, or null when it is not there or is not a plain file of a workflow's size
    private async Task<string?> FileAsync(string repository, string path, string sha, CancellationToken cancellationToken)
    {
        using var file = await GetAsync($"repos/{repository}/contents/{path}?ref={sha}", cancellationToken);
        return file is not null && file.RootElement.ValueKind == JsonValueKind.Object ? await PlainFileAsync(repository, file.RootElement, cancellationToken) : null;
    }

    // The text of an entry of the forge, or null: it is not a plain file (a link, a submodule), or it is larger than any workflow
    private async Task<string?> PlainFileAsync(string repository, JsonElement entry, CancellationToken cancellationToken) =>
        string.Equals(entry.GetProperty("type").GetString(), "file", StringComparison.Ordinal)
        && !(entry.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) && bytes > MaxWorkflowBytes)
        && entry.GetProperty("sha").GetString() is { } blob && Sha().IsMatch(blob)
            ? await BlobAsync(repository, blob, cancellationToken)
            : null;

    private async Task<string?> BlobAsync(string repository, string blob, CancellationToken cancellationToken)
    {
        if (_blobs.TryGetValue(blob, out var known))
        {
            return known;
        }
        using var content = await GetAsync($"repos/{repository}/git/blobs/{blob}", cancellationToken);
        if (content is null || !content.RootElement.TryGetProperty("encoding", out var encoding) || encoding.GetString() != "base64" || content.RootElement.GetProperty("content").GetString() is not { } encoded)
        {
            return null;
        }
        var text = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded.Replace("\n", string.Empty, StringComparison.Ordinal)));
        if (_blobs.Count >= MaxBlobs || Interlocked.Read(ref _cachedCharacters) + text.Length > MaxCachedCharacters)
        {
            _blobs.Clear();
            Interlocked.Exchange(ref _cachedCharacters, 0);
        }
        if (_blobs.TryAdd(blob, text))
        {
            Interlocked.Add(ref _cachedCharacters, text.Length);
        }
        return text;
    }
}
