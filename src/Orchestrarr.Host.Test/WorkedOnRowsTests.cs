using Orchestrarr.Host.Missions;
using Microsoft.Extensions.DependencyInjection;
using Orchestrarr.Core.Decisions;
using Orchestrarr.Core.Missions;
using Orchestrarr.Core.WorkItems;
using Orchestrarr.Host.Decisions;

namespace Orchestrarr.Host.Test;

public sealed class WorkedOnRowsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 25, 8, 0, 0, TimeSpan.Zero);

    private static ProblemRow Row(string id) =>
        new(id, "repository:o/shop", "o/shop", ProblemKind.ImageUpdate, "nginx:1.14 → 1.28", Severity.Info, 1, null, null, null, null, null, Ceiling.Production, CeilingReason.None, false);

    private static PlanEntry Entry(string rowId) =>
        new(PlanEntryFactory.ProblemIdOf(rowId), "shop", "ImageUpdate", "o", ["o/shop"], World.Release, new MissionBudget(1, 1, 1), new Validation("x"), T0);

    private static ProblemRun Run(string rowId, ProblemState state, DateTimeOffset? endedAt = null) =>
        new(PlanEntryFactory.ProblemIdOf(rowId), "shop", state, T0, Entry(rowId), World.Release, true, new Approval("c", "p", "shop", ["o/shop"], World.Release, new MissionBudget(1, 1, 1), T0, T0.AddHours(1), "x"), EndedAt: endedAt);

    private static ServiceProvider Services(IProblemStore? problems, ProblemQueue? queue = null, Orchestrarr.Host.Missions.ProblemPlanning? planning = null, Orchestrarr.Host.Missions.RepairRegistry? repairs = null)
    {
        var services = new ServiceCollection();
        if (repairs is not null)
        {
            services.AddSingleton(repairs);
        }
        if (planning is not null)
        {
            services.AddSingleton(planning);
        }
        if (problems is not null)
        {
            services.AddSingleton(problems);
        }
        if (queue is not null)
        {
            services.AddSingleton(queue);
        }
        return services.BuildServiceProvider();
    }

    [Fact]
    public void A_row_whose_problem_is_in_progress_or_waits_in_the_line_reads_in_progress_and_the_others_do_not()
    {
        var store = new InMemoryProblemStore();
        store.Save(Run("row-working", ProblemState.InProgress));
        store.Save(Run("row-closed", ProblemState.Closed));
        var queue = new ProblemQueue();
        queue.Enqueue(new QueuedProblem("row-waiting", Entry("row-waiting"), T0));
        using var services = Services(store, queue);

        var rows = ProblemsEndpoints.MarkWorkedOn([Row("row-working"), Row("row-waiting"), Row("row-closed"), Row("row-free")], services);

        rows.Select(row => (row.Id, row.InProgress)).Should().Equal(("row-working", true), ("row-waiting", true), ("row-closed", false), ("row-free", false));
    }

    [Fact]
    public void The_pull_requests_of_a_lot_read_through_the_lot_and_a_member_it_dropped_is_a_decision_to_take_again()
    {
        static ProblemRow Bot(string id, int number) => Row(id) with { Kind = ProblemKind.DependencyUpdate, PullRequest = number, HeadSha = "abc", ParsedChange = "vite 8.3.5 → 8.3.7" };
        var members = new[] { new LotMember("pr:o/shop#12", 12, "abc", "vite 8.3.5 → 8.3.7"), new LotMember("pr:o/shop#13", 13, "abc", "vite 8.3.5 → 8.3.7") };
        var lot = Run("pr:o/shop#12", ProblemState.InProgress);
        var store = new InMemoryProblemStore();
        store.Save(lot with { Entry = lot.Entry with { Members = members } });
        using var services = Services(store);

        var rows = ProblemsEndpoints.MarkWorkedOn([Bot("pr:o/shop#12", 12), Bot("pr:o/shop#13", 13), Bot("pr:o/shop#14", 14)], services);

        rows.Select(row => (row.Id, row.InProgress)).Should().Equal(("pr:o/shop#12", true), ("pr:o/shop#13", true), ("pr:o/shop#14", false));
    }

    [Fact]
    public void A_pull_request_that_its_bot_moved_to_another_version_is_not_carried_by_the_lot_that_carried_the_first_one()
    {
        // The same pull request, rewritten by its bot for the next version: a lot that is stopped and waits for a person does not hold it
        var lot = Run("lot-1", ProblemState.Escalated) with { Entry = Entry("lot-1") with { Members = [new LotMember("pr:o/shop#12", 12, "abc", "vite 8.3.5 → 8.3.7")] } };
        var store = new InMemoryProblemStore();
        store.Save(lot);
        using var services = Services(store);

        var same = Row("pr:o/shop#12") with { Kind = ProblemKind.DependencyUpdate, PullRequest = 12, HeadSha = "abc", ParsedChange = "vite 8.3.5 → 8.3.7" };
        var moved = same with { ParsedChange = "vite 8.3.7 → 8.3.9", HeadSha = "def" };

        ProblemsEndpoints.MarkWorkedOn([same], services).Single().InProgress.Should().BeTrue("an escalated lot waits for a person: the decision taken stays taken");
        ProblemsEndpoints.MarkWorkedOn([moved], services).Single().InProgress.Should().BeFalse("it is another change: a decision to take");
        ProblemsEndpoints.MarkWorkedOn([same], services).Single().AgainWith.Should().Be(lot.ProblemId, "the row names the lot that carries it: the lot is validated again with it from the decisions taken");
        // What went back to the table goes with the lot of its repository when it is of the kinds a lot carries, and nothing else does (ADR 0111)
        var alert = Row("finding:repository:o/shop:DependencyAlerts") with { Kind = ProblemKind.DependencyAlert, Application = "o/shop", Source = "o/shop" };
        var secret = Row("row-secret") with { Kind = ProblemKind.ExposedSecret, Application = "o/shop", Source = "o/shop" };
        var elsewhere = alert with { Id = "finding:repository:o/other:DependencyAlerts", Application = "o/other", Source = "o/other" };
        ProblemsEndpoints.MarkWorkedOn([same, alert, secret, elsewhere], services).Select(row => row.AgainWith).Should().Equal(lot.ProblemId, lot.ProblemId, null, null);
        // An image that somebody else makes is a lot of its own in that repository (ADR 0117): the lot of the pull requests is not the one it goes with
        var image = alert with { Id = "finding:image", Kind = ProblemKind.ImageUpdate, GoesUpTo = Ceiling.Qualification, Why = CeilingReason.ImageMadeElsewhere };
        ProblemsEndpoints.MarkWorkedOn([same, image], services).Select(row => row.AgainWith).Should().Equal(lot.ProblemId, null);
    }

    [Fact]
    public void A_first_pull_request_that_the_lot_dropped_is_not_taken_for_a_member_and_a_lot_that_is_done_is_a_decision_taken_for_a_day()
    {
        static ProblemRow Bot(string id, int number) => Row(id) with { Kind = ProblemKind.DependencyUpdate, PullRequest = number, HeadSha = "abc", ParsedChange = "vite 8.3.5 → 8.3.7" };
        var lot = Run("lot-1", ProblemState.Closed, endedAt: T0.AddMinutes(30)) with { Entry = Entry("lot-1") with { Members = [new LotMember("pr:o/shop#13", 13, "abc", "vite 8.3.5 → 8.3.7")] } };
        var store = new InMemoryProblemStore();
        store.Save(lot);
        var services = new ServiceCollection().AddSingleton<IProblemStore>(store).AddSingleton<TimeProvider>(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T0.AddHours(2))).BuildServiceProvider();
        using var scope = services;

        var rows = ProblemsEndpoints.MarkWorkedOn([Bot("pr:o/shop#12", 12), Bot("pr:o/shop#13", 13)], services, fleetReadAt: T0.AddHours(1));

        rows.Select(row => (row.Id, row.RecentlyDone)).Should().Equal(("pr:o/shop#12", false), ("pr:o/shop#13", true));
    }

    [Fact]
    public void A_member_with_no_pull_request_reads_in_progress_with_its_lot_and_comes_back_when_a_newer_read_still_reports_it()
    {
        // ADR 0111: no bot closes an alert, so the day of grace of the pull requests of a lot is not its own
        static ProblemRow Bot(string id, int number) => Row(id) with { Kind = ProblemKind.DependencyUpdate, PullRequest = number, HeadSha = "abc", ParsedChange = "vite 8.3.5 → 8.3.7" };
        var alert = Row("alerts:o/shop") with { Kind = ProblemKind.DependencyAlert, Count = 3 };
        LotMember[] members = [new LotMember("pr:o/shop#13", 13, "abc", "vite 8.3.5 → 8.3.7"), new LotMember("alerts:o/shop", null, null, "3 finding(s) of kind DependencyAlert", "DependencyAlert", 1)];
        var working = new InMemoryProblemStore();
        working.Save(Run("lot-1", ProblemState.InProgress) with { Entry = Entry("lot-1") with { Members = members } });
        var done = new InMemoryProblemStore();
        done.Save(Run("lot-1", ProblemState.Closed, endedAt: T0.AddMinutes(30)) with { Entry = Entry("lot-1") with { Members = members } });
        using var atWork = new ServiceCollection().AddSingleton<IProblemStore>(working).BuildServiceProvider();
        using var over = new ServiceCollection().AddSingleton<IProblemStore>(done).AddSingleton<TimeProvider>(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T0.AddHours(2))).BuildServiceProvider();

        ProblemsEndpoints.MarkWorkedOn([alert], atWork).Single().InProgress.Should().BeTrue("the lot works on it");
        var later = ProblemsEndpoints.MarkWorkedOn([Bot("pr:o/shop#13", 13), alert], over, fleetReadAt: T0.AddHours(1));
        later.Select(row => (row.Id, row.RecentlyDone)).Should().Equal(("pr:o/shop#13", true), ("alerts:o/shop", false));
        ProblemsEndpoints.MarkWorkedOn([alert], over, fleetReadAt: T0.AddMinutes(10)).Single().RecentlyDone.Should().BeTrue("the fleet was not read since the lot was done");
    }

    [Fact]
    public void A_pull_request_validated_again_on_its_own_after_a_lot_is_told_by_its_own_run()
    {
        static ProblemRow Bot(string id, int number) => Row(id) with { Kind = ProblemKind.DependencyUpdate, PullRequest = number, HeadSha = "abc", ParsedChange = "vite 8.3.5 → 8.3.7" };
        var older = Run("lot-1", ProblemState.Closed, endedAt: T0.AddMinutes(30)) with { Entry = Entry("lot-1") with { Members = [new LotMember("pr:o/shop#12", 12, "abc", "vite 8.3.5 → 8.3.7")] } };
        var alone = Run("pr:o/shop#12", ProblemState.InProgress) with { StartedAt = T0.AddDays(2) };
        var store = new InMemoryProblemStore();
        store.Save(older);
        store.Save(alone);
        using var services = Services(store);

        var rows = ProblemsEndpoints.MarkWorkedOn([Bot("pr:o/shop#12", 12)], services, fleetReadAt: T0.AddDays(3));

        rows.Single().InProgress.Should().BeTrue("its own run is in progress");
        rows.Single().RecentlyDone.Should().BeFalse("the older lot that carried it is over");
    }

    [Fact]
    public void A_decision_done_is_taken_until_the_fleet_is_read_again_and_one_put_aside_stays_a_decision_taken()
    {
        var store = new InMemoryProblemStore();
        store.Save(Run("row-done", ProblemState.Closed, endedAt: T0.AddMinutes(30)));
        store.Save(Run("row-aside", ProblemState.Failed));
        using var services = Services(store);

        var before = ProblemsEndpoints.MarkWorkedOn([Row("row-done"), Row("row-aside")], services, fleetReadAt: T0.AddMinutes(20));

        // The maintainer, 2026-12-01: a validated row never comes back to the decisions to take; one put aside is validated again from the decisions taken
        before.Select(row => (row.Id, row.RecentlyDone, row.InProgress)).Should().Equal(("row-done", true, false), ("row-aside", false, true));
        ProblemsEndpoints.MarkWorkedOn([Row("row-done")], services, fleetReadAt: T0.AddMinutes(40)).Single().RecentlyDone.Should().BeFalse("a read of the fleet made after it was done that still reports it says it is there again");
    }

    [Theory]
    [InlineData(ProblemState.Closed, World.Staging, "proved", Ceiling.Qualification, true, MissionState.Accepted, 2)]
    // A change that an agent repaired was proved at the agent's commit, not at the one the pull request has; a pull request with a new commit is proved again
    [InlineData(ProblemState.Closed, World.Staging, "agent", Ceiling.Qualification, false, MissionState.Accepted, 2)]
    [InlineData(ProblemState.Closed, World.Git, "proved", Ceiling.Qualification, false, MissionState.Accepted, 2)]
    [InlineData(ProblemState.Escalated, World.Staging, "proved", Ceiling.Qualification, false, MissionState.Accepted, 2)]
    // A mission that ended without being accepted proved nothing, whatever its dossier says; a run about another pull request is not about this row
    [InlineData(ProblemState.Closed, World.Staging, "proved", Ceiling.Qualification, false, MissionState.Ended, 2)]
    [InlineData(ProblemState.Closed, World.Staging, "proved", Ceiling.Qualification, false, MissionState.Accepted, 7)]
    // A row that Orchestrarr can merge is offered again as before: validating it is how it gets merged
    [InlineData(ProblemState.Closed, World.Staging, "proved", Ceiling.Production, false, MissionState.Accepted, 2)]
    public void A_row_only_proved_at_the_commit_its_pull_request_has_is_the_maintainers_to_merge(ProblemState state, World world, string dossierCommit, Ceiling ceiling, bool proven, MissionState mission, int runPullRequest)
    {
        var problems = new InMemoryProblemStore();
        var run = Run("row-pr", state, endedAt: T0.AddMinutes(30));
        problems.Save(run with { Entry = run.Entry with { PullRequest = runPullRequest, HeadSha = "proved" } });
        var missions = new InMemoryMissionStore();
        missions.Save(new Mission("m-1", run.ProblemId, "shop", world, "prove it", new MissionFrame(["o/shop"], [], "slot-1"), new MissionBudget(1, 1, 1), mission));
        var dossiers = new InMemoryDossierStore();
        dossiers.Save(new Dossier("m-1", "claim", "why", [], [], false, null, dossierCommit));
        var services = new ServiceCollection().AddSingleton<IProblemStore>(problems).AddSingleton<IMissionStore>(missions).AddSingleton<IDossierStore>(dossiers);
        using var provider = services.BuildServiceProvider();
        var row = Row("row-pr") with { PullRequest = 2, HeadSha = "proved", GoesUpTo = ceiling };

        // Read after it ended: the pull request is still open, so the fleet still reports it
        ProblemsEndpoints.MarkWorkedOn([row], provider, fleetReadAt: T0.AddMinutes(40)).Single().Proven.Should().Be(proven);
    }

    [Fact]
    public void A_change_repaired_and_put_in_a_pull_request_announces_that_one_as_the_maintainers_to_merge()
    {
        var problems = new InMemoryProblemStore();
        var run = Run("row-alerts", ProblemState.Closed, endedAt: T0.AddMinutes(30));
        problems.Save(run);
        var missions = new InMemoryMissionStore();
        missions.Save(new Mission("m-1", run.ProblemId, "shop", World.Staging, "mend it", new MissionFrame(["o/shop"], [], "slot-1"), new MissionBudget(1, 1, 1), MissionState.Accepted));
        var repairs = new RepairRegistry();
        repairs.Opened(run.ProblemId, 41, new string('a', 40), new string('b', 40));
        var services = new ServiceCollection().AddSingleton<IProblemStore>(problems).AddSingleton<IMissionStore>(missions).AddSingleton<IDossierStore>(new InMemoryDossierStore()).AddSingleton(repairs);
        using var provider = services.BuildServiceProvider();

        // Alerts: no pull request of its own, and the fleet still reports them until the new one is merged
        var row = ProblemsEndpoints.MarkWorkedOn([Row("row-alerts") with { GoesUpTo = Ceiling.Qualification }], provider, fleetReadAt: T0.AddMinutes(40)).Single();

        row.Proven.Should().BeTrue();
        row.RepairPullRequest.Should().Be(41);
        row.RepairUrl.Should().BeNull("no forge is set here to give an address");
    }

    [Fact]
    public void A_pull_request_that_orchestrarr_opened_for_a_problem_is_carried_by_it_and_is_no_decision_to_take()
    {
        var store = new InMemoryProblemStore();
        store.Save(Run("row-image", ProblemState.InProgress));
        var repairs = new Orchestrarr.Host.Missions.RepairRegistry();
        repairs.Opened(PlanEntryFactory.ProblemIdOf("row-image"), 35, "head", "base");
        using var services = Services(store, repairs: repairs);
        static ProblemRow Pull(int number) => Row($"pr:o/shop#{number}") with { PullRequest = number, Source = "o/shop" };

        var rows = ProblemsEndpoints.MarkWorkedOn([Pull(35), Pull(36)], services);

        // the one it opened (the change of a free agent, or one that waits for the maintainer's review) is in progress with its problem; another pull request of the repository is a decision of its own
        rows.Select(row => (row.PullRequest, row.InProgress)).Should().Equal((35, true), (36, false));
    }

    [Theory]
    [InlineData(ProblemState.Failed)]
    [InlineData(ProblemState.SetAside)]
    public void The_pull_request_of_a_problem_dropped_for_more_than_a_day_is_a_decision_again(ProblemState state)
    {
        var store = new InMemoryProblemStore();
        store.Save(Run("row-old", state, endedAt: DateTimeOffset.UtcNow.AddDays(-2)));
        store.Save(Run("row-recent", state, endedAt: DateTimeOffset.UtcNow.AddHours(-1)));
        var repairs = new Orchestrarr.Host.Missions.RepairRegistry();
        repairs.Opened(PlanEntryFactory.ProblemIdOf("row-old"), 35, "head", "base");
        repairs.Opened(PlanEntryFactory.ProblemIdOf("row-recent"), 36, "head", "base");
        using var services = Services(store, repairs: repairs);
        static ProblemRow Pull(int number) => Row($"pr:o/shop#{number}") with { PullRequest = number, Source = "o/shop" };

        var rows = ProblemsEndpoints.MarkWorkedOn([Pull(35), Pull(36)], services);

        // what was opened is kept across restarts (ADR 0044): without this, the row of a problem long given up would stay hidden for good
        rows.Select(row => (row.PullRequest, row.InProgress)).Should().Equal((35, false), (36, true));
    }

    [Fact]
    public void A_new_branch_forgets_the_pull_request_of_the_old_one_and_a_restarted_problem_holds_nothing()
    {
        var repairs = new Orchestrarr.Host.Missions.RepairRegistry();
        var branch = new PendingBranch("agent/p1-abc", "head-2", ["package.json"], "reading");
        repairs.KeepBranch("p1", "head-1", branch);
        repairs.Opened("p1", 12, "head-2", "head-1");

        repairs.KeepBranch("p1", "head-1", branch with { Sha = "head-3" });

        repairs.FixOf("p1").Should().BeNull();
        repairs.PendingOf("p1")!.Branch.Sha.Should().Be("head-3");
        repairs.Opened("p1", 13, "head-3", "head-1");
        repairs.Restarted("p1");
        repairs.PendingOf("p1").Should().BeNull();
        repairs.FixOf("p1").Should().BeNull();
        repairs.AllFixes().Should().BeEmpty();
    }

    [Fact]
    public void The_bell_does_not_say_that_a_problem_taken_or_done_is_left_aside()
    {
        // Once the fix of an image is merged, the image is no longer written in the code: the row the fleet still reports has no action, and it is not one that Orchestrarr leaves aside
        static ProblemRow NoAction(string id) => Row(id) with { GoesUpTo = Ceiling.NoAction, Why = CeilingReason.NotInScope };

        var rows = new[] { NoAction("row-done") with { RecentlyDone = true }, NoAction("row-taken") with { InProgress = true }, NoAction("row-left") with { Url = new Uri("https://forge.example/example/shop/pull/3") } };

        var left = ProblemsEndpoints.LeftOut(rows).Should().ContainSingle().Which;
        left.Why.Should().Be(CeilingReason.NotInScope);
        left.Url.Should().Be(new Uri("https://forge.example/example/shop/pull/3"), "the bell links each problem left aside to its page");
    }

    [Fact]
    public void A_decision_taken_that_failed_stays_taken_for_a_day_and_one_that_waits_for_a_person_stays_taken_until_it_is_dealt_with()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T0.AddDays(10));
        var store = new InMemoryProblemStore();
        store.Save(Run("row-recent", ProblemState.Failed, endedAt: T0.AddDays(10).AddHours(-2)));
        store.Save(Run("row-old", ProblemState.Failed, endedAt: T0.AddDays(10).AddHours(-30)));
        store.Save(Run("row-waits", ProblemState.Escalated));
        var services = new ServiceCollection();
        services.AddSingleton<IProblemStore>(store);
        services.AddSingleton<TimeProvider>(time);
        using var provider = services.BuildServiceProvider();

        var rows = ProblemsEndpoints.MarkWorkedOn([Row("row-recent"), Row("row-old"), Row("row-waits")], provider);

        // a failure is taken for a day, then offered again if the fleet still reports it; what waits for the maintainer is taken until he deals with it
        rows.Select(row => (row.Id, row.InProgress)).Should().Equal(("row-recent", true), ("row-old", false), ("row-waits", true));
    }

    [Fact]
    public void A_row_validated_and_being_planned_is_a_decision_taken()
    {
        var planning = new Orchestrarr.Host.Missions.ProblemPlanning();
        planning.Add(new Orchestrarr.Host.Missions.PlannedRow(PlanEntryFactory.ProblemIdOf("row-planned"), "x", null, "o/shop", T0));
        using var services = Services(new InMemoryProblemStore(), planning: planning);

        ProblemsEndpoints.MarkWorkedOn([Row("row-planned"), Row("row-free")], services).Select(row => row.InProgress).Should().Equal(true, false);
    }

    [Fact]
    public void A_host_without_missions_leaves_the_table_as_it_is()
    {
        using var services = Services(null);
        IReadOnlyList<ProblemRow> table = [Row("row-1")];

        ProblemsEndpoints.MarkWorkedOn(table, services).Should().BeSameAs(table);
    }

    [Fact]
    public void The_rows_of_a_validation_are_shown_as_being_planned_until_it_ends_however_it_ends()
    {
        var planning = new Orchestrarr.Host.Missions.ProblemPlanning();
        var scope = planning.Track([new Orchestrarr.Host.Missions.PlannedRow("p-a", "a", "DependencyUpdate", "o/one", DateTimeOffset.UnixEpoch), new Orchestrarr.Host.Missions.PlannedRow("p-b", "b", "DependencyUpdate", "o/one", DateTimeOffset.UnixEpoch)]);
        planning.All().Select(row => row.ProblemId).Should().BeEquivalentTo("p-a", "p-b");

        // p-a is placed; then the validation fails or is cancelled before p-b is
        planning.Remove("p-a");
        scope.Dispose();

        planning.All().Should().BeEmpty("a validation that ends early leaves nothing shown as being planned");
    }
}
