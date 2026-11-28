using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Merge.Core;

public sealed record SavedScenario(string Name, TableOperation[] Operations)
{
    public override string ToString() => Name;
}

public sealed record HistoryEntry(DateTimeOffset Time, string Action, string Table, int? Rows, string Result);

public sealed class WorkspaceStore(string path)
{
    private static readonly JsonSerializerOptions ScenarioJson = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = path,
        DefaultTimeout = 5
    }.ToString();

    public void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS scenarios (
                name TEXT PRIMARY KEY COLLATE NOCASE,
                operations TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS history (
                id INTEGER PRIMARY KEY,
                time TEXT NOT NULL,
                action TEXT NOT NULL,
                table_name TEXT NOT NULL,
                rows INTEGER,
                result TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<SavedScenario> LoadScenarios()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name, operations FROM scenarios ORDER BY name COLLATE NOCASE";
        using var reader = command.ExecuteReader();
        var scenarios = new List<SavedScenario>();
        while (reader.Read())
        {
            var steps = JsonSerializer.Deserialize<TableOperation[]>(reader.GetString(1), ScenarioJson)
                ?? throw new InvalidDataException("Сценарий в базе данных повреждён.");
            scenarios.Add(new(reader.GetString(0), steps));
        }
        return scenarios;
    }

    public void SaveScenario(SavedScenario scenario, bool replace = false)
    {
        if (string.IsNullOrWhiteSpace(scenario.Name) || scenario.Operations.Length == 0)
            throw new InvalidDataException("Сценарию нужны имя и хотя бы один шаг.");
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO scenarios (name, operations) VALUES ($name, $operations)" +
            (replace ? " ON CONFLICT(name) DO UPDATE SET operations = excluded.operations" : "");
        command.Parameters.AddWithValue("$name", scenario.Name);
        command.Parameters.AddWithValue("$operations", JsonSerializer.Serialize(scenario.Operations, ScenarioJson));
        command.ExecuteNonQuery();
    }

    public void DeleteScenario(string name)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM scenarios WHERE name = $name";
        command.Parameters.AddWithValue("$name", name);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<HistoryEntry> LoadHistory(int limit = 150)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT time, action, table_name, rows, result FROM history ORDER BY id DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        var entries = new List<HistoryEntry>();
        while (reader.Read())
            entries.Add(new(DateTimeOffset.Parse(reader.GetString(0), CultureInfo.InvariantCulture),
                reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt32(3),
                reader.GetString(4)));
        return entries;
    }

    public void AddHistory(HistoryEntry entry)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO history (time, action, table_name, rows, result)
            VALUES ($time, $action, $table, $rows, $result)
            """;
        command.Parameters.AddWithValue("$time", entry.Time.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$action", entry.Action);
        command.Parameters.AddWithValue("$table", entry.Table);
        command.Parameters.AddWithValue("$rows", (object?)entry.Rows ?? DBNull.Value);
        command.Parameters.AddWithValue("$result", entry.Result);
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
