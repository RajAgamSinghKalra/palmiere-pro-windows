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
}
