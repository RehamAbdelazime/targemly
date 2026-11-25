// SPDX-License-Identifier: AGPL-3.0-only

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Targemly.App.Services;
using Targemly.App.Views;
using Targemly.Shell;
using Microsoft.Win32;

namespace Targemly.App;

/// <summary>Uygulamanın tek penceresi: kurulum bitmediyse sihirbaz, bittiyse ana ekran.</summary>
public partial class ShellWindow : Window
{
    private readonly AppController controller;
    private GlobalHotkeys? hotkeys;

    public ShellWindow(AppController controller)
    {
        this.controller = controller;
        InitializeComponent();
        UiLanguagePicker.SelectedItem = UiLanguagePicker.Items.OfType<ComboBoxItem>()
            .First(item => (string)item.Tag == UiText.Language);
        UiText.LanguageChanged += OnUiLanguageChanged;
        controller.PropertyChanged += OnChanged;
        // Bilgisayar uykudan uyanınca bağlantılar hemen yenilenir.
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        // Num 0, 1, 2, 3, 5, 8, 9 kısayolları yalnız çeviri sürerken tutulur.
        SourceInitialized += (_, _) =>
        {
            try
            {
                hotkeys = new GlobalHotkeys(new WindowInteropHelper(this).Handle, OnHotkey);
                hotkeys.Enabled = controller.IsRunning;
            }
            catch { }
        };
        // Bilgisayarda gösterilecek çeviriler küçük, üstte duran bir kutuda çıkar.
        controller.PcResultReady += PcResultWindow.Display;
        // Show the translated Arabic subtitle in the optional desktop overlay.
        Action<string, int, Targemly.Core.TextBox?> overlayHandler = (text, ms, box) => DesktopSubtitleOverlay.Display(text, ms, controller.Settings.Style, box);
        controller.LiveSubtitleShown += overlayHandler;
        controller.SubtitlesCleared += DesktopSubtitleOverlay.Clear;
        DesktopSubtitleOverlay.Initialize();
        Closed += (_, _) =>
        {
            controller.PcResultReady -= PcResultWindow.Display;
            controller.LiveSubtitleShown -= overlayHandler;
            controller.SubtitlesCleared -= DesktopSubtitleOverlay.Clear;
            DesktopSubtitleOverlay.Clear();
            hotkeys?.Dispose();
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            UiText.LanguageChanged -= OnUiLanguageChanged;
            controller.Dispose();
        };
        Host.Content = new MainView(controller);
    }

    private void OnUiLanguageChange(object sender, SelectionChangedEventArgs e)
    {
        if (UiLanguagePicker?.SelectedItem is ComboBoxItem option && option.Tag is string selected)
            UiText.ChangeLanguage(selected);
    }

    private void OnUiLanguageChanged(object? sender, EventArgs e)
    {
        // XAML labels are live bindings; dynamic status text must refresh explicitly.
        if (Host.Content is MainView workspace) workspace.RefreshLanguage();
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppController.IsRunning) && hotkeys is not null) hotkeys.Enabled = controller.IsRunning;
    }

    private void OnHotkey(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.ExtraRegion1: _ = controller.TranslateExtraRegionAsync(1); break;
            case HotkeyAction.ExtraRegion2: _ = controller.TranslateExtraRegionAsync(2); break;
            case HotkeyAction.ExtraRegion3: _ = controller.TranslateExtraRegionAsync(3); break;
            case HotkeyAction.PauseSubtitles: controller.ToggleSubtitles(); break;
            case HotkeyAction.Snapshot: controller.RequestSnapshot(); break;
            case HotkeyAction.FreeArea: FreeAreaWindow.Open(controller); break;
            case HotkeyAction.Screen: _ = controller.TranslateScreenAsync(); break;
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) Dispatcher.Invoke(controller.SystemResumed);
    }
}
