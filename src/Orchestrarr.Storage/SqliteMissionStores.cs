using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Storage;

/// <summary>
/// The stores of the missions, the mandates, the problems and the dossiers in the SQLite file. Each entity is a document kept under the key it is looked up by; the
/// domain decides what a valid change is, the store only remembers it. A read or a write that fails raises the unavailable failure, like the other stores.
/// </summary>
internal static class MissionJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Read<T>(object? body) where T : class
    {
        try
        {
            return body is string text ? JsonSerializer.Deserialize<T>(text, Options) : null;
        }
        catch (JsonException)
        {
            // An unreadable document is the same failure as an unreachable file: the endpoints answer 503, the sweep does not skip it
            throw new StorageUnavailableException("a stored document of the missions cannot be read");
        }
    }
}

public sealed class SqliteMissionStore(SqliteDatabase database) : IMissionStore
{
    public Mission? Get(string id) => SqliteDatabase.Guard(() => MissionJson.Read<Mission>(Scalar(database, "SELECT body FROM missions WHERE id = $key;", id)));

    public void Save(Mission mission)
    {
        ArgumentNullException.ThrowIfNull(mission);
        SqliteDatabase.Guard(() =>
        {
            using var connection = database.ConnectShared();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO missions (id, problem_id, body) VALUES ($id, $problem, $body) ON CONFLICT(id) DO UPDATE SET body = excluded.body;";
            command.Parameters.AddWithValue("$id", mission.Id);
            command.Parameters.AddWithValue("$problem", mission.ProblemId);
            command.Parameters.AddWithValue("$body", MissionJson.Write(mission));
            command.ExecuteNonQuery();
            return true;
        });
    }

    public IReadOnlyList<Mission> ForProblem(string problemId) => SqliteDatabase.Guard(() =>
    {
        using var connection = database.ConnectShared();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT body FROM missions WHERE problem_id = $problem ORDER BY rowid;";
        command.Parameters.AddWithValue("$problem", problemId);
        return Bodies<Mission>(command);
    });

    public IReadOnlyList<Mission> Recent(int limit) => SqliteDatabase.Guard(() =>
    {
        using var connection = database.ConnectShared();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT body FROM missions ORDER BY rowid DESC LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", Math.Max(limit, 0));
        return Bodies<Mission>(command);
    });

    public IReadOnlyList<Mission> Open() => SqliteDatabase.Guard(() =>
    {
        using var connection = database.ConnectShared();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT body FROM missions WHERE json_extract(body, '$.state') NOT IN ('Accepted', 'Ended') ORDER BY rowid;";
        return Bodies<Mission>(command);
    });

    internal static object? Scalar(SqliteDatabase database, string sql, string key)
    {
        using var connection = database.ConnectShared();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar();
    }

    /// <summary>The documents of a query that takes its keys as one JSON array (<c>json_each($keys)</c>): one read for a page of a screen, the SQL a constant and the keys a bound value.</summary>
    internal static IReadOnlyList<T> BodiesIn<T>(SqliteDatabase database, string sql, IReadOnlyCollection<string> keys) where T : class
    {
        if (keys.Count == 0)
        {
            return [];
        }
        using var connection = database.ConnectShared();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$keys", MissionJson.Write(keys));
        return Bodies<T>(command);
    }

    internal static IReadOnlyList<T> Bodies<T>(SqliteCommand command) where T : class
    {
        var list = new List<T>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            // A row that cannot be read is a failure of the store, never a row that is left out: the sweep that stops problems must not skip one
            list.Add(MissionJson.Read<T>(reader.GetString(0)) ?? throw new StorageUnavailableException("a stored document of the missions cannot be read"));
        }
        return list;
    }
}

public sealed class SqliteMandateLedger(SqliteDatabase database) : IMandateLedger
{
    public void Record(Mandate mandate)
    {
        ArgumentNullException.ThrowIfNull(mandate);
        SqliteDatabase.Guard(() =>
        {
            using var connection = database.ConnectShared();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO mandates (id, problem_id, approval_id, body) VALUES ($id, $problem, $approval, $body) ON CONFLICT(id) DO NOTHING;";
            command.Parameters.AddWithValue("$id", mandate.Id);
            command.Parameters.AddWithValue("$problem", mandate.ProblemId);
            command.Parameters.AddWithValue("$approval", mandate.ApprovalId);
            command.Parameters.AddWithValue("$body", MissionJson.Write(mandate));
            command.ExecuteNonQuery();
            return true;
        });
    }

    public Mandate? Get(string id) => SqliteDatabase.Guard(() => MissionJson.Read<Mandate>(SqliteMissionStore.Scalar(database, "SELECT body FROM mandates WHERE id = $key;", id)));

