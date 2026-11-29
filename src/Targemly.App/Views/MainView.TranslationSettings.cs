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

/// <summary>Targemly: TranslationSettings UI behavior.</summary>
public partial class MainView
{
    private bool nanoInstalling;
    private bool engineKeyBusy;

    private void OnChangeEngine(object sender, RoutedEventArgs e) => ShowSettings(TabModels);

    private void RefreshEngineControls()
    {
        if (NanoEngineRadio is null || WizardNanoRadio is null || NanoInstallStatus is null) return;
        var local = controller.NanoLocalEnabled;
        var installed = controller.NanoLocalInstalled;
        // DPAPI loads from disk; reuse the result within this UI refresh.
        var hasGeminiKey = controller.HasGeminiKey;
        var busy = controller.IsRunning || controller.IsStarting || nanoInstalling || engineKeyBusy || wizardBusy;
        NanoEngineRadio.IsChecked = WizardNanoRadio.IsChecked = local;
        GeminiEngineRadio.IsChecked = WizardGeminiRadio.IsChecked = !local;
        NanoChoiceCard.BorderBrush = local ? Accent : new SolidColorBrush(Color.FromRgb(38, 53, 69));
        GeminiChoiceCard.BorderBrush = !local ? Accent : new SolidColorBrush(Color.FromRgb(38, 53, 69));
        EnginePicker.IsEnabled = !busy && controller.CanSelectEngine;
        WizardNanoRadio.IsEnabled = WizardGeminiRadio.IsEnabled = !busy && controller.CanSelectEngine;
        EngineLockedNote.Visibility = controller.IsRunning || controller.IsStarting ? Visibility.Visible : Visibility.Collapsed;
        NanoLocalPanel.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        CloudTranslationPanel.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
        CloudPromptButton.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
        WizardCloudKeyPanel.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
        WizardNanoStatus.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        WizardNanoStatus.Text = UiText.Key(installed ? "engineNanoReady" : "engineWizardMissing");
        NanoChoiceStatus.Text = UiText.Key(installed ? "engineInstalled" : "engineNotInstalled");
        GeminiChoiceStatus.Text = UiText.Key(hasGeminiKey ? "engineKeySaved" : "engineNoKey");
        NanoInstallStatus.Text = UiText.Key(nanoInstalling ? "engineInstalling" : installed ? "engineInstalledDetail" : "engineNanoMissing");
        NanoInstallButton.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        NanoInstallButton.IsEnabled = !busy;
        GeminiKeyEditor.IsEnabled = !busy;
        if (!wizardBusy) WizardKeyStatus.Text = UiText.Key(hasGeminiKey ? "engineKeySaved" : "engineCloudMissing");
        if (!engineKeyBusy) GeminiKeyStatus.Text = UiText.Key(hasGeminiKey ? "engineKeySaved" : "engineCloudMissing");
        LanguageBox.IsEnabled = !local;
    }

    private void OnEngineSelected(object sender, RoutedEventArgs e)
    {
        if (loading || nanoInstalling || engineKeyBusy || wizardBusy || sender is not RadioButton radio ||
            !Enum.TryParse<TranslationEngine>(radio.Tag?.ToString(), out var engine)) return;
        if (controller.SelectTranslationEngine(engine))
        {
            GeminiKeyInput.Clear();
            WizardKeyInput.Clear();
            LoadSettings();
        }
        Refresh();
    }

    private async void OnInstallNano(object sender, RoutedEventArgs e)
    {
        if (controller.IsRunning || controller.IsStarting || nanoInstalling || engineKeyBusy || wizardBusy || !controller.NanoLocalEnabled) return;
        var model = NanoAssets.DefaultModel;
        var runtime = NanoAssets.DefaultExecutable;
        if (!File.Exists(model))
        {
            var picker = new OpenFileDialog { Title = UiText.Key("enginePickModel"), Filter = "GGUF (*.gguf)|*.gguf", CheckFileExists = true };
            if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
            model = picker.FileName;
        }
        if (!File.Exists(runtime))
        {
            var picker = new OpenFileDialog { Title = UiText.Key("enginePickRuntime"), Filter = "llama-server.exe|llama-server.exe", CheckFileExists = true };
            if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
            runtime = picker.FileName;
        }
        if (UiText.Show(UiText.Key("engineImportConfirm"), UiText.Key("engineLocalSetup"), MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;
        nanoInstalling = true;
        Refresh();
        try
        {
            await Task.Run(() => NanoAssets.Install(model, runtime));
            controller.RefreshNanoInstallation();
        }
        catch (Exception error)
        {
            UiText.Show(UiText.Key("engineImportFailed") + "\n" + error.Message, UiText.Key("engineNano"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            nanoInstalling = false;
            Refresh();
        }
    }

    private async void OnGeminiSave(object sender, RoutedEventArgs e)
    {
        if (controller.NanoLocalEnabled || controller.IsRunning || controller.IsStarting || engineKeyBusy || nanoInstalling || wizardBusy) return;
        var key = GeminiKeyInput.Password?.Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            UiText.Show("Enter a valid Gemini API key.", "Missing API key", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        engineKeyBusy = true;
        Refresh();
        GeminiKeyStatus.Text = UiText.L("Checking Gemini key…");
        try
        {
            var check = await controller.SetGeminiKeyAsync(key);
            if (check.State is OnlineKeyState.Valid or OnlineKeyState.QuotaExceeded)
            {
                GeminiKeyInput.Clear();
                if (check.State == OnlineKeyState.QuotaExceeded)
                    UiText.Show("Gemini is selected, but its current API quota is exhausted. Check AI Studio limits before going live.",
                        "Gemini quota", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else UiText.Show(UiText.Key("engineKeyFailed"), UiText.Key("engineGemini"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception)
        {
            UiText.Show(UiText.Key("engineKeyFailed"), UiText.Key("engineGemini"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            engineKeyBusy = false;
            Refresh();
        }
    }

    private void OnEditGeminiPrompt(object sender, RoutedEventArgs e)
    {
        try
        {
            var file = GeminiPromptFile.PathOnDisk;
            // Notepad is able to edit the deployed prompt in-place; the next request reads changes.
            Process.Start(new ProcessStartInfo("notepad.exe")
            {
                Arguments = $"\"{file}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            UiText.Show($"Could not open the Gemini prompt: {ex.Message}", "Prompt", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnEditActiveGame(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("notepad.exe")
            {
                Arguments = $"\"{ActiveGameTitle.PathOnDisk}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception error)
        {
            UiText.Show($"Could not open game title: {error.Message}",
                "Active game", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnEditCharacterProfiles(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("notepad.exe")
            {
                Arguments = $"\"{CharacterProfiles.PathOnDisk}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception error)
        {
            UiText.Show($"Could not open character facts: {error.Message}",
                "Character profiles", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // --- Geçmiş Dışa Aktarma ---


}
