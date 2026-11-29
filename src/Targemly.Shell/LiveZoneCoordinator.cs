// SPDX-License-Identifier: AGPL-3.0-only
using Targemly.Core;

namespace Targemly.Shell;

/// <summary>
/// Live translations for the three OPTIONAL areas beside the normal dialogue pipeline.
/// Frame capture is shared. Only changed ROIs are read; each zone keeps its own
/// last OCR text, expiry, and OBS output. At most one extra OCR and two extra
/// cloud requests run at once. No capture-card or dialogue engine changes.
/// </summary>
public sealed class LiveZoneCoordinator : IDisposable
{
    private sealed class ZoneState(LiveZoneSettings configuration)
    {
        public LiveZoneSettings Config = configuration;
        public byte[] Signature = new byte[LiveZoneFrameSignature.SampleCount];
        public byte[] SampleBuffer = new byte[LiveZoneFrameSignature.SampleCount];
        public bool HasSignature;
        public long LastSampleAt;
        public long LastScheduledAt;
        public Frame? Pending;
        public bool WorkerRunning;
        public bool Visible;
        public int EmptyReads;
        public string LastSource = "";
        public ITextTranslator? Translator;
        public string LastTranslation = "";
        public TextBox LastBox;
    }

    private readonly object gate = new();
    private readonly ZoneState[] zones;
    private readonly ITextReader reader;
    private readonly Func<ITextTranslator> translatorFactory;
    private readonly SubtitleServer server;
    private readonly Action<int, string, string>? onTranslated;
    private readonly Action<int, string>? onStatus;
    private readonly SemaphoreSlim readerGate = new(1, 1);
    private readonly SemaphoreSlim translationGate = new(2, 2);
    private readonly CancellationTokenSource stop = new();
    private bool disposed;

    public LiveZoneCoordinator(IEnumerable<LiveZoneSettings>? configured, ITextReader reader,
        Func<ITextTranslator> translatorFactory, SubtitleServer server,
        Action<int, string, string>? onTranslated = null,
        Action<int, string>? onStatus = null)
    {
        this.reader = reader;
        this.translatorFactory = translatorFactory;
        this.server = server;
        this.onTranslated = onTranslated;
        this.onStatus = onStatus;
        var provided = (configured ?? []).Where(item => item.Slot is >= 2 and <= 4)
            .GroupBy(item => item.Slot).ToDictionary(group => group.Key, group => group.First());
        zones = LiveZoneSettings.Defaults().Select(fallback =>
            new ZoneState(LiveZoneSettings.Safe(provided.GetValueOrDefault(fallback.Slot) ?? fallback))).ToArray();
    }

    /// <summary>Called on the capture callback. Samples 1536 pixels per active zone;
    /// never queues a growing frame backlog. Frame bytes are immutable snapshots.</summary>
    public void OfferFrame(Frame frame)
    {
        var now = Environment.TickCount64;
        lock (gate)
        {
            if (disposed) return;
            foreach (var state in zones)
            {
                if (!state.Config.Enabled || now - state.LastSampleAt < 300) continue;
                state.LastSampleAt = now;
                LiveZoneFrameSignature.Sample(frame, state.Config.Region, state.SampleBuffer);
                var changed = !state.HasSignature || LiveZoneFrameSignature.Changed(state.Signature, state.SampleBuffer);
                (state.Signature, state.SampleBuffer) = (state.SampleBuffer, state.Signature);
                state.HasSignature = true;
                // Periodically re-read even static screens to detect missed or occluded text,
                // but keep the expensive extra OCR rate strictly bounded.
                var elapsed = now - state.LastScheduledAt;
                var minGap = state.Config.Kind == LiveZoneKind.Notification ? 450 : 750;
                // Confirm an empty OCR result quickly before hiding the old zone.
                var confirmingEmpty = state.Visible && state.EmptyReads > 0;
                if (elapsed < minGap || (!changed && !confirmingEmpty && elapsed < 3500)) continue;
                state.LastScheduledAt = now;
                state.Pending = frame;
                if (state.WorkerRunning) continue;
                state.WorkerRunning = true;
                _ = Task.Run(() => PumpAsync(state));
            }
        }
    }

    /// <summary>Force a single read of the selected zone, e.g. from the settings test button.</summary>
    public void RequestNow(int slot, Frame frame)
    {
        lock (gate)
        {
            if (disposed) return;
            var state = zones.FirstOrDefault(item => item.Config.Slot == slot);
            if (state is null || !state.Config.Enabled) return;
            state.Pending = frame;
            state.LastScheduledAt = Environment.TickCount64;
            if (state.WorkerRunning) return;
            state.WorkerRunning = true;
            _ = Task.Run(() => PumpAsync(state));
        }
    }

