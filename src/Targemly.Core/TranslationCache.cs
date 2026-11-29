// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace Targemly.Core;

/// <summary>
/// Translation cache. Shared() uses a bounded RAM LRU with context-aware SQLite persistence.
/// Direct instances keep the original JSONL behavior for backwards compatibility and tests.
/// Engine and language pairs are isolated by distinct filenames.
/// </summary>
/// <remarks>
/// The legacy JSONL backend writes JSON string pairs. The Shared SQLite backend migrates that file
/// on first access and keeps only HybridMemoryLimit values in RAM; disk errors leave an in-memory cache.
/// </remarks>
public sealed class TranslationCache : IDisposable
{
    public const int DefaultLimit = 20_000;
    public const int HybridMemoryLimit = 750;
    public const int HybridDiskLimit = 20_000;
    /// <summary>Dosya adındaki biçim sürümü: çeviri öncesi temizlik kuralları değişince eski çeviriler bırakılabilsin.</summary>
    public const int FormatVersion = 1;

    private static readonly UTF8Encoding NoBom = new(false);
    private static readonly ConcurrentDictionary<string, TranslationCache> Opened = new(StringComparer.OrdinalIgnoreCase);

    private readonly string? _file;
    // Only the production Shared() path opts in; direct JSONL caches retain their original behavior.
    private readonly SqliteTranslationCache? _sqlite;
    private readonly int _limit;
    private readonly object _gate = new();
    private readonly Dictionary<string, (string Value, long Used)> _entries = new(StringComparer.Ordinal);
    private long _tick;
    private bool _loaded;
    /// <summary>Dosyadaki satır sayısı (yinelenenler ve atılanlar dahil).</summary>
    private int _fileLines;

    /// <param name="file">null ise önbellek yalnız bellekte tutulur (testler, geçici çevirmenler).</param>
    /// <param name="engine">Motor adı (<see cref="Shared"/> verir); altyazı günlüğünde çevirinin hangi motordan geldiği görünür.</param>
    public TranslationCache(string? file = null, int limit = DefaultLimit, string? engine = null)
    {
        _file = file;
        _limit = Math.Max(1, limit);
        Engine = engine;
    }

    private TranslationCache(string legacyFile, string? engine, int memoryLimit, int diskLimit)
        : this(file: null, engine: engine)
    {
        _sqlite = new SqliteTranslationCache(legacyFile, memoryLimit, diskLimit);
    }

    // Tests can exercise restart/eviction without leaking a process-wide Shared() instance.
    internal static TranslationCache HybridForTesting(string legacyFile, int memoryLimit = HybridMemoryLimit,
        int diskLimit = HybridDiskLimit) => new(legacyFile, "gemini", memoryLimit, diskLimit);

    /// <summary>Motor adı (<see cref="Shared"/> ile açılanlarda).</summary>
    public string? Engine { get; }

    /// <summary>Motor ve dil çiftine göre dosya: <c>v1-opus_mt-en-tr.jsonl</c>.</summary>
    public static string FileFor(string directory, string engine, string source, string target) =>
        Path.Combine(directory, string.Join('-', new[] { $"v{FormatVersion}", engine, source, target }.Select(Safe)) + ".jsonl");

    /// <summary>Shared production cache: 750-entry RAM LRU plus lossless SQLite storage.
    /// Existing JSONL is migrated once, without changing its contextual keys.</summary>
    public static TranslationCache Shared(string directory, string engine, string source, string target) =>
        Opened.GetOrAdd(Path.GetFullPath(FileFor(directory, engine, source, target)),
            file => new TranslationCache(file, engine, HybridMemoryLimit, HybridDiskLimit));

    public int Count
    {
        get
        {
            lock (_gate)
            {
                if (_sqlite is { } sqlite) return sqlite.MemoryCount;
                LoadIfNeeded();
                return _entries.Count;
            }
        }
    }

    public bool TryGet(string key, out string value)
    {
        lock (_gate)
        {
            if (_sqlite is { } sqlite)
            {
                if (sqlite.TryGet(key, out value))
                {
                    TranslationProbe.Current?.NoteHit();
                    return true;
                }
                value = "";
                return false;
            }
            LoadIfNeeded();
            if (_entries.TryGetValue(key, out var entry))
            {
                _entries[key] = (entry.Value, ++_tick);
                value = entry.Value;
                TranslationProbe.Current?.NoteHit();
                return true;
            }
            value = "";
            return false;
        }
    }

