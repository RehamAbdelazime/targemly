// SPDX-License-Identifier: AGPL-3.0-only

namespace Targemly.Core;

/// <summary>
/// Lightweight subtitle-region activity check, NOT OCR. Samples 32 x 8 BGRA pixels
/// without allocating/copying a full-size crop. A still region switches the capture
/// loop to its idle rate; any significant visual change immediately restores the
/// active rate. Even in idle mode the image is still sampled at least 5 FPS.
/// </summary>
public sealed class AdaptiveFramePacer
{
    private const int Columns = 32;
    private const int Rows = 8;
    private const int SampleCount = Columns * Rows;
    private readonly byte[] previous = new byte[SampleCount];
    private readonly int activeIntervalMs;
    private readonly int idleIntervalMs;
    private readonly int idleAfterMs;
    private bool hasPrevious;
    private int previousWidth;
    private int previousHeight;
    private long lastActivityAt;

    public AdaptiveFramePacer(int activeFps = 10, int idleFps = 5, int idleAfterMs = 1500)
    {
        if (activeFps is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(activeFps));
        if (idleFps is < 1 or > 60 || idleFps > activeFps) throw new ArgumentOutOfRangeException(nameof(idleFps));
        if (idleAfterMs < 0) throw new ArgumentOutOfRangeException(nameof(idleAfterMs));
        activeIntervalMs = (int)Math.Ceiling(1000.0 / activeFps);
        idleIntervalMs = (int)Math.Ceiling(1000.0 / idleFps);
        this.idleAfterMs = idleAfterMs;
    }

    /// <summary>Milliseconds between capture starts (caller subtracts capture work time).</summary>
    public int Observe(Frame frame, CropRegion region, long monotonicNowMs)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Stride <= 0 || frame.Pixels.Length < (long)frame.Stride * frame.Height)
            return activeIntervalMs;

        var left = Math.Clamp((int)(region.Left * frame.Width), 0, frame.Width - 1);
        var right = Math.Clamp((int)(region.Right * frame.Width), left + 1, frame.Width);
        var top = Math.Clamp((int)(region.Top * frame.Height), 0, frame.Height - 1);
        var bottom = Math.Clamp((int)(region.Bottom * frame.Height), top + 1, frame.Height);
        int changed = 0;
        bool first = !hasPrevious || previousWidth != frame.Width || previousHeight != frame.Height;
        var pixels = frame.Pixels;
        for (int row = 0, i = 0; row < Rows; row++)
        {
            var y = top + ((bottom - top - 1) * (row * 2 + 1) / (Rows * 2));
            for (var col = 0; col < Columns; col++, i++)
            {
                var x = left + ((right - left - 1) * (col * 2 + 1) / (Columns * 2));
                var at = (y * frame.Stride) + (x * 4);
                // Approximate luminance; integer arithmetic, no allocations.
                var gray = (byte)((pixels[at] * 29 + pixels[at + 1] * 150 + pixels[at + 2] * 77) >> 8);
                if (!first && Math.Abs(gray - previous[i]) > 24) changed++;
                previous[i] = gray;
            }
        }
        hasPrevious = true;
        previousWidth = frame.Width;
        previousHeight = frame.Height;
        // A few changed samples indicate text changes; suppress single-pixel video noise.
        if (first || changed >= 3 || monotonicNowMs < lastActivityAt)
            lastActivityAt = monotonicNowMs;
        return monotonicNowMs - lastActivityAt >= idleAfterMs ? idleIntervalMs : activeIntervalMs;
    }

    public void Reset() => hasPrevious = false;
}

/// <summary>Lock-free, time-based preview notification throttle. Processing/OCR is independent.</summary>
public sealed class PreviewFrameLimiter(int intervalMs = 200)
{
    private long nextAt = long.MinValue;

    public bool ShouldPublish(long nowMs)
    {
        while (true)
        {
            var due = Interlocked.Read(ref nextAt);
            if (due != long.MinValue && nowMs < due) return false;
            if (Interlocked.CompareExchange(ref nextAt, nowMs + intervalMs, due) == due) return true;
        }
    }

    public void Reset() => Interlocked.Exchange(ref nextAt, long.MinValue);
}
