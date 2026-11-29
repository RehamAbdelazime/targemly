// SPDX-License-Identifier: AGPL-3.0-only
using System.Diagnostics;
using Targemly.Core;
using Targemly.Shell;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace Targemly.App.Services;

/// <summary>
/// Captures BGRA frames directly from a Windows camera / UVC HDMI capture device.
/// The existing OCR and subtitle pipeline receives the same Frame type as desktop capture.
/// No OBS projector and no new native library required.
/// </summary>
public sealed class DirectCaptureStreamSession(string deviceId, CapturePerformanceMode performance,
    CropRegion subtitleRegion) : IStreamSession
{
    public event Action<Frame>? FrameReceived;
    public event Action<SessionState>? StateChanged;

    private readonly AdaptiveFramePacer pacer = new(
        CapturePerformancePolicy.Rates(performance).ActiveFps,
        CapturePerformancePolicy.Rates(performance).IdleFps);
    private static readonly SemaphoreSlim HardwareGate = new(1, 1);
    private readonly object lifecycle = new();
    private CancellationTokenSource? stopSource;
    private Task? captureTask;
    private long lastFrameTimestamp;
    private int minFrameSpacingMs = 1000 / CapturePerformancePolicy.Rates(performance).ActiveFps;
    private int callbackBusy;
    private int consecutiveFrameErrors;
    private int lifecycleGeneration;
    private bool disposed;

    public void Start()
    {
        lock (lifecycle)
        {
            if (disposed || captureTask is { IsCompleted: false }) return;
            lifecycleGeneration++;
            stopSource?.Dispose();
            stopSource = new CancellationTokenSource();
            var token = stopSource.Token;
            pacer.Reset();
            Interlocked.Exchange(ref lastFrameTimestamp, 0);
            Volatile.Write(ref minFrameSpacingMs, 1000 / CapturePerformancePolicy.Rates(performance).ActiveFps);
            Interlocked.Exchange(ref consecutiveFrameErrors, 0);
            StateChanged?.Invoke(SessionState.Connecting);
            captureTask = Task.Run(() => RunAsync(token));
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        MediaCapture? capture = null;
        MediaFrameReader? reader = null;
        bool opened = false;
        bool acquired = false;
        // Bind the callback to its own run, never to a replacement stopSource.
        void HandleFrame(MediaFrameReader sender, MediaFrameArrivedEventArgs args) => OnFrameArrived(sender, token);
        try
        {
            // A previous session may still be releasing the same UVC device after a switch.
            await HardwareGate.WaitAsync(token);
            acquired = true;
            capture = new MediaCapture();
            await capture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                VideoDeviceId = deviceId,
                StreamingCaptureMode = StreamingCaptureMode.Video,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                SharingMode = MediaCaptureSharingMode.SharedReadOnly
            });
            token.ThrowIfCancellationRequested();

            var source = capture.FrameSources.Values.FirstOrDefault(s =>
                s.Info.SourceKind == MediaFrameSourceKind.Color &&
                s.Info.MediaStreamType == MediaStreamType.VideoPreview)
                ?? capture.FrameSources.Values.FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
            if (source is null)
                throw new InvalidOperationException("This video device has no readable color-video stream.");

            // Request an RGB-compatible output: OCR expects BGRA (not MJPEG/YUY2).
            reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8);
            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            reader.FrameArrived += HandleFrame;
            if (await reader.StartAsync() != MediaFrameReaderStartStatus.Success)
                throw new InvalidOperationException("Windows could not start this capture device. Close any application with exclusive camera access.");

            opened = true;
            token.ThrowIfCancellationRequested();
            StateChanged?.Invoke(SessionState.Streaming);
            await Task.Delay(Timeout.Infinite, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                StateChanged?.Invoke(SessionState.Disconnected(DisconnectKind.Other,
                    $"Couldn't open the selected video device: {ex.Message}. Check Windows camera privacy settings and device availability."));
        }
        finally
        {
            try
            {
                if (reader != null)
                {
                    try
                    {
                        reader.FrameArrived -= HandleFrame;
                        if (opened) await reader.StopAsync();
                    }
                    catch (Exception error)
                    {
                        SubtitleLog.Write("Capture reader stop failed: " + error.GetType().Name);
                    }
                    finally { reader.Dispose(); }
                }
            }
            finally
            {
                try { capture?.Dispose(); }
                finally { if (acquired) HardwareGate.Release(); }
            }
        }
    }

    private void OnFrameArrived(MediaFrameReader sender, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        // Skip surplus device frames BEFORE copying pixels or engaging OCR.
        var now = Stopwatch.GetTimestamp();
        var previous = Interlocked.Read(ref lastFrameTimestamp);
        if (previous != 0 && Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds <
            Volatile.Read(ref minFrameSpacingMs)) return;
        if (Interlocked.CompareExchange(ref callbackBusy, 1, 0) != 0) return;
        try
        {
            Interlocked.Exchange(ref lastFrameTimestamp, now);
            using var reference = sender.TryAcquireLatestFrame();
            var sourceBitmap = reference?.VideoMediaFrame?.SoftwareBitmap;
            if (sourceBitmap is null) return;
            SoftwareBitmap? converted = null;
            try
            {
                // The frame reader normally delivers BGRA8. Convert only if a driver ignores it.
                var bitmap = sourceBitmap;
                if (bitmap.BitmapPixelFormat != BitmapPixelFormat.Bgra8)
                    bitmap = converted = SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
                int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
                if (width <= 0 || height <= 0 || width > 8192 || height > 8192) return;

                // CopyToBuffer writes packed BGRA8 rows (no native camera row padding).
                // This avoids a second managed full-frame allocation on the OCR path.
                var bytes = new byte[checked(width * height * 4)];
                var buffer = new Windows.Storage.Streams.Buffer(checked((uint)bytes.Length));
                bitmap.CopyToBuffer(buffer);
                using var reader = DataReader.FromBuffer(buffer);
                reader.ReadBytes(bytes);
                if (token.IsCancellationRequested) return;
                var frame = new Frame(bytes, width, height, width * 4);
                var monotonicMs = (long)(now * (1000.0 / Stopwatch.Frequency));
                var next = pacer.Observe(frame, subtitleRegion, monotonicMs);
                Volatile.Write(ref minFrameSpacingMs, Math.Max(1, next));
                Interlocked.Exchange(ref consecutiveFrameErrors, 0);
                FrameReceived?.Invoke(frame);
            }
            finally
            {
                converted?.Dispose();
                sourceBitmap.Dispose();
            }
        }
        catch (Exception ex)
        {
            // Surface persistent conversion/driver errors instead of silently hanging on a blank preview.
            if (!token.IsCancellationRequested && Interlocked.Increment(ref consecutiveFrameErrors) == 10)
            {
                lock (lifecycle)
                {
                    if (disposed || stopSource is null || stopSource.Token != token || token.IsCancellationRequested) return;
                    StateChanged?.Invoke(SessionState.Disconnected(DisconnectKind.Other,
                        $"Capture device frames could not be read: {ex.Message}"));
                    stopSource.Cancel();
                }
            }
        }
        finally { Volatile.Write(ref callbackBusy, 0); }
    }

    public void Stop()
    {
        lock (lifecycle)
        {
            // Even a second Stop must invalidate a reconnect waiting for native shutdown.
            lifecycleGeneration++;
            if (stopSource is null || stopSource.IsCancellationRequested) return;
            stopSource.Cancel();
            StateChanged?.Invoke(SessionState.Disconnected(DisconnectKind.Stopped));
        }
    }

    public void ReconnectNow()
    {
        lock (lifecycle)
        {
            if (disposed) return;
            Stop();
            _ = ReconnectAsync(captureTask, lifecycleGeneration);
        }
    }

    private async Task ReconnectAsync(Task? old, int generation)
    {
        if (old is not null)
        {
            try { await old.ConfigureAwait(false); }
            catch (Exception error) { SubtitleLog.Write("Capture reconnect cleanup failed: " + error.GetType().Name); }
        }
        lock (lifecycle)
        {
            if (!disposed && generation == lifecycleGeneration) Start();
        }
    }

    public void Dispose()
    {
        lock (lifecycle)
        {
            if (disposed) return;
            disposed = true;
            Stop();
            var source = stopSource;
            stopSource = null;
            if (source is null) return;
            if (captureTask is { IsCompleted: false } running)
                _ = running.ContinueWith(t => { _ = t.Exception; source.Dispose(); },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            else
            {
                _ = captureTask?.Exception;
                source.Dispose();
            }
        }
    }
}
