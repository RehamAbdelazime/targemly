// SPDX-License-Identifier: AGPL-3.0-only
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Targemly.Core;

/// <summary>
/// Permanent, append-only record of accepted on-screen subtitles. This is NOT
/// an LRU cache or the last-200-lines UI history. It imports all historical
/// JSON entries on first use without rewriting the original file.
/// </summary>
public sealed class TranslationArchive : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly object gate = new();
    private bool disposed;

    public TranslationArchive(string databaseFile, string? legacyHistoryFile = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseFile);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databaseFile))!);
        connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databaseFile,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            Execute("PRAGMA busy_timeout=1500");
            Execute("PRAGMA journal_mode=WAL");
            Execute("PRAGMA synchronous=FULL");
            Execute("""
                CREATE TABLE IF NOT EXISTS accepted_subtitles (
                    event_key TEXT PRIMARY KEY NOT NULL,
                    time_utc TEXT NOT NULL,
                    source TEXT NOT NULL,
                    translation TEXT NOT NULL,
                    origin TEXT NOT NULL
                )
                """);
            Execute("CREATE TABLE IF NOT EXISTS archive_metadata (name TEXT PRIMARY KEY NOT NULL, value TEXT NOT NULL)");
            if (!string.IsNullOrWhiteSpace(legacyHistoryFile) && File.Exists(legacyHistoryFile))
            {
                using var check = connection.CreateCommand();
                check.CommandText = "SELECT value FROM archive_metadata WHERE name='initial_history_import'";
                if (check.ExecuteScalar() is null)
                {
                    // Corrupt legacy JSON must not prevent startup or new archival writes;
                    // the user's original file remains unchanged for recovery.
                    try
                    {
                        ImportLegacy(legacyHistoryFile);
                        Execute("INSERT OR IGNORE INTO archive_metadata(name, value) VALUES ('initial_history_import', 'complete')");
                    }
                    catch (JsonException) { /* leave marker absent: retry only if input is later repaired */ }
                }
            }
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private void Execute(string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Import is idempotent; source JSON is never edited or truncated.</summary>
    public void ImportLegacy(string historyFile)
    {
        if (!File.Exists(historyFile)) return;
        using var json = JsonDocument.Parse(File.ReadAllText(historyFile));
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new JsonException("Invalid legacy history structure.");
        lock (gate)
        {
            ThrowIfDisposed();
            using var transaction = connection.BeginTransaction();
            var ordinal = 0;
            foreach (var item in entries.EnumerateArray())
            {
                ordinal++;
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.String ||
                    !item.TryGetProperty("translation", out var translation) || translation.ValueKind != JsonValueKind.String) continue;
                var date = item.TryGetProperty("date", out var time) && time.ValueKind == JsonValueKind.String
                    ? time.GetString() ?? string.Empty : string.Empty;
                var origin = item.TryGetProperty("origin", out var originField) && originField.ValueKind == JsonValueKind.String
                    ? originField.GetString() ?? string.Empty : string.Empty;
                // Stable historic record ID independent of its position in a rotating
                // last-200 history file. Prevent duplicate imports across restarts.
                var historicId = item.TryGetProperty("id", out var field) && field.ValueKind == JsonValueKind.Number
                    ? field.GetRawText() : "pos:" + ordinal;
                var eventKey = "legacy:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(historyFile + "\n" + historicId + "\n" + date + "\n" + source.GetString() + "\n" + translation.GetString())));
                Insert(eventKey, date, source.GetString()!, translation.GetString()!, origin, transaction);
            }
            transaction.Commit();
        }
    }

    public void Append(string source, string translation, LineOrigin origin, DateTime? timestamp = null)
    {
        if (string.IsNullOrWhiteSpace(translation)) return;
        lock (gate)
        {
            ThrowIfDisposed();
            Insert(Guid.NewGuid().ToString("N"), (timestamp ?? DateTime.UtcNow).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                source, translation, origin.ToString().ToLowerInvariant(), null);
        }
    }

    private void Insert(string key, string date, string source, string translation, string origin, SqliteTransaction? tx)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO accepted_subtitles(event_key, time_utc, source, translation, origin)
            VALUES ($key, $date, $source, $translation, $origin)
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$date", date);
        cmd.Parameters.AddWithValue("$source", source);
        cmd.Parameters.AddWithValue("$translation", translation);
        cmd.Parameters.AddWithValue("$origin", origin);
        cmd.ExecuteNonQuery();
    }

    public long Count
    {
        get
        {
            lock (gate)
            {
                ThrowIfDisposed();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM accepted_subtitles";
                return (long)(cmd.ExecuteScalar() ?? 0L);
            }
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            connection.Dispose();
        }
    }
}
