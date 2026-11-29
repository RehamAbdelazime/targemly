// SPDX-License-Identifier: AGPL-3.0-only
namespace Targemly.Core;

/// <summary>
/// Per-source auto-region learning. All mutable classifier/reader state belongs
/// to one scan worker. Readers of Current get a coherent immutable snapshot.
/// Replacing this object isolates old native OCR completions from a new source.
/// </summary>
public sealed class AutoSubtitleLocator(Func<ITextReader?> makeReader, Action<string>? log = null,
    Func<long>? clock = null)
{
    public static readonly CropRegion DefaultRegion = new(Top: 0.55, Bottom: 0.98, Left: 0.08, Right: 0.92);
    private const int LearnEveryMs = 1000, FindEveryMs = 2000;
    private const double BandMarginTop = 0.08, BandMarginBottom = 0.10;
    public sealed record Location(CropRegion Region, (double Top, double Bottom) Band);

    private readonly Func<long> now = clock ?? (() => Environment.TickCount64);
    private readonly object gate = new();
    private readonly SubtitleFinder finder = new();
    private readonly HashSet<string> logged = [];
    private ITextReader? reader;
    private long lastFind = long.MinValue / 2;
    private bool finding;
    private volatile Location? current;
    public Location? Current => current;

    public Task OfferAsync(Frame frame)
    {
        var at = now();
        lock (gate)
        {
            var every = current is null ? LearnEveryMs : FindEveryMs;
            if (finding || at - lastFind < every) return Task.CompletedTask;
            lastFind = at;
            finding = true;
        }
        return Task.Run(() => Scan(frame, at));
    }

    private void Scan(Frame frame, long at)
    {
        try
        {
            reader ??= makeReader();
            if (reader is null) return;
            var reading = reader.ReadLines(frame, deep: false).WithoutOcrNoise();
            var took = now() - at;
            foreach (var found in finder.Classify(reading, at))
            {
                if (!logged.Add(found.Verdict + ":" + TextMatch.Normalize(found.Line.Text))) continue;
                if (logged.Count > 600) logged.Clear();
                if (found.Line.Box is not { } box) continue;
                log?.Invoke($"otomatik: {FindName(found.Verdict)} y=%{(box.Top + box.Bottom) * 50:0} x=%{(box.Left + box.Right) * 50:0} " +
                    $"({took} ms) {SubtitleLog.Excerpt(found.Line.Text)}");
            }
            if (finder.Band is { } band &&
                (current is not { } old || Math.Abs(old.Band.Top - band.Top) > 0.035 || Math.Abs(old.Band.Bottom - band.Bottom) > 0.035))
            {
                var region = new CropRegion(Math.Max(0, band.Top - BandMarginTop),
                    Math.Min(0.99, band.Bottom + BandMarginBottom), DefaultRegion.Left, DefaultRegion.Right);
                current = new Location(region, band);
                log?.Invoke($"otomatik: altyazı şeridi %{band.Top * 100:0}–%{band.Bottom * 100:0}");
            }
        }
        catch (Exception error)
        {
            log?.Invoke("Auto-region scan failed: " + error.GetType().Name);
        }
        finally
        {
            lock (gate) finding = false;
        }
    }

    private static string FindName(SubtitleFinder.Verdict verdict) => verdict switch
    {
        SubtitleFinder.Verdict.Subtitle => "ALTYAZI",
        SubtitleFinder.Verdict.Prompt => "elendi(tuş ipucu)",
        SubtitleFinder.Verdict.Menu => "elendi(menü)",
        SubtitleFinder.Verdict.Static => "elendi(sabit yazı)",
        SubtitleFinder.Verdict.OffCenter => "elendi(ortada değil)",
        SubtitleFinder.Verdict.NotSentence => "elendi(cümle değil)",
        _ => "elendi(şerit dışı)",
    };
}
