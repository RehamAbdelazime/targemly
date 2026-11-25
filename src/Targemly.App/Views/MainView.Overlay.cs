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

/// <summary>Targemly: Display UI behavior.</summary>
public partial class MainView
{
    private void UpdateObsPreview()
    {
        if (ObsPreviewSubtitleText == null || ObsPreviewSubtitleBox == null || TextSizeSlider == null || BoldCheck == null || BackgroundSlider == null || BottomPercentSlider == null) return;
        try
        {
            var converter = new BrushConverter();
            if (converter.ConvertFromString(selectedColor) is Brush brush)
                ObsPreviewSubtitleText.Foreground = brush;
        }
        catch { }

        var size = TextSizeSlider.Value;
        ObsPreviewSubtitleText.FontSize = Math.Max(11, size * 0.35);
        ObsPreviewSubtitleText.FontWeight = BoldCheck.IsChecked == true ? FontWeights.Bold : FontWeights.Normal;

        var opacity = BackgroundSlider.Value / 100.0;
        var byteAlpha = (byte)Math.Clamp(Math.Round(opacity * 255), 0, 255);
        ObsPreviewSubtitleBox.Background = new SolidColorBrush(Color.FromArgb(byteAlpha, 0, 0, 0));

        // OBS measures the actual rendered Arabic box. The WPF preview is only
        // indicative, but must communicate the same Above / Below / Cover modes.
        var placement = controller.Settings.Style.Placement;
        BottomPercentSlider.IsEnabled = placement == SubtitlePlacement.Fixed;
        if (ObsPreviewOriginalText != null)
            ObsPreviewOriginalText.Margin = new Thickness(0, 0, 0,
                placement == SubtitlePlacement.Below ? 96 : 14);
        ObsPreviewSubtitleBox.VerticalAlignment = VerticalAlignment.Bottom;
        var bottomPx = placement switch
        {
            SubtitlePlacement.Above => 54.0,
            SubtitlePlacement.Below => 10.0,
            SubtitlePlacement.Cover => 14.0,
            _ => BottomPercentSlider.Value * 1.5,
        };
        ObsPreviewSubtitleBox.Margin = new Thickness(0, 0, 0, bottomPx);
    }

    private async void OnTestSubtitle(object sender, RoutedEventArgs e)
    {
        try
        {
            await controller.EnsureOverlayServerAsync();
            controller.SendTestSubtitle();
        }
        catch (Exception ex)
        {
            UiText.Show($"Unable to start the OBS subtitle server: {ex.Message}",
                "OBS connection error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnDragOverlayPosition(object sender, RoutedEventArgs e)
    {
        DesktopSubtitleOverlay.StartDragMode();
    }

    private void OnDesktopOverlayToggle(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb)
        {
            var isEnabled = cb.IsChecked == true;
            DesktopSubtitleOverlay.IsOverlayEnabled = isEnabled;
            UpdateOverlayStatusUi(isEnabled);
        }
    }

    private void OnToggleOverlayButton(object sender, RoutedEventArgs e)
    {
        var newState = !DesktopSubtitleOverlay.IsOverlayEnabled;
        DesktopSubtitleOverlay.IsOverlayEnabled = newState;
        if (DesktopOverlayCheck != null) DesktopOverlayCheck.IsChecked = newState;
        UpdateOverlayStatusUi(newState);
    }

    private void UpdateOverlayStatusUi(bool enabled)
    {
        if (OverlayStatusDot != null)
        {
            OverlayStatusDot.Fill = new SolidColorBrush(enabled ? Color.FromRgb(0x10, 0xB9, 0x81) : Color.FromRgb(0x94, 0xA3, 0xB8));
        }
        if (OverlayToggleButton != null)
        {
            OverlayToggleButton.Content = enabled ? UiText.L("On") : UiText.L("Off");
        }
    }

    // --- Tab 3: Modeller ---


}
