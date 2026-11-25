// SPDX-License-Identifier: AGPL-3.0-only
// Targemly interface strings only. Never translates OCR/dialogue/history/game subtitles.

using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using Targemly.Core;

namespace Targemly.App.Localization;

public sealed class UiText : INotifyPropertyChanged
{
    private sealed record Entry(string En, string Ar);
    private static readonly Lazy<Dictionary<string, Entry>> Entries = new(Load);
    private static readonly Lazy<Dictionary<string, string>> Reverse = new(() =>
    {
        var all = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in Entries.Value)
        {
            all.TryAdd(value.En, key);
            all.TryAdd(value.Ar, key);
        }
        return all;
    });

    private const string LanguageFileName = "ui-language.json";
    private string language = "ar";
    private int revision;

    public static UiText Instance { get; } = new();
    public static string Language => Instance.language;
    public int Revision => revision;
    public event PropertyChangedEventHandler? PropertyChanged;
    public static event EventHandler? LanguageChanged;

    private static string LanguageFile => Path.Combine(AppDataPaths.Data, LanguageFileName);

    public static void Initialize()
    {
        // Separate UI preference: never rewrites, migrates or invalidates the cache/history/settings.
        var next = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ar" ? "ar" : "en";
        try
        {
            if (File.Exists(LanguageFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(LanguageFile));
                var saved = doc.RootElement.GetProperty("language").GetString();
                if (saved is "ar" or "en") next = saved;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException)
        {
            // Fall back to OS language without modifying a malformed existing preference file.
        }
        Instance.SetCore(next, false);
    }

    public static void ChangeLanguage(string selected)
    {
        if (selected is not ("ar" or "en")) throw new ArgumentException("Unsupported UI language", nameof(selected));
        if (Instance.language == selected) return;
        // Update visual language even when the portable folder cannot save preferences.
        Instance.SetCore(selected, true);
        try
        {
            Directory.CreateDirectory(AppDataPaths.Data);
            var tmp = LanguageFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new { language = selected }));
            File.Move(tmp, LanguageFile, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(
                selected == "ar" ? "اتغيرت لغة الواجهة مؤقتا، لكن تعذر حفظها. تأكدي إن مجلد البيانات قابل للكتابة." :
                "The interface language changed for this session, but could not be saved. Check data-folder permissions.",
                "Targemly", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SetCore(string value, bool notify)
    {
        language = value;
        if (!notify) return;
        revision++;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Revision)));
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    public static string Key(string key)
    {
        if (Entries.Value.TryGetValue(key, out var item)) return Language == "ar" ? item.Ar : item.En;
        // Untranslated labels are discoverable during development instead of silently mixed in production.
        return key;
    }

    /// <summary>Translate only explicit UI literals. Do not call this on gameplay subtitles.</summary>
    public static string L(string value)
    {
        if (Reverse.Value.TryGetValue(value, out var key) && !string.IsNullOrEmpty(key)) return Key(key);
        // Prefixes are for technical error messages containing OS details, never for game text.
        foreach (var (prefix, id) in Reverse.Value)
        {
            if (!prefix.EndsWith(": ", StringComparison.Ordinal)) continue;
            if (value.StartsWith(prefix, StringComparison.Ordinal)) return Key(id) + value[prefix.Length..];
        }
        return value;
    }

    public static string F(string template, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, L(template), args);

    public static MessageBoxResult Show(string message, string title, MessageBoxButton buttons, MessageBoxImage icon) =>
        MessageBox.Show(L(message), L(title), buttons, icon);
    public static MessageBoxResult Show(string message, string title, MessageBoxButton buttons) =>
        MessageBox.Show(L(message), L(title), buttons);
    public static MessageBoxResult Show(string message, string title) =>
        MessageBox.Show(L(message), L(title));
    public static MessageBoxResult Show(string message) => MessageBox.Show(L(message));

    private static Dictionary<string, Entry> Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Targemly.UiText")
            ?? throw new InvalidOperationException("Targemly UI resource catalog is missing.");
        using var doc = JsonDocument.Parse(stream);
        var dict = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var item in doc.RootElement.EnumerateObject())
        {
            var en = item.Value.GetProperty("en").GetString() ?? string.Empty;
            var ar = item.Value.GetProperty("ar").GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(en) || string.IsNullOrWhiteSpace(ar))
                throw new InvalidDataException($"Empty UI translation in {item.Name}");
            dict.Add(item.Name, new Entry(en, ar));
        }
        return dict;
    }
}

[MarkupExtensionReturnType(typeof(object))]
public sealed class TrExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new Binding(nameof(UiText.Revision))
        {
            Source = UiText.Instance,
            Mode = BindingMode.OneWay,
            Converter = new UiTextConverter(key)
        }.ProvideValue(serviceProvider);
}

internal sealed class UiTextConverter(string key) : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => UiText.Key(key);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException("UI translation bindings are read only.");
}
