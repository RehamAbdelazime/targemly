// SPDX-License-Identifier: AGPL-3.0-only
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Targemly.Core;
using Targemly.Shell;
using Targemly.Translation;

namespace Targemly.App.Views;

/// <summary>Small UI-only model: each OCR area has its own source + Egyptian translation.</summary>
public sealed class TranslationZoneCard : INotifyPropertyChanged
{
    private string name = "";
    private string english = "في انتظار الكلام…";
    private string arabic = "لسه مفيش ترجمة";
    private string status = "جاهز";
    public int Slot { get; init; }
    public string Name { get => name; set { name = value; Changed(nameof(Name)); } }
    public string English { get => english; set { english = value; Changed(nameof(English)); } }
    public string Arabic { get => arabic; set { arabic = value; Changed(nameof(Arabic)); } }
    public string Status { get => status; set { status = value; Changed(nameof(Status)); } }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

public partial class MainView
{
    private readonly ObservableCollection<TranslationZoneCard> zoneCards = [];
    private readonly Dictionary<int, TranslationZoneCard> zoneCardLookup = [];
    private static string SetupCompletePath => Path.Combine(AppDataPaths.Data, "studio-setup-v2.4.complete");
    private int wizardStep = 1;
    private bool wizardBusy;

    private void InitializeStudioSetup()
    {
        ZoneSummaryList.ItemsSource = zoneCards;
        UpdateZoneSummary();
        RefreshStudioSummary();
        // Explicit first-run marker. Never lose existing credentials, cache or prompts.
        if (!File.Exists(SetupCompletePath)) OpenStudioWizard();
        else { SetupWizardLayer.Visibility = Visibility.Collapsed; HomeLayer.Visibility = Visibility.Visible; }
    }

    private void OnOpenWizard(object sender, RoutedEventArgs e) => OpenStudioWizard();

    private void OpenStudioWizard()
    {
        SettingsLayer.Visibility = Visibility.Collapsed;
        HomeLayer.Visibility = Visibility.Collapsed;
        SetupWizardLayer.Visibility = Visibility.Visible;
        WizardCancelButton.Visibility = File.Exists(SetupCompletePath) ? Visibility.Visible : Visibility.Collapsed;
        WizardKeyInput.Clear();
        WizardKeyStatus.Text = controller.HasGeminiKey ? UiText.L("المفتاح محفوظ بالفعل، مش محتاجة تدخليه تاني.") : UiText.L("اكتبي مفتاح Gemini لو مش محفوظ.");
        WizardFontSizeSlider.Value = controller.Settings.Style.FontSize;
        foreach (ComboBoxItem option in WizardPlacementBox.Items)
            if (option.Tag?.ToString() == controller.Settings.Style.Placement.ToString())
                WizardPlacementBox.SelectedItem = option;
        WizardMainRegionPicker.ShowRegion(controller.Settings.Region);
        WizardMainRegionPicker.DefaultRegion = controller.Settings.Region;
        WizardMainRegionPicker.Frame = null;
        RefreshWizardZoneRows();
        wizardStep = 1;
        SetWizardStep();
        PopulateSourceWindows();
    }

    private void SetWizardStep()
    {
        Volatile.Write(ref previewUiActive, wizardStep == 1 ? 1 : 0);
        WizardSourceStep.Visibility = wizardStep == 1 ? Visibility.Visible : Visibility.Collapsed;
        WizardKeyStep.Visibility = wizardStep == 2 ? Visibility.Visible : Visibility.Collapsed;
        WizardZonesStep.Visibility = wizardStep == 3 ? Visibility.Visible : Visibility.Collapsed;
        WizardStepIndicator.Text = UiText.F("Step {0} of 3", wizardStep);
        WizardStep1Label.Foreground = wizardStep == 1 ? Accent : Muted;
        WizardStep2Label.Foreground = wizardStep == 2 ? Accent : Muted;
        WizardStep3Label.Foreground = wizardStep == 3 ? Accent : Muted;
        WizardBackButton.Visibility = wizardStep == 1 ? Visibility.Collapsed : Visibility.Visible;
        WizardNextButton.Content = wizardStep == 3 ? UiText.L("حفظ الإعداد") : UiText.L("التالي");
        // A picker displays only the last snapshot, never creates a parallel capture loop.
        if (wizardStep == 3 && controller.LastFrame is { } frame)
            WizardMainRegionPicker.Frame = frame;
        // Releasing all preview bitmaps when leaving step 1 removes UI memory/CPU pressure.
        if (wizardStep != 1) { CancelPendingPreview(); HomePreviewImage.Source = null; HomePreviewPlaceholder.Visibility = Visibility.Visible; }
    }