    public IReadOnlyDictionary<string, Mandate> GetMany(IReadOnlyCollection<string> ids) =>
        SqliteDatabase.Guard(() => SqliteMissionStore.BodiesIn<Mandate>(database, "SELECT body FROM mandates WHERE id IN (SELECT value FROM json_each($keys));", ids).ToDictionary(mandate => mandate.Id, StringComparer.Ordinal));

    public IReadOnlySet<string> RevokedAmong(IReadOnlyCollection<string> ids) => SqliteDatabase.Guard(() =>
    {
        var revoked = new HashSet<string>(StringComparer.Ordinal);
        if (ids.Count == 0)
        {
            return revoked;
        }
        using var connection = database.ConnectShared();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM mandates WHERE revoked = 1 AND id IN (SELECT value FROM json_each($keys));";
        command.Parameters.AddWithValue("$keys", MissionJson.Write(ids));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            revoked.Add(reader.GetString(0));
        }
        return revoked;
    });

    public int CountForProblem(string problemId) => SqliteDatabase.Guard(() => Convert.ToInt32(SqliteMissionStore.Scalar(database, "SELECT COUNT(*) FROM mandates WHERE problem_id = $key;", problemId), System.Globalization.CultureInfo.InvariantCulture));

    public int CountForRun(string problemId, string approvalId) => SqliteDatabase.Guard(() =>
    {
        using var connection = database.ConnectShared();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM mandates WHERE problem_id = $problem AND approval_id = $approval;";
        command.Parameters.AddWithValue("$problem", problemId);
        command.Parameters.AddWithValue("$approval", approvalId);
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    });

    public int CountForApproval(string approvalId) => SqliteDatabase.Guard(() => Convert.ToInt32(SqliteMissionStore.Scalar(database, "SELECT COUNT(*) FROM mandates WHERE approval_id = $key;", approvalId), System.Globalization.CultureInfo.InvariantCulture));

    public void Revoke(string id) => SqliteDatabase.Guard(() =>
    {
        using var connection = database.ConnectShared();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE mandates SET revoked = 1 WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
        return true;
    });

    public bool IsRevoked(string id) => SqliteDatabase.Guard(() => Convert.ToInt32(SqliteMissionStore.Scalar(database, "SELECT revoked FROM mandates WHERE id = $key;", id), System.Globalization.CultureInfo.InvariantCulture) == 1);

    public void Extend(string id, DateTimeOffset expiresAt)
    {
        if (Get(id) is not { } mandate || expiresAt <= mandate.ExpiresAt)
        {
            return;
        }
        SqliteDatabase.Guard(() =>
        {
            using var connection = database.ConnectShared();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE mandates SET body = $body WHERE id = $id;";
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$body", MissionJson.Write(mandate with { ExpiresAt = expiresAt }));
            command.ExecuteNonQuery();
            return true;
        });
    }
}

public sealed class SqliteProblemStore(SqliteDatabase database) : IProblemStore
{
    public ProblemRun? Get(string problemId) => SqliteDatabase.Guard(() => MissionJson.Read<ProblemRun>(SqliteMissionStore.Scalar(database, "SELECT body FROM problems WHERE problem_id = $key;", problemId)));

    public IReadOnlyDictionary<string, ProblemRun> GetMany(IReadOnlyCollection<string> problemIds) =>
        SqliteDatabase.Guard(() => SqliteMissionStore.BodiesIn<ProblemRun>(database, "SELECT body FROM problems WHERE problem_id IN (SELECT value FROM json_each($keys));", problemIds).ToDictionary(run => run.ProblemId, StringComparer.Ordinal));

    public IReadOnlyList<ProblemRun> InProgress() => InState(ProblemState.InProgress);

    public IReadOnlyList<ProblemRun> Escalated() => InState(ProblemState.Escalated);

    public IReadOnlyList<ProblemRun> Finished(int limit) => SqliteDatabase.Guard(() =>
    {
        using var connection = database.ConnectShared();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT body FROM problems WHERE state IN ('Closed', 'Failed', 'SetAside') ORDER BY COALESCE(json_extract(body, '$.endedAt'), json_extract(body, '$.startedAt')) DESC LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", Math.Max(0, limit));
        return SqliteMissionStore.Bodies<ProblemRun>(command);
    });

    private IReadOnlyList<ProblemRun> InState(ProblemState state) => SqliteDatabase.Guard(() =>
    {
        using var connection = database.ConnectShared();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT body FROM problems WHERE state = $state;";
        command.Parameters.AddWithValue("$state", state.ToString());
        return SqliteMissionStore.Bodies<ProblemRun>(command);
    });

    public void Save(ProblemRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        SqliteDatabase.Guard(() =>
        {
            using var connection = database.ConnectShared();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO problems (problem_id, state, body) VALUES ($id, $state, $body) ON CONFLICT(problem_id) DO UPDATE SET state = excluded.state, body = excluded.body;";
            command.Parameters.AddWithValue("$id", run.ProblemId);
            command.Parameters.AddWithValue("$state", run.State.ToString());
            command.Parameters.AddWithValue("$body", MissionJson.Write(run));
            command.ExecuteNonQuery();
            return true;
        });
    }
}

