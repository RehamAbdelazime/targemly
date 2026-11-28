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
    private async void OnGeminiSave(object sender, RoutedEventArgs e)
    {
        if (controller.NanoLocalEnabled) return;
        var key = GeminiKeyInput.Password?.Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            UiText.Show("Enter a valid Gemini API key.", "Missing API key", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var check = await controller.SetGeminiKeyAsync(key);
        if (check.State is OnlineKeyState.Valid or OnlineKeyState.QuotaExceeded)
        {
            controller.Settings = controller.Settings with { Engine = TranslationEngine.Gemini, OnlineTranslation = true };
            if (GeminiKeyStatus != null) GeminiKeyStatus.Text = UiText.L("API key: securely saved — no action needed");
            GeminiKeyInput.Password = string.Empty;
            controller.SendTestSubtitle();
            if (check.State == OnlineKeyState.QuotaExceeded)
                UiText.Show("Gemini is selected, but its current API quota is exhausted. Check AI Studio limits before going live.",
                    "Gemini quota", MessageBoxButton.OK, MessageBoxImage.Warning);
            else
                UiText.Show("Gemini API key verified. The fixed translation chain is active.",
                    "Gemini active", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            var explanation = check.State switch
            {
                OnlineKeyState.Invalid => "The Gemini API key is invalid. Create a key in Google AI Studio.",
                OnlineKeyState.QuotaExceeded => "Gemini quota is exhausted. Check usage limits in Google AI Studio.",
                OnlineKeyState.ModelRejected => "Gemini rejected this model. Check model availability in your Google AI Studio account.",
                _ => "Cannot reach Gemini right now. Check internet access and try again."
            };
            UiText.Show(explanation, "Gemini connection error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnEditLocalFallback(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("notepad.exe")
            {
                Arguments = $"\"{LocalFallbackOptions.PathOnDisk}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception error)
        {
            UiText.Show($"Cannot open local fallback settings: {error.Message}",
                "Local fallback", MessageBoxButton.OK, MessageBoxImage.Error);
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
