// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using Targemly.Core;



namespace Targemly.Shell;

public static class StoreKeys
{
    /// <summary>Kullanıcının Google Gemini API anahtarı.</summary>
    public const string GeminiKey = "geminiKey";
}

/// <summary>Kullanıcının seçtiği çeviri motoru/modeli.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TranslationEngine>))]
public enum TranslationEngine
{
    /// <summary>Legacy serialized name; now denotes the Google Translate fallback.</summary>
    DirectML,
    /// <summary>Google Gemini cloud translation.</summary>
    Gemini,
    /// <summary>Legacy saved-settings value. Automatically migrated to fallback translation.</summary>
    [Obsolete("Legacy only; use DirectML or Gemini") ]
    DeepL,
    NanoLocal
}

/// <summary>Capture only; never changes the game's FPS or OCR algorithms.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CapturePerformanceMode>))]
public enum CapturePerformanceMode { Eco, Balanced, Fast }

public static class CapturePerformancePolicy
{
    public static (int ActiveFps, int IdleFps) Rates(CapturePerformanceMode mode) => mode switch
    {
        CapturePerformanceMode.Eco => (5, 5),
        CapturePerformanceMode.Fast => (20, 10),
        _ => (12, 7),
    };
}

/// <summary>Optional live OCR areas. The existing dialogue pipeline is always zone 1;
/// slots 2–4 run independently without replacing the legacy Num1–3 one-shot tools.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LiveZoneKind>))]
public enum LiveZoneKind { Mission, Notification, Other }

[JsonConverter(typeof(JsonStringEnumConverter<LiveZonePlacement>))]
public enum LiveZonePlacement { FollowOriginal, Custom }

public sealed record LiveZoneSettings
{
    public int Slot { get; init; }
    public bool Enabled { get; init; }
    public string Name { get; init; } = "Extra";
    public LiveZoneKind Kind { get; init; } = LiveZoneKind.Other;
    public CropRegion Region { get; init; } = new(0.12, 0.34, 0.65, 0.96);
    public LiveZonePlacement Placement { get; init; } = LiveZonePlacement.FollowOriginal;
    public CropRegion OutputRegion { get; init; } = new(0.10, 0.24, 0.61, 0.96);
    // Null preserves the original kind-specific OBS appearance for existing settings.
    public ZoneAppearance? Appearance { get; init; }
    [JsonIgnore]
    public ZoneAppearance EffectiveAppearance => Appearance ?? new(
        FontSize: Kind == LiveZoneKind.Notification ? 28 : 32,
        Alignment: Kind == LiveZoneKind.Other ? ZoneTextAlignment.Center : ZoneTextAlignment.Right);

    public static List<LiveZoneSettings> Defaults() =>
    [
        new() { Slot = 2, Name = "Mission", Kind = LiveZoneKind.Mission,
            Region = new CropRegion(0.05, 0.28, 0.63, 0.98) },
        new() { Slot = 3, Name = "Notifications", Kind = LiveZoneKind.Notification,
            Region = new CropRegion(0.06, 0.34, 0.02, 0.35) },
        new() { Slot = 4, Name = "Extra", Kind = LiveZoneKind.Other,
            Region = new CropRegion(0.30, 0.62, 0.32, 0.70) },
    ];

    public static bool IsValid(CropRegion region) =>
        double.IsFinite(region.Top) && double.IsFinite(region.Bottom) &&
        double.IsFinite(region.Left) && double.IsFinite(region.Right) &&
        region.Top >= 0 && region.Bottom <= 1 && region.Left >= 0 && region.Right <= 1 &&
        region.Bottom - region.Top >= 0.03 && region.Right - region.Left >= 0.03;

    public static LiveZoneSettings Safe(LiveZoneSettings value)
    {
        var defaults = Defaults().First(item => item.Slot == value.Slot);
        return value with
        {
            Name = string.IsNullOrWhiteSpace(value.Name) ? defaults.Name : value.Name.Trim()[..Math.Min(40, value.Name.Trim().Length)],
            Region = IsValid(value.Region) ? value.Region : defaults.Region,
            OutputRegion = IsValid(value.OutputRegion) ? value.OutputRegion : defaults.OutputRegion,
            Appearance = value.Appearance is null ? null : ZoneAppearance.Safe(value.Appearance),
        };
    }
}

