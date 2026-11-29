// SPDX-License-Identifier: AGPL-3.0-only
namespace Targemly.Core;

/// <summary>
/// Serializes replaceable snapshots on a worker. At most one snapshot is being
/// written and one newer snapshot is pending. Never use for append-only events.
/// </summary>
public sealed class LatestSnapshotWriter<T>(Action<T> write, Action<Exception>? onError = null) where T : class
{
    private readonly object gate = new();
    private T? pending;
    private bool running;
    private bool closed;
    private Task worker = Task.CompletedTask;

    public void Submit(T snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            pending = snapshot;
            if (running) return;
            running = true;
            worker = Task.Run(Drain);
        }
    }

    public Task WaitAsync()
    {
        lock (gate) return worker;
    }

    /// <summary>Reject new submissions and finish the last accepted snapshot.</summary>
    public Task CompleteAsync()
    {
        lock (gate)
        {
            closed = true;
            return worker;
        }
    }

    private void Drain()
    {
        while (true)
        {
            T snapshot;
            lock (gate)
            {
                if (pending is null)
                {
                    running = false;
                    return;
                }
                snapshot = pending;
                pending = null;
            }

            try { write(snapshot); }
            catch (Exception error)
            {
                // A failed snapshot must not strand a newer pending snapshot.
                try { onError?.Invoke(error); }
                catch (Exception) { }
            }
        }
    }
}
