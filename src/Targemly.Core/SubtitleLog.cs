// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Text;

namespace Targemly.Core;

/// <summary>
/// Altyazı günlüğü: her oturumda okunan altyazı satırlarının ve akıbetlerinin kısa kaydı
/// (saved in the user data folder without touching previous log files).
/// "İlk satırlar görünmedi" gibi bildirimlerde ne okunduğu ve her satıra ne olduğu (paket, önbellek, çeviri, geç kaldı,
/// atıldı, çöp) buradan görülür. Altyazı metni dışında kişisel bilgi yazılmaz. Uygulama açılışta <see cref="Enable"/>
/// çağırır; çağrılmazsa (testler) hiçbir şey yazılmaz. Satırlar arka planda yazılır; dosya 1 MB'yi geçince
/// altyazi.log.1'e taşınır (en çok ~2 MB). legacy upstream/SubtitleLog.swift ile aynı biçim.
/// </summary>
public static class SubtitleLog
{
    /// <summary>Kullanıcıya gösterilen yol (Dosya Gezgini'nin adres çubuğuna yazılabilir).</summary>
    public static string DisplayPath => DefaultPath;
    /// <summary>Bir dosyanın en büyük boyutu; aşılınca eskisi <c>.1</c> olur.</summary>
    internal const long MaxBytes = 1 << 20;
    /// <summary>Günlükteki altyazı alıntısının en uzun hâli.</summary>
    public const int ExcerptLength = 120;

    public static string DefaultPath =>
        Path.Combine(AppDataPaths.Data, "altyazi.log");

    private static readonly BlockingCollection<(string? Path, string? Line, TaskCompletionSource<bool>? Done, bool PreserveTrace)> Queue = new(boundedCapacity: 2000);
    private static readonly object Gate = new();
    private static string? file;
    private static bool writerStarted;
    private static bool preserveTrace;
    private static long sequence;
    private static readonly UTF8Encoding NoBom = new(false);

    public static bool IsEnabled { get { lock (Gate) return file is not null; } }

    public static void Enable(string? path = null, bool preserveReplayTrace = false)
    {
        lock (Gate)
        {
            file = path ?? DefaultPath;
            preserveTrace = preserveReplayTrace;
            sequence = 0;
            if (writerStarted) return;
            writerStarted = true;
            new Thread(WriteLoop) { IsBackground = true, Name = "altyazi.log" }.Start();
        }
    }

    public static void Disable()
    {
        // Stop accepting new entries before placing the flush barrier.
        lock (Gate) file = null;
        Flush();
    }

    /// <summary>Bekleyen satırlar yazılana kadar bekler (testler ve kapanış için; en çok iki saniye).</summary>
    public static void Flush() => TryFlush();

    public static bool TryFlush()
    {
        lock (Gate) if (!writerStarted) return true;
        // A timed-out caller must not dispose a signal the writer will still use.
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return Queue.TryAdd((null, null, done, false)) && done.Task.Wait(TimeSpan.FromSeconds(2));
    }

    public static void Write(string line)
    {
        lock (Gate)
        {
            if (file is null) return;
            // Increment before enqueue, so overload or a failed disk write is
            // detectable as a sequence gap. Replay must not silently rotate
            // away the beginning of the measured session.
            var prefix = preserveTrace ? $"[seq={++sequence}] " : "";
            Queue.TryAdd((file, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {prefix}{line}\n", null, preserveTrace));
        }
    }

    /// <summary>Günlükteki tırnaklı, tek satırlık, en çok <paramref name="limit"/> karakterlik alıntı.</summary>
    public static string Excerpt(string text, int limit = ExcerptLength)
    {
        var flat = string.Join(" / ", text.Split('\n', '\r').Select(part => part.Trim()).Where(part => part.Length > 0));
        var runes = flat.EnumerateRunes().ToList();
        var shortText = runes.Count > limit ? string.Concat(runes.Take(limit - 1).Select(r => r.ToString())) + "…" : flat;
        return $"\"{shortText}\"";
    }

    internal static void RotateIfNeeded(string path, long incoming)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length + incoming <= MaxBytes) return;
        File.Move(path, path + ".1", overwrite: true);
    }

    private static void WriteLoop()
    {
        foreach (var (path, line, done, keepTrace) in Queue.GetConsumingEnumerable())
        {
            if (done is not null)
            {
                done.TrySetResult(true);
                continue;
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path!)!);
                var bytes = NoBom.GetBytes(line!);
                if (!keepTrace) RotateIfNeeded(path!, bytes.Length);
                using var stream = new FileStream(path!, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                stream.Write(bytes);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Günlük yazılamasa da altyazı sürer.
            }
        }
    }
}

