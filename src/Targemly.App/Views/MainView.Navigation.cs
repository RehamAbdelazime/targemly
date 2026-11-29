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

/// <summary>Targemly: Navigation UI behavior.</summary>
public partial class MainView
{
    private void OnTabChanged(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        if (PanelOcrArea == null || PanelDisplay == null || PanelModels == null || PanelSystem == null || PanelGuide == null || PanelZones == null) return;

        PanelOcrArea.Visibility = TabOcrArea.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelDisplay.Visibility = TabDisplay.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelModels.Visibility = TabModels.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelSystem.Visibility = TabSystem.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelZones.Visibility = TabZones.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelGuide.Visibility = TabGuide.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        Volatile.Write(ref previewUiActive, TabOcrArea.IsChecked == true || TabDisplay.IsChecked == true ? 1 : 0);
        if (TabOcrArea.IsChecked == true) UpdateOcrBox();
        if (TabDisplay.IsChecked == true) UpdateObsPreview();
    }

    // --- Ana ekran ve Ayarlar ekranı ---

    /// <summary>Ayarlar ekranını istenen sekmeyle açar (ana ekran mobildeki gibi sadedir; ayrıntılar burada).</summary>
    private void ShowSettings(RadioButton tab)
    {
        tab.IsChecked = true;
        HomeLayer.Visibility = Visibility.Collapsed;
        SetupWizardLayer.Visibility = Visibility.Collapsed;
        ReleaseSetupPreview();
        SettingsLayer.Visibility = Visibility.Visible;
        Volatile.Write(ref previewUiActive, tab == TabOcrArea || tab == TabDisplay ? 1 : 0);
        if (tab == TabOcrArea) UpdateOcrBox();
        if (tab == TabDisplay) UpdateObsPreview();
        if (tab == TabZones) RefreshLiveZoneEditor();
        if (tab == TabModels) RefreshEngineControls();
    }

    private void OnBackHome(object sender, RoutedEventArgs e)
    {
        SettingsLayer.Visibility = Visibility.Collapsed;
        CloseStudioWizard();
        Refresh();
    }

    private void OnOcrShortcut(object sender, RoutedEventArgs e) => ShowSettings(TabOcrArea);

    private void OnDisplayShortcut(object sender, RoutedEventArgs e) => ShowSettings(TabDisplay);

    private void OnGuideShortcut(object sender, RoutedEventArgs e) => ShowSettings(TabGuide);

    /// <summary>Oyun seçme penceresi (paketler yüklenmeden açılmaz; yükleme sürerken liste eksik kalırdı).</summary>
    private void OnGameShortcut(object sender, RoutedEventArgs e)
    {
        GamePickerWindow.Open(Window.GetWindow(this));
        FillGames();
    }

    /// <summary>Ana ekrandaki ve ayarlardaki seçili oyun yazısı.</summary>
    private void FillGames()
    {
        var pm = CommunityPatchManager.Shared;
        var selected = pm.SelectedGameId;
        // Paketler henüz yükleniyor: ad yükleme bitince gelen olayla yazılır, arayüz beklemez.
        var name = selected is null ? UiText.L("Automatic")
            : pm.PacksReady ? pm.Games.FirstOrDefault(g => g.Id == selected).Title ?? selected
            : "…";
        if (HomeGameText != null) HomeGameText.Text = name;
    }

    // Diagnostic screenshot hook. It uses the same settings area the customer sees.
    public void ShowSettingsForVisualTest() => ShowSettings(TabSystem);

    private void OnSettingsButton(object sender, RoutedEventArgs e) => ShowSettings(TabOcrArea);

    // --- Tab 1: Oyun Okuma Alanı & Şablonlar ---

    private void OnAbout(object sender, RoutedEventArgs e)
    {
        new AboutWindow { Owner = Window.GetWindow(this) }.ShowDialog();
    }

    private void OnResetAll(object sender, RoutedEventArgs e)
    {
        if (UiText.Show("Reset Targemly settings?", "Reset settings",
            MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            controller.ResetSettings();
            LoadSettings();
            UpdateOcrBox();
            UpdateObsPreview();
        }
    }

    private void OnDone(object sender, RoutedEventArgs e) => OnBackHome(sender, e);

    private void OnHyperlink(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
    }

    // --- Video Giriş Kaynağı (Capture Card, Masaüstü/OBS) ---


}
