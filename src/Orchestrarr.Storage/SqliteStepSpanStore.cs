using System.Globalization;
using Microsoft.Data.Sqlite;
using Orchestrarr.Core.Metrics;

namespace Orchestrarr.Storage;

/// <summary>The steps that the runners report, in the SQLite file of the control plane (ADR 0100): they are kept, so that the dashboard still has the history after a restart.</summary>
public sealed class SqliteStepSpanStore(SqliteDatabase database) : IStepSpanStore
{
    private const int Retention = 31;

    public void Begin(StepSpan span)
    {
        ArgumentNullException.ThrowIfNull(span);
        SqliteDatabase.Guard(() =>
        {
            database.Atomically(() =>
            {
                using var connection = database.ConnectShared();
                using (var close = connection.CreateCommand())
                {
                    close.CommandText = "UPDATE step_spans SET ended_at = $at, outcome = $outcome WHERE mission_id = $mission AND step = $step AND ended_at IS NULL;";
                    close.Parameters.AddWithValue("$at", Text(span.StartedAt));
                    close.Parameters.AddWithValue("$outcome", InMemoryStepSpanStore.Abandoned);
                    close.Parameters.AddWithValue("$mission", span.MissionId ?? string.Empty);
                    close.Parameters.AddWithValue("$step", span.Step);
                    close.ExecuteNonQuery();
                }
                using (var purge = connection.CreateCommand())
                {
                    // Nothing older than the longest period of the dashboard (thirty days) is read again
                    purge.CommandText = "DELETE FROM step_spans WHERE started_at < $before;";
                    purge.Parameters.AddWithValue("$before", Text(span.StartedAt.AddDays(-Retention)));
                    purge.ExecuteNonQuery();
                }
                using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO step_spans (problem_id, mission_id, world, kind, repository, step, started_at, ended_at, outcome) VALUES ($problem, $mission, $world, $kind, $repository, $step, $at, NULL, $outcome);";
                insert.Parameters.AddWithValue("$problem", span.ProblemId);
                insert.Parameters.AddWithValue("$mission", span.MissionId ?? string.Empty);
                insert.Parameters.AddWithValue("$world", span.World);
                insert.Parameters.AddWithValue("$kind", (object?)span.Kind ?? DBNull.Value);
                insert.Parameters.AddWithValue("$repository", (object?)span.Repository ?? DBNull.Value);
                insert.Parameters.AddWithValue("$step", span.Step);
                insert.Parameters.AddWithValue("$at", Text(span.StartedAt));
                insert.Parameters.AddWithValue("$outcome", StepOutcomes.Running);
                insert.ExecuteNonQuery();
            });
            return true;
        });
    }

    public bool End(string missionId, string step, DateTimeOffset at, string outcome) => SqliteDatabase.Guard(() =>
    {
        using var connection = database.ConnectShared();
        using var command = connection.CreateCommand();
        // The newest open step of that mission and name; never before its own start
        command.CommandText = """
            UPDATE step_spans SET ended_at = MAX($at, started_at), outcome = $outcome
            WHERE id = (SELECT id FROM step_spans WHERE mission_id = $mission AND step = $step AND ended_at IS NULL ORDER BY id DESC LIMIT 1);
            """;
        command.Parameters.AddWithValue("$at", Text(at));
        command.Parameters.AddWithValue("$outcome", outcome);
        command.Parameters.AddWithValue("$mission", missionId);
        command.Parameters.AddWithValue("$step", step);
        return command.ExecuteNonQuery() > 0;
    });

    public IReadOnlyList<StepSpan> Since(DateTimeOffset since) => SqliteDatabase.Guard(() =>
    {
        using var connection = database.ConnectShared();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT problem_id, mission_id, world, kind, repository, step, started_at, ended_at, outcome FROM step_spans WHERE ended_at IS NULL OR ended_at >= $since ORDER BY id;";
        command.Parameters.AddWithValue("$since", Text(since));
        using var reader = command.ExecuteReader();
        var spans = new List<StepSpan>();
        while (reader.Read())
        {
            spans.Add(new StepSpan(reader.GetString(0), reader.GetString(1) is { Length: > 0 } mission ? mission : null, reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetString(5), Parse(reader.GetString(6)), reader.IsDBNull(7) ? null : Parse(reader.GetString(7)), reader.GetString(8)));
        }
        return spans;
    });

    // ISO 8601 in UTC, so that the text sorts like the time
    private static string Text(DateTimeOffset at) => at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
