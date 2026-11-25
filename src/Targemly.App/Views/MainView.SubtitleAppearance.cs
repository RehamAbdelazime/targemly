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
    private void OnColorWhite(object sender, RoutedEventArgs e) => SelectColor("#FFFFFF");
    private void OnColorYellow(object sender, RoutedEventArgs e) => SelectColor("#FFE600");
    private void OnColorCyan(object sender, RoutedEventArgs e) => SelectColor("#38BDF8");
    private void OnColorGreen(object sender, RoutedEventArgs e) => SelectColor("#10B981");
    private void OnColorOrange(object sender, RoutedEventArgs e) => SelectColor("#FF9F0A");

    private void SelectColor(string hex)
    {
        selectedColor = hex;
        UpdateColorSelection();

        var textColor = hex switch
        {
            "#FFE600" => SubtitleTextColor.Yellow,
            "#38BDF8" => SubtitleTextColor.Cyan,
            "#10B981" => SubtitleTextColor.Green,
            "#FF9F0A" => SubtitleTextColor.Orange,
            _ => SubtitleTextColor.White
        };
        controller.Settings = controller.Settings with
        {
            Style = controller.Settings.Style with { TextColor = textColor }
        };
        controller.SyncStyle();
        UpdateObsPreview();
    }

    private void UpdateColorSelection()
    {
        ColorWhiteBorder.BorderBrush = selectedColor == "#FFFFFF" ? new SolidColorBrush(Color.FromRgb(10, 132, 255)) : Brushes.Transparent;
        ColorYellowBorder.BorderBrush = selectedColor == "#FFE600" ? new SolidColorBrush(Color.FromRgb(10, 132, 255)) : Brushes.Transparent;
        ColorCyanBorder.BorderBrush = selectedColor == "#38BDF8" ? new SolidColorBrush(Color.FromRgb(10, 132, 255)) : Brushes.Transparent;
        ColorGreenBorder.BorderBrush = selectedColor == "#10B981" ? new SolidColorBrush(Color.FromRgb(10, 132, 255)) : Brushes.Transparent;
        ColorOrangeBorder.BorderBrush = selectedColor == "#FF9F0A" ? new SolidColorBrush(Color.FromRgb(10, 132, 255)) : Brushes.Transparent;
    }

    private void OnTextSize(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (loading) return;
        var val = (int)Math.Round(e.NewValue);
        TextSizeLabel.Text = $"{val} px";
        controller.Settings = controller.Settings with { Style = controller.Settings.Style with { FontSize = val } };
        controller.SyncStyle();
        UpdateObsPreview();
    }

    private void OnBackground(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (loading) return;
        var val = (int)Math.Round(e.NewValue);
        BackgroundLabel.Text = $"%{val}";
        controller.Settings = controller.Settings with { Style = controller.Settings.Style with { Background = val } };
        controller.SyncStyle();
        UpdateObsPreview();
    }

    private void OnBottomPercent(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (loading) return;
        var val = (int)Math.Round(e.NewValue);
        BottomPercentLabel.Text = $"%{val}";
        controller.Settings = controller.Settings with { Style = controller.Settings.Style with { BottomPercent = val } };
        controller.SyncStyle();
        UpdateObsPreview();
    }

    private void OnPlacement(object sender, SelectionChangedEventArgs e)
    {
        if (loading || PlacementBox.SelectedItem is not ComboBoxItem item) return;
        if (Enum.TryParse<SubtitlePlacement>((string)item.Tag, true, out var placement))
        {
            controller.Settings = controller.Settings with { Style = controller.Settings.Style with { Placement = placement } };
            controller.SyncStyle();
            UpdateObsPreview();
        }
    }

    private void OnLanguage(object sender, SelectionChangedEventArgs e)
    {
        if (loading || LanguageBox.SelectedItem is not ComboBoxItem item) return;
        var lang = (string)item.Tag;
        controller.Settings = controller.Settings with { SourceLanguage = lang };
    }

    private void OnBold(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        controller.Settings = controller.Settings with { Style = controller.Settings.Style with { Bold = BoldCheck.IsChecked == true } };
        controller.SyncStyle();
        UpdateObsPreview();
    }

    private void OnSpeakerColor(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        controller.Settings = controller.Settings with { Style = controller.Settings.Style with { SpeakerColor = SpeakerColorCheck.IsChecked == true } };
        controller.SyncStyle();
        UpdateObsPreview();
    }

    private void OnMutePc(object sender, RoutedEventArgs e)
    {
        isMutePc = MutePcCheck.IsChecked == true;
        UpdatePcSesiButton();
    }

    private void OnPcSesiToggle(object sender, RoutedEventArgs e)
    {
        isMutePc = !isMutePc;
        MutePcCheck.IsChecked = isMutePc;
        UpdatePcSesiButton();
    }

    private void UpdatePcSesiButton()
    {
        if (PcSesiButton == null) return;
        PcSesiButton.Content = isMutePc ? UiText.L("Muted") : UiText.L("On");
        var color = isMutePc ? Color.FromRgb(239, 68, 68) : Color.FromRgb(16, 185, 129);
        PcSesiButton.Foreground = new SolidColorBrush(color);
        PcSesiButton.Background = new SolidColorBrush(Color.FromArgb(31, color.R, color.G, color.B));
        PcSesiButton.BorderBrush = new SolidColorBrush(color);
    }


}
