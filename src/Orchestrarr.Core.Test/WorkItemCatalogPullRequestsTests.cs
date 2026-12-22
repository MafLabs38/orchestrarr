using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Orchestrarr.Core.Fleet;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.WorkItems;
using static Orchestrarr.Core.Test.FleetBuilders;

namespace Orchestrarr.Core.Test;

public sealed class WorkItemCatalogPullRequestsTests : IDisposable
{
    private readonly FakeTimeProvider _time = new(Now);
    private readonly IFleetSource _source = Substitute.For<IFleetSource>();
    private readonly IPullRequestSource _forge = Substitute.For<IPullRequestSource>();
    private readonly WorkItemCatalogOptions _options = new() { ForgeParallelism = 2 };
    private WorkItemCatalog? _catalog;

    private static PullRequestInfo PullRequest(int number) => new(
        number, $"Bump a from 1.0.0 to 2.0.0 ({number})", new Uri($"https://forge.example/o/r/pull/{number}"), "bot", "bot/a", false,
        ChecksState.Passing, MergeState.Clean, [], [new DependencyChange("a", "1.0.0", "2.0.0", UpdateKind.Major)], Now, new string('a', 40));

    private static PullRequestList One(int number) => new([PullRequest(number)], Truncated: false);

    private WorkItemCatalog Catalog(params RepositoryState[] repositories) => Catalog(Snapshot(repositories));

