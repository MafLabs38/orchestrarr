using System.Globalization;
using Microsoft.Data.Sqlite;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Launch;

namespace Orchestrarr.Storage;

/// <summary>
/// The SQLite file that holds what must survive a restart: the approvals, the audit trail and the global stop (ADR 0013). One file, opened
/// for each operation; WAL so that a reader never blocks the writer. The schema is created here and versioned with <c>user_version</c>.
/// </summary>
public sealed class SqliteDatabase : IDisposable
{
    public static readonly TimeSpan DefaultBusyTimeout = TimeSpan.FromSeconds(5);

    // The version is the number of steps: one place to say it

    // The extended codes of a constraint, so that only a duplicate is read as "this decision is already there"
    private const int UniqueConstraint = 2067;
    private const int PrimaryKeyConstraint = 1555;

    // A timestamp as text, in UTC with a fixed width, so that sorting the text sorts the time
    internal const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

    private readonly string _connectionString;

    private SqliteDatabase(string path, TimeSpan busyTimeout)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            // No pool: a pooled connection keeps reading and writing a file that was deleted or replaced under the host, and nothing would say so
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = (int)busyTimeout.TotalSeconds < 1 ? 1 : (int)busyTimeout.TotalSeconds,
        }.ToString();
        BusyTimeoutMilliseconds = (int)busyTimeout.TotalMilliseconds;
    }

    /// <summary>Whether this call created the database: whatever history there was before is gone.</summary>
    public bool IsNew { get; private set; }

    private int BusyTimeoutMilliseconds { get; }

    /// <summary>
    /// Opens the file, creating its folder (for its owner only), the file and the schema when they are not there. Fails loudly when it cannot.
    /// A database that is created while <paramref name="startEngagedWhenNew"/> is set starts with the global stop engaged and a trace of it: an
    /// empty database may be a lost volume, and a stop that a lost volume releases does not stop.
    /// </summary>
    public static SqliteDatabase Open(string path, bool startEngagedWhenNew = false, TimeProvider? time = null, TimeSpan? busyTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("The path of the database is required.", nameof(path));
        }

        var full = System.IO.Path.GetFullPath(path);
        EnsureFolder(full);
        CreateEmptyFile(full);
        var database = new SqliteDatabase(full, busyTimeout ?? DefaultBusyTimeout);
        database.Migrate(startEngagedWhenNew, time ?? TimeProvider.System);
        return database;
    }

    /// <summary>Creates the folder of the database for its owner only, when it is not there. The lock of the one writer needs it too.</summary>
    internal static void EnsureFolder(string fullPath)
    {
        if (System.IO.Path.GetDirectoryName(fullPath) is not { Length: > 0 } folder)
        {
            return;
        }
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // The file is created here and only here, for its owner only: every later operation opens it read-write, so a file that vanishes while the
    // host runs is an error and not a new empty database that hides the loss.
    private static void CreateEmptyFile(string full)
    {
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        using var created = new FileStream(full, options);
    }

    // The lock of the one writer, when this database was opened as the sole writer: it lives as long as the database does
    private SqliteWriterLock? _writerLock;

    /// <summary>
    /// Opens the database as the one writer of its file: the lock is taken first, before anything is created, migrated or written, and it is held
    /// until this database is disposed. A second host on the same file gets a <see cref="WriterLockException"/> and has touched nothing.
    /// </summary>
    public static SqliteDatabase OpenAsSoleWriter(string path, bool startEngagedWhenNew = false, TimeProvider? time = null, TimeSpan? busyTimeout = null)
    {
        var writerLock = SqliteWriterLock.Acquire(path);
        try
        {
            var database = Open(path, startEngagedWhenNew, time, busyTimeout);
            database._writerLock = writerLock;
            return database;
        }
        catch
        {
            writerLock.Dispose();
            throw;
        }
    }

    /// <summary>Lets go of the lock of the one writer, when this database holds one.</summary>
    public void Dispose()
    {
        _shared.Dispose();
        _writerLock?.Dispose();
    }

    // The connection that the unit of work of this thread holds, for the stores of the missions: what they write inside it goes in one transaction
    private readonly ThreadLocal<SqliteConnection?> _shared = new();

    /// <summary>A connection for the stores of the missions: the one of the unit of work of this thread when there is one (and it is left open), else a connection of its own.</summary>
    internal Lease ConnectShared() => _shared.Value is { } shared ? new Lease(shared, owned: false) : new Lease(Connect(), owned: true);

    /// <summary>Runs synchronous work as one write transaction over the stores of the missions: all of it or none of it. A unit inside a unit is the outer one.</summary>
    internal void Atomically(Action work)
    {
        if (_shared.Value is not null)
        {
            work();
            return;
        }
        using var connection = Connect();
        Run(connection, "BEGIN IMMEDIATE;");
        _shared.Value = connection;
        try
        {
            work();
            Run(connection, "COMMIT;");
        }
        catch
        {
            TryRollback(connection);
            throw;
        }
        finally
        {
            _shared.Value = null;
        }
    }

    internal sealed class Lease(SqliteConnection connection, bool owned) : IDisposable
    {
        public SqliteCommand CreateCommand() => connection.CreateCommand();

        public void Dispose()
        {
            if (owned)
            {
                connection.Dispose();
            }
        }
    }

    internal SqliteConnection Connect()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        // The wait for the write lock, in milliseconds: the connection string only knows whole seconds
        Run(connection, string.Create(CultureInfo.InvariantCulture, $"PRAGMA busy_timeout = {BusyTimeoutMilliseconds};"));
        return connection;
    }

    /// <summary>Whether an error of SQLite says that the same decision is already there (a unique key), and not any other constraint.</summary>
    internal static bool IsDuplicate(SqliteException failure) => failure.SqliteExtendedErrorCode is UniqueConstraint or PrimaryKeyConstraint;

    /// <summary>
    /// Takes the write lock first (so that what was counted is still there when the rows go in), does the work, and commits or rolls back. A
    /// rollback that fails because SQLite already did it never hides the failure that came first.
    /// </summary>
    internal T InWriteTransaction<T>(Func<SqliteConnection, (bool Commit, T Result)> work)
    {
        using var connection = Connect();
        Run(connection, "BEGIN IMMEDIATE;");
        try
        {
            var (commit, result) = work(connection);
            Run(connection, commit ? "COMMIT;" : "ROLLBACK;");
            return result;
        }
        catch
        {
            TryRollback(connection);
            throw;
        }
    }

    /// <summary>What a file can do wrong: the storage cannot be used.</summary>
    internal static bool IsUnavailable(Exception failure) => failure is SqliteException or IOException;

    /// <summary>Turns what a file can do wrong into the one failure the product knows: the storage cannot be used.</summary>
    internal static T Guard<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception failure) when (IsUnavailable(failure) || failure is FormatException or ArgumentException)
        {
            // A row that does not read back (a date, an identifier, a step that does not exist) is as unusable as a file that does not open
            throw new StorageUnavailableException("The storage cannot be used.", failure);
        }
    }

    internal static string Format(DateTimeOffset moment) => moment.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    internal static DateTimeOffset Parse(string text) =>
        DateTimeOffset.ParseExact(text, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    internal static void Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void TryRollback(SqliteConnection connection)
    {
        try
        {
            Run(connection, "ROLLBACK;");
        }
        catch (SqliteException)
        {
            // SQLite may have rolled back by itself (a full disk, an I/O error): what matters is the failure that came first
        }
    }

    // The schema as ordered steps: step n brings a database of version n to version n + 1, and each runs in the transaction that sets the version.
    // A new step is appended here, and SchemaVersion goes up with it.
    private delegate void Step(SqliteConnection connection, bool created, bool startEngagedWhenNew, TimeProvider time);

    private static readonly Step[] Steps = [CreateVersion1, CreateVersion2, CreateVersion3, CreateVersion4, CreateVersion5, CreateVersion6, CreateVersion7, CreateVersion8, CreateVersion9, CreateVersion10, CreateVersion11, CreateVersion12];

    private static int SchemaVersion => Steps.Length;

    private void Migrate(bool startEngagedWhenNew, TimeProvider time)
    {
        using var connection = Connect();
        Run(connection, "PRAGMA journal_mode = WAL;");
        var version = Convert.ToInt32(Scalar(connection, "PRAGMA user_version;"), CultureInfo.InvariantCulture);
        if (version > SchemaVersion)
        {
            throw new InvalidOperationException($"The database is of a newer version ({version}) than this program knows ({SchemaVersion}).");
        }
        IsNew = version == 0;
        for (var from = version; from < SchemaVersion; from++)
        {
            using var transaction = connection.BeginTransaction();
            Steps[from](connection, IsNew, startEngagedWhenNew, time);
            Run(connection, string.Create(CultureInfo.InvariantCulture, $"PRAGMA user_version = {from + 1};"));
            transaction.Commit();
        }
    }

    // Version 0 to 1: the tables, the triggers that keep the trail append-only and its counters, and the row of the stop
    private static void CreateVersion1(SqliteConnection connection, bool created, bool startEngagedWhenNew, TimeProvider time)
    {
        Run(connection, """
            CREATE TABLE IF NOT EXISTS approvals (
              id TEXT NOT NULL PRIMARY KEY,
              work_item_id TEXT NOT NULL,
              repository TEXT NOT NULL,
              pull_request INTEGER NOT NULL,
              head_sha TEXT NOT NULL,
              steps TEXT NOT NULL,
              approver TEXT NOT NULL,
              approved_at TEXT NOT NULL,
              step_up_at TEXT NULL,
              UNIQUE (repository, pull_request, head_sha, steps)
            );
            CREATE TABLE IF NOT EXISTS audit (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              at TEXT NOT NULL,
              event TEXT NOT NULL,
              subject TEXT NOT NULL,
              order_id TEXT NULL,
              detail TEXT NULL,
              refusal INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS audit_counters (
              id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
              refusals INTEGER NOT NULL
            );
            INSERT OR IGNORE INTO audit_counters (id, refusals) VALUES (1, 0);
            CREATE TRIGGER IF NOT EXISTS audit_counts_refusals AFTER INSERT ON audit WHEN NEW.refusal = 1
              BEGIN UPDATE audit_counters SET refusals = refusals + 1 WHERE id = 1; END;
            CREATE TRIGGER IF NOT EXISTS audit_is_append_only_update BEFORE UPDATE ON audit
              BEGIN SELECT RAISE(ABORT, 'the audit trail is append-only'); END;
            CREATE TRIGGER IF NOT EXISTS audit_is_append_only_delete BEFORE DELETE ON audit
              BEGIN SELECT RAISE(ABORT, 'the audit trail is append-only'); END;
            -- The traveler of an operation reads the trail by subject, newest first (ADR 0056): an index, so that it never reads the whole trail
            CREATE INDEX IF NOT EXISTS audit_by_subject ON audit (subject, id);
            CREATE TABLE IF NOT EXISTS kill_switch (
              id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
              engaged INTEGER NOT NULL CHECK (engaged IN (0, 1))
            );
            """);
        // The row of the stop is always there: a row that is missing later is unknown, and unknown counts as engaged. An engaged stop that was
        // already there stays engaged.
        Run(connection, string.Create(CultureInfo.InvariantCulture,
            $"INSERT INTO kill_switch (id, engaged) VALUES (1, {(created && startEngagedWhenNew ? 1 : 0)}) ON CONFLICT (id) DO UPDATE SET engaged = MAX(engaged, excluded.engaged);"));
        if (created && startEngagedWhenNew)
        {
            SqliteAuditLog.Insert(connection, AuditEvents.InstanceCreatedEntry(time.GetUtcNow(), "database"));
        }
    }

    // Version 1 to 2 (ADR 0017): an approval has a life (waiting, taken, ended) and belongs to a batch of tasks. The unique key of a decision now holds
    // only while the approval is open, so a decision that ended may be approved again; SQLite cannot drop a table constraint, so the table is rebuilt.
    private static void CreateVersion2(SqliteConnection connection, bool created, bool startEngagedWhenNew, TimeProvider time)
    {
        // A file whose version was reset by hand may already hold the new shape: every statement here leaves what is already there
        if (Convert.ToInt32(Scalar(connection, "SELECT COUNT(*) FROM pragma_table_info('approvals') WHERE name = 'state';"), CultureInfo.InvariantCulture) == 0)
        {
            Run(connection, """
                CREATE TABLE approvals_v2 (
                  id TEXT NOT NULL PRIMARY KEY,
                  work_item_id TEXT NOT NULL,
                  repository TEXT NOT NULL,
                  pull_request INTEGER NOT NULL,
                  head_sha TEXT NOT NULL,
                  steps TEXT NOT NULL,
                  approver TEXT NOT NULL,
                  approved_at TEXT NOT NULL,
                  step_up_at TEXT NULL,
                  state TEXT NOT NULL DEFAULT 'Waiting' CHECK (state IN ('Waiting', 'Taken', 'DryRunDone', 'Refused', 'Expired')),
                  batch_id TEXT NULL,
                  ended_at TEXT NULL
                );
                -- An approval of version 1 has no batch and no code: no executor can ever take it, so it ends here instead of waiting for good
                -- (and blocking the same decision from being approved again).
                INSERT INTO approvals_v2 (id, work_item_id, repository, pull_request, head_sha, steps, approver, approved_at, step_up_at, state, ended_at)
                  SELECT id, work_item_id, repository, pull_request, head_sha, steps, approver, approved_at, step_up_at, 'Expired', strftime('%Y-%m-%dT%H:%M:%S.0000000Z', 'now') FROM approvals;
                DROP TABLE approvals;
                ALTER TABLE approvals_v2 RENAME TO approvals;
                """);
        }
        Run(connection, """
            CREATE UNIQUE INDEX IF NOT EXISTS approvals_open_decision ON approvals (repository, pull_request, head_sha, steps) WHERE state IN ('Waiting', 'Taken');
            CREATE INDEX IF NOT EXISTS approvals_by_batch ON approvals (batch_id);
            CREATE TABLE IF NOT EXISTS batches (
              id TEXT NOT NULL PRIMARY KEY,
              work_item_id TEXT NOT NULL,
              approver TEXT NOT NULL,
              created_at TEXT NOT NULL,
              expires_at TEXT NOT NULL,
              delegation_id TEXT NULL,
              digest TEXT NOT NULL,
              state TEXT NOT NULL CHECK (state IN ('Waiting', 'Delivered', 'Done', 'Refused', 'Expired')),
              code TEXT NULL,
              executor TEXT NULL,
              delivered_at TEXT NULL,
              ended_at TEXT NULL,
              refusal TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS batches_by_state ON batches (state, created_at);
            CREATE TABLE IF NOT EXISTS tasks (
              id TEXT NOT NULL PRIMARY KEY,
              batch_id TEXT NOT NULL REFERENCES batches (id),
              sequence INTEGER NOT NULL,
              kind TEXT NOT NULL,
              repository TEXT NOT NULL,
              pull_request INTEGER NOT NULL,
              head_sha TEXT NOT NULL,
              approval_id TEXT NOT NULL,
              result TEXT NULL,
              reason TEXT NULL,
              UNIQUE (batch_id, sequence)
            );
            CREATE TABLE IF NOT EXISTS run_events (
              batch_id TEXT NOT NULL REFERENCES batches (id),
              sequence INTEGER NOT NULL,
              at TEXT NOT NULL,
              type TEXT NOT NULL,
              task_id TEXT NULL,
              detail TEXT NULL,
              previous_hash TEXT NOT NULL,
              hash TEXT NOT NULL,
              PRIMARY KEY (batch_id, sequence)
            );
            CREATE TRIGGER IF NOT EXISTS run_events_are_append_only_update BEFORE UPDATE ON run_events
              BEGIN SELECT RAISE(ABORT, 'the trace of a run is append-only'); END;
            CREATE TRIGGER IF NOT EXISTS run_events_are_append_only_delete BEFORE DELETE ON run_events
              BEGIN SELECT RAISE(ABORT, 'the trace of a run is append-only'); END;
            """);
    }

    // Version 2 to 3: the accounts of the people who sign in, and their sessions (ADR 0018). A session is kept by the hash of its id.
    private static void CreateVersion3(SqliteConnection connection, bool created, bool startEngagedWhenNew, TimeProvider time)
    {
        Run(connection, """
            CREATE TABLE IF NOT EXISTS accounts (
              id TEXT NOT NULL PRIMARY KEY,
              name TEXT NOT NULL,
              role TEXT NOT NULL,
              enabled INTEGER NOT NULL,
              password_hash TEXT NOT NULL,
              created_at TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS accounts_by_name ON accounts (name COLLATE NOCASE);
            CREATE TABLE IF NOT EXISTS sessions (
              id TEXT NOT NULL PRIMARY KEY,
              account_id TEXT NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
              created_at TEXT NOT NULL,
              expires_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS sessions_by_account ON sessions (account_id);
            """);
    }

    // Version 3 to 4: the options that an operator turns on and off (ADR 0023), with when and by whom each was last set
    private static void CreateVersion4(SqliteConnection connection, bool created, bool startEngagedWhenNew, TimeProvider time)
    {
        Run(connection, """
            CREATE TABLE IF NOT EXISTS options (
              id TEXT NOT NULL PRIMARY KEY,
              value INTEGER NOT NULL,
              changed_at TEXT NOT NULL,
              changed_by TEXT NOT NULL
            );
            """);
    }

    // Version 4 to 5: the process that takes the batches is the Orchestrarr Runner (ADR 0026); the column that names it follows
    private static void CreateVersion5(SqliteConnection connection, bool created, bool startEngagedWhenNew, TimeProvider time)
    {
        // Only when the old name is still there: a file that went back to an older version and forward again has the new one already
        if (Convert.ToInt32(Scalar(connection, "SELECT COUNT(*) FROM pragma_table_info('batches') WHERE name = 'executor';"), CultureInfo.InvariantCulture) > 0)
        {
            Run(connection, "ALTER TABLE batches RENAME COLUMN executor TO runner;");
        }
    }

    // Version 5 to 6: the history of what was decided about the problems of the table (ADR 0027): photographs of the approved rows and of the skipped ones
    private static void CreateVersion6(SqliteConnection connection, bool created, bool startEngagedWhenNew, TimeProvider time)
    {
        Run(connection, """
            CREATE TABLE IF NOT EXISTS problem_history (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              row_id TEXT NOT NULL,
              target TEXT NOT NULL,
              state TEXT NOT NULL CHECK (state IN ('Approved', 'Skipped')),
              application TEXT NOT NULL,
              kind TEXT NOT NULL,
              description TEXT NOT NULL,
              repository TEXT NULL,
              pull_request INTEGER NULL,
              head_sha TEXT NULL,
              approval_id TEXT NULL,
              batch_id TEXT NULL,
              at TEXT NOT NULL,
              by TEXT NOT NULL,
              reason TEXT NULL,
              undone_at TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS problem_history_by_time ON problem_history (id DESC);
            CREATE INDEX IF NOT EXISTS problem_history_skips ON problem_history (state, undone_at);
            """);
    }

    // Version 6 to 7: how an approved line of the history ended, written down when it is known (the approval and the run are trimmed, the history is not)
    private static void CreateVersion7(SqliteConnection connection, bool created, bool startEngagedWhenNew, TimeProvider time)
    {
        if (Convert.ToInt32(Scalar(connection, "SELECT COUNT(*) FROM pragma_table_info('problem_history') WHERE name = 'outcome';"), CultureInfo.InvariantCulture) == 0)
        {
            Run(connection, "ALTER TABLE problem_history ADD COLUMN outcome TEXT NULL;");
        }
    }

    // Version 7 to 8: the missions, the mandates, the problems and the dossiers of the restructuring (ADR 0030 to 0032); each is a document with the key it is looked up by
    private static void CreateVersion8(SqliteConnection connection, bool created, bool startEngagedWhenNew, TimeProvider time)
    {
        Run(connection, """
            CREATE TABLE IF NOT EXISTS missions (id TEXT PRIMARY KEY, problem_id TEXT NOT NULL, body TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS missions_by_problem ON missions (problem_id);
            CREATE TABLE IF NOT EXISTS mandates (id TEXT PRIMARY KEY, problem_id TEXT NOT NULL, approval_id TEXT NOT NULL, body TEXT NOT NULL, revoked INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS mandates_by_problem ON mandates (problem_id);
            CREATE INDEX IF NOT EXISTS mandates_by_approval ON mandates (approval_id);
            CREATE TABLE IF NOT EXISTS problems (problem_id TEXT PRIMARY KEY, state TEXT NOT NULL, body TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS problems_by_state ON problems (state);
            CREATE TABLE IF NOT EXISTS dossiers (mission_id TEXT PRIMARY KEY, body TEXT NOT NULL);
            """);
    }

    private static void CreateVersion9(SqliteConnection connection, bool created, bool startEngagedWhenNew, TimeProvider time)
    {
        // The lab machines and their state, and every change of state for ever (the time up, down and in process is computed from them)
        Run(connection, """
            CREATE TABLE IF NOT EXISTS machines (id TEXT PRIMARY KEY, body TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS machine_transitions (id INTEGER PRIMARY KEY AUTOINCREMENT, machine_id TEXT NOT NULL, at TEXT NOT NULL, body TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS machine_transitions_by_machine ON machine_transitions (machine_id, id);
            """);
    }

    private static void CreateVersion10(SqliteConnection connection, bool created, bool startEngagedWhenNew, TimeProvider time)
    {
        // The steps that the runners report as they begin and end (ADR 0100); an open step has no end
        Run(connection, """
            CREATE TABLE IF NOT EXISTS step_spans (id INTEGER PRIMARY KEY AUTOINCREMENT, problem_id TEXT NOT NULL, mission_id TEXT NOT NULL, world TEXT NOT NULL, kind TEXT, repository TEXT, step TEXT NOT NULL,
                started_at TEXT NOT NULL, ended_at TEXT, outcome TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS step_spans_by_end ON step_spans (ended_at);
            CREATE INDEX IF NOT EXISTS step_spans_by_mission ON step_spans (mission_id, step);
            """);
    }

    private static void CreateVersion11(SqliteConnection connection, bool created, bool startEngagedWhenNew, TimeProvider time)
    {
        // The line of validated problems that wait for their turn, kept as one document: a restart does not lose it
        Run(connection, "CREATE TABLE IF NOT EXISTS problem_line (id INTEGER PRIMARY KEY CHECK (id = 1), body TEXT NOT NULL);");
    }

    private static void CreateVersion12(SqliteConnection connection, bool created, bool startEngagedWhenNew, TimeProvider time)
    {
        // The repairs that the control plane holds (the audited branch, the pull request it opened), so that a restart does not send a finished repair back to staging
        Run(connection, "CREATE TABLE IF NOT EXISTS repairs (problem_id TEXT PRIMARY KEY, body TEXT NOT NULL);");
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
