// SPDX-License-Identifier: AGPL-3.0-only
namespace Targemly.Core;

/// <summary>One exact-source tentative inference. Never publishes or commits context.
/// The pipeline owns this slot and drains it before starting other inference.</summary>
internal sealed class SubtitleSpeculation
{
    internal sealed record Result(string Text, long Started, long Finished, string Outcome);
    private readonly object gate = new();
    private readonly CancellationTokenSource cancel = new();
    private bool finished;
    private volatile bool invalidated;
    public bool Invalidated => invalidated;
    public string Source { get; }
    public int Session { get; }
    public SubtitleReadInfo Read { get; }
    public Task<Result?> Completion { get; }

    public SubtitleSpeculation(string source, int session, SubtitleReadInfo read,
        ITextTranslator translator, Func<long> now)
    {
        Source = source;
        Session = session;
        Read = read;
        Completion = Task.Run(async () =>
        {
            try
            {
                var token = cancel.Token;
                token.ThrowIfCancellationRequested();
                var started = now();
                var probe = new TranslationProbe();
                TranslationProbe.Current = probe;
                var text = PublicStreamTextGuard.Sanitize(await translator.TranslateAsync(source, token).ConfigureAwait(false));
                token.ThrowIfCancellationRequested();
                return new Result(text, started, now(), probe.Outcome());
            }
            catch (Exception) { return null; } // Confirmed request may retry normally.
            finally
            {
                lock (gate)
                {
                    finished = true;
                    cancel.Dispose();
                }
            }
        });
    }

    public bool Matches(string source, int session) =>
        !Invalidated && Session == session && Source == source;

    public void Cancel()
    {
        lock (gate)
        {
            if (invalidated) return;
            invalidated = true;
            if (!finished) cancel.Cancel();
        }
    }
}
