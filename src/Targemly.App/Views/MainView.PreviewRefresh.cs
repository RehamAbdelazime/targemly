// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Threading;
using Targemly.App.Controls;
using Targemly.App.Services;
using Targemly.Core;
using Targemly.Shell;
using Targemly.Translation;
using Microsoft.Win32;


namespace Targemly.App.Views;

/// <summary>Targemly: CaptureSources UI behavior.</summary>
public partial class MainView
{
    private CancellationTokenSource? previewRequest;

    private void CancelPendingPreview()
    {
        try { previewRequest?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async void OnRefreshCapture(object sender, RoutedEventArgs e)
    {
        CancelPendingPreview();
        using var request = new CancellationTokenSource();
        previewRequest = request;
        try
        {
            var s = controller.Settings;
            if (s.VideoSource == VideoSourceType.CaptureCard &&
                !string.IsNullOrWhiteSpace(s.CaptureCardDeviceName))
            {
                if (controller.LastFrame is { } live && controller.IsRunning)
                {
                    lastThumbnailUpdate = DateTime.MinValue;
                    UpdateLiveFrame(live);
                    return;
                }
                // Single-shot preview from real hardware, even before Start is pressed.
                using var preview = new DirectCaptureStreamSession(s.CaptureCardDeviceName,
                    CapturePerformanceMode.Eco, s.Region);
                var firstFrame = new TaskCompletionSource<Targemly.Core.Frame>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                preview.FrameReceived += frame => firstFrame.TrySetResult(frame);
                preview.StateChanged += state =>
                {
                    if (state.Phase == SessionPhase.Disconnected && state.Reason?.Kind != DisconnectKind.Stopped)
                        firstFrame.TrySetException(new InvalidOperationException(
                            state.Reason?.Detail ?? "Video device unavailable"));
                };
                preview.Start();
                try
                {
                    var frame = await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(7), request.Token);
                    if (request.IsCancellationRequested) return;
                    controller.FeedFrame(frame); // populate OCR selection and main preview, even when idle
                    lastThumbnailUpdate = DateTime.MinValue;
                    UpdateLiveFrame(frame);
                }
                finally { preview.Stop(); }
                return;
            }
            if (s.VideoSource is VideoSourceType.CaptureCard or VideoSourceType.DesktopScreen)
            {
                var target = s.DesktopWindowName;
                Targemly.Core.Frame? frame = null;

                if (!string.IsNullOrWhiteSpace(target) && target.StartsWith("window:", StringComparison.OrdinalIgnoreCase))
                {
                    var winTitle = target["window:".Length..];
                    var hWnd = WindowCaptureService.FindWindowBySubstring(winTitle);
                    if (hWnd != IntPtr.Zero) frame = WindowCaptureService.Capture(hWnd);
                }
                else if (!string.IsNullOrWhiteSpace(target) && target.StartsWith("monitor:", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(target["monitor:".Length..], out int mIndex))
                    {
                        var monitors = WindowCaptureService.GetDisplayMonitors();
                        var targetMon = monitors.FirstOrDefault(m => m.Index == mIndex) ?? monitors.FirstOrDefault(m => m.IsPrimary);
                        if (targetMon != null) frame = WindowCaptureService.CaptureScreen(targetMon.Left, targetMon.Top, targetMon.Width, targetMon.Height);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(target))
                {
                    var hWnd = WindowCaptureService.FindWindowBySubstring(target);
                    if (hWnd != IntPtr.Zero) frame = WindowCaptureService.Capture(hWnd);
                }
                else if (s.VideoSource != VideoSourceType.CaptureCard)
                {
                    // Desktop mode only: without target, capture the primary monitor.
                    var monitors = WindowCaptureService.GetDisplayMonitors();
                    var primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
                    if (primary != null) frame = WindowCaptureService.CaptureScreen(primary.Left, primary.Top, primary.Width, primary.Height);
                }

                if (frame != null && !request.IsCancellationRequested)
                {
                    controller.FeedFrame(frame);
                    lastThumbnailUpdate = DateTime.MinValue;
                    UpdateLiveFrame(frame);
                    return;
                }
            }


            if (request.IsCancellationRequested) return;
            UiText.Show(
                controller.Settings.VideoSource == VideoSourceType.CaptureCard
                    ? UiText.L("Select your physical capture device from the dropdown, or an OBS projector. Check camera access under Windows privacy settings.")
                    : UiText.L("Could not capture the selected window or display.") + "\n\n" +
                      UiText.L("Please keep your OBS projector or game capture window visible."),
                "Video unavailable",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (OperationCanceledException) { /* Setup was closed: stop the device quietly. */ }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested)
                UiText.Show($"Capture error: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (ReferenceEquals(previewRequest, request)) previewRequest = null;
        }
    }

    // --- Tab 2: OBS Subtitles & Renkler ---


}