public sealed class SqliteDossierStore(SqliteDatabase database) : IDossierStore
{
    public Dossier? Get(string missionId) => SqliteDatabase.Guard(() => MissionJson.Read<Dossier>(SqliteMissionStore.Scalar(database, "SELECT body FROM dossiers WHERE mission_id = $key;", missionId)));

    public IReadOnlyDictionary<string, Dossier> GetMany(IReadOnlyCollection<string> missionIds) =>
        SqliteDatabase.Guard(() => SqliteMissionStore.BodiesIn<Dossier>(database, "SELECT body FROM dossiers WHERE mission_id IN (SELECT value FROM json_each($keys));", missionIds).ToDictionary(dossier => dossier.MissionId, StringComparer.Ordinal));

    public void Save(Dossier dossier)
    {
        ArgumentNullException.ThrowIfNull(dossier);
        SqliteDatabase.Guard(() =>
        {
            using var connection = database.ConnectShared();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO dossiers (mission_id, body) VALUES ($id, $body) ON CONFLICT(mission_id) DO UPDATE SET body = excluded.body;";
            command.Parameters.AddWithValue("$id", dossier.MissionId);
            command.Parameters.AddWithValue("$body", MissionJson.Write(dossier));
            command.ExecuteNonQuery();
            return true;
        });
    }
}

/// <summary>The unit of work of the SQLite stores of the missions: one write transaction for everything written inside it.</summary>
public sealed class SqliteMissionUnit(SqliteDatabase database) : IMissionUnit
{
    public void Atomically(Action work)
    {
        MissionUnitWork.RequireSynchronous(work);
        SqliteDatabase.Guard(() =>
        {
            database.Atomically(work);
            return true;
        });
    }
}

/// <summary>The repairs that the control plane holds, in its SQLite file: a restart does not forget the branch that was audited nor the pull request that was opened.</summary>
public sealed class SqliteRepairStore(SqliteDatabase database) : IRepairStore
{
    public HeldRepair? Get(string problemId) => SqliteDatabase.Guard(() => MissionJson.Read<HeldRepair>(SqliteMissionStore.Scalar(database, "SELECT body FROM repairs WHERE problem_id = $key;", problemId)));

    public void Write(string problemId, HeldRepair repair)
    {
        ArgumentNullException.ThrowIfNull(repair);
        SqliteDatabase.Guard(() =>
        {
            using var connection = database.ConnectShared();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO repairs (problem_id, body) VALUES ($problem, $body) ON CONFLICT(problem_id) DO UPDATE SET body = excluded.body;";
            command.Parameters.AddWithValue("$problem", problemId);
            command.Parameters.AddWithValue("$body", MissionJson.Write(repair));
            command.ExecuteNonQuery();
            return true;
        });
    }

    public void Remove(string problemId) => SqliteDatabase.Guard(() =>
    {
        using var connection = database.ConnectShared();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM repairs WHERE problem_id = $problem;";
        command.Parameters.AddWithValue("$problem", problemId);
        return command.ExecuteNonQuery();
    });

    public IReadOnlyList<(string ProblemId, HeldRepair Repair)> All() => SqliteDatabase.Guard(() =>
    {
        using var connection = database.ConnectShared();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT problem_id, body FROM repairs ORDER BY rowid;";
        using var reader = command.ExecuteReader();
        var held = new List<(string, HeldRepair)>();
        while (reader.Read())
        {
            held.Add((reader.GetString(0), MissionJson.Read<HeldRepair>(reader.GetString(1))!));
        }
        return (IReadOnlyList<(string, HeldRepair)>)held;
    });
}

/// <summary>The line of validated problems in the SQLite file of the control plane: what waited before a restart waits again.</summary>
public sealed class SqliteProblemLineStore(SqliteDatabase database) : IProblemLineStore
{
    public IReadOnlyList<QueuedProblem> Load() =>
        SqliteDatabase.Guard(() => MissionJson.Read<List<QueuedProblem>>(SqliteMissionStore.Scalar(database, "SELECT body FROM problem_line WHERE id = $key;", "1"))) ?? [];

    public void Write(IReadOnlyList<QueuedProblem> line)
    {
        ArgumentNullException.ThrowIfNull(line);
        SqliteDatabase.Guard(() =>
        {
            using var connection = database.ConnectShared();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO problem_line (id, body) VALUES (1, $body) ON CONFLICT(id) DO UPDATE SET body = excluded.body;";
            command.Parameters.AddWithValue("$body", MissionJson.Write(line.ToList()));
            command.ExecuteNonQuery();
            return true;
        });
    }
}
