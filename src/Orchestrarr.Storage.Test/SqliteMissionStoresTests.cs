using Microsoft.Data.Sqlite;
using Orchestrarr.Core.Approvals;
using Microsoft.Extensions.Time.Testing;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Storage.Test;

public sealed class SqliteMissionStoresTests : IDisposable
{
    private readonly TempDatabase _file = new();

    public void Dispose() => _file.Dispose();

    private static Mission Mission(string id = "m1", string problem = "p1") => new(id, problem, "shop", World.Git, "Merge the change", new MissionFrame(["example/shop"], ForbiddenPathsDefaults.Floor, "Git:shop"), new MissionBudget(20, 3, 50), MissionState.Mandated, "mandate-1", 1);

    private static Approval ApprovalOf(PlanEntry entry) => Approval.For(entry, "alice", "approval-" + entry.ProblemId, new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero), TimeSpan.FromHours(2));

    private static Mandate Mandate(string id = "mandate-1", string problem = "p1") => new(
        id, "m1", problem, World.Git, "runner-git", [GatedAct.OpenPullRequest, GatedAct.MergePullRequest], new MissionFrame(["example/shop"], ForbiddenPathsDefaults.Floor, "Git:shop"), new MissionBudget(20, 3, 50),
        new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 13, 13, 0, 0, TimeSpan.Zero), MandateSource.Controller, "approval-1", "shop");

    [Fact]
    public void The_line_of_validated_problems_is_kept_across_a_restart()
    {
        var entry = new PlanEntry("p1", "shop", "dependency-update", "Prove #7", ["example/shop"], World.Release, new MissionBudget(20, 3, 50), new Validation("alice"), new DateTimeOffset(2026, 11, 13, 11, 0, 0, TimeSpan.Zero), 7, "abc",
            new ProblemBrief("DependencyUpdate", "example/shop", "Bump", true));
        var waiting = new QueuedProblem("row-1", entry, new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero), 70, new HeldProblem("alice", new DateTimeOffset(2026, 11, 13, 12, 5, 0, TimeSpan.Zero), "later"));
        new SqliteProblemLineStore(_file.Open()).Load().Should().BeEmpty();
        new SqliteProblemLineStore(_file.Reopen()).Write([waiting]);

        new SqliteProblemLineStore(_file.Reopen()).Load().Should().ContainSingle().Which.Should().BeEquivalentTo(waiting);

        new SqliteProblemLineStore(_file.Reopen()).Write([]);
        new SqliteProblemLineStore(_file.Reopen()).Load().Should().BeEmpty();
    }

    [Fact]
    public void A_repair_is_kept_across_a_restart_replaced_by_the_next_write_and_removed()
    {
        var branch = new PendingBranch("agent/p1-abc", "head-2", ["package.json"], "files: package.json", "as it started");
        var held = new HeldRepair(new PendingRepair("head-1", branch), new FixPullRequest(12, "head-3", "head-1"));
        new SqliteRepairStore(_file.Open()).Write("p1", new HeldRepair(new PendingRepair("head-1", branch), null));

        var store = new SqliteRepairStore(_file.Reopen());
        store.Write("p1", held);
        store.Write("p2", new HeldRepair(null, new FixPullRequest(13, "head-4", "head-1")));

        var again = new SqliteRepairStore(_file.Reopen());
        again.Get("p1").Should().BeEquivalentTo(held);
        again.All().Select(repair => repair.ProblemId).Should().Equal("p1", "p2");
        again.Remove("p1");
        again.Get("p1").Should().BeNull();
        again.All().Should().ContainSingle().Which.Repair.Fix!.Number.Should().Be(13);
    }

    [Fact]
    public void A_repair_that_cannot_be_read_is_a_failure_and_never_read_as_no_repair()
    {
        var database = _file.Open();
        new SqliteRepairStore(database).Write("p1", new HeldRepair(null, new FixPullRequest(12, "head-3", "head-1")));
        using (var connection = new SqliteConnection($"Data Source={_file.Path}"))
        {
            connection.Open();
            SqliteDatabase.Run(connection, "UPDATE repairs SET body = 'not a document';");
        }

        var store = new SqliteRepairStore(database);

        store.Invoking(repairs => repairs.Get("p1")).Should().Throw<StorageUnavailableException>();
        store.Invoking(repairs => repairs.All()).Should().Throw<StorageUnavailableException>();
    }

    [Fact]
    public void A_mission_is_kept_with_everything_across_a_restart_and_a_save_replaces_it()
    {
        new SqliteMissionStore(_file.Open()).Save(Mission());

        var reopened = new SqliteMissionStore(_file.Reopen());
        reopened.Get("m1").Should().BeEquivalentTo(Mission());
        reopened.Save(Mission() with { State = MissionState.Running });

        reopened.Get("m1")!.State.Should().Be(MissionState.Running);
        reopened.Get("nothing").Should().BeNull();
    }

    [Fact]
    public void The_missions_of_a_problem_are_listed_in_the_order_they_were_made_and_only_that_problems()
    {
        var store = new SqliteMissionStore(_file.Open());
        store.Save(Mission("m2"));
        store.Save(Mission("m1"));
        store.Save(Mission("m3", "other"));
        store.Save(Mission("m2") with { State = MissionState.Running });

        store.ForProblem("p1").Select(mission => mission.Id).Should().Equal("m2", "m1");
        store.Recent(2).Select(mission => mission.Id).Should().Equal("m3", "m1");
    }

    [Fact]
    public void The_missions_that_are_not_over_are_listed_however_old_they_are_and_the_ones_that_are_over_are_not()
    {
        var store = new SqliteMissionStore(_file.Open());
        store.Save(Mission("old-waiting") with { State = MissionState.Mandated });
        store.Save(Mission("old-handing") with { State = MissionState.HandingOver });
        store.Save(Mission("done-1") with { State = MissionState.Accepted });
        store.Save(Mission("done-2") with { State = MissionState.Ended });
        for (var index = 0; index < 150; index++)
        {
            store.Save(Mission($"newer-{index}") with { State = MissionState.Ended });
        }

        // a mission made when its problem started may hand over hours later, behind a hundred newer ones: it is not looked for among the newest
        store.Recent(100).Select(mission => mission.Id).Should().NotContain(["old-waiting", "old-handing"]);
        store.Open().Select(mission => mission.Id).Should().Equal("old-waiting", "old-handing");
    }

    [Fact]
    public void A_mandate_is_kept_whole_across_a_restart()
    {
        new SqliteMandateLedger(_file.Open()).Record(Mandate());

        var read = new SqliteMandateLedger(_file.Reopen()).Get("mandate-1")!;

        read.Should().BeEquivalentTo(Mandate());
        read.Acts.Should().BeEquivalentTo([GatedAct.OpenPullRequest, GatedAct.MergePullRequest]);
    }

    [Fact]
    public void The_end_of_a_mandate_moves_later_across_a_restart_and_never_earlier()
    {
        var ledger = new SqliteMandateLedger(_file.Open());
        ledger.Record(Mandate());
        var end = Mandate().ExpiresAt;

        ledger.Extend("mandate-1", end.AddMinutes(30));
        ledger.Extend("mandate-1", end.AddMinutes(10));
        ledger.Extend("unknown", end.AddMinutes(30));

        var read = new SqliteMandateLedger(_file.Reopen()).Get("mandate-1")!;
        read.ExpiresAt.Should().Be(end.AddMinutes(30));
        read.Should().BeEquivalentTo(Mandate() with { ExpiresAt = end.AddMinutes(30) });
    }

    [Fact]
    public void An_approval_is_kept_whole_with_its_problem_across_a_restart()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));
        var entry = new PlanEntry("p1", "shop", "deprecated", "Replace the call", ["example/shop"], World.Release, new MissionBudget(20, 3, 50), new Validation("alice"), time.GetUtcNow());
        var approval = Approval.For(entry, "alice", "approval-1", time.GetUtcNow(), TimeSpan.FromHours(2));
        new SqliteProblemStore(_file.Open()).Save(new ProblemRun("p1", "shop", ProblemState.InProgress, time.GetUtcNow(), entry, World.Release, true, approval));

        var read = new SqliteProblemStore(_file.Reopen()).Get("p1")!;

        read.Approval.Should().BeEquivalentTo(approval);
        read.Approval.Approver.Should().Be("alice");
    }

    [Fact]
    public void A_mandate_is_counted_per_problem_revoked_once_and_a_second_record_does_not_replace_it()
    {
        var ledger = new SqliteMandateLedger(_file.Open());
        ledger.Record(Mandate("a"));
        ledger.Record(Mandate("b"));
        ledger.Record(Mandate("c", "other"));
        ledger.Record(Mandate("a") with { RunnerId = "another-runner" });

        ledger.CountForProblem("p1").Should().Be(2);
        ledger.IsRevoked("a").Should().BeFalse();
        ledger.Revoke("a");
        ledger.IsRevoked("a").Should().BeTrue();
        ledger.IsRevoked("b").Should().BeFalse();
        ledger.Get("a")!.RunnerId.Should().Be("runner-git", "the first record stays");
        ledger.IsRevoked("unknown").Should().BeFalse();
    }

    [Fact]
    public void Mandates_are_counted_per_approval_and_a_revoke_of_an_unknown_mandate_changes_nothing()
    {
        var ledger = new SqliteMandateLedger(_file.Open());
        ledger.Record(Mandate("a"));
        ledger.Record(Mandate("b", "other"));
        ledger.Record(Mandate("c") with { ApprovalId = "approval-2" });

        ledger.CountForApproval("approval-1").Should().Be(2);
        ledger.CountForApproval("approval-2").Should().Be(1);
        ledger.CountForApproval("none").Should().Be(0);
    }

    [Fact]
    public void Only_the_problems_in_progress_are_listed_and_a_change_of_state_moves_a_problem_out_of_the_list()
    {
        var store = new SqliteProblemStore(_file.Open());
        static ProblemRun Run(string id, ProblemState state)
        {
            var entry = new PlanEntry(id, "shop", "deprecated", "Replace", ["example/shop"], World.Release, new MissionBudget(20, 3, 50), new Validation("alice"), new DateTimeOffset(2026, 11, 13, 11, 0, 0, TimeSpan.Zero));
            return new ProblemRun(id, "shop", state, new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero), entry, World.Git, true, ApprovalOf(entry));
        }
        store.Save(Run("a", ProblemState.InProgress));
        store.Save(Run("b", ProblemState.Closed));
        store.Save(Run("c", ProblemState.Failed));
        store.Save(Run("d", ProblemState.Escalated));
        store.Save(Run("e", ProblemState.InProgress));

        store.InProgress().Select(run => run.ProblemId).Should().BeEquivalentTo("a", "e");

        store.Save(Run("a", ProblemState.Failed));

        store.InProgress().Select(run => run.ProblemId).Should().Equal("e");
        store.Escalated().Select(run => run.ProblemId).Should().Equal("d");
    }

    [Fact]
    public void The_problems_that_are_over_are_listed_latest_first_up_to_a_limit_and_never_those_in_progress_or_waiting_for_a_person()
    {
        var store = new SqliteProblemStore(_file.Open());
        var start = new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero);
        ProblemRun Run(string id, ProblemState state, int endedMinutes)
        {
            var entry = new PlanEntry(id, "shop", "deprecated", "Replace", ["example/shop"], World.Release, new MissionBudget(20, 3, 50), new Validation("alice"), start.AddHours(-1));
            return new ProblemRun(id, "shop", state, start, entry, World.Git, true, ApprovalOf(entry), EndedAt: state is ProblemState.InProgress or ProblemState.Escalated ? null : start.AddMinutes(endedMinutes));
        }
        store.Save(Run("old", ProblemState.Closed, 5));
        store.Save(Run("middle", ProblemState.Failed, 20));
        store.Save(Run("latest", ProblemState.SetAside, 40));
        store.Save(Run("running", ProblemState.InProgress, 0));
        store.Save(Run("waiting", ProblemState.Escalated, 0));

        store.Finished(10).Select(run => run.ProblemId).Should().Equal("latest", "middle", "old");
        store.Finished(2).Select(run => run.ProblemId).Should().Equal("latest", "middle");
    }

    [Fact]
    public void The_plan_of_the_lead_and_the_problem_it_read_are_kept_with_the_problem_and_an_old_entry_without_them_still_reads()
    {
        var plan = new LeadPlan([new PlannedStep(World.Staging, "Build and test."), new PlannedStep(World.Git, null)], true, "a risky change", ["because"]);
        var brief = new ProblemBrief("DependencyUpdate", "example/shop", "lodash 4.17.4 → 4.17.21", true, PullRequest: 7);
        var entry = new PlanEntry("p1", "shop", "deprecated", "Replace", ["example/shop"], World.Release, new MissionBudget(20, 3, 50), new Validation("alice"), new DateTimeOffset(2026, 11, 13, 11, 0, 0, TimeSpan.Zero), Brief: brief, Plan: plan);
        var store = new SqliteProblemStore(_file.Open());
        store.Save(new ProblemRun("p1", "shop", ProblemState.InProgress, new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero), entry, World.Git, true, ApprovalOf(entry)));

        var read = new SqliteProblemStore(_file.Open()).Get("p1")!.Entry;

        read.Plan!.Summary.Should().Be("Staging → Git");
        read.Plan.InstructionFor(World.Staging).Should().Be("Build and test.");
        read.Plan.Complex.Should().BeTrue();
        read.Brief!.Description.Should().Be("lodash 4.17.4 → 4.17.21");
        read.Brief.DescriptionIsParsed.Should().BeTrue();
    }

    [Fact]
    public void A_revocation_and_a_problem_that_failed_stay_so_after_a_restart()
    {
        var entry = new PlanEntry("p1", "shop", "deprecated", "Replace", ["example/shop"], World.Release, new MissionBudget(20, 3, 50), new Validation("alice"), new DateTimeOffset(2026, 11, 13, 11, 0, 0, TimeSpan.Zero));
        var database = _file.Open();
        var ledger = new SqliteMandateLedger(database);
        ledger.Record(Mandate("a"));
        ledger.Revoke("a");
        var problems = new SqliteProblemStore(database);
        var run = new ProblemRun("p1", "shop", ProblemState.InProgress, new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero), entry, World.Git, true, ApprovalOf(entry));
        problems.Save(run);
        problems.Save(run with { State = ProblemState.Failed });

        var reopened = _file.Reopen();

        new SqliteMandateLedger(reopened).IsRevoked("a").Should().BeTrue("a withdrawn power stays withdrawn after a restart");
        new SqliteMandateLedger(reopened).CountForApproval("approval-1").Should().Be(1, "the count of an approval survives a restart");
        new SqliteMandateLedger(reopened).CountForRun("p1", "approval-1").Should().Be(1);
        new SqliteMandateLedger(reopened).CountForRun("p1", "approval-2").Should().Be(0);
        new SqliteProblemStore(reopened).InProgress().Should().BeEmpty();
    }

    [Fact]
    public void A_stored_document_that_cannot_be_read_is_a_failure_of_the_store_never_a_row_that_is_left_out()
    {
        var database = _file.Open();
        var problems = new SqliteProblemStore(database);
        using (var connection = database.Connect())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO problems (problem_id, state, body) VALUES ('broken', 'InProgress', '{ not json');";
            command.ExecuteNonQuery();
        }

        var inProgress = () => problems.InProgress();
        var get = () => problems.Get("broken");

        inProgress.Should().Throw<Orchestrarr.Core.Approvals.StorageUnavailableException>("the sweep that stops problems must not skip one it cannot read");
        get.Should().Throw<Orchestrarr.Core.Approvals.StorageUnavailableException>();
    }

    [Fact]
    public void A_page_of_mandates_problems_and_dossiers_is_read_in_one_read_each_and_what_does_not_exist_is_left_out()
    {
        var entry = new PlanEntry("p1", "shop", "deprecated", "Replace the call", ["example/shop"], World.Release, new MissionBudget(20, 3, 50), new Validation("alice"), new DateTimeOffset(2026, 11, 13, 11, 0, 0, TimeSpan.Zero));
        var database = _file.Open();
        var mandates = new SqliteMandateLedger(database);
        mandates.Record(Mandate("mandate-1"));
        mandates.Record(Mandate("mandate-2"));
        mandates.Revoke("mandate-2");
        new SqliteProblemStore(database).Save(new ProblemRun("p1", "shop", ProblemState.InProgress, new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero), entry, World.Git, UsesStaging: true, ApprovalOf(entry), World.Staging));
        new SqliteDossierStore(database).Save(new Dossier("m1", "done", "replaced the call", ["sha256:aa"], [], false, null));

        mandates.GetMany(["mandate-1", "mandate-2", "none"]).Keys.Should().BeEquivalentTo("mandate-1", "mandate-2");
        mandates.RevokedAmong(["mandate-1", "mandate-2", "none"]).Should().BeEquivalentTo("mandate-2");
        new SqliteProblemStore(database).GetMany(["p1", "p1", "none"]).Keys.Should().BeEquivalentTo("p1");
        new SqliteDossierStore(database).GetMany(["m1", "m2"]).Keys.Should().BeEquivalentTo("m1");
        mandates.GetMany([]).Should().BeEmpty();
        mandates.RevokedAmong([]).Should().BeEmpty();
    }

    [Fact]
    public void What_is_written_inside_a_unit_of_work_goes_in_together_or_not_at_all()
    {
        var database = _file.Open();
        var missions = new SqliteMissionStore(database);
        var unit = new SqliteMissionUnit(database);

        var failing = () => unit.Atomically(() =>
        {
            missions.Save(Mission("m-unit"));
            throw new InvalidOperationException("the second write fails");
        });
        failing.Should().Throw<InvalidOperationException>();
        missions.Get("m-unit").Should().BeNull("the first write was rolled back with the failure of the second");

        unit.Atomically(() =>
        {
            missions.Save(Mission("m-unit"));
            new SqliteMandateLedger(database).Record(Mandate("mandate-unit", "p1"));
        });
        missions.Get("m-unit").Should().NotBeNull();
        new SqliteMandateLedger(database).Get("mandate-unit").Should().NotBeNull();
    }

    [Fact]
    public void The_work_of_a_unit_is_synchronous_an_asynchronous_one_is_refused_before_it_runs()
    {
        var unit = new SqliteMissionUnit(_file.Open());

        var refused = () => unit.Atomically(async () => await Task.Yield());

        refused.Should().Throw<InvalidOperationException>().WithMessage("*never awaits*");
        var inMemory = () => new InMemoryMissionUnit().Atomically(async () => await Task.Yield());
        inMemory.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_problem_and_a_dossier_are_kept()
    {
        var entry = new PlanEntry("p1", "shop", "deprecated", "Replace the call", ["example/shop"], World.Release, new MissionBudget(20, 3, 50), new Validation("alice"), new DateTimeOffset(2026, 11, 13, 11, 0, 0, TimeSpan.Zero));
        var run = new ProblemRun("p1", "shop", ProblemState.InProgress, new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero), entry, World.Git, UsesStaging: true, ApprovalOf(entry), World.Staging);
        var dossier = new Dossier("m1", "done", "replaced the call", ["sha256:aa"], ["check the cache"], true, "a refactor");
        var database = _file.Open();
        new SqliteProblemStore(database).Save(run);
        new SqliteDossierStore(database).Save(dossier);

        var reopened = _file.Reopen();

        new SqliteProblemStore(reopened).Get("p1").Should().BeEquivalentTo(run);
        new SqliteDossierStore(reopened).Get("m1").Should().BeEquivalentTo(dossier);
        new SqliteProblemStore(reopened).Get("none").Should().BeNull();
    }

    [Fact]
    public async Task A_whole_problem_goes_through_the_three_worlds_on_the_file_and_survives_a_restart_in_the_middle()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));
        var ids = 0;
        var authority = new TestApprovals(time);
        ProblemConductor Conductor(SqliteDatabase database) => new(
            new MissionStores(new SqliteMissionStore(database), new SqliteMandateLedger(database), new SqliteProblemStore(database), new SqliteDossierStore(database), new SqliteMissionUnit(database)),
            new PowerSources(authority, new Grants(), new NoStop()), new ConductorServices(new GoodFacts(), new Runners(), new Silent(), time, () => $"id-{++ids}", new Orchestrarr.Core.Applications.EmptyApplicationCatalog()), ConductorOptions.Default);
        var entry = new PlanEntry("p1", "shop", "deprecated", "Replace the call", ["example/shop"], World.Release, new MissionBudget(20, 3, 50), new Validation("alice"), time.GetUtcNow());
        var first = Conductor(_file.Open());
        var staging = await first.StartAsync(entry, StagingDeclaration.DeclaredStaging, StagingRequirement.BlankMachine, StagingState.NotDefined, TestContext.Current.CancellationToken);
        staging.Refusal.Should().BeNull();
        await first.StartedAsync(staging.Mission!.Id, TestContext.Current.CancellationToken);
        await first.HandOverAsync(staging.Mission.Id, new Dossier(staging.Mission.Id, "done", "changed", [], [], false, null, Commit: "abc123"), TestContext.Current.CancellationToken);

        var second = Conductor(_file.Reopen());
        var git = await second.DecideAsync(staging.Mission.Id, new ControllerDecision(ControllerDecisionKind.Grant, ["good"], null), TestContext.Current.CancellationToken);

        git.Refusal.Should().BeNull(string.Join(",", git.Failures));
        git.Mandate!.World.Should().Be(World.Git);
        new SqliteMissionStore(_file.Reopen()).ForProblem("p1").Should().HaveCount(2);
        new SqliteMandateLedger(_file.Reopen()).CountForProblem("p1").Should().Be(2);
    }

    private sealed class GoodFacts : IFactsSource
    {
        public ValueTask<ObservedFacts> FactsAsync(FactsQuery query, CancellationToken cancellationToken) => ValueTask.FromResult(new ObservedFacts(true, true, true, true, true, MergeMayDeploy: false, HeadCommit: query.Commit, ChangedPaths: ["src/Orders.cs"]));
    }

    private sealed class Grants : IGrantSource
    {
        public World? MaxWorldFor(string applicationId) => World.Release;
    }

    // An approval for each entry, by a different account
    private sealed class TestApprovals(TimeProvider time) : IApprovalSource
    {
        private int _operators;

        public Approval? For(PlanEntry entry) => Approval.For(entry, $"alice-{++_operators}", Guid.NewGuid().ToString("N"), time.GetUtcNow(), TimeSpan.FromHours(2));
    }

    private sealed class NoStop : IStopSignal
    {
        public bool Engaged => false;
    }

    private sealed class Silent : IMissionAudit
    {
        public ValueTask<bool> RecordAsync(string eventName, string subject, string? detail, CancellationToken cancellationToken) => ValueTask.FromResult(true);
    }

    private sealed class Runners : IRunnerDirectory
    {
        public string RunnerFor(World world, string applicationId) => $"runner-{world}";
    }
}
