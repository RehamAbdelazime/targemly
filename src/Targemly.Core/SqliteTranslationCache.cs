// SPDX-License-Identifier: AGPL-3.0-only

using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Targemly.Core;

/// <summary>
/// Production L1/L2 translation cache. All operations are serialized by the owning
/// TranslationCache's gate: hot lookups only touch a bounded in-memory LRU;
/// cold lookups use a key-indexed SQLite query. The legacy JSONL is streamed once
/// into SQLite without loading it into RAM or changing any cache keys.
/// </summary>
internal sealed class SqliteTranslationCache : IDisposable
{
    private readonly record struct CacheItem(string Key, string Value);

    private readonly string _legacyFile;
    private readonly string _databaseFile;
    private readonly int _memoryLimit;
    private readonly Dictionary<string, LinkedListNode<CacheItem>> _memory = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheItem> _lru = new();
    private SqliteConnection? _connection;
    private bool _attemptedOpen;
    private bool _disposed;

    public SqliteTranslationCache(string legacyFile, int memoryLimit, int diskLimit)
    {
        _legacyFile = legacyFile;
        _databaseFile = Path.ChangeExtension(legacyFile, ".sqlite3");
        _memoryLimit = Math.Max(1, memoryLimit);
        _ = diskLimit; // legacy parameter retained for binary/test compatibility; SQLite is lossless.
    }

    public int MemoryCount => _memory.Count;

    public bool TryGet(string key, out string value)
    {
        if (_memory.TryGetValue(key, out var node))
        {
            Touch(node);
            value = node.Value.Value;
            return true;
        }

        if (EnsureOpen())
        {
            try
            {
                using var command = _connection!.CreateCommand();
                command.CommandText = "SELECT translated_text FROM translations WHERE cache_key = $key LIMIT 1";
                command.Parameters.AddWithValue("$key", key);
                if (command.ExecuteScalar() is string saved && saved.Length > 0)
                {
                    PutInMemory(key, saved);
                    value = saved;
                    return true;
                }
            }
            catch (Exception error) when (StorageFailure(error))
            {
                DisableStorage(error); // In-memory cache and translation continue to work.
            }
        }

        value = "";
        return false;
    }

    /// <returns>False if the existing hot memory value was unchanged.</returns>
    public bool Store(string key, string value)
    {
        if (_memory.TryGetValue(key, out var node) && node.Value.Value == value)
        {
            Touch(node);
            return false;
        }

        PutInMemory(key, value);
        if (EnsureOpen())
        {
            try
            {
                using var command = _connection!.CreateCommand();
                command.CommandText = """
                    INSERT INTO translations (cache_key, translated_text)
                    VALUES ($key, $value)
                    ON CONFLICT(cache_key) DO UPDATE SET translated_text = excluded.translated_text
                    """;
                command.Parameters.AddWithValue("$key", key);
                command.Parameters.AddWithValue("$value", value);
                command.ExecuteNonQuery();
            }
            catch (Exception error) when (StorageFailure(error))
            {
                DisableStorage(error);
            }
        }
        return true;
    }

    private void Touch(LinkedListNode<CacheItem> node)
    {
        _lru.Remove(node);
        _lru.AddFirst(node);
    }

    private void PutInMemory(string key, string value)
    {
        if (_memory.TryGetValue(key, out var node))
        {
            node.Value = new CacheItem(key, value);
            Touch(node);
            return;
        }

        var added = _lru.AddFirst(new CacheItem(key, value));
        _memory.Add(key, added);
        if (_memory.Count > _memoryLimit)
        {
            var oldest = _lru.Last!;
            _memory.Remove(oldest.Value.Key);
            _lru.RemoveLast();
        }
    }

