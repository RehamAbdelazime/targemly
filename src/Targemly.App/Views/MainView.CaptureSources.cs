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
    private void OnCapturePerformanceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loading || CapturePerformanceBox?.SelectedItem is not ComboBoxItem selected) return;
        if (!Enum.TryParse<CapturePerformanceMode>(selected.Tag?.ToString(), out var mode)) return;
        if (controller.Settings.CapturePerformance != mode)
            controller.Settings = controller.Settings with { CapturePerformance = mode };
    }

    // The original capture-card source choice remains available directly on the home screen.
    // This project captures the OBS/projector or capture-utility window; it does not enumerate
    // USB video devices. Never silently substitute an unrelated desktop window.
    private void OnHomeCaptureCardSelected(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        SourceRadioCaptureCard.IsChecked = true;
        UpdateHomeVideoSource();
    }

    private void OnHomeDesktopSelected(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        SourceRadioDesktop.IsChecked = true;
        UpdateHomeVideoSource();
    }

    private static bool LooksLikeCaptureWindow(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        return title.Contains("OBS", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Projector", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Capture", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Elgato", StringComparison.OrdinalIgnoreCase)
            || title.Contains("RECentral", StringComparison.OrdinalIgnoreCase)
            || title.Contains("4K Capture", StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateHomeVideoSource()
    {
        if (HomeCaptureCardButton == null || HomeDesktopButton == null) return;
        var card = controller.Settings.VideoSource == VideoSourceType.CaptureCard;
        var active = new SolidColorBrush(Color.FromRgb(14, 165, 233));
        var inactive = new SolidColorBrush(Color.FromRgb(49, 66, 92));
        HomeCaptureCardButton.BorderBrush = card ? active : inactive;
        HomeCaptureCardButton.BorderThickness = new Thickness(card ? 2 : 1);
        HomeDesktopButton.BorderBrush = card ? inactive : active;
        HomeDesktopButton.BorderThickness = new Thickness(card ? 1 : 2);
        HomeSourceExplanation.Text = card
            ? "Select your USB/HDMI capture card by its device name, or an OBS projector as a fallback."
            : "Choose the game window, OBS projector, or monitor you want to read.";
    }

    private void OnVideoSourceChanged(object sender, RoutedEventArgs e)
    {
        if (loading || SourceRadioCaptureCard == null || SourceRadioDesktop == null) return;

        var newSource = SourceRadioCaptureCard.IsChecked == true
            ? VideoSourceType.CaptureCard
            : VideoSourceType.DesktopScreen;
        if (controller.Settings.VideoSource == newSource)
        {
            UpdateHomeVideoSource();
            return;
        }

        // If switching from monitor/game to capture card, do not keep capturing the
        // unrelated desktop target and mistakenly report it as a capture-card feed.
        var target = controller.Settings.DesktopWindowName;
        if (newSource == VideoSourceType.CaptureCard &&
            (string.IsNullOrWhiteSpace(target) || !LooksLikeCaptureWindow(target)))
            target = null;

        // Save the mode BEFORE populating choices (the picker must know what is selected).
        controller.Settings = controller.Settings with
        {
            VideoSource = newSource,
            DesktopWindowName = target
        };

        if (LiveStreamImage != null) LiveStreamImage.Source = null;
        if (ThumbnailStreamImage != null) ThumbnailStreamImage.Source = null;
        if (HomePreviewImage != null) HomePreviewImage.Source = null;
        if (ObsStylePreviewImage != null) ObsStylePreviewImage.Source = null;
        if (HomePreviewPlaceholder != null) HomePreviewPlaceholder.Visibility = Visibility.Visible;
        if (StreamPlaceholder != null) StreamPlaceholder.Visibility = Visibility.Visible;
        if (ThumbnailPlaceholder != null) ThumbnailPlaceholder.Visibility = Visibility.Visible;
        controller.ClearLastFrame();

        SourceWindowPickerCard.Visibility = Visibility.Visible;
        PopulateSourceWindows();
        UpdateHomeVideoSource();
    }

    private void OnRefreshWindows(object sender, RoutedEventArgs e)
    {
        PopulateSourceWindows();
    }

    private bool populatingSourceWindows;
    private bool refreshSourceListPending;
    private async void PopulateSourceWindows()
    {
        if (populatingSourceWindows)
        {
            refreshSourceListPending = true;
            return;
        }
        populatingSourceWindows = true;
        try
        {
            if (SourceWindowComboBox != null) SourceWindowComboBox.Items.Clear();
            if (QuickSourceWindowComboBox != null) QuickSourceWindowComboBox.Items.Clear();

            ComboBoxItem? toSelectMain = null;
            ComboBoxItem? toSelectQuick = null;
            var cardMode = controller.Settings.VideoSource == VideoSourceType.CaptureCard;
            var currentTarget = cardMode && !string.IsNullOrWhiteSpace(controller.Settings.CaptureCardDeviceName)
                ? $"device:{controller.Settings.CaptureCardDeviceName}"
                : controller.Settings.DesktopWindowName;
            // Enumerate real Windows video capture devices first. These are NOT window titles.
            // Always show hardware in BOTH dropdowns. Selecting a device auto-switches to Capture Card.
            {
                IReadOnlyList<VideoCaptureDeviceCatalog.Device> devices;
                string? deviceListError = null;
                try { devices = await VideoCaptureDeviceCatalog.FindAsync(); }
                catch (Exception ex)
                {
                    devices = [];
                    deviceListError = ex.Message;
                }
                var hardwareHeader = UiText.L("── Connected video devices (USB / HDMI) ──");
                SourceWindowComboBox?.Items.Add(new ComboBoxItem { Content = hardwareHeader, IsEnabled = false });
                QuickSourceWindowComboBox?.Items.Add(new ComboBoxItem { Content = hardwareHeader, IsEnabled = false });
                foreach (var device in devices)
                {
                    var tag = $"device:{device.Id}";
                    var item1 = new ComboBoxItem { Content = $"📹 {device.Name}", Tag = tag };
                    var item2 = new ComboBoxItem { Content = $"📹 {device.Name}", Tag = tag };
                    SourceWindowComboBox?.Items.Add(item1);
                    QuickSourceWindowComboBox?.Items.Add(item2);
                    if (string.Equals(tag, currentTarget, StringComparison.Ordinal))
                    {
                        toSelectMain = item1;
                        toSelectQuick = item2;
                    }
                }
                if (devices.Count == 0 && cardMode)
                {
                    var noDevices = deviceListError is null
                        ? UiText.L("No camera/capture devices found — check USB and Windows camera privacy")
                        : UiText.L("Windows couldn't list video devices: ") + deviceListError;
                    SourceWindowComboBox?.Items.Add(new ComboBoxItem { Content = noDevices, IsEnabled = false });
                    QuickSourceWindowComboBox?.Items.Add(new ComboBoxItem { Content = noDevices, IsEnabled = false });
                }
            }

            // 1. On Pencereler & OBS Projektörleri (Öncelikli Seçim!)
            var titles = WindowCaptureService.GetTopLevelWindowTitles()
                .Where(t => !cardMode || LooksLikeCaptureWindow(t))
                .OrderByDescending(LooksLikeCaptureWindow)
                .ToArray();
            if (titles.Length > 0)
            {
                var h1 = new ComboBoxItem { Content = cardMode ? UiText.L("── OBS projector / capture utility (optional) ──") : UiText.L("── Game windows & OBS ──"), IsEnabled = false, FontWeight = FontWeights.Bold };
                var h1q = new ComboBoxItem { Content = cardMode ? UiText.L("── OBS projector / capture utility (optional) ──") : UiText.L("── Game windows & OBS ──"), IsEnabled = false, FontWeight = FontWeights.Bold };
                SourceWindowComboBox?.Items.Add(h1);
                QuickSourceWindowComboBox?.Items.Add(h1q);

                foreach (var title in titles)
                {
                    var tag = $"window:{title}";
                    var item1 = new ComboBoxItem { Content = $"🪟 {title}", Tag = tag };
                    var item2 = new ComboBoxItem { Content = $"🪟 {title}", Tag = tag };
                    SourceWindowComboBox?.Items.Add(item1);
                    QuickSourceWindowComboBox?.Items.Add(item2);

                    if (!string.IsNullOrEmpty(currentTarget) && !currentTarget.StartsWith("device:", StringComparison.OrdinalIgnoreCase) &&
                        (currentTarget == tag || currentTarget == title || title.Contains(currentTarget, StringComparison.OrdinalIgnoreCase)))
                    {
                        toSelectMain = item1;
                        toSelectQuick = item2;
                    }
                }
            }

            // 2. Fiziksel Monitörler (Tüm Masaüstü)
            var monitors = WindowCaptureService.GetDisplayMonitors();
            var h2 = new ComboBoxItem { Content = UiText.L("── 🖥️ Displays / monitors ──"), IsEnabled = false, FontWeight = FontWeights.Bold };
            var h2q = new ComboBoxItem { Content = UiText.L("── 🖥️ Displays / monitors ──"), IsEnabled = false, FontWeight = FontWeights.Bold };
            if (!cardMode)
            {
                SourceWindowComboBox?.Items.Add(h2);
                QuickSourceWindowComboBox?.Items.Add(h2q);
            }

            foreach (var mon in cardMode ? Array.Empty<WindowCaptureService.DisplayMonitorInfo>() : monitors)
            {
                var tag = $"monitor:{mon.Index}";
                var item1 = new ComboBoxItem { Content = $"🖥️ {mon.Name} ({UiText.L("Full screen")})", Tag = tag };
                var item2 = new ComboBoxItem { Content = $"🖥️ {mon.Name} ({UiText.L("Full screen")})", Tag = tag };
                SourceWindowComboBox?.Items.Add(item1);
                QuickSourceWindowComboBox?.Items.Add(item2);

                if (currentTarget == tag)
                {
                    toSelectMain = item1;
                    toSelectQuick = item2;
                }
            }

            // Eğer daha önce bir hedef seçilmemişse: On bir pencere varsa İLK PENCEREYİ seç, yoksa monitörü seç!
            if (toSelectMain == null)
            {
                if (SourceWindowComboBox != null)
                {
                    foreach (ComboBoxItem it in SourceWindowComboBox.Items)
                    {
                        if (it.IsEnabled && it.Tag is string tag &&
                            !cardMode && !tag.StartsWith("device:", StringComparison.OrdinalIgnoreCase))
                        {
                            toSelectMain = it;
                            break;
                        }
                    }
                }
                if (QuickSourceWindowComboBox != null)
                {
                    foreach (ComboBoxItem it in QuickSourceWindowComboBox.Items)
                    {
                        if (it.IsEnabled && it.Tag is string tag &&
                            !cardMode && !tag.StartsWith("device:", StringComparison.OrdinalIgnoreCase))
                        {
                            toSelectQuick = it;
                            break;
                        }
                    }
                }
            }

            if (cardMode && toSelectMain is null)
            {
                SourceWindowComboBox?.Items.Insert(0, new ComboBoxItem
                {
                    Content = UiText.L("Select a USB capture device above, or open an OBS projector and Refresh"),
                    IsEnabled = false
                });
                QuickSourceWindowComboBox?.Items.Insert(0, new ComboBoxItem
                {
                    Content = UiText.L("Select a USB capture device above, or open an OBS projector and Refresh"),
                    IsEnabled = false
                });
            }

            if (SourceWindowComboBox != null && toSelectMain != null)
            {
                SourceWindowComboBox.SelectedItem = toSelectMain;
            }
            if (QuickSourceWindowComboBox != null && toSelectQuick != null)
            {
                QuickSourceWindowComboBox.SelectedItem = toSelectQuick;
            }

            // Eğer ayarda henüz bir hedef kayıtlı değilse, seçilen öğeyi kaydet
            if (string.IsNullOrEmpty(currentTarget) && toSelectMain?.Tag is string defTarget)
            {
                controller.Settings = controller.Settings with { DesktopWindowName = defTarget };
            }
        }
        catch (Exception ex)
        {
            var message = new ComboBoxItem { Content = UiText.L("Windows couldn't list video devices: ") + ex.Message, IsEnabled = false };
            QuickSourceWindowComboBox?.Items.Add(message);
            SourceWindowComboBox?.Items.Add(new ComboBoxItem { Content = message.Content, IsEnabled = false });
        }
        finally
        {
            populatingSourceWindows = false;
            if (refreshSourceListPending)
            {
                refreshSourceListPending = false;
                _ = Dispatcher.BeginInvoke(new Action(PopulateSourceWindows));
            }
        }
    }

    private void SelectCaptureTarget(string target)
    {
        if (target.StartsWith("device:", StringComparison.OrdinalIgnoreCase))
        {
            controller.Settings = controller.Settings with
            {
                VideoSource = VideoSourceType.CaptureCard,
                CaptureCardDeviceName = target["device:".Length..],
                DesktopWindowName = null
            };
            // Preserve the selected device while syncing both mode buttons and the settings radio.
            var wasLoading = loading;
            loading = true;
            SourceRadioCaptureCard.IsChecked = true;
            loading = wasLoading;
            UpdateHomeVideoSource();
        }
        else
        {
            controller.Settings = controller.Settings with
            {
                CaptureCardDeviceName = null,
                DesktopWindowName = target
            };
        }
    }

    private void OnSourceWindowSelected(object sender, SelectionChangedEventArgs e)
    {
        if (loading || populatingSourceWindows) return;
        if (SourceWindowComboBox.SelectedItem is ComboBoxItem item && item.Tag is string target && !string.IsNullOrEmpty(target))
        {
            SelectCaptureTarget(target);
            if (QuickSourceWindowComboBox != null)
            {
                foreach (ComboBoxItem q in QuickSourceWindowComboBox.Items)
                {
                    if ((q.Tag as string) == target)
                    {
                        QuickSourceWindowComboBox.SelectedItem = q;
                        break;
                    }
                }
            }

            if (target.StartsWith("monitor:", StringComparison.OrdinalIgnoreCase) && int.TryParse(target["monitor:".Length..], out int mIndex))
            {
                var monitors = WindowCaptureService.GetDisplayMonitors();
                if (monitors.FirstOrDefault(m => m.Index == mIndex) is { } mon)
                {
                    DesktopSubtitleOverlay.SetTargetMonitor(mon.Left, mon.Top, mon.Width, mon.Height);
                }
            }
        }
    }

    private void OnQuickSourceWindowSelected(object sender, SelectionChangedEventArgs e)
    {
        if (loading || populatingSourceWindows) return;
        if (QuickSourceWindowComboBox?.SelectedItem is ComboBoxItem item && item.Tag is string target && !string.IsNullOrEmpty(target))
        {
            SelectCaptureTarget(target);
            if (SourceWindowComboBox != null)
            {
                foreach (ComboBoxItem m in SourceWindowComboBox.Items)
                {
                    if ((m.Tag as string) == target)
                    {
                        SourceWindowComboBox.SelectedItem = m;
                        break;
                    }
                }
            }

            if (target.StartsWith("monitor:", StringComparison.OrdinalIgnoreCase) && int.TryParse(target["monitor:".Length..], out int mIndex))
            {
                var monitors = WindowCaptureService.GetDisplayMonitors();
                if (monitors.FirstOrDefault(m => m.Index == mIndex) is { } mon)
                {
                    DesktopSubtitleOverlay.SetTargetMonitor(mon.Left, mon.Top, mon.Width, mon.Height);
                }
            }
        }
    }


}
