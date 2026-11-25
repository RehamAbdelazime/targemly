// SPDX-License-Identifier: AGPL-3.0-only
namespace Targemly.Core;

/// <summary>
/// Stable legacy data folder is deliberately retained for backward-compatible access to
/// saved API credentials, SQLite caches, translation history, and user preferences.
/// The product is Targemly; changing the directory name would hide existing data.
/// </summary>
public static class AppDataPaths
{
    public static string InstalledData => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameTranslatorArabicNova");
    public static string OldLiteData => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameTranslatorArabicLite");
    public static bool IsPortable => File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.flag"));
    public static string Data => IsPortable ? Path.Combine(AppContext.BaseDirectory, "data") : InstalledData;

    /// <summary>
    /// One-time migration of ONLY encrypted DPAPI credentials, preserving separate settings,
    /// history, caches, models and prompts. Never overwrites a saved Targemly credential.
    /// </summary>
    public static void InitializePortable()
    {
        var folder = Data;
        Directory.CreateDirectory(folder);
        var marker = Path.Combine(folder, ".nova-initialized");
        if (File.Exists(marker)) return;
        var newKey = Path.Combine(folder, "secure.dat");
        var oldKey = Path.Combine(OldLiteData, "secure.dat");
        if (!File.Exists(newKey) && File.Exists(oldKey))
        {
            try { File.Copy(oldKey, newKey); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        File.WriteAllText(marker, "Targemly preserves existing settings. Encrypted credentials can be copied from Arabic Lite on the same Windows user account.\n");
    }
}
