// SPDX-License-Identifier: AGPL-3.0-only

using Targemly.Core;
using System.Diagnostics;
using Targemly.Shell;

namespace Targemly.App.Services;

/// <summary>
/// Masaüstünü, seçili monitörü veya OBS / Pencereyi yakalayarak kareleri altyazı motoruna aktaran IStreamSession.
/// Capture Card kullanıcıları ve OBS Fullscreen Projector kullananlar için ve diğer video kaynakları için kullanılır.
/// </summary>
public sealed class DesktopCaptureStreamSession : IStreamSession
{
    public event Action<Frame>? FrameReceived;
    public event Action<SessionState>? StateChanged;

    private readonly string? targetWindowTitle;
    private readonly int screenIndex;
    private readonly CropRegion subtitleRegion;
    private readonly int activeFps, idleFps;
    private CancellationTokenSource? cts;
    private Task? loopTask;
    private bool running;

    public DesktopCaptureStreamSession(string? targetWindowTitle = null, int screenIndex = 0,
        CapturePerformanceMode performance = CapturePerformanceMode.Balanced, CropRegion? subtitleRegion = null)
    {
        this.targetWindowTitle = targetWindowTitle;
        this.screenIndex = screenIndex;
        this.subtitleRegion = subtitleRegion ?? new CropRegion(0.55, 0.98, 0.08, 0.92);
        (activeFps, idleFps) = CapturePerformancePolicy.Rates(performance);
    }

    public void Start()
    {
        if (running) return;
        running = true;
        var source = new CancellationTokenSource();
        cts = source;
        StateChanged?.Invoke(SessionState.Connecting);

        var token = source.Token;
        loopTask = Task.Run(() => CaptureLoopAsync(token));
    }

    private async Task CaptureLoopAsync(CancellationToken token)
    {
        bool emittedStreaming = false;
        var clock = Stopwatch.StartNew();
        // A reconnect may overlap a cancelling native capture. Never share pacing state.
        var pacer = new AdaptiveFramePacer(activeFps, idleFps);
        IReadOnlyList<WindowCaptureService.DisplayMonitorInfo>? monitorCache = null;
        long monitorCacheAt = long.MinValue;
        IntPtr cachedWindow = IntPtr.Zero;
        long windowLookupAt = long.MinValue;

        try
        {
            while (!token.IsCancellationRequested)
            {
                var startedAt = clock.ElapsedMilliseconds;
                var intervalMs = 100; // No source: retry without busy spinning.
                try
                {
                    Frame? frame = null;

                    // 1. Belirli bir fiziksel monitör seçilmişse o monitörün koordinatlarını yakala
                    if (!string.IsNullOrWhiteSpace(targetWindowTitle) && targetWindowTitle.StartsWith("monitor:", StringComparison.OrdinalIgnoreCase))
                    {
                        if (int.TryParse(targetWindowTitle["monitor:".Length..], out int mIndex))
                        {
                            // Monitor enumeration is relatively costly; refresh every 3 seconds.
                            if (monitorCache == null || startedAt - monitorCacheAt >= 3000)
                            {
                                monitorCache = WindowCaptureService.GetDisplayMonitors();
                                monitorCacheAt = startedAt;
                            }
                            var monitors = monitorCache;
                            // An explicitly selected monitor must not fall back to another monitor.
                            var targetMon = monitors.FirstOrDefault(m => m.Index == mIndex);
                            if (targetMon != null)
                            {
                                frame = WindowCaptureService.CaptureScreen(targetMon.Left, targetMon.Top, targetMon.Width, targetMon.Height);
                            }
                        }
                    }
                    // 2. Özel bir pencere seçilmişse (SADECE o pencere yakalanır, asla tüm ekrana taşmaz)
                    else if (!string.IsNullOrWhiteSpace(targetWindowTitle))
                    {
                        string winTitle = targetWindowTitle.StartsWith("window:", StringComparison.OrdinalIgnoreCase)
                            ? targetWindowTitle["window:".Length..]
                            : targetWindowTitle;

                        // Window lookup can enumerate desktop windows; do it at most every
                        // 2 seconds unless capture fails. A stale handle is retried next frame.
                        if (cachedWindow == IntPtr.Zero || startedAt - windowLookupAt >= 2000)
                        {
                            cachedWindow = WindowCaptureService.FindWindowBySubstring(winTitle);
                            windowLookupAt = startedAt;
                        }
                        if (cachedWindow != IntPtr.Zero)
                        {
                            frame = WindowCaptureService.Capture(cachedWindow);
                            if (frame is null) cachedWindow = IntPtr.Zero;
                        }
                    }
                    // 3. Özel bir pencere veya monitör belirtilmemişse genel masaüstünü yakala
                    else
                    {
                        // Use the actual selected/default monitor dimensions, not a hardcoded 1080p crop.
                        if (monitorCache == null || startedAt - monitorCacheAt >= 3000)
                        {
                            monitorCache = WindowCaptureService.GetDisplayMonitors();
                            monitorCacheAt = startedAt;
                        }
                        var targetMon = monitorCache.FirstOrDefault(m => m.Index == screenIndex)
                            ?? monitorCache.FirstOrDefault(m => m.IsPrimary);
                        if (targetMon is not null)
                            frame = WindowCaptureService.CaptureScreen(targetMon.Left, targetMon.Top, targetMon.Width, targetMon.Height);
                    }

                    if (frame != null && !token.IsCancellationRequested)
                    {
                        intervalMs = pacer.Observe(frame, subtitleRegion, startedAt);
                        if (!emittedStreaming)
                        {
                            emittedStreaming = true;
                            StateChanged?.Invoke(SessionState.Streaming);
                        }
                        FrameReceived?.Invoke(frame);
                    }
                }
                catch { }

                try
                {
                    // Keep capture-start spacing stable even when grabbing a frame takes time.
                    // We no longer force the OS-wide 1 ms timer resolution for a 60 FPS polling loop.
                    var remaining = intervalMs - (int)(clock.ElapsedMilliseconds - startedAt);
                    await Task.Delay(Math.Max(1, remaining), token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            clock.Stop();
        }
    }

    public void Stop()
    {
        if (!running) return;
        running = false;
        var source = cts;
        var loop = loopTask;
        cts = null;
        loopTask = null;
        if (source is not null)
        {
            source.Cancel();
            if (loop is null) source.Dispose();
            else _ = loop.ContinueWith(t => { _ = t.Exception; source.Dispose(); },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        StateChanged?.Invoke(SessionState.Disconnected(DisconnectKind.Stopped));
    }

    public void ReconnectNow()
    {
        if (!running) return;
        Stop();
        Start();
    }

    public void Dispose()
    {
        Stop();

    }
}
