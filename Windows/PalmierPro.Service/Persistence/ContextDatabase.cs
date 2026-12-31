using System.Text.Json;
using Microsoft.Data.Sqlite;
using PalmierPro.Windows.Contracts;
using PalmierPro.Windows.Infrastructure;

namespace PalmierPro.Windows.Persistence;

public sealed class ContextDatabase
{
    private readonly string _connectionString;

    public ContextDatabase(LocalPaths paths)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.Database,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS context_snapshots (
                revision INTEGER PRIMARY KEY,
                captured_at TEXT NOT NULL,
                json TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS audit_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                created_at TEXT NOT NULL,
                category TEXT NOT NULL,
                summary TEXT NOT NULL,
                json TEXT
            );
            CREATE TABLE IF NOT EXISTS export_jobs (
                id TEXT PRIMARY KEY,
                output_path TEXT NOT NULL COLLATE NOCASE,
                status TEXT NOT NULL,
                created_at TEXT NOT NULL,
                json TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS export_jobs_active_path ON export_jobs(output_path)
                WHERE status IN ('submitting','queued','unknown');
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SaveSnapshotAsync(ContextSnapshot snapshot, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO context_snapshots(revision, captured_at, json)
            VALUES ($revision, $capturedAt, $json);
            DELETE FROM context_snapshots
            WHERE revision NOT IN (SELECT revision FROM context_snapshots ORDER BY revision DESC LIMIT 128);
            """;
        command.Parameters.AddWithValue("$revision", snapshot.Revision);
        command.Parameters.AddWithValue("$capturedAt", snapshot.CapturedAt.ToString("O"));
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(snapshot, JsonDefaults.Options));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AppendAuditAsync(string category, string summary, object? data, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO audit_events(created_at, category, summary, json)
            VALUES ($createdAt, $category, $summary, $json);
            """;
        command.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$category", category);
        command.Parameters.AddWithValue("$summary", summary);
        command.Parameters.AddWithValue("$json", data is null ? DBNull.Value : JsonSerializer.Serialize(data, JsonDefaults.Options));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> TryReserveExportAsync(string id, string outputPath, object data, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO export_jobs(id, output_path, status, created_at, json)
            VALUES ($id, $path, 'submitting', $createdAt, $json);
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$path", outputPath);
        command.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(data, JsonDefaults.Options));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task CompleteExportAsync(string id, string status, object data, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE export_jobs SET status = $status, json = $json WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(data, JsonDefaults.Options));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ExportJobReceipt>> ListExportsAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, output_path, status, created_at, json FROM export_jobs ORDER BY created_at DESC LIMIT 200;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var jobs = new List<ExportJobReceipt>();
        while (await reader.ReadAsync(cancellationToken))
        {
            using var data = JsonDocument.Parse(reader.GetString(4));
            jobs.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), data.RootElement.Clone(), File.Exists(reader.GetString(1))));
        }
        return jobs;
    }
}

public sealed record ExportJobReceipt(string JobId, string OutputPath, string Status, string CreatedAt, JsonElement Data, bool OutputExists);