    private WorkItemCatalog Catalog(FleetSnapshot fleet, bool forgeConfigured = true)
    {
        _source.Kind.Returns("test");
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(fleet));
        _forge.Configured.Returns(forgeConfigured);
        _forge.Kind.Returns("fake");
        _catalog = new WorkItemCatalog(_source, _forge, _time, _options, NullLogger<WorkItemCatalog>.Instance);
        return _catalog;
    }

    private void Serve(string repository, PullRequestList list) =>
        _forge.ListDependencyPullRequestsAsync(repository, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(list);

    private void Fail(string repository, Exception exception) =>
        _forge.ListDependencyPullRequestsAsync(repository, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ => Task.FromException<PullRequestList>(exception));

    public void Dispose() => _catalog?.Dispose();

    // A read that waits on the test's clock is let go by moving the clock until it is done, never once on a guess (a busy machine may register the wait late)
    private async Task<T> Settled<T>(Task<T> task, TimeSpan step)
    {
        for (var i = 0; i < 400 && !task.IsCompleted; i++)
        {
            _time.Advance(step);
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        return await task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_work_item_with_pull_requests_waiting_gets_them_from_the_forge()
    {
        Serve("example/app", new PullRequestList([PullRequest(1), PullRequest(2)], Truncated: false));

        var report = await Catalog(Repository(pullRequests: 2)).GetAsync(refresh: false, CancellationToken.None);

        var read = report.Items.Should().ContainSingle().Which.PullRequests;
        read.Status.Should().Be(PullRequestsStatus.Read);
        read.Items.Select(p => p.Number).Should().Equal(1, 2);
        read.Truncated.Should().BeFalse();
    }

    [Fact]
    public async Task A_truncated_read_says_so()
    {
        Serve("example/app", new PullRequestList([PullRequest(1)], Truncated: true));

        var report = await Catalog(Repository(pullRequests: 41)).GetAsync(refresh: false, CancellationToken.None);

        report.Items.Single().PullRequests.Truncated.Should().BeTrue();
    }

    [Fact]
    public async Task The_forge_is_only_asked_about_work_items_that_wait_for_pull_requests()
    {
        Serve("example/b", One(1));

        var report = await Catalog(Repository("example/a", secrets: 1), Repository("example/b", pullRequests: 1)).GetAsync(refresh: false, CancellationToken.None);

        await _forge.DidNotReceive().ListDependencyPullRequestsAsync("example/a", Arg.Any<bool>(), Arg.Any<CancellationToken>());
        report.Items.Single(i => i.Title == "example/a").PullRequests.Status.Should().Be(PullRequestsStatus.NotNeeded);
        report.Items.Single(i => i.Title == "example/b").PullRequests.Status.Should().Be(PullRequestsStatus.Read);
    }

    [Fact]
    public async Task A_third_party_image_is_not_looked_up_in_the_forge()
    {
        var catalog = Catalog(Snapshot(images: [Image("grafana/grafana:11", placements: Place("a"))]));

        var report = await catalog.GetAsync(refresh: false, CancellationToken.None);

        await _forge.DidNotReceive().ListDependencyPullRequestsAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        report.Items.Single().PullRequests.Status.Should().Be(PullRequestsStatus.NotNeeded);
    }

    [Fact]
    public async Task Without_a_forge_the_pull_requests_are_not_connected_and_nothing_is_asked()
    {
        var catalog = Catalog(Snapshot([Repository(pullRequests: 3)]), forgeConfigured: false);

        var report = await catalog.GetAsync(refresh: false, CancellationToken.None);

        report.Items.Single().PullRequests.Status.Should().Be(PullRequestsStatus.NotConnected);
        await _forge.DidNotReceive().ListDependencyPullRequestsAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        catalog.ForgeConfigured.Should().BeFalse();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, SourceError.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests, SourceError.RateLimited)]
    [InlineData(HttpStatusCode.InternalServerError, SourceError.Unreachable)]
    public async Task A_forge_that_fails_for_one_repository_says_so_on_that_work_item_only(HttpStatusCode status, SourceError expected)
    {
        Fail("example/a", new HttpRequestException("secret detail", null, status));
        Serve("example/b", One(7));

        var report = await Catalog(Repository("example/a", pullRequests: 1), Repository("example/b", pullRequests: 1)).GetAsync(refresh: false, CancellationToken.None);

        report.Error.Should().BeNull();
        var failed = report.Items.Single(i => i.Title == "example/a").PullRequests;
        failed.Status.Should().Be(PullRequestsStatus.Failed);
        failed.Error.Should().Be(expected);
        failed.Items.Should().BeEmpty();
        report.Items.Single(i => i.Title == "example/b").PullRequests.Status.Should().Be(PullRequestsStatus.Read);
    }

    [Fact]
    public async Task A_rate_limit_of_the_forge_has_its_own_code()
    {
        Fail("example/app", new ForgeRateLimitedException(HttpStatusCode.Forbidden, TimeSpan.FromMinutes(1)));

        var report = await Catalog(Repository(pullRequests: 1)).GetAsync(refresh: false, CancellationToken.None);

        report.Items.Single().PullRequests.Error.Should().Be(SourceError.RateLimited);
    }

    [Fact]
    public async Task A_timeout_of_the_forge_and_a_bad_repository_name_are_errors_of_that_work_item_not_of_the_report()
    {
        Fail("example/a", new TaskCanceledException());
        Fail("example/b", new ArgumentException("Not a repository name"));

        var report = await Catalog(Repository("example/a", pullRequests: 1), Repository("example/b", pullRequests: 1)).GetAsync(refresh: false, CancellationToken.None);

        report.Error.Should().BeNull();
        report.Items.Single(i => i.Title == "example/a").PullRequests.Error.Should().Be(SourceError.Timeout);
        report.Items.Single(i => i.Title == "example/b").PullRequests.Error.Should().Be(SourceError.Failed);
    }

    [Fact]
    public async Task A_failed_read_after_a_good_one_keeps_the_last_good_list_and_marks_it_stale()
    {
        Serve("example/app", One(1));
        var catalog = Catalog(Repository(pullRequests: 1));
        await catalog.GetAsync(refresh: false, CancellationToken.None);
        _time.Advance(_options.CacheDuration);
        Fail("example/app", new HttpRequestException("down"));

        var report = await catalog.GetAsync(refresh: false, CancellationToken.None);

        var read = report.Items.Single().PullRequests;
        read.Status.Should().Be(PullRequestsStatus.Failed);
        read.Error.Should().Be(SourceError.Unreachable);
        read.Stale.Should().BeTrue();
        read.Items.Select(p => p.Number).Should().Equal(1);
    }

    [Fact]
    public async Task A_refresh_asks_the_forge_to_read_again_and_a_plain_read_does_not()
    {
        Serve("example/app", One(1));
        var catalog = Catalog(Repository(pullRequests: 1));

        await catalog.GetAsync(refresh: false, CancellationToken.None);
        _time.Advance(_options.CacheDuration);
        await catalog.GetAsync(refresh: true, CancellationToken.None);

        await _forge.Received(1).ListDependencyPullRequestsAsync("example/app", false, Arg.Any<CancellationToken>());
        await _forge.Received(1).ListDependencyPullRequestsAsync("example/app", true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_slow_forge_does_not_hold_the_report_which_answers_with_the_pull_requests_pending_then_gets_them()
    {
        var release = new TaskCompletionSource<PullRequestList>();
        _forge.ListDependencyPullRequestsAsync("example/app", Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ => release.Task);
        var catalog = Catalog(Repository(pullRequests: 1));

        var answer = catalog.GetAsync(refresh: false, CancellationToken.None);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        _time.Advance(_options.ForgeFirstWait);
        var report = await answer;

        report.Items.Single().PullRequests.Status.Should().Be(PullRequestsStatus.Pending);
        release.SetResult(One(3));
        await catalog.EnrichmentIdle;
        catalog.Peek()!.Items.Single().PullRequests.Items.Select(p => p.Number).Should().Equal(3);
    }

    [Fact]
    public async Task A_refresh_while_the_pull_requests_are_read_joins_that_reading_and_one_more_reading_follows_it()
    {
        // The fake clock is advanced by the waits below as many times as a busy machine needs: the budget of the reading must not be the thing that ends it (it would, after twenty steps, and a follow-up reading would start by itself)
        _options.ForgeTimeBudget = TimeSpan.FromHours(1);
        var first = new TaskCompletionSource<PullRequestList>();
        var calls = 0;
        _forge.ListDependencyPullRequestsAsync("example/app", Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ => Interlocked.Increment(ref calls) == 1 ? first.Task : Task.FromResult(One(5)));
        var catalog = Catalog(Repository(pullRequests: 1));

        await Settled(catalog.GetAsync(refresh: false, TestContext.Current.CancellationToken), _options.ForgeFirstWait);
        _time.Advance(_options.MinRefreshInterval);
        await Settled(catalog.GetAsync(refresh: true, TestContext.Current.CancellationToken), _options.ForgeFirstWait);

        calls.Should().Be(1, "a refresh while the reading goes on does not start another one beside it nor throw it away");
        first.SetResult(One(3));
        await catalog.EnrichmentIdle;

        calls.Should().Be(2, "one more reading follows, for the refresh that was asked");
        await _forge.Received(1).ListDependencyPullRequestsAsync("example/app", true, Arg.Any<CancellationToken>());
        catalog.Peek()!.Items.Single().PullRequests.Items.Select(p => p.Number).Should().Equal(5);
    }

    [Fact]
    public async Task What_the_forge_has_not_answered_when_the_time_budget_is_spent_has_timed_out()
    {
        _forge.ListDependencyPullRequestsAsync("example/app", Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            return new PullRequestList([], false);
        });
        var catalog = Catalog(Repository(pullRequests: 1));

        var answer = catalog.GetAsync(refresh: false, CancellationToken.None);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        _time.Advance(_options.ForgeTimeBudget);
        await catalog.EnrichmentIdle;
        await answer;

        var read = catalog.Peek()!.Items.Single().PullRequests;
        read.Status.Should().Be(PullRequestsStatus.Failed);
        read.Error.Should().Be(SourceError.Timeout);
    }

    [Fact]
    public async Task Only_a_bounded_number_of_repositories_are_read_from_the_forge_at_once()
    {
        var running = 0;
        var peak = 0;
        _forge.ListDependencyPullRequestsAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);
            await Task.Delay(30);
            Interlocked.Decrement(ref running);
            return new PullRequestList([], false);
        });
        var repositories = Enumerable.Range(1, 8).Select(i => Repository($"example/r{i}", pullRequests: 1)).ToArray();

        await Catalog(repositories).GetAsync(refresh: false, CancellationToken.None);
        await _catalog!.EnrichmentIdle;

        peak.Should().BeInRange(1, _options.ForgeParallelism);
    }

    [Fact]
    public async Task A_source_that_reads_several_repositories_at_once_is_given_them_by_batches_and_a_failed_batch_fails_each_of_them()
    {
        var forge = Substitute.For<IPullRequestSource, IPullRequestBatchSource>();
        forge.Configured.Returns(true);
        forge.Kind.Returns("fake");
        var batches = new List<int>();
        ((IPullRequestBatchSource)forge).ListManyAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var asked = call.Arg<IReadOnlyList<string>>();
            lock (batches)
            {
                batches.Add(asked.Count);
            }
            if (asked.Contains("example/r25"))
            {
                return Task.FromException<IReadOnlyDictionary<string, PullRequestsRead>>(new ForgeRateLimitedException(System.Net.HttpStatusCode.TooManyRequests, null));
            }
            return Task.FromResult<IReadOnlyDictionary<string, PullRequestsRead>>(asked.ToDictionary(repository => repository, _ => PullRequestsRead.Of(One(7)), StringComparer.OrdinalIgnoreCase));
        });
        _source.Kind.Returns("test");
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(Snapshot([.. Enumerable.Range(1, 25).Select(i => Repository($"example/r{i}", pullRequests: 1))])));
        _catalog = new WorkItemCatalog(_source, forge, _time, _options, NullLogger<WorkItemCatalog>.Instance);

        await _catalog.GetAsync(refresh: false, CancellationToken.None);
        await _catalog.EnrichmentIdle;

        batches.Should().BeEquivalentTo([10, 10, 5], "25 repositories are three reads, not twenty-five");
        await forge.DidNotReceiveWithAnyArgs().ListDependencyPullRequestsAsync(default!, default, TestContext.Current.CancellationToken);
        var items = _catalog.Peek()!.Items;
        items.Single(item => item.RepositoryFullName == "example/r1").PullRequests.Items.Select(p => p.Number).Should().Equal(7);
        items.Single(item => item.RepositoryFullName == "example/r25").PullRequests.Error.Should().Be(SourceError.RateLimited, "a batch that fails says so on each of its repositories");
    }

    [Fact]
    public async Task An_event_of_the_forge_reads_again_the_repositories_it_named_gathered_and_never_one_the_table_does_not_show()
    {
        Serve("example/a", One(1));
        Serve("example/b", One(2));
        var catalog = Catalog(Repository("example/a", pullRequests: 1), Repository("example/b", pullRequests: 1));
        await catalog.GetAsync(refresh: false, CancellationToken.None);
        await catalog.EnrichmentIdle;
        Serve("example/a", One(9));
        _forge.ClearReceivedCalls();

        catalog.RepositoryChanged("example/a");
        catalog.RepositoryChanged("example/a");
        catalog.RepositoryChanged("example/unknown");
        // The gathering waits on the test's clock: it is moved until the read of the event is done, never once on a guess
        for (var i = 0; i < 200 && catalog.Peek()!.Items.Single(item => item.RepositoryFullName == "example/a").PullRequests.Items.Single().Number != 9; i++)
        {
            _time.Advance(_options.EventGathering / 4);
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        catalog.Peek()!.Items.Single(item => item.RepositoryFullName == "example/a").PullRequests.Items.Select(p => p.Number).Should().Equal(9);
        await _forge.Received(1).ListDependencyPullRequestsAsync("example/a", true, Arg.Any<CancellationToken>());
        await _forge.DidNotReceive().ListDependencyPullRequestsAsync("example/b", Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await _forge.DidNotReceive().ListDependencyPullRequestsAsync("example/unknown", Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_event_that_comes_while_a_reading_goes_on_reads_its_repository_alone_just_after_that_reading()
    {
        var first = new TaskCompletionSource<PullRequestList>();
        var reads = new System.Collections.Concurrent.ConcurrentQueue<(string Repository, bool Refresh)>();
        _forge.ListDependencyPullRequestsAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            reads.Enqueue((call.ArgAt<string>(0), call.ArgAt<bool>(1)));
            return call.ArgAt<string>(0) == "example/a" && reads.Count(read => read.Repository == "example/a") == 1 ? first.Task : Task.FromResult(One(4));
        });
        var catalog = Catalog(Repository("example/a", pullRequests: 1), Repository("example/b", pullRequests: 1));
        await Settled(catalog.GetAsync(refresh: false, TestContext.Current.CancellationToken), _options.ForgeFirstWait);

        catalog.RepositoryChanged("example/a");
        for (var i = 0; i < 4000 && reads.Count(read => read.Repository == "example/a") < 2; i++)
        {
            _time.Advance(_options.EventGathering / 4);
            await Task.Delay(5, TestContext.Current.CancellationToken);
            if (i == 20)
            {
                first.TrySetResult(One(3));
            }
        }
        await catalog.EnrichmentIdle.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        reads.Where(read => read.Repository == "example/a").Should().HaveCount(2, "the reading that went on, then the event's, never both at once").And.ContainSingle(read => read.Refresh);
        reads.Count(read => read.Repository == "example/b").Should().Be(1, "the event named a alone");
    }

    [Fact]
    public async Task The_catalog_can_be_peeked_without_reading_anything()
    {
        var catalog = Catalog(Repository(pullRequests: 1));

        catalog.Peek().Should().BeNull();
        await _source.DidNotReceive().ReadAsync(Arg.Any<CancellationToken>());

        Serve("example/app", One(1));
        await catalog.GetAsync(refresh: false, CancellationToken.None);
        catalog.Peek().Should().NotBeNull();
    }

    [Fact]
    public async Task A_cancelled_request_is_not_taken_for_a_forge_error()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var catalog = Catalog(Repository(pullRequests: 1));

        var read = () => catalog.GetAsync(refresh: false, cancelled.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        do
        {
            current = Volatile.Read(ref target);
        }
        while (value > current && Interlocked.CompareExchange(ref target, value, current) != current);
    }
}