/// <summary>Kalıcı ayarlar (şifreli depo değil, sıradan ayar dosyası).</summary>
public sealed record UserSettings
{
    public CropRegion Region { get; init; } = new();
    /// <summary>Optional live areas 2–4. Disabled by default for the existing stream workflow.</summary>
    public List<LiveZoneSettings> LiveZones { get; init; } = LiveZoneSettings.Defaults();
    /// <summary>
    /// Altyazının yeri kendiliğinden bulunur (<see cref="SubtitleFinder"/>); <see cref="Region"/> yalnız kapalıyken
    /// kullanılır. Altyazıyı alışılmadık yerde gösteren oyunlar için kapatılıp alan elle çizilebilir.
    /// </summary>
    public bool AutoRegion { get; init; } = true;
    /// <summary>Active translation engine. DeepL is read only for legacy settings migration.</summary>
    public TranslationEngine Engine { get; init; } = TranslationEngine.NanoLocal;
    public bool TranslationEngineChosen { get; init; }
    /// <summary>Ek bölge 1 (ör. sağ üstteki görev paneli); null ise kapalı. Num 1 tuşuyla bir kez okunup çevrilir.</summary>
    public CropRegion? ExtraRegion1 { get; init; }
    /// <summary>Ek bölge 2 (ör. sağ alttaki bilgi kutusu); null ise kapalı. Num 2 tuşuyla bir kez okunup çevrilir.</summary>
    public CropRegion? ExtraRegion2 { get; init; }
    /// <summary>Ek bölge 3 (ör. ekranın ortası); null ise kapalı. Num 3 tuşuyla bir kez okunup çevrilir.</summary>
    public CropRegion? ExtraRegion3 { get; init; }
    /// <summary>Ek bölgelerin çevirisi nerede gösterilir (OBS overlay, PC or both).</summary>
    public ResultTarget ExtraTarget1 { get; init; } = ResultTarget.Overlay;
    public ResultTarget ExtraTarget2 { get; init; } = ResultTarget.Overlay;
    public ResultTarget ExtraTarget3 { get; init; } = ResultTarget.Overlay;
    /// <summary>Serbest alan çevirisinin (Num 5) sonucu nerede gösterilir.</summary>
    public ResultTarget FreeAreaTarget { get; init; } = ResultTarget.Overlay;
    public SubtitleStyle Style { get; init; } = new();
    public string SourceLanguage { get; init; } = "en";
    public string TargetLanguage { get; init; } = "ar";
    /// <summary>Preserved for compatibility with existing settings; Gemini selection is stored in Engine.</summary>
    public bool OnlineTranslation { get; init; }
    /// <summary>Görüntü kaynağı: Yakalama Kartı (Capture Card), Masaüstü / Ekran / OBS.</summary>
    public VideoSourceType VideoSource { get; init; } = VideoSourceType.DesktopScreen;
    public string? CaptureCardDeviceName { get; init; }
    public string? DesktopWindowName { get; init; }
    public int ScreenIndex { get; init; } = 0;
    /// <summary>Eco 5 FPS, Balanced 12/7 FPS adaptive, Fast 20/10 FPS adaptive.</summary>
    public CapturePerformanceMode CapturePerformance { get; init; } = CapturePerformanceMode.Balanced;

    /// <summary>Ek bölgenin sayısı; <see cref="ExtraRegion"/> 1..ExtraRegionCount arasında çalışır.</summary>
    public const int ExtraRegionCount = 3;

    /// <summary>1, 2 ya da 3 numaralı ek bölge; kapalıysa null.</summary>
    public CropRegion? ExtraRegion(int slot) => slot switch { 1 => ExtraRegion1, 2 => ExtraRegion2, 3 => ExtraRegion3, _ => null };

    public UserSettings WithExtraRegion(int slot, CropRegion? region) => slot switch
    {
        1 => this with { ExtraRegion1 = region },
        2 => this with { ExtraRegion2 = region },
        3 => this with { ExtraRegion3 = region },
        _ => this,
    };

    /// <summary>Ek bölgenin çevirisinin gösterileceği yer.</summary>
    public ResultTarget ExtraTarget(int slot) => slot switch { 1 => ExtraTarget1, 2 => ExtraTarget2, 3 => ExtraTarget3, _ => ResultTarget.Overlay };