    public void Store(string key, string value)
    {
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(value)) return;
        lock (_gate)
        {
            if (_sqlite is { } sqlite)
            {
                if (sqlite.Store(key, value)) TranslationProbe.Current?.NoteFresh(Engine);
                return;
            }
            LoadIfNeeded();
            var same = _entries.TryGetValue(key, out var old) && old.Value == value;
            _entries[key] = (value, ++_tick);
            if (same) return;
            EvictIfNeeded();
            Append(key, value);
            TranslationProbe.Current?.NoteFresh(Engine);
        }
    }

    /// <summary>Close SQLite handles when an explicit instance is no longer needed.
    /// Production Shared caches remain open for the application's lifetime.</summary>
    public void Dispose()
    {
        lock (_gate) _sqlite?.Dispose();
    }

    /// <summary>Dosyayı ilk kullanımda okur (çeviri arayüz iş parçacığının dışında olduğu için arayüzü bekletmez).</summary>
    private void LoadIfNeeded()
    {
        if (_loaded) return;
        _loaded = true;
        if (_file is null) return;
        string[] lines;
        try
        {
            if (!File.Exists(_file)) return;
            lines = File.ReadAllLines(_file, Encoding.UTF8);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return;
        }
        foreach (var line in lines)
        {
            if (line.Length == 0) continue;
            _fileLines++;
            string[]? pair;
            try { pair = JsonSerializer.Deserialize(line, CacheJson.Default.StringArray); }
            catch (JsonException) { continue; }
            if (pair is not { Length: 2 } || string.IsNullOrEmpty(pair[0]) || string.IsNullOrEmpty(pair[1])) continue;
            _entries[pair[0]] = (pair[1], ++_tick);
        }
        EvictIfNeeded();
        if (_fileLines > _entries.Count + _limit / 2) Rewrite();
    }

    private void EvictIfNeeded()
    {
        if (_entries.Count <= _limit) return;
        // Her seferinde tek kayıt atmak yerine onda biri atılır; sıralama seyrek yapılır.
        var drop = _entries.Count - _limit + _limit / 10;
        foreach (var key in _entries.OrderBy(entry => entry.Value.Used).Take(drop).Select(entry => entry.Key).ToList())
            _entries.Remove(key);
    }

    private void Append(string key, string value)
    {
        if (_file is null) return;
        if (_fileLines >= _limit * 2)
        {
            Rewrite();
            return;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.AppendAllText(_file, Line(key, value), NoBom);
            _fileLines++;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Disk dolu ya da yazılamıyor: önbellek bellekte çalışmaya devam eder.
        }
    }

    /// <summary>Dosyayı bellektekilerle, en eski kullanılandan yeniye doğru yeniden yazar.</summary>
    private void Rewrite()
    {
        if (_file is null) return;
        var builder = new StringBuilder();
        foreach (var (key, entry) in _entries.OrderBy(entry => entry.Value.Used)) builder.Append(Line(key, entry.Value));
        var temporary = _file + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(temporary, builder.ToString(), NoBom);
            File.Move(temporary, _file, overwrite: true);
            _fileLines = _entries.Count;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Yazılamadıysa eski dosya yerinde kalır.
        }
    }

    private static string Line(string key, string value) =>
        JsonSerializer.Serialize([key, value], CacheJson.Default.StringArray) + "\n";

    private static string Safe(string part) =>
        new([.. part.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_')]);
}

/// <summary>
/// Bir çeviri isteğinde önbelleğin ne yaptığını sayar (altyazı günlüğü için; çeviriyi değiştirmez). Okuma hattı isteği
/// <see cref="Current"/> ayarlıyken çalıştırır (<see cref="AsyncLocal{T}"/>: çağrının bekledikleri de görür); önbellekten
/// dönen ve motorun yeni ürettiği (önbelleğe yeni yazılan) parçalar sayılır. Yedeğe düşen çevrimiçi motorda yeni parçayı
/// yedeğin önbelleği yazar; günlükte gerçekten çeviren motor görünür. Mac'teki <c>TranslationProbe</c> ile aynı.
/// </summary>
public sealed class TranslationProbe
{
    private static readonly AsyncLocal<TranslationProbe?> Local = new();
    private readonly object gate = new();
    private readonly List<string> fresh = [];
    private int hits;

    public static TranslationProbe? Current
    {
        get => Local.Value;
        set => Local.Value = value;
    }

    // Public because Targemly.Translation records verified offline pack hits.
    public void NoteHit() { lock (gate) hits++; }

    // Identify editorial fixes and third-party fallback in the log. Neither is
    // stored under Gemini's namespace, and "motor" alone hid GTX usage before.
    public void NoteOrigin(string engine) { lock (gate) fresh.Add(engine); }

    internal void NoteFresh(string? engine) { lock (gate) fresh.Add(engine ?? ""); }

    public int Hits { get { lock (gate) return hits; } }

    /// <summary>"çeviri:&lt;motor&gt;" (motor yeni çevirdi), "önbellek" (her parça önbellekten geldi) ya da bilinmiyorsa "çeviri:&lt;yedek ad&gt;".</summary>
    public string Outcome(string fallbackEngine = "motor")
    {
        lock (gate)
        {
            if (fresh.Count > 0) return "çeviri:" + (fresh[^1].Length == 0 ? fallbackEngine : fresh[^1]);
            return hits > 0 ? "önbellek" : "çeviri:" + fallbackEngine;
        }
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string[]))]
internal sealed partial class CacheJson : System.Text.Json.Serialization.JsonSerializerContext;