    private bool EnsureOpen()
    {
        if (_connection is not null) return true;
        if (_attemptedOpen || _disposed) return false;
        _attemptedOpen = true;
        SqliteConnection? connection = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_databaseFile)!);
            connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = _databaseFile,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
                DefaultTimeout = 1,
            }.ToString());
            connection.Open();
            Execute(connection, "PRAGMA busy_timeout = 500");
            Execute(connection, "PRAGMA journal_mode = WAL");
            Execute(connection, "PRAGMA synchronous = NORMAL");
            // SQLite's own page cache is capped at ~1 MiB; L1 is independently bounded.
            Execute(connection, "PRAGMA cache_size = -1024");
            Execute(connection, """
                CREATE TABLE IF NOT EXISTS translations (
                    id INTEGER PRIMARY KEY,
                    cache_key TEXT NOT NULL UNIQUE,
                    translated_text TEXT NOT NULL
                )
                """);

            MigrateLegacy(connection);
            _connection = connection;
            return true;
        }
        catch (Exception error) when (StorageFailure(error))
        {
            connection?.Dispose();
            SubtitleLog.Write("Translation cache open failed: " + error.GetType().Name + "; memory-only fallback");
            return false;
        }
    }

    private void MigrateLegacy(SqliteConnection connection)
    {
        if (!File.Exists(_legacyFile)) return;
        // Merge with a temporary SQLite table: the LAST line in JSONL wins
        // within that legacy file, but an existing SQLite value ALWAYS wins
        // over legacy. Re-import is safe even when renaming JSONL fails.
        using (var transaction = connection.BeginTransaction())
        {
            using (var create = connection.CreateCommand())
            {
                create.Transaction = transaction;
                create.CommandText = "CREATE TEMP TABLE legacy_import_buffer(cache_key TEXT PRIMARY KEY, translated_text TEXT NOT NULL)";
                create.ExecuteNonQuery();
            }
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO legacy_import_buffer (cache_key, translated_text)
                VALUES ($key, $value)
                ON CONFLICT(cache_key) DO UPDATE SET translated_text = excluded.translated_text
                """;
            var keyParam = insert.Parameters.Add("$key", SqliteType.Text);
            var valueParam = insert.Parameters.Add("$value", SqliteType.Text);
            foreach (var line in File.ReadLines(_legacyFile, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                string[]? pair;
                try { pair = JsonSerializer.Deserialize(line, CacheJson.Default.StringArray); }
                catch (JsonException) { continue; }
                if (pair is not { Length: 2 } || string.IsNullOrEmpty(pair[0]) || string.IsNullOrEmpty(pair[1])) continue;
                keyParam.Value = pair[0];
                valueParam.Value = pair[1];
                insert.ExecuteNonQuery();
            }
            using (var merge = connection.CreateCommand())
            {
                merge.Transaction = transaction;
                merge.CommandText = """
                    INSERT OR IGNORE INTO translations(cache_key, translated_text)
                    SELECT cache_key, translated_text FROM legacy_import_buffer
                    """;
                merge.ExecuteNonQuery();
            }
            using (var cleanup = connection.CreateCommand())
            {
                cleanup.Transaction = transaction;
                cleanup.CommandText = "DROP TABLE legacy_import_buffer";
                cleanup.ExecuteNonQuery();
            }
            // No trimming: older translations remain available forever.
            transaction.Commit();
        }

        try
        {
            var archived = _legacyFile + ".migrated";
            if (File.Exists(archived)) archived += "." + Guid.NewGuid().ToString("N");
            File.Move(_legacyFile, archived, overwrite: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Keep the original file untouched; importing again is safe.
        }
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static bool StorageFailure(Exception error) => error is
        SqliteException or IOException or UnauthorizedAccessException or
        InvalidOperationException or DllNotFoundException or TypeInitializationException or
        BadImageFormatException;

    private void DisableStorage(Exception? error = null)
    {
        if (error is not null)
            SubtitleLog.Write("Translation cache storage failed: " + error.GetType().Name + "; memory-only fallback");
        _connection?.Dispose();
        _connection = null;
        _attemptedOpen = true; // Never keep retrying a failing disk/native DLL mid-game.
    }

    public void Dispose()
    {
        _disposed = true;
        DisableStorage();
    }
}
