// SPDX-License-Identifier: AGPL-3.0-only
namespace Targemly.Core;

/// <summary>Non-allocating frame scan except for the tiny signature. The capture frame
/// is never copied or recaptured; work is limited to the configured text rectangle.</summary>
public static class LiveZoneFrameSignature
{
    public const int Columns = 64;
    public const int Rows = 24;
    public const int SampleCount = Columns * Rows;

    public static byte[] Sample(Frame frame, CropRegion region)
    {
        var bytes = new byte[SampleCount];
        Sample(frame, region, bytes);
        return bytes;
    }

    /// <summary>Writes into caller-owned storage for allocation-free repeated sampling.</summary>
    public static void Sample(Frame frame, CropRegion region, Span<byte> bytes)
    {
        if (bytes.Length != SampleCount) throw new ArgumentException("Unexpected signature length.", nameof(bytes));
        if (frame.Width < 1 || frame.Height < 1 || region.Right <= region.Left || region.Bottom <= region.Top)
        {
            bytes.Clear();
            return;
        }
        var left = Math.Clamp((int)(frame.Width * region.Left), 0, frame.Width - 1);
        var top = Math.Clamp((int)(frame.Height * region.Top), 0, frame.Height - 1);
        var width = Math.Max(1, Math.Min(frame.Width - left, (int)(frame.Width * (region.Right - region.Left))));
        var height = Math.Max(1, Math.Min(frame.Height - top, (int)(frame.Height * (region.Bottom - region.Top))));
        for (var y = 0; y < Rows; y++)
        {
            var row = (top + (y * height / Rows)) * frame.Stride;
            for (var x = 0; x < Columns; x++)
            {
                var pixel = row + (left + (x * width / Columns)) * 4;
                bytes[y * Columns + x] = (byte)((frame.Pixels[pixel] +
                    (2 * frame.Pixels[pixel + 1]) + frame.Pixels[pixel + 2]) / 4);
            }
        }
    }

    public static bool Changed(byte[]? previous, byte[] current)
    {
        if (previous is null || previous.Length != current.Length) return true;
        var changed = 0;
        for (var i = 0; i < current.Length; i++)
        {
            if (Math.Abs(current[i] - previous[i]) > 20 && ++changed >= 3)
                return true;
        }
        return false;
    }
}
