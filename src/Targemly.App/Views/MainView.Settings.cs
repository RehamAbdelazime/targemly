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

/// <summary>Targemly: Settings UI behavior.</summary>
public partial class MainView
{
    private void LoadSettings()
    {
        loading = true;
        var s = controller.Settings;

        // Sliders & Ayarlar
        TextSizeSlider.Value = Math.Clamp(s.Style.FontSize, TextSizeSlider.Minimum, TextSizeSlider.Maximum);
        TextSizeLabel.Text = $"{Math.Round(TextSizeSlider.Value)} px";

        BackgroundSlider.Value = Math.Clamp(s.Style.Background, BackgroundSlider.Minimum, BackgroundSlider.Maximum);
        BackgroundLabel.Text = $"%{Math.Round(BackgroundSlider.Value)}";

        BottomPercentSlider.Value = Math.Clamp(s.Style.BottomPercent, BottomPercentSlider.Minimum, BottomPercentSlider.Maximum);
        BottomPercentLabel.Text = $"%{Math.Round(BottomPercentSlider.Value)}";

        // Renk
        selectedColor = s.Style.TextColor switch
        {
            SubtitleTextColor.Yellow => "#FFE600",
            SubtitleTextColor.Cyan => "#38BDF8",
            SubtitleTextColor.Green => "#10B981",
            SubtitleTextColor.Orange => "#FF9F0A",
            _ => "#FFFFFF"
        };
        UpdateColorSelection();

        // Kırpma Alanı (CropRegion)
        CropTopSlider.Value = s.Region.Top;
        CropBottomSlider.Value = s.Region.Bottom;
        CropLeftSlider.Value = s.Region.Left;
        CropRightSlider.Value = s.Region.Right;

        if (s.AutoRegion)
        {
            selectedPreset = "Auto";
            ShortcutPresetText.Text = UiText.L("Automatic");
        }

        CropTopLabel.Text = $"%{Math.Round(s.Region.Top * 100)}";
        CropBottomLabel.Text = $"%{Math.Round(s.Region.Bottom * 100)}";
        CropLeftLabel.Text = $"%{Math.Round(s.Region.Left * 100)}";
        CropRightLabel.Text = $"%{Math.Round(s.Region.Right * 100)}";

        // Checkboxlar
        BoldCheck.IsChecked = s.Style.Bold;
        SpeakerColorCheck.IsChecked = s.Style.SpeakerColor;
        MutePcCheck.IsChecked = isMutePc;
        UpdatePcSesiButton();

        // Yerleşim Dropdown
        foreach (ComboBoxItem item in PlacementBox.Items)
        {
            if (string.Equals((string)item.Tag, s.Style.Placement.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                PlacementBox.SelectedItem = item;
                break;
            }
        }

        // Dil Dropdown
        foreach (ComboBoxItem item in LanguageBox.Items)
        {
            if (string.Equals((string)item.Tag, s.SourceLanguage, StringComparison.OrdinalIgnoreCase))
            {
                LanguageBox.SelectedItem = item;
                break;
            }
        }

        ObsText.Text = $"http://127.0.0.1:{controller.ServerPort}/obs";

        foreach (ComboBoxItem item in CapturePerformanceBox.Items)
            if (string.Equals((string)item.Tag, s.CapturePerformance.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                CapturePerformanceBox.SelectedItem = item;
                break;
            }

        // Video Giriş Kaynağı (Capture Card / Desktop)
        if (s.VideoSource == VideoSourceType.CaptureCard)
        {
            SourceRadioCaptureCard.IsChecked = true;
            SourceWindowPickerCard.Visibility = Visibility.Visible;
            if (QuickSourcePickerCard != null) QuickSourcePickerCard.Visibility = Visibility.Visible;
            PopulateSourceWindows();
            if (StreamThumbnailTitle != null) StreamThumbnailTitle.Text = UiText.L("📹 Capture card preview");
            if (ThumbnailStatusText != null) ThumbnailStatusText.Text = UiText.L("Waiting for capture card");
        }
        else if (s.VideoSource == VideoSourceType.DesktopScreen)
        {
            SourceRadioDesktop.IsChecked = true;
            SourceWindowPickerCard.Visibility = Visibility.Visible;
            if (QuickSourcePickerCard != null) QuickSourcePickerCard.Visibility = Visibility.Visible;
            PopulateSourceWindows();
            if (StreamThumbnailTitle != null) StreamThumbnailTitle.Text = UiText.L("🖥️ Desktop / OBS preview");
            if (ThumbnailStatusText != null) ThumbnailStatusText.Text = UiText.L("Waiting for OBS");
        }
        else
        {
            SourceRadioDesktop.IsChecked = true;
            SourceWindowPickerCard.Visibility = Visibility.Visible;
            if (QuickSourcePickerCard != null) QuickSourcePickerCard.Visibility = Visibility.Visible;
            PopulateSourceWindows();
        }

        if (NanoLocalPanel != null) NanoLocalPanel.Visibility = controller.NanoLocalEnabled ? Visibility.Visible : Visibility.Collapsed;
        if (CloudTranslationPanel != null) CloudTranslationPanel.Visibility = controller.NanoLocalEnabled ? Visibility.Collapsed : Visibility.Visible;
        if (GeminiKeyInput != null) GeminiKeyInput.Password = string.Empty;
        if (GeminiKeyStatus != null) GeminiKeyStatus.Text = controller.HasGeminiKey
            ? UiText.L("API key: securely saved — no action needed")
            : UiText.L("API key: not configured");



        loading = false;
        UpdateHomeVideoSource();
        RefreshLiveZoneEditor();
    }


}
