// SPDX-License-Identifier: AGPL-3.0-only
namespace Targemly.Core;

/// <summary>Satırın okunduğu kare: geliş anı, okumanın süresi ve yazı tanımanın güveni (0–1).</summary>
internal readonly record struct SubtitleReadInfo(long CapturedAt, int? OcrMs, double? Confidence);

internal sealed class SubtitleRequest(int number, string source, TextBox? box, int session)
{
    public int Number { get; } = number;
    public string Source { get; } = source;
    public TextBox? Box { get; } = box;
    public int Session { get; } = session;
    /// <summary>Satırın ekrandan kalktığı an (hâlâ ekrandaysa null).</summary>
    public long? LeftAt { get; set; }
    /// <summary>Yerine aynı cümlenin uzamış okuması geldi (daktilo efekti); çevirisi gösterilmez.</summary>
    public bool Superseded { get; set; }
    /// <summary>Satırın okunduğu kare (ölçümler için).</summary>
    public SubtitleReadInfo Read { get; init; }
    public long QueuedAt { get; init; }
}


/// <summary>
/// Owns the bounded waiting queue and its existing eviction rules. The pipeline
/// owns in-flight work and holds its state lock for every call to this component.
/// </summary>
internal sealed class SubtitleRequestQueue(int capacity)
{
    private readonly List<SubtitleRequest> waiting = [];
    public IReadOnlyList<SubtitleRequest> Items => waiting;

    public void Enqueue(SubtitleRequest request, bool latestOnly, Action<SubtitleRequest, string> log)
    {
        // Check each revision once; keep the original FIFO order for other entries.
        for (int i = 0; i < waiting.Count;)
        {
            var old = waiting[i];
            if (TextMatch.IsRevision(request.Source, old.Source))
            {
                log(old, $"atıldı: yerine düzelmiş okuması geldi (#{request.Number})");
                waiting.RemoveAt(i);
            }
            else i++;
        }
        waiting.Add(request);
        if (latestOnly) KeepNewest("skipped: latest visible subtitle replaces queued obsolete work", log);
        TrimTo(capacity, "atıldı: sıra doldu", log);
    }

    public void KeepNewest(string reason, Action<SubtitleRequest, string> log) => TrimTo(1, reason, log);

    private void TrimTo(int count, string reason, Action<SubtitleRequest, string> log)
    {
        int drop = waiting.Count - count;
        if (drop <= 0) return;
        for (int i = 0; i < drop; i++) log(waiting[i], reason);
        waiting.RemoveRange(0, drop);
    }

    public void Clear(string? reason = null, Action<SubtitleRequest, string>? log = null)
    {
        if (reason is not null && log is not null)
            foreach (var old in waiting) log(old, reason);
        waiting.Clear();
    }

    public SubtitleRequest? TakeNext(int session, int? lineOnScreen, long time, int lateResultMs,
        bool visibleOnly, Func<string, string, bool> sameLineRead, Action<SubtitleRequest, string> log)
    {
        foreach (var old in waiting)
        {
            if (old.Session != session) log(old, "atıldı: oturum bitti");
            else if (old.LeftAt is { } gone && time - gone > lateResultMs)
                log(old, $"atıldı: çevrilmeden ekrandan kalktı ({time - gone} ms önce)");
        }
        waiting.RemoveAll(w => w.Session != session || w.LeftAt is { } left && time - left > lateResultMs);
        var superseded = waiting.Where(w => w.Number != lineOnScreen &&
            waiting.Any(later => later.Number > w.Number && sameLineRead(later.Source, w.Source))).ToList();
        foreach (var old in superseded) log(old, "atıldı: ekrandan kalktı, aynı satırın yeni okuması geldi");
        waiting.RemoveAll(superseded.Contains);
        if (visibleOnly)
        {
            foreach (var stale in waiting.Where(w => w.Number != lineOnScreen))
                log(stale, "skipped before inference: no longer the current visible subtitle");
            waiting.RemoveAll(w => w.Number != lineOnScreen);
        }
        if (waiting.Count == 0) return null;
        var next = waiting[0];
        waiting.RemoveAt(0);
        return next;
    }
}
