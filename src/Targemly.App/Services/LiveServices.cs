// SPDX-License-Identifier: AGPL-3.0-only
using System.IO;
using System.Text.Json;

using Targemly.Core;
using Targemly.Shell;
using Targemly.Translation;

namespace Targemly.App.Services;

/// <summary>OBS/window capture, OCR and translation services. No console pairing or TV installation.</summary>
public sealed class LiveServices : IAppServices
{
    public ITranslationModel Translation { get; } = new FallbackTranslationModel();
    private readonly object nanoGate = new();
    private NanoRuntime? nanoRuntime;
    public bool SupportsNanoLocal => true;
    public bool NanoLocalInstalled => NanoAssets.IsInstalled;
    public Task PrepareNanoLocalAsync()
    {
        lock (nanoGate)
        {
            if (!NanoLocalInstalled) throw new TranslatorException(TranslatorStatus.NeedsDownload);
            nanoRuntime ??= new NanoRuntime(NanoAssets.Executable, NanoAssets.Model, NanoAssets.Device(), NanoAssets.BaselineSha256);
            return nanoRuntime.PrepareAsync();
        }
    }
    public ITextTranslator? MakeNanoLocalTranslator() => MakeNanoLocalTranslator(InferenceWorkKind.Manual);
    public ITextTranslator? MakeNanoLocalTranslator(InferenceWorkKind kind)
    {
        lock (nanoGate) return nanoRuntime is null ? null : new NanoTranslator(nanoRuntime, () => CommunityPatchManager.Shared.PlayedGameTitle ?? ActiveGameTitle.Current(), kind);
    }
    public void StopNanoLocal()
    {
        lock (nanoGate)
        {
            nanoRuntime?.Dispose();
            nanoRuntime = null;
        }
    }
    // Automatic last-resort GTX is used only after BOTH Gemini models fail.
    // Its lower-quality results never enter the Gemini cache or impersonate Gemini output.
    public ITextTranslator? MakeGeminiTranslator(string key, ITextTranslator? fallback) =>
        MakeGeminiTranslator(key, fallback, "en", "ar");

    public ITextTranslator? MakeGeminiTranslator(string key, ITextTranslator? fallback, string sourceLanguage, string targetLanguage) =>
        GeminiFailoverChain.Create(key, Path.Combine(AppPaths.Data, "translation-cache"),
            sourceLanguage, targetLanguage, () => CommunityPatchManager.Shared.PlayedGameTitle, allowLegacyFallbacks: false);
    public async Task<OnlineKeyCheck> CheckGeminiKeyAsync(string key)
    {
        var result = await AiTranslator.TestAsync(AiProvider.Gemini, key, model: null);
        return new OnlineKeyCheck(result.State);
    }
    public string? HistoryFile { get; init; } = Path.Combine(AppPaths.Data, "history.json");
    public static Func<IStreamSession>? ReplayStream { get; set; }
    public IStreamSession MakeStream(UserSettings settings)
    {
        if (ReplayStream is { } replay) return replay();
        var region = settings.AutoRegion ? new CropRegion(0.55, 0.98, 0.08, 0.92) : settings.Region;
        if (settings.VideoSource == VideoSourceType.CaptureCard)
        {
            if (!string.IsNullOrWhiteSpace(settings.CaptureCardDeviceName))
                return new DirectCaptureStreamSession(settings.CaptureCardDeviceName, settings.CapturePerformance, region);
            if (string.IsNullOrWhiteSpace(settings.DesktopWindowName))
                return new MissingCaptureSourceSession();
        }
        return new DesktopCaptureStreamSession(settings.DesktopWindowName, settings.ScreenIndex,
            settings.CapturePerformance, region);
    }

    public ITextReader? MakeReader(string language) => WindowsOcrReader.Create(language);

    /// <summary>PP-OCR modelinin klasörü (%LOCALAPPDATA%\[legacy-folder]\models\ppocr).</summary>
    private static readonly string PpOcrDirectory = Path.Combine(AppPaths.Models, "ppocr");
    private static readonly object PpOcrGate = new();
    private static PpOcrReader? ppOcr;
    private static bool ppOcrEnglish;
    private static bool ppOcrFailed;

    /// <summary>
    /// Altyazı okuyucusu: Windows'un yazı tanıması, PP-OCR modeli kuruluysa onunla birlikte (bozuk okunan satır güçlü
    /// okuyucuyla yeniden okunur). Model yoksa ya da açılamazsa yalnız Windows okuyucu. Model oturumları uygulama
    /// boyunca tek örnektir ve okuma hatları arasında paylaşılır (eşzamanlı çağrıya dayanıklıdır).
    /// </summary>
    public ITextReader? MakeSubtitleReader(string language)
    {
        var fast = WindowsOcrReader.Create(language);
        if (fast is null) return null;
        // Color recovery only on the English game subtitle reader, not the
        // general locator/manual-screen OCR path.
        fast.RecoverColoredSubtitles = language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
        if (PpOcrShared(language) is not { } strong)
        {
            SubtitleLog.Write("subtitle OCR: Windows only; PP-OCR unavailable");
            return fast;
        }
        SubtitleLog.Write("subtitle OCR: Windows + PP-OCR");
        return new HybridReader(fast, strong)
        {
            LooksMisread = text => LiveDialogueQuality.IsSeverelyCorrupt(text, SubtitlePipeline.ExtraWordCheck) ||
                (SubtitlePipeline.ExtraMisreadCheck?.Invoke(text) ?? false),
            Score = text => (SubtitlePipeline.ExtraReadingScore ?? OcrNoise.Score)(text),
            Repair = text => OcrConfusions.Repair(text, SubtitlePipeline.ExtraWordCheck),
            Log = SubtitleLog.Write,
        };
    }