    public UserSettings WithExtraTarget(int slot, ResultTarget target) => slot switch
    {
        1 => this with { ExtraTarget1 = target },
        2 => this with { ExtraTarget2 = target },
        3 => this with { ExtraTarget3 = target },
        _ => this,
    };
}

/// <summary>Tek seferlik çevirinin sonucunun gösterileceği yer.</summary>
public enum ResultTarget { Overlay = 0, Pc = 1, Both = 2 }

/// <summary>Görüntünün alınacağı video giriş kaynağı.</summary>
public enum VideoSourceType
{
    // Legacy settings serialized the removed capture mode as 0; treat that value as desktop capture.
    DesktopLegacy = 0,
    CaptureCard = 1,
    DesktopScreen = 2
}

/// <summary>Translation API key store.</summary>
public interface IAppStore
{
    void Save<T>(string key, T value);
    T? Load<T>(string key);
    void Remove(string key);
}

public interface ISettingsStore
{
    UserSettings Load();
    void Save(UserSettings settings);
}

/// <summary>Çeviri sürerken bilgisayarın boşta uykuya geçmesini engeller.</summary>
public interface ISleepGuard
{
    void Begin();
    void End();
}

/// <summary>Cihaz üstü çeviri modeli: kurulu mu, indir, çevirmen oluştur.</summary>
public interface ITranslationModel
{
    bool IsSupported(string source, string target);
    bool IsInstalled(string source, string target);
    Task DownloadAsync(string source, string target, IProgress<double> progress, CancellationToken cancellationToken);
    ITextTranslator Create(string source, string target);
}

/// <summary>Dış dünyayla (capture, OCR, translation) konuşan her şey; testlerde sahtesi kullanılır.</summary>
public interface IAppServices
{
    IStreamSession MakeStream(UserSettings settings);
    /// <summary>Oyun dili için yazı tanıyıcı; bilgisayarda hiç OCR dili yoksa null.</summary>
    ITextReader? MakeReader(string language);
    /// <summary>
    /// Altyazı şeridini okuyan tanıyıcı. Varsayılanı <see cref="MakeReader"/>; uygulama, güçlü okuyucunun modeli
    /// kuruluysa hızlı okuyucuyu onunla birleştirir (<see cref="HybridReader"/>). Karenin tamamını tarayan işler
    /// (altyazı yerini bulma, bölge çevirisi) hızlı okuyucuda kalır.
    /// </summary>
    ITextReader? MakeSubtitleReader(string language) => MakeReader(language);
    /// <summary>
    /// Oyun dilinin kendi yazı tanıma paketi yüklü mü. Değilse okuyucu sistemin diliyle (ör. Türkçe) okur ve İngilizce
    /// altyazı "thıs.messs" gibi bozulur; kullanıcıya paketi yüklemesi söylenir.
    /// </summary>
    bool HasOcrLanguage(string language) => true;
    ITranslationModel Translation { get; }
    bool SupportsNanoLocal => false;
    bool NanoLocalInstalled => false;
    Task PrepareNanoLocalAsync() => Task.CompletedTask;
    ITextTranslator? MakeNanoLocalTranslator() => null;
    ITextTranslator? MakeNanoLocalTranslator(InferenceWorkKind kind) => MakeNanoLocalTranslator();
    void StopNanoLocal() { }
    /// <summary>Google Gemini çevirmeni; <paramref name="fallback"/> Gemini'ye ulaşılamayan satırları çevirir.</summary>
    ITextTranslator? MakeGeminiTranslator(string key, ITextTranslator? fallback) => null;
    /// <summary>Language-scoped Gemini instance; legacy test services can use the original overload.</summary>
    ITextTranslator? MakeGeminiTranslator(string key, ITextTranslator? fallback, string sourceLanguage, string targetLanguage) =>
        MakeGeminiTranslator(key, fallback);
    Task<OnlineKeyCheck> CheckGeminiKeyAsync(string key) => Task.FromResult(new OnlineKeyCheck(OnlineKeyState.Unreachable));
    /// <summary>Windows Güvenlik Duvarı izni; Windows dışında ve testlerde null (hiçbir şey önerilmez).</summary>
    /// <summary>Altyazı geçmişinin dosyası (%LOCALAPPDATA%\[legacy-folder]\history.json); testlerde null (diske yazılmaz).</summary>
    string? HistoryFile => null;
}

/// <summary>Capture / overlay status indicator colors.</summary>
public enum StatusTone { Idle, Warning, Good }
