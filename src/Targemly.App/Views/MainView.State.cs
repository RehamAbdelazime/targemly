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

/// <summary>Controller notifications, history and connection indicators.</summary>
public partial class MainView
{
    /// <summary>
    /// Session and OCR events may originate on capture/translation worker threads.
    /// All WPF element access is marshalled to the UI thread. Camera frames are
    /// coalesced: only the most recent controller.LastFrame is rendered, so slow
    /// preview drawing never makes an unbounded UI notification queue.
    /// </summary>
    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        var propertyName = e.PropertyName;
        // No background preview UI notifications on the day-to-day dashboard.
        if (propertyName == nameof(AppController.LastFrame) && Volatile.Read(ref previewUiActive) == 0)
            return;
        if (Dispatcher.CheckAccess())
        {
            ApplyControllerChange(propertyName);
            return;
        }

        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        var isFrame = propertyName == nameof(AppController.LastFrame);
        if (isFrame && Interlocked.Exchange(ref previewUpdatePosted, 1) != 0) return;
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (isFrame) Volatile.Write(ref previewUpdatePosted, 0);
                if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                    ApplyControllerChange(propertyName);
            }));
        }
        catch (InvalidOperationException)
        {
            if (isFrame) Volatile.Write(ref previewUpdatePosted, 0);
        }
    }

    private void ApplyControllerChange(string? propertyName)
    {
        if (propertyName is nameof(AppController.IsRunning) 
            or nameof(AppController.IsStarting)
            or nameof(AppController.TranslatorStatus) 
            or nameof(AppController.NanoLocalEnabled)
            or nameof(AppController.NanoLocalInstalled)
            or nameof(AppController.ModelInstalled)
            or nameof(AppController.SessionState)
            or nameof(AppController.OverlayClients)
            or nameof(AppController.ServerPort))
        {
            Refresh();
        }

        if (propertyName == nameof(AppController.LastFrame))
        {
            if (controller.LastFrame != null)
            {
                UpdateLiveFrame(controller.LastFrame);
            }
            else
            {
                if (LiveStreamImage != null) LiveStreamImage.Source = null;
                if (ThumbnailStreamImage != null) ThumbnailStreamImage.Source = null;
                if (HomePreviewImage != null) HomePreviewImage.Source = null;
                if (ObsStylePreviewImage != null) ObsStylePreviewImage.Source = null;
                if (HomePreviewPlaceholder != null) HomePreviewPlaceholder.Visibility = Visibility.Visible;
                if (StreamPlaceholder != null) StreamPlaceholder.Visibility = Visibility.Visible;
                if (ThumbnailPlaceholder != null) ThumbnailPlaceholder.Visibility = Visibility.Visible;
            }
        }

        if (propertyName == nameof(AppController.LastTranslation) && !string.IsNullOrWhiteSpace(controller.LastTranslation))
        {
            MonitorArabicText.Text = controller.LastTranslation;
            MonitorEnglishText.Text = string.IsNullOrWhiteSpace(controller.LastSource) ? UiText.L("Subtitles active") : controller.LastSource;
            UpdateMainZoneDisplay();
        }

        if (propertyName == nameof(AppController.History)) ReloadHistory();
    }

    /// <summary>Listeyi denetleyicinin geçmişinden yeniden kurar (en çok 200 satır; satır başına bir kez çağrılır).</summary>
    private IReadOnlyList<SubtitleHistory.Entry> renderedHistory = Array.Empty<SubtitleHistory.Entry>();

    private void ReloadHistory()
    {
        var next = controller.History;
        // The normal update either replaces the first revision or inserts a new
        // first item and evicts the oldest. Preserve WPF containers and scroll
        // position rather than clearing/recreating up to 200 items per subtitle.
        if (next.Count > 0 && next.Count == renderedHistory.Count &&
            next[0].Id == renderedHistory[0].Id &&
            next.Skip(1).SequenceEqual(renderedHistory.Skip(1)))
        {
            if (next[0] != renderedHistory[0]) history[0] = RenderHistoryItem(next[0]);
        }
        else if (next.Count > 0 && renderedHistory.Count > 0 &&
                 next[0].Id != renderedHistory[0].Id &&
                 next.Skip(1).SequenceEqual(renderedHistory.Take(next.Count - 1)))
        {
            history.Insert(0, RenderHistoryItem(next[0]));
            while (history.Count > next.Count) history.RemoveAt(history.Count - 1);
        }
        else
        {
            history.Clear();
            foreach (var entry in next) history.Add(RenderHistoryItem(entry));
        }
        renderedHistory = next;
    }

    private static SubtitleHistoryItem RenderHistoryItem(SubtitleHistory.Entry entry)
    {
        var local = entry.Date.ToLocalTime();
        return new SubtitleHistoryItem
        {
            Arabic = entry.Translation,
            English = entry.Source,
            Time = local.ToString(local.Date == DateTime.Today ? "HH:mm:ss" : "dd.MM HH:mm"),
            FromPack = entry.Origin == LineOrigin.Pack,
        };
    }

    private void OnClearHistory(object sender, RoutedEventArgs e) => controller.ClearHistory();

    private void Refresh()
    {
        if (ObsText != null) ObsText.Text = $"http://127.0.0.1:{controller.ServerPort}/obs";
        var running = controller.IsRunning;
        Toggle.IsEnabled = !controller.IsStarting && !nanoInstalling && !engineKeyBusy && !wizardBusy;
        Toggle.Background = new SolidColorBrush(Color.FromRgb(128, 221, 242));
        ToggleGlyph.Text = running ? "■" : "▶";
        ToggleText.Text = running ? UiText.L("إيقاف الترجمة") : UiText.L("بدء الترجمة");

        bool hasFrame = controller.LastFrame != null;
        bool isStreaming = running && hasFrame;

        StreamThumbnailDot.Fill = new SolidColorBrush(isStreaming
            ? Color.FromRgb(16, 185, 129)
            : (running ? Color.FromRgb(245, 158, 11) : Color.FromRgb(156, 163, 175)));
        StreamThumbnailBadge.Text = isStreaming ? UiText.L("LIVE") : (running ? UiText.L("CONNECTING") : UiText.L("OFF"));
        StreamThumbnailBadge.Foreground = new SolidColorBrush(isStreaming ? Color.FromRgb(56, 189, 248) : Color.FromArgb(140, 255, 255, 255));
        ThumbnailStatusText.Text = isStreaming ? UiText.L("Video capture active") : (running ? UiText.L("Waiting for capture...") : UiText.L("Waiting for video"));
        LiveBadgeText.Text = isStreaming ? UiText.L("Live") : (running ? UiText.L("Waiting") : UiText.L("Idle"));

        if (CaptureStatusDot != null && CaptureStatusLabel != null)
        {
            CaptureStatusDot.Fill = new SolidColorBrush(isStreaming ? Color.FromRgb(16, 185, 129) : Color.FromRgb(148, 163, 184));
            CaptureStatusLabel.Text = isStreaming ? UiText.L("Video connected") : UiText.L("Waiting for video");
        }
        if (ObsStatusDot != null && ObsStatusLabel != null)
        {
            bool connected = controller.OverlayClients > 0;
            ObsStatusDot.Fill = new SolidColorBrush(connected ? Color.FromRgb(16, 185, 129) : Color.FromRgb(148, 163, 184));
            ObsStatusLabel.Text = connected ? UiText.L("OBS overlay connected") : UiText.L("OBS overlay not connected");
        }

        RefreshEngineControls();
        RefreshHome(running, isStreaming);
        RefreshStudioSummary();
        UpdateMainZoneDisplay();

        if (!running)
        {
            // Preserve manually refreshed preview while translation is stopped.
            if (HomePreviewPlaceholder != null && HomePreviewImage?.Source == null)
                HomePreviewPlaceholder.Visibility = Visibility.Visible;
            if (StreamPlaceholder != null)
            {
                StreamPlaceholder.Visibility = Visibility.Visible;
                if (StreamPlaceholderTitle != null) StreamPlaceholderTitle.Text = UiText.L("No video");
                if (StreamPlaceholderSubtitle != null) StreamPlaceholderSubtitle.Text = UiText.L("Start translation or refresh to preview video.");
            }
            if (ThumbnailPlaceholder != null) ThumbnailPlaceholder.Visibility = Visibility.Visible;
        }
        else
        {
            if (LiveStreamImage?.Source == null && StreamPlaceholder != null)
            {
                StreamPlaceholder.Visibility = Visibility.Visible;
                if (StreamPlaceholderTitle != null) StreamPlaceholderTitle.Text = UiText.L("Waiting for video...");
                if (StreamPlaceholderSubtitle != null) StreamPlaceholderSubtitle.Text = UiText.L("Select a video device or game window, then press Preview or Start.");
            }
        }
    }

    /// <summary>
    /// Ana ekranın durumu (mobildeki gibi): tek cümlelik ipucu, Capture → PC → OBS zinciri ve yalnız bir sorun
    /// varken görünen uyarı.
    /// </summary>
    private void RefreshHome(bool running, bool streaming)
    {
        if (HomeHint == null) return;
        var green = new SolidColorBrush(Color.FromRgb(128, 221, 242));
        var orange = new SolidColorBrush(Color.FromRgb(128, 221, 242));
        var idle = new SolidColorBrush(Color.FromRgb(109, 135, 153));
        ToggleText.Text = running ? UiText.L("الترجمة شغالة") : UiText.L("بدء الترجمة");
        (HomeCaptureText.Text, HomeCaptureDot.Fill) = streaming ? (UiText.L("متصل"), green)
            : running ? (UiText.L("في الانتظار"), orange) : (UiText.L("جاهز"), idle);
        var engineReady = controller.TranslatorStatus == TranslatorStatus.Ready;
        HomePcText.Text = UiText.Key(controller.IsStarting ? "engineLoading" : controller.NanoLocalEnabled && !controller.NanoLocalInstalled ? "engineNotInstalled" : !controller.NanoLocalEnabled && !controller.HasGeminiKey ? "engineNoKey" : !engineReady ? "engineError" : running ? "engineActive" : "engineReady");
        HomePcDot.Fill = running && engineReady ? green : engineReady ? idle : new SolidColorBrush(Color.FromRgb(247, 204, 136));
        bool obsConnected = controller.OverlayClients > 0;
        (HomeObsText.Text, HomeObsDot.Fill) = obsConnected ? (UiText.L("متصل"), green) : (UiText.L("غير متصل"), idle);
        HomeHint.Text = controller.NanoLocalEnabled
            ? UiText.Key(controller.IsStarting ? "engineLoading" : !controller.NanoLocalInstalled ? "engineNanoMissing" : controller.TranslatorStatus != TranslatorStatus.Ready ? "engineNanoFailed" : running ? "engineNanoActive" : "engineNanoReady")
            : UiText.L(running && controller.Settings.Engine == TranslationEngine.Gemini && controller.TranslatorStatus != TranslatorStatus.Ready
            ? "Gemini is unavailable. Check API limits under Settings → Translation."
            : !running && controller.Settings.Engine == TranslationEngine.Gemini && !controller.HasGeminiKey
            ? "Gemini needs an API key. Open Settings → Translation."
            : controller.SessionState.Phase == SessionPhase.Disconnected &&
              controller.SessionState.Reason?.Kind is DisconnectKind.Other or DisconnectKind.NotFound
            ? controller.SessionState.Reason.Detail ?? "Selected video source is unavailable."
            : !running ? "كل الإعدادات جاهزة. اضغطي بدء الترجمة."
            : obsConnected ? "الترجمة بتتبعت إلى OBS."
            : $"{UiText.L("Add http://127.0.0.1:")}{controller.ServerPort}/obs{UiText.L(" as OBS Browser Source.")}");
        HomeNotice.Visibility = Visibility.Collapsed;
        HomePresetText.Text = ShortcutPresetText.Text;
        RefreshStudioSummary();
    }

}