    private async Task PumpAsync(ZoneState state)
    {
        try
        {
            while (true)
            {
                Frame frame;
                LiveZoneSettings config;
                lock (gate)
                {
                    if (disposed || state.Pending is null) return;
                    frame = state.Pending;
                    state.Pending = null;
                    config = state.Config;
                }

                string source;
                TextBox targetBox;
                await readerGate.WaitAsync(stop.Token).ConfigureAwait(false);
                try
                {
                    var cropped = RegionCropper.Crop(frame, config.Region);
                    if (cropped.Width < 5 || cropped.Height < 5) continue;
                    var reading = reader.ReadLines(cropped, deep: false)
                        .WithoutButtonPrompts().WithoutOcrNoise();
                    source = reading.Text.Trim();
                    var area = new TextBox(config.Region.Left, config.Region.Top,
                        config.Region.Right, config.Region.Bottom);
                    // Use the full selected rectangle for FollowOriginal. Tight OCR
                    // glyph boxes are often narrower than the Egyptian translation.
                    targetBox = config.Placement == LiveZonePlacement.Custom
                        ? new TextBox(config.OutputRegion.Left, config.OutputRegion.Top,
                            config.OutputRegion.Right, config.OutputRegion.Bottom)
                        : area;
                }
                finally { readerGate.Release(); }

                // If the source changed while OCR was running, the pending latest
                // frame is read next. Avoid discarding every result on animated
                // backgrounds, which could otherwise starve zones forever.
                if (IsStopped()) return;
                if (source.Length < 2)
                {
                    lock (gate)
                    {
                        if (disposed) return;
                        state.EmptyReads++;
                        if (state.Visible && state.EmptyReads >= 2)
                        {
                            state.Visible = false;
                            state.LastSource = "";
                            state.LastTranslation = "";
                            server.ClearZone(config.Slot);
                        }
                    }
                    onStatus?.Invoke(config.Slot, "No readable text in this zone");
                    continue;
                }
                lock (gate)
                {
                    if (disposed) return;
                    state.EmptyReads = 0;
                    if (string.Equals(source, state.LastSource, StringComparison.Ordinal))
                    {
                        // Keep a static mission visible without spending more Gemini quota.
                        if (config.Kind == LiveZoneKind.Mission && state.Visible &&
                            !string.IsNullOrEmpty(state.LastTranslation))
                            server.SendZone(config.Slot, state.LastTranslation, 18000,
                                state.LastBox, config.Kind.ToString());
                        continue;
                    }
                }

                await translationGate.WaitAsync(stop.Token).ConfigureAwait(false);
                string translated;
                try
                {
                    // Zone metadata is deliberately NOT injected into the source text: GTX
                    // and some local models may print those instructions on stream.
                    // A dedicated translator instance per area keeps mission and
                    // notification context histories independent from each other
                    // and from the dialogue pipeline.
                    state.Translator ??= translatorFactory();
                    translated = await state.Translator.TranslateAsync(source, stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception)
                {
                    // Keep the previous valid result on a transient fallback/API failure.
                    onStatus?.Invoke(config.Slot, "Translation unavailable (previous result preserved)");
                    continue;
                }
                finally { translationGate.Release(); }

                if (IsStopped()) return;
                translated = PublicStreamTextGuard.Sanitize(translated).Trim();
                if (translated.Length == 0) continue;
                lock (gate)
                {
                    if (disposed) return;
                    state.LastSource = source;
                    state.LastTranslation = translated;
                    state.LastBox = targetBox;
                    state.Visible = true;
                    // Publish under the same lock as disposal: a stopped coordinator
                    // must not restore a zone after ClearZones.
                    server.SendZone(config.Slot, translated,
                        config.Kind == LiveZoneKind.Mission ? 18000 : 8500,
                        targetBox, config.Kind.ToString());
                }
                onTranslated?.Invoke(config.Slot, source, translated);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception)
        {
            // An OCR failure must not stop the capture stream or the main dialogue.
            onStatus?.Invoke(state.Config.Slot, "Zone OCR failed; retrying on next changed frame");
        }
        finally
        {
            lock (gate)
            {
                state.WorkerRunning = false;
                if (!disposed && state.Pending is not null)
                {
                    state.WorkerRunning = true;
                    _ = Task.Run(() => PumpAsync(state));
                }
            }
        }
    }

    private bool IsStopped()
    {
        lock (gate) return disposed || stop.IsCancellationRequested;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            foreach (var zone in zones) zone.Pending = null;
            server.ClearZones();
        }
        // Cancellation callbacks may execute synchronously. Run them outside the
        // state lock; don't dispose gates while canceled workers are unwinding.
        stop.Cancel();
    }
}