    private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(128, 221, 242));
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(112, 134, 151));

    private bool HasVideoSource()
    {
        var settings = controller.Settings;
        return settings.VideoSource == VideoSourceType.CaptureCard
            ? !string.IsNullOrWhiteSpace(settings.CaptureCardDeviceName) || !string.IsNullOrWhiteSpace(settings.DesktopWindowName)
            : !string.IsNullOrWhiteSpace(settings.DesktopWindowName);
    }

    private async void OnWizardNext(object sender, RoutedEventArgs e)
    {
        if (wizardBusy) return;
        if (wizardStep == 1)
        {
            if (!HasVideoSource())
            {
                UiText.Show("Choose a capture device, window or monitor before continuing.", "Source required",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            wizardStep = controller.NanoLocalEnabled ? 3 : 2;
            SetWizardStep();
            return;
        }
        if (wizardStep == 2)
        {
            var newKey = WizardKeyInput.Password.Trim();
            if (newKey.Length > 0)
            {
                wizardBusy = true;
                WizardNextButton.IsEnabled = false;
                WizardKeyStatus.Text = UiText.L("Checking Gemini key…");
                try
                {
                    var result = await controller.SetGeminiKeyAsync(newKey);
                    if (result.State is not (OnlineKeyState.Valid or OnlineKeyState.QuotaExceeded))
                    {
                        WizardKeyStatus.Text = UiText.L("Key couldn't be verified. Check internet access, model availability and quota.");
                        return;
                    }
                    WizardKeyInput.Clear();
                    controller.Settings = controller.Settings with { Engine = TranslationEngine.Gemini, OnlineTranslation = true };
                }
                catch (Exception ex)
                {
                    WizardKeyStatus.Text = UiText.L("Unable to verify key: ") + ex.Message;
                    return;
                }
                finally { wizardBusy = false; WizardNextButton.IsEnabled = true; }
            }
            if (!controller.HasGeminiKey)
            {
                WizardKeyStatus.Text = UiText.L("An API key is required to use Gemini.");
                return;
            }
            wizardStep = 3;
            SetWizardStep();
            return;
        }
        if (!LiveZoneSettings.IsValid(WizardMainRegionPicker.Region))
        {
            UiText.Show("Resize the dialogue rectangle so it covers a valid part of the image.",
                "Invalid reading area", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // Commit settings only on Save. Existing capture, OCR, OBS & key storage remain unchanged.
        var style = controller.Settings.Style with
        {
            FontSize = (int)Math.Round(WizardFontSizeSlider.Value),
            Placement = Enum.TryParse<SubtitlePlacement>((WizardPlacementBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var place)
                ? place : SubtitlePlacement.Cover
        };
        controller.Settings = controller.Settings with
        {
            AutoRegion = false,
            Region = WizardMainRegionPicker.Region,
            Style = style,
        };
        controller.SyncStyle();
        try
        {
            Directory.CreateDirectory(AppDataPaths.Data);
            File.WriteAllText(SetupCompletePath, "Targemly setup completed.\n");
        }
        catch (Exception ex)
        {
            UiText.Show($"Couldn't save setup: {ex.Message}", "Save failed",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        // Keep the advanced WPF sliders and preset badges synchronized with wizard choices.
        LoadSettings();
        CloseStudioWizard();
    }

    private void OnWizardBack(object sender, RoutedEventArgs e)
    {
        if (wizardStep <= 1) return;
        wizardStep = controller.NanoLocalEnabled && wizardStep == 3 ? 1 : wizardStep - 1;
        SetWizardStep();
    }

    private void OnWizardCancel(object sender, RoutedEventArgs e)
    {
        if (File.Exists(SetupCompletePath)) CloseStudioWizard();
    }

    private void CloseStudioWizard()
    {
        Volatile.Write(ref previewUiActive, 0);
        SetupWizardLayer.Visibility = Visibility.Collapsed;
        SettingsLayer.Visibility = Visibility.Collapsed;
        HomeLayer.Visibility = Visibility.Visible;
        ReleaseSetupPreview();
        RefreshStudioSummary();
        UpdateZoneSummary();
    }

    private void ReleaseSetupPreview()
    {
        CancelPendingPreview();
        // Both controls retain large pixel buffers unless we explicitly detach them.
        HomePreviewImage.Source = null;
        HomePreviewPlaceholder.Visibility = Visibility.Visible;
        WizardMainRegionPicker.Frame = null;
        LiveStreamImage.Source = null;
        ObsStylePreviewImage.Source = null;
        ThumbnailStreamImage.Source = null;
        if (!controller.IsRunning) controller.ClearLastFrame();
    }

    private void RefreshStudioSummary()
    {
        if (SummarySource is null) return;
        var settings = controller.Settings;
        SummarySource.Text = settings.VideoSource == VideoSourceType.CaptureCard
            ? (string.IsNullOrWhiteSpace(settings.CaptureCardDeviceName) ? "OBS / capture window" : "USB / HDMI capture card")
            : "Desktop / OBS window";
        SummaryKey.Text = controller.NanoLocalEnabled ? "Nano Local (Offline)" : controller.HasGeminiKey ? UiText.L("المفتاح محفوظ") : UiText.L("المفتاح مطلوب");
        SummaryObs.Text = controller.OverlayClients > 0 ? UiText.L("متصل") : UiText.L("غير متصل");
    }

    private void UpdateZoneSummary()
    {
        if (ZoneSummaryList is null) return;
        var enabled = controller.ConfiguredLiveZones.Where(x => x.Enabled).OrderBy(x => x.Slot).ToArray();
        var slots = new[] { 1 }.Concat(enabled.Select(z => z.Slot)).ToHashSet();
        foreach (var old in zoneCards.Where(z => !slots.Contains(z.Slot)).ToArray())
        {
            zoneCards.Remove(old);
            zoneCardLookup.Remove(old.Slot);
        }
        foreach (var slot in slots.OrderBy(x => x))
        {
            var title = slot == 1 ? UiText.L("الحوار") : UiText.L(enabled.First(x => x.Slot == slot).Name);
            if (!zoneCardLookup.TryGetValue(slot, out var card))
            {
                card = new TranslationZoneCard { Slot = slot, Name = title };
                zoneCardLookup[slot] = card;
                zoneCards.Add(card);
            }
            else card.Name = title;
        }
    }

    private void UpdateMainZoneDisplay()
    {
        if (!zoneCardLookup.TryGetValue(1, out var card)) return;
        card.English = string.IsNullOrWhiteSpace(controller.LastSource) ? UiText.L("في انتظار الحوار…") : controller.LastSource;
        card.Arabic = string.IsNullOrWhiteSpace(controller.LastTranslation) ? UiText.L("لسه مفيش ترجمة") : controller.LastTranslation;
        card.Status = controller.IsRunning ? UiText.L("شغّال") : UiText.L("متوقف");
    }

    private void RefreshWizardZoneRows()
    {
        if (WizardExtraZonesHost is null) return;
        WizardExtraZonesHost.Children.Clear();
        foreach (var slot in new[] { 2, 3, 4 })
        {
            var z = LiveConfig(slot);
            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            var line = new DockPanel { LastChildFill = true };
            var enabled = new CheckBox { Content = $"{UiText.L("Zone ")}{slot}", IsChecked = z.Enabled, Width = 105,
                VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.White };
            enabled.Checked += (_, _) => { SaveLiveZone(slot, it => it with { Enabled = true }); UpdateZoneSummary(); };
            enabled.Unchecked += (_, _) => { SaveLiveZone(slot, it => it with { Enabled = false }); UpdateZoneSummary(); };
            DockPanel.SetDock(enabled, Dock.Left);
            line.Children.Add(enabled);
            var name = new System.Windows.Controls.TextBox { Text = z.Name, MinHeight = 30, MaxWidth = 245 };
            name.LostFocus += (_, _) => { SaveLiveZone(slot, it => it with { Name = name.Text }); UpdateZoneSummary(); };
            line.Children.Add(name);
            row.Children.Add(line);
            var actions = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
            var readButton = ZoneButton("تحديد القراءة");
            readButton.Click += (_, _) => EditZoneRectangle(slot, false);
            actions.Children.Add(readButton);
            var obsButton = ZoneButton("مكانها في OBS");
            obsButton.Click += (_, _) => EditZoneRectangle(slot, true);
            actions.Children.Add(obsButton);
            row.Children.Add(actions);
            WizardExtraZonesHost.Children.Add(row);
        }
    }
}
