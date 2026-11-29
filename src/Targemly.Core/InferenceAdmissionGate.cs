// SPDX-License-Identifier: AGPL-3.0-only
namespace Targemly.Core;

/// <summary>Single admission lease shared by all callers of one native runtime.
/// Highest priority eligible waiter wins; equal priorities retain arrival order.
/// Cancellation removes queued work immediately. Running work is not preempted:
/// a canceled HTTP request is not proof that native GPU execution has stopped.</summary>
public sealed class InferenceAdmissionGate
{
    private readonly object gate = new();
    private readonly LinkedList<Waiter> waiting = new();
    private bool occupied;

    private sealed class Waiter(InferenceWorkKind kind, CancellationToken token)
    {
        public InferenceWorkKind Kind { get; } = kind;
        public CancellationToken Token { get; } = token;
        public TaskCompletionSource<Lease> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Waiter>? Node { get; set; }
    }

    public sealed class Lease : IDisposable
    {
        private InferenceAdmissionGate? owner;
        internal Lease(InferenceAdmissionGate owner) => this.owner = owner;
        public void Dispose() => Interlocked.Exchange(ref owner, null)?.Release();
    }

    public int WaitingCount { get { lock (gate) return waiting.Count; } }

    public async Task<Lease> EnterAsync(InferenceWorkKind kind, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Waiter waiter;
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (!occupied)
            {
                occupied = true;
                return new Lease(this);
            }
            waiter = new(kind, token);
            waiter.Node = waiting.AddLast(waiter);
        }
        // Register outside gate. If release/cancellation races with registration,
        // either the queued node is removed or the granted lease is disposed below.
        using var registration = token.Register(() => Cancel(waiter));
        var lease = await waiter.Ready.Task.ConfigureAwait(false);
        if (token.IsCancellationRequested)
        {
            lease.Dispose();
            token.ThrowIfCancellationRequested();
        }
        return lease;
    }

    private void Cancel(Waiter waiter)
    {
        lock (gate)
        {
            if (waiter.Node is not { } node) return;
            waiting.Remove(node);
            waiter.Node = null;
            waiter.Ready.TrySetCanceled(waiter.Token);
        }
    }

    private void Release()
    {
        lock (gate)
        {
            while (waiting.Count > 0)
            {
                LinkedListNode<Waiter> best = waiting.First!;
                for (var node = best.Next; node is not null; node = node.Next)
                    if (node.Value.Kind < best.Value.Kind) best = node;
                var next = best.Value;
                waiting.Remove(best);
                next.Node = null;
                if (next.Token.IsCancellationRequested)
                {
                    next.Ready.TrySetCanceled(next.Token);
                    continue;
                }
                next.Ready.SetResult(new Lease(this));
                return;
            }
            occupied = false;
        }
    }
}
