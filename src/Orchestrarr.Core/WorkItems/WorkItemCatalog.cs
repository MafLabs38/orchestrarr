using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Orchestrarr.Core.Fleet;
using Orchestrarr.Core.Forge;

namespace Orchestrarr.Core.WorkItems;

/// <summary>Settings of the catalog (<c>WorkItems</c> section).</summary>
public sealed class WorkItemCatalogOptions
{
    public const string SectionName = "WorkItems";

    /// <summary>How long a read, good or failed, is kept before the source is read again.</summary>
    public TimeSpan CacheDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The shortest time between two reads when the operator asks for a refresh: it protects the source.</summary>
    public TimeSpan MinRefreshInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>A read answers at once; it waits at most this long for the pull requests, which are still being read when it is exceeded.</summary>
    public TimeSpan ForgeFirstWait { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>The time allowed to read the pull requests of the whole fleet; what is not read by then has timed out.</summary>
    public TimeSpan ForgeTimeBudget { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How many repositories are read from the forge at the same time: the rate limit is shared. With a source that reads several at once, how many batches.</summary>
    public int ForgeParallelism { get; set; } = 4;

    /// <summary>How many repositories one batch reads, with a source that reads several at once (ADR 0060); the source may cap it at what one query of its own holds (GitHub: ten).</summary>
    public int ForgeBatchSize { get; set; } = 10;

    /// <summary>How long the events of the forge about repositories are gathered before those repositories are read again: they come in bursts (the suites of a push, the pull requests of a bot).</summary>
    public TimeSpan EventGathering { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// The work items as of the last read of the source. <c>Error</c>: why the last read failed. <c>Stale</c>: it failed and the items come
/// from an earlier read.
/// </summary>
public sealed record WorkItemReport(
    DateTimeOffset? ReadAt, string SourceKind, IReadOnlyList<WorkItem> Items, SourceError? Error, bool Stale, IReadOnlyList<ApplicationInfo>? Applications = null, DateTimeOffset? ObservedAt = null);

/// <summary>
/// Reads the source of findings and builds the work items. A failed read is kept like a good one for the cache duration, so that a source
/// that is down is not asked again by every request. The pull requests are read from the forge after the report is built, in the background,
/// never under the lock: a slow forge cannot hold up what Portarr already says.
/// </summary>
public sealed class WorkItemCatalog : IDisposable
{
    private readonly IFleetSource _source;
    private readonly IPullRequestSource _forge;
    private readonly TimeProvider _time;
    private readonly WorkItemCatalogOptions _options;
    private readonly ILogger<WorkItemCatalog> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentDictionary<string, PullRequestsRead> _lastGood = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _state = new();
    private volatile WorkItemReport? _last;
    private DateTimeOffset _lastAttempt;
    private Task _enrichment = Task.CompletedTask;

    // A read of the fleet while the pull requests are still being read joins that reading instead of throwing it away; one more reading is made after it, with a refresh if one was asked
    // The one more reading asked while a reading goes on (under the state lock)
    private readonly PendingRead _pending = new();
    private bool _enriching;


    // When the read that each repository shows started: an older read that ends later never replaces a newer one (a slow poll after the read of an event)
    private readonly Dictionary<string, DateTimeOffset> _shownSince = new(StringComparer.OrdinalIgnoreCase);

    // The repositories that the forge said changed, gathered before they are read again (ADR 0060)
    private readonly HashSet<string> _changed = new(StringComparer.OrdinalIgnoreCase);
    private bool _gathering;

    public WorkItemCatalog(IFleetSource source, IPullRequestSource forge, TimeProvider time, WorkItemCatalogOptions options, ILogger<WorkItemCatalog> logger)
    {
        _source = source;
        _forge = forge;
        _time = time;
        _options = options;
        _logger = logger;
    }

    public string SourceKind => _source.Kind;

    public bool SourceConfigured => _source.Configured;

    public string ForgeKind => _forge.Kind;

    public bool ForgeConfigured => _forge.Configured;

    /// <summary>The web site of the forge, for the links of the bell (ADR 0090).</summary>
    public Uri? ForgeWebUrl => _forge.WebUrl;

    /// <summary>Completes when the pull requests of the last read are all read or failed. For tests.</summary>
    internal Task EnrichmentIdle => _enrichment;

    /// <summary>Raised when the table has new things to show: a read of the fleet, a pull request list that arrived or timed out. The handler must not wait.</summary>
    public event Action? Changed;

    /// <summary>What was read last, without reading anything: null before the first read. The status page uses it.</summary>
    public WorkItemReport? Peek() => _last;

    public async Task<WorkItemReport> GetAsync(bool refresh, CancellationToken cancellationToken)
    {
        Task enrichment;
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var now = _time.GetUtcNow();
            var keep = refresh ? _options.MinRefreshInterval : _options.CacheDuration;
            if (_last is { } kept && now - _lastAttempt < keep)
            {
                return kept;
            }

            _lastAttempt = now;
            try
            {
                var fleet = await _source.ReadAsync(cancellationToken);
                var items = WithForgeState(WorkItemBuilder.Build(fleet));
                lock (_state)
                {
                    _last = new WorkItemReport(fleet.ReadAt, _source.Kind, items, Error: null, Stale: false, fleet.Applications, fleet.ObservedAt ?? fleet.ReadAt);
                    _enrichment = StartEnrichment(items, refresh);
                    enrichment = _enrichment;
                }

                // Told outside the lock: a listener is foreign code
                Changed?.Invoke();
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Reading the {Kind} source failed", _source.Kind);
                var error = SourceErrors.From(ex);

                // Keep what was read before: a source that is down must not empty the screen
                lock (_state)
                {
                    _last = _last is null
                        ? new WorkItemReport(null, _source.Kind, [], error, Stale: false)
                        : _last with { Error = error, Stale = true };
                    return _last;
                }
            }
        }
        finally
        {
            _lock.Release();
        }

        // A fast forge shows its pull requests at once; a slow one never holds the request
        if (!enrichment.IsCompleted)
        {
            await Task.WhenAny(enrichment, Task.Delay(_options.ForgeFirstWait, _time, cancellationToken));
        }

        return _last;
    }

    /// <summary>
    /// The forge said that a repository changed (an event, ADR 0060): its pull requests are read again, with the other repositories that the forge named meanwhile, and the screens are told. A repository the
    /// table does not show is not read. Returns at once.
    /// </summary>
    public void RepositoryChanged(string repository)
    {
        if (!_forge.Configured)
        {
            return;
        }
        lock (_state)
        {
            if (_last is null || !_last.Items.Any(item => WaitsForPullRequests(item) && string.Equals(item.RepositoryFullName, repository, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }
            _changed.Add(repository);
            if (_gathering)
            {
                return;
            }
            _gathering = true;
        }
        // Started whatever happens: its end is what lets go of the gathering (it watches the shutdown itself)
        _ = Task.Run(ReadChangedAsync, CancellationToken.None);
    }

    // Read with a refresh, through the same path as the polls: when a reading goes on, the repositories named are read just after it (never beside it, never twice at once), else they are read now. A fault is logged
    private async Task ReadChangedAsync()
    {
        try
        {
            await Task.Delay(_options.EventGathering, _time, _shutdown.Token);
            List<string> repositories;
            lock (_state)
            {
                repositories = [.. _changed];
                _changed.Clear();
                _gathering = false;
                if (_enriching)
                {
                    _pending.AskOnly(repositories);
                    return;
                }
                _enriching = true;
                _enrichment = Task.Run(() => EnrichThenAgainAsync(repositories, refresh: true), CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // Shutting down
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Reading again the repositories that the forge named failed");
            lock (_state)
            {
                _changed.Clear();
                _gathering = false;
            }
        }
    }

    public async Task<WorkItem?> FindAsync(string id, CancellationToken cancellationToken)
    {
        var report = await GetAsync(refresh: false, cancellationToken);
        return report.Items.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _shutdown.Dispose();
        _lock.Dispose();
    }

    private static bool WaitsForPullRequests(WorkItem item) =>
        item.RepositoryFullName is not null && item.Findings.Any(f => f.Kind == FindingKind.OpenDependencyPullRequests);

    // The state of the pull requests of each work item as soon as the report exists: not connected, what was last read, or pending
    private IReadOnlyList<WorkItem> WithForgeState(IReadOnlyList<WorkItem> items)
    {
        return [.. items.Select(item =>
        {
            if (!WaitsForPullRequests(item))
            {
                return item;
            }

            if (!_forge.Configured)
            {
                return item with { PullRequests = PullRequestsRead.NotConnected };
            }

            return item with { PullRequests = _lastGood.TryGetValue(item.RepositoryFullName!, out var previous) ? previous : PullRequestsRead.Pending };
        })];
    }

    // Called under the state lock. A reading still going on is joined: under load, a refresh that started it over each time would never let it finish (seen in the rehearsal of the lab, 2026-11-29)
    private Task StartEnrichment(IReadOnlyList<WorkItem> items, bool refresh)
    {
        if (!_forge.Configured)
        {
            return Task.CompletedTask;
        }

        if (_enriching)
        {
            _pending.AskAll(refresh);
            return _enrichment;
        }

        var repositories = items.Where(WaitsForPullRequests).Select(i => i.RepositoryFullName!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (repositories.Count == 0)
        {
            return Task.CompletedTask;
        }

        _enriching = true;
        // Started whatever happens: its end is what lets go of the flag (the reading itself watches the shutdown)
        return Task.Run(() => EnrichThenAgainAsync(repositories, refresh), CancellationToken.None);
    }

    // The reading, then the one more that a read of the fleet asked for while it was going on, on the items as they are then. The flag is cleared under the same lock as it is read: an ask is never lost
    private async Task EnrichThenAgainAsync(IReadOnlyList<string> repositories, bool refresh)
    {
        var ended = false;
        try
        {
            while (repositories.Count > 0)
            {
                await EnrichAsync(repositories, refresh);
                lock (_state)
                {
                    if (_last is null || _shutdown.IsCancellationRequested || !_pending.Take(out refresh, out var only))
                    {
                        _pending.Clear();
                        _enriching = false;
                        ended = true;
                        return;
                    }
                    repositories = [.. _last.Items.Where(WaitsForPullRequests).Select(i => i.RepositoryFullName!).Where(repository => only is null || only.Contains(repository)).Distinct(StringComparer.OrdinalIgnoreCase)];
                }
            }
        }
        finally
        {
            // A reading that ended on a fault leaves nothing it was asked behind; one that ended well already let go under the lock, and a new reading may have started since: its flags are its own
            if (!ended)
            {
                lock (_state)
                {
                    _enriching = false;
                    _pending.Clear();
                }
            }
        }
    }

    private async Task EnrichAsync(IReadOnlyList<string> repositories, bool refresh)
    {
        try
        {
            using var budget = new CancellationTokenSource(_options.ForgeTimeBudget, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, budget.Token);
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _options.ForgeParallelism), CancellationToken = linked.Token };
            // A source that reads several repositories at once is given them by batches, each repository applied as its answer comes (ADR 0060)
            if (_forge is IPullRequestBatchSource batch)
            {
                await Parallel.ForEachAsync(repositories.Chunk(Math.Max(1, _options.ForgeBatchSize)), parallel, async (chunk, token) =>
                {
                    var started = _time.GetUtcNow();
                    foreach (var (repository, read) in await ReadManyAsync(batch, chunk, refresh, token))
                    {
                        Apply(repository, read, started);
                    }
                });
                return;
            }
            await Parallel.ForEachAsync(repositories, parallel, async (repository, token) =>
            {
                var started = _time.GetUtcNow();
                Apply(repository, await ReadAsync(repository, refresh, token), started);
            });
        }
        catch (OperationCanceledException exception) when (!_shutdown.IsCancellationRequested)
        {
            // The time budget is spent: what is still pending did not answer in time
            _logger.LogWarning(exception, "Reading the pull requests of the fleet from the {Kind} forge exceeded its time budget", _forge.Kind);
            ApplyTimeout(repositories);
        }
        catch (OperationCanceledException)
        {
            // Shutting down
        }
    }

    // A batch that fails as a whole (a rate limit, the network) fails each of its repositories, with what was last read of each
    private async Task<IReadOnlyList<(string Repository, PullRequestsRead Read)>> ReadManyAsync(IPullRequestBatchSource batch, string[] repositories, bool refresh, CancellationToken cancellationToken)
    {
        try
        {
            var read = await batch.ListManyAsync(repositories, refresh, cancellationToken);
            return [.. repositories.Select(repository => (repository, Remembered(repository, read.TryGetValue(repository, out var one) ? one : MissingFrom(repository))))];
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Reading the pull requests of {Count} repositories from the {Kind} forge failed", repositories.Length, _forge.Kind);
            var error = SourceErrors.From(ex);
            return [.. repositories.Select(repository => (repository, PullRequestsRead.Failure(error, _lastGood.TryGetValue(repository, out var previous) ? previous : null)))];
        }
    }

    // A repository that a batch's answer does not hold keeps what was read of it last, as a failure of the whole batch does
    private PullRequestsRead MissingFrom(string repository)
    {
        _lastGood.TryGetValue(repository, out var previous);
        return PullRequestsRead.Failure(SourceError.InvalidResponse, previous);
    }

    private PullRequestsRead Remembered(string repository, PullRequestsRead read)
    {
        if (read.Status == PullRequestsStatus.Read)
        {
            _lastGood[repository] = read;
        }
        return read;
    }

    private async Task<PullRequestsRead> ReadAsync(string repository, bool refresh, CancellationToken cancellationToken)
    {
        try
        {
            var read = PullRequestsRead.Of(await _forge.ListDependencyPullRequestsAsync(repository, refresh, cancellationToken));
            _lastGood[repository] = read;
            return read;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Reading the pull requests of {Repository} from the {Kind} forge failed", Sanitize(repository), _forge.Kind);
            _lastGood.TryGetValue(repository, out var previous);
            return PullRequestsRead.Failure(SourceErrors.From(ex), previous);
        }
    }

    // Applied to the items as they are now: a read of the fleet that came meanwhile keeps the rows of the same repositories
    private void Apply(string repository, PullRequestsRead read, DateTimeOffset started)
    {
        lock (_state)
        {
            if (_last is null || (_shownSince.TryGetValue(repository, out var shown) && started < shown))
            {
                return;
            }
            _shownSince[repository] = started;

            _last = _last with
            {
                Items = [.. _last.Items.Select(item =>
                    WaitsForPullRequests(item) && string.Equals(item.RepositoryFullName, repository, StringComparison.OrdinalIgnoreCase) ? item with { PullRequests = read } : item)],
            };
        }

        Changed?.Invoke();
    }

    // Only the rows of the repositories of this reading: another reading (an event's, one more after a refresh) may still be going on for the others
    private void ApplyTimeout(IReadOnlyList<string> repositories)
    {
        lock (_state)
        {
            if (_last is null)
            {
                return;
            }

            _last = _last with
            {
                Items = [.. _last.Items.Select(item =>
                {
                    if (item.PullRequests.Status != PullRequestsStatus.Pending || !repositories.Contains(item.RepositoryFullName, StringComparer.OrdinalIgnoreCase))
                    {
                        return item;
                    }

                    _lastGood.TryGetValue(item.RepositoryFullName!, out var previous);
                    return item with { PullRequests = PullRequestsRead.Failure(SourceError.Timeout, previous) };
                })],
            };
        }

        // The rows that were waiting say so now: the screens are told, not left to the next poll
        Changed?.Invoke();
    }

    // A repository name comes from another system: it goes into the log without anything that could forge a line
    private static string Sanitize(string value)
    {
        var clean = new string([.. value.Where(c => !char.IsControl(c))]);
        return clean.Length > 120 ? clean[..120] : clean;
    }

    /// <summary>
    /// The one more reading that is asked while a reading goes on: every repository (a read of the fleet asked it), or only the repositories that the forge named; a refresh if any ask was one. Used under the state lock.
    /// </summary>
    private sealed class PendingRead
    {
        private bool _asked;
        private bool _refresh;
        private HashSet<string>? _only;

        // A read of the fleet: every repository, whatever was asked before
        public void AskAll(bool refresh)
        {
            _asked = true;
            _refresh |= refresh;
            _only = null;
        }

        // An event: its repositories, unless every repository is already asked
        public void AskOnly(IEnumerable<string> repositories)
        {
            if (!_asked || _only is not null)
            {
                _only ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _only.UnionWith(repositories);
            }
            _asked = true;
            _refresh = true;
        }

        // What was asked, and nothing left behind; false when nothing was asked
        public bool Take(out bool refresh, out IReadOnlySet<string>? only)
        {
            refresh = _refresh;
            only = _only;
            var asked = _asked;
            Clear();
            return asked;
        }

        public void Clear()
        {
            _asked = false;
            _refresh = false;
            _only = null;
        }
    }
}
