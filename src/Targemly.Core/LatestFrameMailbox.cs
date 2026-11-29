// SPDX-License-Identifier: AGPL-3.0-only
namespace Targemly.Core;

/// <summary>
/// One active frame and one replaceable newest waiting frame. No FIFO backlog.
/// Generation invalidates deliveries captured before a reset; lease tokens prevent
/// an old worker from consuming frames belonging to a replacement worker.
/// </summary>
public sealed class LatestFrameMailbox<T>(int stuckAfterMs = FrameGate.DefaultStuckAfterMs) where T : class
{
    private readonly object gate = new();
    private long generation;
    private int lastToken;
    private (int Token, long Since)? active;
    private T? pending;
    private long latestCapture = long.MinValue;
    private bool stuck;
    private TaskCompletionSource<bool>? idle;

    public long Generation { get { lock (gate) return generation; } }

    public FrameGate.Entry Offer(T item, long capturedAt, long now, long expectedGeneration)
    {
        lock (gate)
        {
            if (generation != expectedGeneration || stuck || capturedAt < latestCapture)
                return new(FrameGate.EntryKind.Busy);
            latestCapture = capturedAt;
            if (active is { } running)
            {
                var elapsed = now - running.Since;
                if (elapsed >= stuckAfterMs)
                {
                    // Do not admit another worker on this reader before reset.
                    stuck = true;
                    pending = null;
                    return new(FrameGate.EntryKind.Stuck, Ms: elapsed);
                }
                pending = item;
                return new(FrameGate.EntryKind.Busy);
            }
            int token = unchecked(++lastToken);
            active = (token, now);
            idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new(FrameGate.EntryKind.Enter, token);
        }
    }

    /// <summary>Called by the owner after processing a frame. Retains its lease
    /// if a newer frame is available; otherwise atomically releases ownership.</summary>
    public T? TakeNext(int token, long now)
    {
        lock (gate)
        {
            if (active?.Token != token) return null;
            if (!stuck && pending is { } item)
            {
                pending = null;
                active = (token, now);
                return item;
            }
            active = null;
            idle?.TrySetResult(true);
            idle = null;
            return null;
        }
    }

    public Task WaitForIdleAsync()
    {
        lock (gate) return idle?.Task ?? Task.CompletedTask;
    }

    public void Reset()
    {
        lock (gate)
        {
            generation++;
            active = null;
            pending = null;
            latestCapture = long.MinValue;
            stuck = false;
            idle?.TrySetResult(true);
            idle = null;
        }
    }
}
