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

/// <summary>Targemly: ObsHistory UI behavior.</summary>
public partial class MainView
{
    private void OnExportTxt(object sender, RoutedEventArgs e)
    {
        if (history.Count == 0)
        {
            UiText.Show("No subtitles to export yet.", "History empty", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new SaveFileDialog { Filter = UiText.L("Text files (*.txt)|*.txt"), FileName = "Targemly_Subtitle_History.txt" };
        if (dlg.ShowDialog() == true)
        {
            var lines = history.Select(h => $"{h.Time}\tArabic: {h.Arabic}\tEnglish: {h.English}");
            File.WriteAllLines(dlg.FileName, lines);
            UiText.Show("Subtitle history exported.", "Export complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OnExportJson(object sender, RoutedEventArgs e)
    {
        if (history.Count == 0)
        {
            UiText.Show("No subtitles to export yet.", "History empty", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new SaveFileDialog { Filter = UiText.L("JSON files (*.json)|*.json"), FileName = "Targemly_Subtitle_History.json" };
        if (dlg.ShowDialog() == true)
        {
            var json = JsonSerializer.Serialize(history, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(dlg.FileName, json);
            UiText.Show("Subtitle history exported as JSON.", "Export complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    // --- Genel Aksiyonlar & Footer ---

    private async void OnCopyObs(object sender, RoutedEventArgs e)
    {
        // Resolve the *actual* listening port first. The original app and Targemly may
        // both be running, and OBS must never be given a stale localhost URL.
        try
        {
            await controller.EnsureOverlayServerAsync();
        }
        catch (Exception ex)
        {
            UiText.Show($"Unable to start the OBS subtitle server: {ex.Message}",
                "OBS connection error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        var url = $"http://127.0.0.1:{controller.ServerPort}/obs";
        ObsText.Text = url;
        // OBS or another Windows process may temporarily lock the clipboard.
        // Never let that crash the translator or hide the real URL.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetText(url);
                UiText.Show(UiText.L("Copied! Add a Browser Source in OBS and paste:") + $"\n{url}\n\n" + UiText.L("Set width=1920, height=1080 and keep the source above the video."),
                    "OBS URL copied", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException
                                      or System.Runtime.InteropServices.ExternalException
                                      or InvalidOperationException)
            {
                if (attempt < 2) await Task.Delay(120);
            }
        }
        ShowSettings(TabSystem);
        ObsText.Focus();
        ObsText.SelectAll();
        UiText.Show(UiText.L("Windows clipboard is busy. The OBS URL is selected in the Capture & OBS settings.") + "\n" + UiText.L("Press Ctrl+C, then paste it in a Browser Source in OBS.") + $"\n\n{url}",
            "Copy failed", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async void OnTestObsConnection(object sender, RoutedEventArgs e)
    {
        try
        {
            await controller.EnsureOverlayServerAsync();
            ObsText.Text = $"http://127.0.0.1:{controller.ServerPort}/obs";
            controller.SendTestSubtitle();
            UiText.Show(UiText.L("Test subtitle sent for 8 seconds.") + "\n\n" + UiText.L("In OBS, add a Browser Source with this URL:") + $"\n{ObsText.Text}\n\n" + UiText.L("Set it above the capture-card source. If it does not appear, check the 'OBS Browser Source' connection indicator on Home."),
                "Test OBS subtitles", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            UiText.Show($"Unable to start the OBS subtitle server: {ex.Message}",
                "OBS connection error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }


}
