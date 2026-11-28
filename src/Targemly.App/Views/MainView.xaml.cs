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

/// <summary>Single rendered subtitle history item.</summary>
public sealed class SubtitleHistoryItem
{
    public required string Arabic { get; init; }
    public required string English { get; init; }
    public required string Time { get; init; }
    /// <summary>Whether a legacy translation pack supplied this result.</summary>
    public bool FromPack { get; init; }
    public string Summary => $"[{Time}] {(FromPack ? "📦" : "📺")} {Arabic}  |  🎮 {English}";
}

/// <summary>Targemly desktop workspace. Video capture and translation stay in the controller.</summary>
public partial class MainView : UserControl
{
    private readonly AppController controller;
    private readonly ObservableCollection<SubtitleHistoryItem> history = new();
    private bool loading = true;
    private string selectedColor = "#FFFFFF";
    private bool isMutePc = true;
    private string selectedPreset = "BottomCenter";
    private int isRenderingLiveFrame = 0;
    // Coalesce incoming camera frame notifications before they enter the WPF dispatcher.
    private int previewUpdatePosted;
    // Read safely from capture threads; 0 means no WPF preview subscribers.
    private int previewUiActive;
    private DateTime lastThumbnailUpdate = DateTime.MinValue;

    public MainView(AppController controller)
    {
        this.controller = controller;
        DataContext = controller;
        InitializeComponent();

        HistoryListBox.ItemsSource = history;
        controller.PropertyChanged += OnChanged;
        controller.LiveZoneTranslated += OnZoneTranslated;
        controller.LiveZoneStatusChanged += OnZoneStatus;

        // History belongs to the controller and is persisted across sessions.
        ReloadHistory();

        Loaded += (_, _) =>
        {
            LoadSettings();
            UpdateOcrBox();
            UpdateObsPreview();
            InitializeStudioSetup();
        };

        Action gamesUpdated = () =>
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            Dispatcher.BeginInvoke(FillGames);
        };
        CommunityPatchManager.Shared.PatchesUpdated += gamesUpdated;
        Unloaded += (_, _) =>
        {
            CancelPendingPreview();
            controller.PropertyChanged -= OnChanged;
            controller.LiveZoneTranslated -= OnZoneTranslated;
            controller.LiveZoneStatusChanged -= OnZoneStatus;
            CommunityPatchManager.Shared.PatchesUpdated -= gamesUpdated;
        };

        Refresh();
        FillGames();
        UpdateOverlayStatusUi(DesktopSubtitleOverlay.IsOverlayEnabled);
    }

    internal void RefreshLanguage()
    {
        if (!IsLoaded) return;
        Refresh();
        SetWizardStep();
        RefreshStudioSummary();
        UpdateZoneSummary();
        UpdateMainZoneDisplay();
        UpdateHomeVideoSource();
        FillGames();
        if (SettingsLayer.Visibility == Visibility.Visible)
            RefreshLiveZoneEditor();
        if (SetupWizardLayer.Visibility == Visibility.Visible)
            RefreshWizardZoneRows();
    }

    private async void OnToggle(object sender, RoutedEventArgs e)
    {
        if (controller.IsRunning)
        {
            controller.Stop();
            return;
        }
        if (controller.Settings.VideoSource == VideoSourceType.CaptureCard &&
            string.IsNullOrWhiteSpace(controller.Settings.CaptureCardDeviceName) &&
            string.IsNullOrWhiteSpace(controller.Settings.DesktopWindowName))
        {
            UiText.Show(
                "Choose your USB/HDMI capture card from the video-source dropdown. " +
                "If Windows doesn't list it, check USB connection and Windows camera privacy settings, then click Refresh.",
                "Choose a capture device", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (controller.Settings.Engine == TranslationEngine.Gemini && !controller.HasGeminiKey)
        {
            ShowSettings(TabModels);
            GeminiKeyInput?.Focus();
            UiText.Show("Gemini is required. Add a key under Settings → Translation.",
                "Gemini API key required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (controller.IsStarting) return;
        if (controller.NanoLocalEnabled && !controller.NanoLocalInstalled)
        {
            UiText.Show("Nano model or native runtime is missing. Use the Nano Alpha packaging script.", "Nano Local", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        await controller.StartAsync();
        if (controller.NanoLocalEnabled && !controller.IsRunning)
            UiText.Show("Nano could not start. Check the selected Vulkan device and free GPU memory. No cloud fallback was used.", "Nano Local", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // --- Sekme Yönetimi ---


}