    public static void DownloadReaderModelsInBackground()
    {
        var store = new ModelStore(PpOcrDirectory, [.. PpOcrReader.Files, PpOcrReader.EnglishFile]);
        if (store.IsInstalled) return;
        _ = Task.Run(async () =>
        {
            try
            {
                SubtitleLog.Write("güçlü okuyucu: modeller indiriliyor");
                await store.DownloadAsync(null, CancellationToken.None);
                SubtitleLog.Write("güçlü okuyucu: modeller indirildi");
            }
            catch (Exception error)
            {
                SubtitleLog.Write($"güçlü okuyucu: modeller indirilemedi ({error.GetType().Name})");
            }
        });
    }

    private static PpOcrReader? PpOcrShared(string language)
    {
        lock (PpOcrGate)
        {
            // Oyun dili İngilizceye (ya da İngilizceden) değiştiyse okuyucu ek modelle (ya da onsuz) yeniden kurulur.
            // Ölçüm için (replay): güçlü okuyucu olmadan çalıştırma.
            if (Environment.GetEnvironmentVariable("GAMETRANSLATOR_NO_PPOCR") == "1") return null;
            var english = PpOcrReader.HasEnglish(PpOcrDirectory, language);
            if (ppOcr is not null && ppOcrEnglish == english) return ppOcr;
            if (ppOcrFailed || !PpOcrReader.IsInstalled(PpOcrDirectory)) return ppOcr;
            try
            {
                // Eski okuyucu kapatılmaz: çalışan bir okuma hattı onu hâlâ kullanıyor olabilir.
                ppOcr = new PpOcrReader(PpOcrDirectory, language)
                {
                    Score = text => (SubtitlePipeline.ExtraReadingScore ?? OcrNoise.Score)(text),
                };
                ppOcrEnglish = english;
                SubtitleLog.Write("güçlü okuyucu: PP-OCR modeli yüklendi" + (ppOcr.UsesEnglish ? " (İngilizce tanıma modeliyle)" : ""));
            }
            catch (Exception error)
            {
                // Model açılamadıysa (bozuk dosya, yerel kitaplık) her seferinde yeniden denenmez.
                ppOcrFailed = true;
                SubtitleLog.Write($"güçlü okuyucu: PP-OCR modeli açılamadı ({error.GetType().Name})");
            }
            return ppOcr;
        }
    }
    public bool HasOcrLanguage(string language) => WindowsOcrReader.HasLanguage(language);

    private sealed class FallbackTranslationModel : ITranslationModel
    {
        public bool IsSupported(string source, string target) => true;
        public bool IsInstalled(string source, string target) => true;
        public Task DownloadAsync(string source, string target, IProgress<double> progress, CancellationToken cancellationToken) => Task.CompletedTask;
        public ITextTranslator Create(string source, string target) => new GoogleGtxTranslator(source, target);
    }
}

/// <summary>Protected local key-value store.</summary>
public sealed class DpapiAppStore : IAppStore
{
    public void Save<T>(string key, T value) => SecureStore.Default.Save(key, value);
    public T? Load<T>(string key) => SecureStore.Default.Load<T>(key);
    public void Remove(string key) => SecureStore.Default.Remove(key);
}

/// <summary>Sıradan ayarlar: %LOCALAPPDATA%\[legacy-folder]\settings.json.</summary>
public sealed class FileSettingsStore : ISettingsStore
{
    private static readonly string FilePath = Path.Combine(AppPaths.Data, "settings.json");

    public UserSettings Load()
    {
        try
        {
            var saved = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(FilePath)) ?? new UserSettings();
            return saved with
            {
                TargetLanguage = "ar"
            };
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return new UserSettings(); }
    }

    public void Save(UserSettings settings)
    {
        Directory.CreateDirectory(AppPaths.Data);
        // Write beside the destination, then replace it atomically. A failed write
        // must not truncate the last valid settings file.
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings));
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}

public sealed class WindowsSleepGuard : ISleepGuard
{
    public void Begin() => SleepGuard.Begin();
    public void End() => SleepGuard.End();
}

/// <summary>Do not silently substitute the Windows desktop for a missing capture-card preview.</summary>
internal sealed class MissingCaptureSourceSession : IStreamSession
{
    public event Action<Frame>? FrameReceived;
    public event Action<SessionState>? StateChanged;
    public void Start() => StateChanged?.Invoke(SessionState.Disconnected(DisconnectKind.NotFound,
        "Select your physical capture device in the source dropdown (or an OBS projector as a fallback)."));
    public void Stop() { }
    public void ReconnectNow() => Start();
    public void Dispose() { }
}
