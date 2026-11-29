// SPDX-License-Identifier: AGPL-3.0-only
namespace Targemly.Core;

/// <summary>
/// Owns OCR scheduling and the reusable raw reading. State transitions share
/// the pipeline gate so a stale OCR result cannot restore a reset cache.
/// Native OCR itself always runs outside that gate.
/// </summary>
internal sealed class SubtitleFrameReader(ITextReader reader, ReadScheduler schedule, Func<long> now)
{
    private Reading lastReading = Reading.Empty;
    private int? lastReadMs;
    private long lastReadCapturedAt;
    private CropRegion? lastRegion;
    private (int Width, int Height)? lastDimensions;

    internal readonly record struct Result(Reading Reading, int? OcrMs, byte[]? Signature,
        bool Failed, long CapturedAt, bool Reused);

    public Task<Result> ReadAsync(Frame frame, CropRegion region, long captured, object gate,
        Func<bool> isCurrent, Func<bool> pendingConfirmation, Action<string> log)
    {
        return Task.Run<Result>(() =>
        {
            byte[]? signature = null;
            try
            {
                // Sample in-place first: unchanged frames need no BGRA crop or OCR.
                signature = RegionCropper.Signature(frame, region);
                ReadPlan plan;
                lock (gate)
                {
                    if (!isCurrent()) return new Result(Reading.Empty, null, signature, true, captured, false);
                    // Identical small signatures from different crops or resolutions
                    // are not independent observations of the same source.
                    if (lastRegion != region || lastDimensions != (frame.Width, frame.Height))
                    {
                        schedule.Reset();
                        lastReading = Reading.Empty;
                        lastReadMs = null;
                        lastReadCapturedAt = 0;
                        lastRegion = region;
                        lastDimensions = (frame.Width, frame.Height);
                    }
                    plan = schedule.Plan(signature, pendingConfirmation());
                    if (plan.Reuse) return new Result(lastReading, lastReadMs, signature, false, lastReadCapturedAt, true);
                }
                var area = RegionCropper.Crop(frame, region);
                var readStarted = now();
                var read = reader.ReadLines(area, plan.Deep);
                var readMs = (int)Math.Clamp(now() - readStarted, 0, int.MaxValue);
                lock (gate)
                {
                    // A late OCR completion must never repopulate a reset session's cache.
                    if (!isCurrent()) return new Result(Reading.Empty, null, signature, true, captured, false);
                    schedule.Record(read.Text);
                    lastReading = read;
                    lastReadMs = readMs;
                    lastReadCapturedAt = captured;
                }
                return new Result(read, readMs, signature, false, captured, false);
            }
            catch (Exception error)
            {
                // An OCR exception is not evidence that the subtitle disappeared.
                // Force a fresh read on the next frame (do not reuse the old signature).
                lock (gate)
                {
                    if (!isCurrent()) return new Result(Reading.Empty, null, signature, true, captured, false);
                    schedule.Reset();
                }
                var cause = error is AggregateException aggregate ? aggregate.Flatten().InnerExceptions.FirstOrDefault() ?? error : error.GetBaseException();
                log($"OCR frame error: {error.GetType().Name}; cause={cause.GetType().Name}; HRESULT=0x{cause.HResult:X8}; {SubtitleLog.Excerpt(cause.Message, 180)} (previous subtitle retained, next OCR forced)");
                return new Result(Reading.Empty, null, signature, true, captured, false);
            }
        });
    }

    // Caller holds the pipeline state gate.
    public void Reset()
    {
        lastReading = Reading.Empty;
        lastReadMs = null;
        lastReadCapturedAt = 0;
        lastRegion = null;
        lastDimensions = null;
        schedule.Reset();
    }
}
