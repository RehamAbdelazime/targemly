// SPDX-License-Identifier: AGPL-3.0-only

using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Targemly.Core;



using Targemly.Translation;

namespace Targemly.Shell;

/// <summary>
/// Uygulamanın durumu ve akışı (Mac'teki AppModel'in karşılığı): kurulum sihirbazı, çeviriyi
/// başlatma/durdurma, capture and OBS status. Arayüz bu nesneye bağlanır; olaylar <c>post</c> ile
/// arayüz iş parçacığına aktarılır.
/// </summary>
public sealed partial class AppController : INotifyPropertyChanged, IDisposable
{
    // Targemly uses a dedicated local port so it can coexist with prior versions.
    public const int DefaultServerPort = 8791;
    public Action<Uri> OpenInBrowser { get; set; } = _ => { };

    private readonly IAppServices services;
    private readonly IAppStore store;
    private readonly ISettingsStore settingsStore;
    private readonly ISleepGuard sleep;
    private readonly Localizer text;
    private readonly Action<Action> post;

    private UserSettings settings;
    private bool isRunning;
    private bool isStarting;
    private int startGeneration;
    private SessionState sessionState = SessionState.Disconnected(DisconnectKind.Stopped);
    private int overlayClients;
    private string lastSource = "";
    private string lastTranslation = "";
    private TranslatorStatus translatorStatus = TranslatorStatus.Ready;
    private bool ocrMissing;
    private Frame? lastFrame;
    private bool modelDownloading;
    private double modelProgress;
    private string? modelError;
    private Task? modelDownload;

    private SubtitleServer server = new(DefaultServerPort);
    private volatile bool serverStarted;
    private readonly object serverStartGate = new();
    private volatile bool disposed;
    public bool OverlayServerReady => serverStarted;
    public Task EnsureOverlayServerAsync() => StartServerAsync();
    private IStreamSession? session;
    private SubtitlePipeline? pipeline;
    private LiveZoneCoordinator? liveZones;
    public event Action<int, string, string>? LiveZoneTranslated;
    public event Action<int, string>? LiveZoneStatusChanged;
    /// <summary>Hattın yazı okuyucusu; ek bölgelerin tek seferlik okuması da bunu kullanır.</summary>
    private ITextReader? activeReader;
    private bool subtitlesPaused;
    /// <summary>Oyundaki altyazının son görüldüğü yer; deneme altyazısı OBS overlay'de oraya yerleşir.</summary>
    private TextBox? lastSubtitleBox;
    /// <summary>Hatta aynı anda tek kare girer; durdurma ve yeni hat kapıyı sıfırlar, takılan okuma hattı yeniden kurdurur (CouchSubs 7175247).</summary>
    private readonly FrameGate frameGate = new();
    private readonly PreviewFrameLimiter previewLimiter = new(intervalMs: 200);
    private int previewGeneration;

    public event PropertyChangedEventHandler? PropertyChanged;

    public AppController(IAppServices services, IAppStore store, ISettingsStore settingsStore, ISleepGuard sleep, Localizer text, Action<Action> post)
    {
        this.services = services;
        this.store = store;
        this.settingsStore = settingsStore;
        this.sleep = sleep;
        this.text = text;
        this.post = post;
        settings = NormalizeEngine(settingsStore.Load());
        // Migrate the COMPLETE existing JSON history before any bounded UI-history
        // write can discard older entries. Never overwrite cache, JSON or prompts.
        if (services.HistoryFile is { } historyFile)
        {
            try { archive = new TranslationArchive(Path.Combine(Path.GetDirectoryName(historyFile)!, "translation-archive.sqlite3"), historyFile); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or System.Text.Json.JsonException)
            {
                SubtitleLog.Write($"archive initialization failed ({error.GetType().Name})");
            }
        }
        history = services.HistoryFile is { } existingHistory ? SubtitleHistory.Load(existingHistory) : new SubtitleHistory();
        if (services.HistoryFile is { } snapshotFile)
            historyWriter = new LatestSnapshotWriter<SubtitleHistory>(snapshot => snapshot.Save(snapshotFile),
                error => SubtitleLog.Write("History snapshot write failed: " + error.GetType().Name));
        RefreshTranslatorStatus();
        server.ClientsChanged += OnClientsChanged;
        _ = Task.Run(async () =>
        {
            try { await StartServerAsync(); } catch { }
        });
    }

    // --- Geçmiş ve canlı ölçümler (CouchSubs 93ffdba) ---

    /// <summary>Çevrilen satırların geçmişi (arayüz iş parçacığında değişir); oturumlar arasında history.json'da kalır.</summary>
    private readonly SubtitleHistory history;
    private readonly TranslationArchive? archive;
    /// <summary>Geçmiş dosyaya sırayla yazılır; yazmalar üst üste binmez.</summary>
    private readonly LatestSnapshotWriter<SubtitleHistory>? historyWriter;
    private string metricsText = "";

    /// <summary>OBS overlay'e giden son satırın ölçümleri tek satırda ("OCR 40 ms · Çeviri 300 ms · Gecikme 520 ms"); satır gelene kadar boş.</summary>
    public string MetricsText { get => metricsText; private set => Set(ref metricsText, value); }
    /// <summary>Çevrilen satırlar, en yenisi başta (bu ve önceki oturumlar). Değişince bu özellik bildirilir.</summary>
    public IReadOnlyList<SubtitleHistory.Entry> History => [.. history.Entries];

    // --- Capture and browser-overlay state ---

    public IAppServices Services => services;
    public SubtitleServer Server => server;
    public CommunityPatchManager PatchManager => CommunityPatchManager.Shared;
    public bool IsRunning { get => isRunning; private set => Set(ref isRunning, value, [nameof(CaptureStatusText)]); }
    public bool IsStarting { get => isStarting; private set => Set(ref isStarting, value); }
    public SessionState SessionState { get => sessionState; private set => Set(ref sessionState, value, [nameof(CaptureStatusText)]); }
    public string CaptureStatusText => sessionState.Phase switch
    {
        SessionPhase.Streaming => "Video connected",
        SessionPhase.Connecting => "Connecting to capture source…",
        _ => "Not connected"
    };
    public int OverlayClients { get => overlayClients; private set => Set(ref overlayClients, value); }
    public string LastSource { get => lastSource; private set => Set(ref lastSource, value); }
    public string LastTranslation { get => lastTranslation; private set => Set(ref lastTranslation, PublicStreamTextGuard.Sanitize(value)); }
    public TranslatorStatus TranslatorStatus { get => translatorStatus; private set => Set(ref translatorStatus, value); }
    /// <summary>Bilgisayarda yazı tanıma dili yok; ayarlardan eklenmesi gerekir.</summary>
    public bool OcrMissing { get => ocrMissing; private set => Set(ref ocrMissing, value); }
    /// <summary>Canlı altyazı çevirisi duraklatıldı (Num 0); ek bölge ve serbest alan çevirileri çalışmaya devam eder.</summary>
    public bool SubtitlesPaused { get => subtitlesPaused; private set => Set(ref subtitlesPaused, value); }
    public Frame? LastFrame { get => lastFrame; private set => Set(ref lastFrame, value); }
    public string? ActiveSourceLanguage { get; private set; }
    /// <summary>Actual bound OBS Browser Source port (a spare port is chosen if 8791 is occupied).</summary>
    public int ServerPort { get; private set; } = DefaultServerPort;

    /// <summary>Bu oyun dilinden hedef dile çeviri modeli var mı (ayarlarda listelenecek diller).</summary>
    public bool SupportsLanguage(string source) => NanoLocalEnabled ? source == "en" : services.Translation.IsSupported(source, settings.TargetLanguage);

    public bool ModelInstalled => true;
    public bool ModelDownloading { get => modelDownloading; private set => Set(ref modelDownloading, value); }
    public double ModelProgress { get => modelProgress; private set => Set(ref modelProgress, value); }
    public string? ModelError { get => modelError; private set => Set(ref modelError, value); }

    public UserSettings Settings
    {
        get => settings;
        set
        {
            var old = settings;
            if (isRunning || isStarting)
                value = value with { Engine = old.Engine, TranslationEngineChosen = old.TranslationEngineChosen };
            value = NormalizeEngine(value);
            if (!Set(ref settings, value)) return;
            settingsStore.Save(value);
            if (old.Engine != value.Engine)
            {
                RefreshTranslatorStatus();
                Changed(nameof(NanoLocalEnabled));
            }
            if (old.Style != value.Style) server.SendStyle(value.Style);
            if (isRunning && !ReferenceEquals(old.LiveZones, value.LiveZones))
                RebuildLiveZones();
            if (isRunning && (old.SourceLanguage != value.SourceLanguage || old.TargetLanguage != value.TargetLanguage
                              || old.OnlineTranslation != value.OnlineTranslation || old.Engine != value.Engine))
            {
                RefreshTranslatorStatus();
                MakePipeline();
            }
            if (isRunning && (old.VideoSource != value.VideoSource || old.CaptureCardDeviceName != value.CaptureCardDeviceName || old.DesktopWindowName != value.DesktopWindowName || old.ScreenIndex != value.ScreenIndex ||
                              old.CapturePerformance != value.CapturePerformance))
            {
                RestartStream();
            }
        }
    }

    private UserSettings NormalizeEngine(UserSettings value)
    {
        var local = services.SupportsNanoLocal && (!value.TranslationEngineChosen || value.Engine != TranslationEngine.Gemini);
        return local ? value with { Engine = TranslationEngine.NanoLocal, OnlineTranslation = false, SourceLanguage = "en", TargetLanguage = "ar" }
            : value with { Engine = TranslationEngine.Gemini, OnlineTranslation = true, TargetLanguage = "ar" };
    }

    public void StartModelDownload()
    {
        if (ModelInstalled || modelDownload is { IsCompleted: false }) return;
        ModelDownloading = true;
        ModelError = null;
        var download = services.Translation.DownloadAsync(settings.SourceLanguage, settings.TargetLanguage, new ImmediateProgress(value => post(() => ModelProgress = value)), CancellationToken.None);
        modelDownload = FinishDownload(download);
    }

    private async Task FinishDownload(Task download)
    {
        try
        {
            await download;
            post(() => ModelProgress = 1);
        }
        catch (Exception error)
        {
            post(() => ModelError = error.Message);
        }
        finally
        {
            post(() =>
            {
                ModelDownloading = false;
                Changed(nameof(ModelInstalled));
                RefreshTranslatorStatus();
                // Çeviri sürerken model indiyse hat yeni çevirmenle kurulur.
                if (isRunning && TranslatorStatus == TranslatorStatus.Ready) MakePipeline();
            });
        }
    }

    public Task WaitForModelAsync() => modelDownload ?? Task.CompletedTask;

    public void SyncStyle()
    {
        server.SendStyle(settings.Style);
    }

    public void SendTestSubtitle()
    {
        server.SendStyle(settings.Style);
        // Oyunda henüz altyazı görülmediyse altyazı bölgesinin altına yakın tipik bir yer kullanılır.
        var region = settings.Region;
        var box = lastSubtitleBox ?? new TextBox(0.3, region.Bottom - 0.1, 0.7, region.Bottom - 0.03);
        var msg = text["This is a test subtitle. Can you see it on top of the game?"];
        server.SendSubtitle(msg, 8000, box);
        post(() => LiveSubtitleShown?.Invoke(msg, 8000, box));
    }

    /// <summary>
    /// Num 0: canlı altyazı çevirisini duraklatır ya da sürdürür. Alan çevirirken sürekli çeviri de OBS overlay'de görünüp
    /// karışmasın diye kullanılır. OBS overlay'de kısa bir bildirim çıkar. Çeviri sürmüyorsa bir şey yapmaz.
    /// </summary>
    public void ToggleSubtitles()
    {
        if (!isRunning) return;
        var pause = !subtitlesPaused;
        SubtitlesPaused = pause;
        if (pause)
        {
            pipeline?.Reset();
            server.Clear();
            liveZones?.Dispose();
            liveZones = null;
            post(() => SubtitlesCleared?.Invoke());
        }
        server.SendStyle(settings.Style);
        server.SendSubtitle(text[pause ? "Subtitle translation paused" : "Subtitle translation resumed"], 1800);
    }

    /// <summary>Num 8: ayar ekranı, oyunun şu anki görüntüsünü yeniden alsın.</summary>
    public event Action? SnapshotRequested;

    public void RequestSnapshot() => SnapshotRequested?.Invoke();

    /// <summary>Canlı çeviri metni bilgisayar ekranında da (overlay) gösterilsin diye tetiklenir (metin, süre ms, kutu koordinatı).</summary>
    public event Action<string, int, TextBox?>? LiveSubtitleShown;

    /// <summary>Son altyazının algılandığı normalize ekran koordinatı kutusu.</summary>
    public TextBox? LastSubtitleBox => lastSubtitleBox;

    /// <summary>Altyazılar temizlendiğinde masaüstü overlay'i kapatılsın diye tetiklenir.</summary>
    public event Action? SubtitlesCleared;

    /// <summary>Çeviri bilgisayarda da gösterilecekse (metin, kalma süresi ms) ile çağrılır.</summary>
    public event Action<string, int>? PcResultReady;

    /// <summary>Süren "ekranı çevir" işi; yeniden basılınca iptal edilir.</summary>
    private readonly object manualWorkGate = new();
    private CancellationTokenSource? screenWork;
    private CancellationTokenSource? regionWork;
    private int manualGeneration;
    /// <summary>OBS overlay'deki ekran çevirilerinin kalkacağı an; bu andan önce yeniden basmak onları kaldırır.</summary>
    private DateTime screenShownUntil;

    /// <summary>Tüm kullanıcı ayarlarını varsayılana sıfırlar.</summary>
    public void ResetSettings()
    {
        Settings = new UserSettings();
    }

    // --- Çeviri ---

    public async Task StartAsync()
    {
        // Düğmeye iki kez basılması ya da beklerken tekrar çağrılması ikinci bir oturum açmaz.
        if (disposed || isRunning || isStarting) return;
        IsStarting = true;
        var generation = Interlocked.Increment(ref startGeneration);
        try
        {
            RefreshTranslatorStatus();
            if (NanoLocalEnabled)
            {
                if (!NanoLocalInstalled) return;
                try { await services.PrepareNanoLocalAsync(); }
                catch (TranslatorException error)
                {
                    if (generation != Volatile.Read(ref startGeneration)) return;
                    services.StopNanoLocal();
                    TranslatorStatus = error.Status;
                    return;
                }
            }
            if (generation != Volatile.Read(ref startGeneration)) return;
            try { await StartServerAsync(); } catch { /* port açılamadıysa TV durumu "bekleniyor" kalır */ }
            if (generation != Volatile.Read(ref startGeneration)) return;
            server.SendStyle(settings.Style);
            SubtitlesPaused = false;
            MakePipeline();
            RebuildLiveZones();

            var stream = services.MakeStream(settings);
            AttachStream(stream);

            sleep.Begin();
            IsRunning = true;
        }
        catch
        {
            // A failed start can already own a stream, pipeline, zones or Nano.
            // Use the same cleanup path as an explicit Stop.
            Stop();
            throw;
        }
        finally
        {
            IsStarting = false;
        }
    }

    public void Stop()
    {
        Interlocked.Increment(ref startGeneration);
        Interlocked.Increment(ref previewGeneration);
        previewLimiter.Reset();
        DetachStream();
        pipeline?.Reset();
        pipeline = null;
        liveZones?.Dispose();
        liveZones = null;
        // Yeni "Başlat" eski oturumdan kalan (belki takılmış) okumayı beklemeden temiz başlar.
        frameGate.Reset();
        activeReader = null;
        InvalidateManualWork();
        services.StopNanoLocal();
        SubtitlesPaused = false;
        post(() => SubtitlesCleared?.Invoke());
        ActiveSourceLanguage = null;
        if (isRunning) sleep.End();
        IsRunning = false;
        LastFrame = null;
        LastSource = "";
        MetricsText = "";
        LastTranslation = "";
        SessionState = SessionState.Disconnected(DisconnectKind.Stopped);
    }

    /// <summary>Görüntü giriş kaynağı (Capture Card, Desktop/OBS) değişince akışı anında yeniden başlatır.</summary>
    public void RestartStream()
    {
        if (!isRunning) return;
        Interlocked.Increment(ref previewGeneration);
        previewLimiter.Reset();
        liveZones?.Dispose();
        liveZones = null;
        RebuildLiveZones();
        DetachStream();
        MakePipeline(); // New capture source must not inherit prior OCR or dialogue context.
        LastFrame = null;

        var stream = services.MakeStream(settings);
        AttachStream(stream);
    }

    private void AttachStream(IStreamSession stream)
    {
        session = stream;
        stream.StateChanged += state => post(() =>
        {
            if (ReferenceEquals(session, stream)) SessionStateChanged(state);
        });
        stream.FrameReceived += frame =>
        {
            if (ReferenceEquals(session, stream)) HandleFrame(frame);
        };
        stream.Start();
    }

    private void DetachStream()
    {
        var old = session;
        session = null; // Invalidate callbacks before stopping the native source.
        old?.Stop();
        old?.Dispose();
    }

    /// <summary>Bilgisayar uykudan uyanınca bağlantıları hemen yenile.</summary>
    public void SystemResumed()
    {
        session?.ReconnectNow();
    }

    public void Dispose()
    {
        lock (serverStartGate)
        {
            if (disposed) return;
            disposed = true;
        }
        try { Stop(); }
        finally
        {
            lock (serverStartGate)
            {
                server.ClientsChanged -= OnClientsChanged;
                server.Dispose();
                serverStarted = false;
            }
            try { archive?.Dispose(); }
            finally
            {
                // History is a replaceable UI snapshot; the permanent archive
                // remains separate. Bound the shutdown wait on a slow disk.
                if (historyWriter is { } writer && !writer.CompleteAsync().Wait(TimeSpan.FromSeconds(2)))
                    SubtitleLog.Write("History snapshot flush timed out during shutdown");
            }
        }
    }

    // --- İç işleyiş ---

    /// <summary>Okuma hattını güncel dillerle (yeniden) kurar.</summary>
    private void MakePipeline()
    {
        InvalidateManualWork();
        pipeline?.Reset();
        pipeline = null;
        // Eski hatta süren okuma beklenmez; yeni hat ilk karesini hemen alır.
        frameGate.Reset();
        ActiveSourceLanguage = settings.SourceLanguage;
        var reader = services.MakeSubtitleReader(settings.SourceLanguage);
        activeReader = reader;
        OcrMissing = reader is null || !services.HasOcrLanguage(settings.SourceLanguage);
        if (reader is null) return;
        // Art arda altyazılara bölünen cümle bütün olarak çevrilir (hangi motor seçilirse seçilsin).
        // Konuşmacı adları: Windows'un okuyucusu bazı adları hep aynı biçimde bozuyor ("Aloy" → "Alou"); adı henüz
        // doğrulanmamış satırı güçlü okuyucu da okur, onun okuduğu ad doğru ad sayılır.
        var names = new SpeakerNames();
        if (reader is HybridReader hybrid)
        {
            hybrid.NeedsStrong = names.NeedsCheck;
            hybrid.StrongRead = names.Confirm;
        }
        // (Önce cihaz üstü çeviri gösterip Gemini'ninkini sonra yerine koyma denendi: ekrandaki yazının değişmesi
        // kullanıcıya göre mantıklı değildi; Gemini seçiliyse çeviri yine doğrudan Gemini'den gelir. Hattın Upgrader'ı kaldı.)
        var liveTranslator = new ContinuationTranslator(MakeTranslator(),
            looksMisread: text => SubtitlePipeline.ExtraMisreadCheck?.Invoke(text) ?? false)
        {
            Names = names,
        };
        liveTranslator.EnableDisplayedOnlyContext();
        var built = new SubtitlePipeline(reader, liveTranslator, server,
            new ReadScheduler(maxReuse: 4, deepEvery: 2, maxReuseMs: 550,
                maxEmptyReuseMs: NanoLocalEnabled ? 300 : int.MaxValue,
                compareToLastRead: NanoLocalEnabled, maxPendingReuseMs: NanoLocalEnabled ? 120 : int.MaxValue), synchronizeWithVisibleText: true);
        built.RequireFreshOcrConfirmation = NanoLocalEnabled;
        built.PairShown += liveTranslator.CommitAcceptedSubtitle;
        // Do NOT attach legacy community packs (they contain other languages).
        // No seeded phrases or hardcoded dialogue shortcuts run in the live path.
        // The user-owned caches and external character facts remain available.
        built.PackLookup = null;
        // OBS live mode is latest-only: obsolete in-flight and queued requests
        // are cancelled as soon as a different on-screen subtitle is confirmed.
        built.PreferCurrentSubtitle = true;
        // Paket beklemesi kısa tutulur: 1.5.1'deki 300 / 800 ms her satıra gecikme ekliyordu. Tam cümle zaten
        // beklemez; yarım görünen satır ve bozuk görünen okuma yalnız daha iyisine fırsat verecek kadar bekler.
        // (Başka oyunların paketleri genel satırlarda ("Leave me alone!") isabet verdiği için isabete göre ayarlanmaz.)
        // Bozuk okuma (yazım denetimine göre gerçek olmayan sözcük içeren satır) biraz daha uzun bekler: hareketli
        // sahnede düzgün okuma çoğunlukla yarım saniye içinde geliyor; temiz satır bundan etkilenmez.
        // Kept for possible OCR-hold scenarios. With PackLookup disabled and
        // HoldWithoutPacks false these waits are NOT applied to live subtitles.
        built.CleanWait = 100;
        built.PackWait = 350;
        built.SettledRelease = SubtitlePipeline.SettledAfterMs;
        built.TidySpeakersAndHeadings = true;
        // Otomatik algılamada şerit sert bir kırpma değildir: şeridin çevresi geniş okunur, şeritteki satırlar ve onlara
        // bitişik satırlar altyazıdır (üç dört satıra uzayan altyazının alt satırı kesiliyordu).
        // Şeride düşen arayüz yazısı (envanter çubuğu, savaş günlüğü) kısa sürede aynen yinelenir ve cümle gibi
        // bitmez; üç kez çevrildikten sonra bir süre okunmaz.
        var repeats = new RepeatedText();
        built.LineFilter = (read, area) => WithoutGarbageLines(repeats.Without(settings.AutoRegion
            ? autoBand is { } band ? SubtitleFinder.Grow(read, area, (band.Item1, band.Item2), verticalMargin: 0.065) : WithoutOffCenterLines(read, area)
            : read));
        built.PairShown += (source, _) =>
        {
            if (repeats.Note(source) is { } blocked) SubtitleLog.Write($"arayüz yazısı: {SubtitleLog.Excerpt(blocked)} yineleniyor, artık çevrilmeyecek");
        };
        // Cümlenin başı okunamamış parça ("bad at surrendering.") bozuk okumadır: tamamı gelsin diye bekletilir;
        // çok kısaysa ya da sözcüklerinin çoğu gerçek değilse hiç çevrilmez.
        var misread = built.LooksMisread;
        // Oyun her satırda konuşmacı adı gösteriyorsa (son üç satır adlı geldiyse) adsız okunan satır büyük olasılıkla
        // adı kaçırılmış okumadır: adlı okuması gelsin diye kısa süre bekletilir (aynı satır önce adsız sonra adlı
        // iki kez gösteriliyordu).
        var speakerStreak = 0;
        built.LooksMisread = text => misread(text) || Misspelling.IsOrphanFragment(text, built.LastPair?.Source) || LooksLikeFragment(text) ||
            (Volatile.Read(ref speakerStreak) >= 3 && !text.Contains('\n') && !HasSpeakerLabel(text));
        built.PairShown += (source, _) =>
        {
            if (HasSpeakerLabel(source)) Interlocked.Increment(ref speakerStreak);
            else Volatile.Write(ref speakerStreak, 0);
        };
        // A sentence can remain on screen for seconds even when spellcheck marks
        // one or two OCR words as invalid. Drop obvious UI noise, but do not
        // silently lose a readable dialogue line just because of an OCR typo.
        built.IsGarbage = source => !LiveDialogueQuality.IsRecoverable(source, SubtitlePipeline.ExtraWordCheck) &&
            ((SubtitlePipeline.ExtraGarbageCheck?.Invoke(source) ?? false) ||
             (Misspelling.IsOrphanFragment(source, built.LastPair?.Source) &&
              source.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length <= 3));
        // Altyazı günlüğü (altyazi.log): okunan satırlar ve akıbetleri; gösterilen çevirinin kendisi de yazılır.
        built.Log = SubtitleLog.Write;
        built.MetricsReady += metrics => post(() =>
        {
            if (ReferenceEquals(pipeline, built) && !subtitlesPaused && !disposed)
                MetricsText = metrics.Summary(text);
        });
        built.PairShown += (source, translation) =>
        {
            translation = PublicStreamTextGuard.Sanitize(translation);
            SubtitleLog.Write($"çeviri: {SubtitleLog.Excerpt(source)} ⇒ {SubtitleLog.Excerpt(translation)}");
            var box = built.LastBox;
            var origin = built.LastOrigin == "paket" ? LineOrigin.Pack : LineOrigin.Engine;
            var ms = RegionTranslation.DisplayMilliseconds(translation);
            post(() =>
            {
                if (!ReferenceEquals(pipeline, built) || subtitlesPaused || disposed) return;
                LastSource = source;
                LastTranslation = translation;
                if (box is not null) lastSubtitleBox = box;
                var targetBox = box ?? lastSubtitleBox ?? (ActiveRegion is { } r
                    ? new TextBox(r.Left, r.Top, r.Right, r.Bottom)
                    : null);
                LiveSubtitleShown?.Invoke(translation, ms, targetBox);
                // History persistence/list rebuilding is not a prerequisite for overlay dispatch.
                AddToHistory(source, translation, origin);
            });
        };
        // Model bu arada inmiş olabilir; her çeviri sonucu durumu günceller.
        built.TranslationResult += error => post(() =>
        {
            if (ReferenceEquals(pipeline, built) && !subtitlesPaused && !disposed)
                TranslatorStatus = error ?? TranslatorStatus.Ready;
        });
        pipeline = built;
    }

    /// <summary>
    /// Altyazı değişirken bir anlığına okunan parça gibi mi: konuşmacı adsız tek satır ve ya tek sözcük ("Yeah?",
    /// "Sit?") ya da en çok üç sözcük olup cümlenin ortasından başlıyor (",to me.", "pin Ito me."). Böyle okuma bozuk
    /// sayılır: kısa süre bekletilir, ardından tam satır gelirse atılır, gelmezse her zamanki gibi çevrilir.
    /// </summary>
    public static bool LooksLikeFragment(string text)
    {
        var line = text.Trim();
        if (line.Length == 0 || line.Contains('\n') || HasSpeakerLabel(line)) return false;
        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Count(word => word.Any(char.IsLetter));
        if (words == 1) return true;
        if (words > 3) return false;
        var first = line.FirstOrDefault(char.IsLetter);
        return char.IsLower(first) || ",;.:-'".Contains(line[0]);
    }

    /// <summary>
    /// Birden çok satırlı okumadan okunamayan satırları çıkarır (yazı belirirken ikinci satır "wee eats etic lid entia"
    /// okunuyor ve okunan her bozuk hâli ayrı çeviri olarak gösteriliyordu). Hiç düzgün satır yoksa okuma olduğu gibi
    /// kalır; bütünüyle bozuk okumayı okuma hattının kendi denetimi ele alır.
    /// </summary>
    /// <summary>
    /// Altyazının yeri henüz öğrenilmeden geniş alan okunur; orada ekranın ortasından belirgin biçimde uzaktaki satırlar
    /// (sol üstteki görev yazısı "Activate the statues", köşe göstergeleri) altyazı sayılmaz.
    /// </summary>
    public static Reading WithoutOffCenterLines(Reading reading, TextBox area)
    {
        if (reading.Lines.Count == 0) return reading;
        var kept = reading.Lines.Where(line => line.Box is not { } box ||
            Math.Abs((box.PlacedIn(area).Left + box.PlacedIn(area).Right) / 2 - 0.5) <= 0.2).ToList();
        return kept.Count == reading.Lines.Count ? reading : new Reading(kept);
    }

    /// <summary>
    /// Zemindeki dokudan ya da filigrandan okunan, tek "sözcüklük", tümü büyük harfli ve gerçek sözcük olmayan satır
    /// ("IETTET", "HIITIIE"). Büyük harfli gerçek sözcük ("NO!", "RUN") ve kısaltmalar (en çok 3 harf) kalır.
    /// </summary>
    public static bool IsCapsJunk(string text, Func<string, bool>? isWord)
    {
        var token = text.Trim().Trim('.', ',', '!', '?', '-', '•', '\'', '"');
        if (token.Length < 4 || token.Contains(' ') || !token.All(char.IsUpper)) return false;
        return isWord is null ? !"AEIOU".Any(token.Contains) || token.Distinct().Count() * 2 <= token.Length : !isWord(token.ToLowerInvariant());
    }

    private static Reading WithoutGarbageLines(Reading reading)
    {
        if (reading.Lines.Count < 2 || SubtitlePipeline.ExtraGarbageCheck is not { } garbage) return reading;
        var word = SubtitlePipeline.ExtraWordCheck;
        var kept = reading.Lines.Where(line => !garbage(line.Text) && !IsCapsJunk(line.Text, word)).ToList();
        return kept.Count == reading.Lines.Count || kept.Count == 0 ? reading : new Reading(kept);
    }

    /// <summary>Satır "Ad: söz" biçiminde mi (ad büyük harfle başlar, en çok üç sözcüktür).</summary>
    private static bool HasSpeakerLabel(string text)
    {
        var line = text.TrimStart();
        var colon = line.IndexOf(": ", StringComparison.Ordinal);
        return colon is >= 2 and <= 30 && char.IsUpper(line[0]) && line[..colon].Split(' ').Length <= 3 &&
               line[..colon].All(c => char.IsLetter(c) || c is ' ' or '-' or '.' or '\'' or '’');
    }

    private void SessionStateChanged(SessionState state)
    {
        SessionState = state;
        // Bağlantı koptuysa OBS overlay'de eski altyazı kalmasın.
        if (state.Phase == SessionPhase.Streaming && liveZones is null && isRunning)
            RebuildLiveZones();
        if (state.Phase == SessionPhase.Disconnected)
        {
            InvalidateManualWork();
            pipeline?.Reset();
            server.Clear();
            liveZones?.Dispose();
            liveZones = null;
        }
    }

    public void FeedFrame(Frame frame) => HandleFrame(frame);
    public void ClearLastFrame() => post(() => LastFrame = null);

    private async void HandleFrame(Frame frame)
    {
        if (disposed) return;
        // Timestamp source delivery before preview/zone work. Acquisition and OBS paint remain outside this measurement.
        var deliveredAt = Environment.TickCount64;
        // Preview is not the video pipeline: cap WPF notifications/copies to 5 FPS.
        // OCR and source scanning continue on every captured frame. Ignore any
        // queued update from a stopped/restarted session.
        if (previewLimiter.ShouldPublish(Environment.TickCount64))
        {
            var generation = Volatile.Read(ref previewGeneration);
            post(() =>
            {
                if (generation == Volatile.Read(ref previewGeneration)) LastFrame = frame;
            });
        }
        // Duraklatıldıysa kare yalnız ek bölgeler ve serbest alan için saklanır; altyazı okunmaz.
        liveZones?.OfferFrame(frame);
        if (subtitlesPaused) return;
        TryFindSubtitles(frame);
        // Önceki kare hâlâ işleniyorsa bu kare atlanır; okuma kareleri biriktirmez.
        var current = pipeline;
        if (current is null) return;
        var entry = frameGate.TryEnter(Environment.TickCount64);
        if (entry.Kind == FrameGate.EntryKind.Stuck)
        {
            // Okuma bitmedi: önizleme canlıyken altyazı hiç gelmiyordu ve ancak uygulamayı kapatıp açmak düzeltiyordu.
            SubtitleLog.Write($"okuma {entry.Ms} ms'dir bitmedi; okuma hattı yeniden kuruldu");
            post(() =>
            {
                if (ReferenceEquals(pipeline, current) && !disposed && !subtitlesPaused)
                    MakePipeline();
            });
            return;
        }
        if (entry.Kind != FrameGate.EntryKind.Enter) return;
        try
        {
            await current.ProcessAsync(frame, ActiveRegion, deliveredAt);
        }
        catch (Exception error)
        {
            // A single frame error must not terminate the livestream, but a
            // silent failure makes a frozen subtitle pipeline impossible to debug.
            // Keep the error type only: never log API keys or user file paths.
            SubtitleLog.Write($"live OCR pipeline frame failed: {error.GetType().Name}");
        }
        finally
        {
            frameGate.Leave(entry.Token);
        }
    }

    // Otomatik altyazı algılama (SubtitleFinder): karenin tamamı ayrı bir okuyucuyla aralıklı okunur (şerit öğrenilene
    // kadar saniyede bir, sonra iki saniyede bir). Öğrenilen şerit, ayarlarda "otomatik" açıkken okunan alan olur;
    // hızlı okuma yalnız o şeritte yapılır. Bulgular altyazı günlüğüne "otomatik:" diye yazılır.
    private const int FindEveryMs = 2000;
    private const int LearnEveryMs = 1000;
    /// <summary>Şerit öğrenilene kadar okunan alan: ekranın alt yarısına yakın, kenarlar hariç.</summary>
    private static readonly CropRegion AutoStart = new(Top: 0.55, Bottom: 0.98, Left: 0.08, Right: 0.92);
    private readonly SubtitleFinder finder = new();
    private readonly HashSet<string> findLogged = [];
    private ITextReader? findReader;
    private string? findLanguage;
    private (double Top, double Bottom)? findBand;
    private volatile CropRegion? autoRegion;
    /// <summary>Öğrenilen şerit (üst, alt); okunan geniş alandaki satırlar buna göre süzülür.</summary>
    private volatile Tuple<double, double>? autoBand;
    /// <summary>Okunan alan şeridin bu kadar üstünden ve altından başlar: uzayan altyazının satırları kesilmesin.</summary>
    private const double BandMarginTop = 0.08, BandMarginBottom = 0.10;
    private long lastFind;
    private int finding;

    /// <summary>Altyazının okunduğu alan: otomatikse öğrenilen şerit (henüz öğrenilmediyse geniş alt alan), değilse elle çizilen.</summary>
    public CropRegion ActiveRegion => settings.AutoRegion ? autoRegion ?? AutoStart : settings.Region;

    private void TryFindSubtitles(Frame frame)
    {
        var at = Environment.TickCount64;
        // The subtitle log is always on during normal operation. It must NOT
        // silently enable a second full-screen OCR pass when the user chose a
        // manual region: that scan competes with the real subtitle OCR and
        // increases frame CPU usage without changing manual-region results.
        if (!settings.AutoRegion) return;
        var every = autoRegion is null ? LearnEveryMs : FindEveryMs;
        if (at - lastFind < every || Interlocked.Exchange(ref finding, 1) == 1) return;
        lastFind = at;
        var language = settings.SourceLanguage;
        _ = Task.Run(() =>
        {
            try
            {
                if (findReader is null || findLanguage != language)
                {
                    findReader = services.MakeReader(language);
                    findLanguage = language;
                }
                if (findReader is not { } reader) return;
                var reading = reader.ReadLines(frame, deep: false).WithoutOcrNoise();
                var took = Environment.TickCount64 - at;
                foreach (var found in finder.Classify(reading, at))
                {
                    if (!findLogged.Add(found.Verdict + ":" + TextMatch.Normalize(found.Line.Text))) continue;
                    if (findLogged.Count > 600) findLogged.Clear();
                    var box = found.Line.Box!.Value;
                    SubtitleLog.Write($"otomatik: {FindName(found.Verdict)} y=%{(box.Top + box.Bottom) * 50:0} x=%{(box.Left + box.Right) * 50:0} " +
                                      $"({took} ms) {SubtitleLog.Excerpt(found.Line.Text)}");
                }
                // Şerit her yeni altyazıyla azıcık oynar; okunan alan yalnız belirgin değişince güncellenir (alan
                // değişince okuma baştan kararlı hale gelmek zorunda kalır).
                if (finder.Band is { } band &&
                    (findBand is not { } old || Math.Abs(old.Top - band.Top) > 0.035 || Math.Abs(old.Bottom - band.Bottom) > 0.035))
                {
                    findBand = band;
                    autoBand = Tuple.Create(band.Top, band.Bottom);
                    autoRegion = new CropRegion(Math.Max(0, band.Top - BandMarginTop), Math.Min(0.99, band.Bottom + BandMarginBottom), AutoStart.Left, AutoStart.Right);
                    SubtitleLog.Write($"otomatik: altyazı şeridi %{band.Top * 100:0}–%{band.Bottom * 100:0}" +
                                      (settings.AutoRegion ? " (okunan alan güncellendi)" : " (elle seçilen alan kullanılıyor)"));
                }
            }
            catch
            {
                // Deneme okuması başarısız olursa yalnız o tarama atlanır.
            }
            finally
            {
                Volatile.Write(ref finding, 0);
            }
        });
    }

    private static string FindName(SubtitleFinder.Verdict verdict) => verdict switch
    {
        SubtitleFinder.Verdict.Subtitle => "ALTYAZI",
        SubtitleFinder.Verdict.Prompt => "elendi(tuş ipucu)",
        SubtitleFinder.Verdict.Menu => "elendi(menü)",
        SubtitleFinder.Verdict.Static => "elendi(sabit yazı)",
        SubtitleFinder.Verdict.OffCenter => "elendi(ortada değil)",
        SubtitleFinder.Verdict.NotSentence => "elendi(cümle değil)",
        _ => "elendi(şerit dışı)",
    };

    private Task StartServerAsync()
    {
        // Binding is synchronous; do not allow a queued startup to reopen a
        // listener after the controller has been disposed.
        lock (serverStartGate)
        {
            if (disposed || serverStarted) return Task.CompletedTask;
            try { ServerPort = server.Start(); }
            catch (SocketException)
            {
                server.ClientsChanged -= OnClientsChanged;
                server.Dispose();
                server = new SubtitleServer(0);
                server.ClientsChanged += OnClientsChanged;
                ServerPort = server.Start();
            }
            serverStarted = true;
        }
        post(() =>
        {
            if (!disposed) { Changed(nameof(ServerPort)); Changed(nameof(OverlayServerReady)); }
        });
        return Task.CompletedTask;
    }

    private void OnClientsChanged(int count) => post(() =>
    {
        if (!disposed) OverlayClients = server.ConnectedClients;
    });

    /// <summary>Değer değiştiyse yazar ve özelliği (ve ona bağlı olanları) bildirir.</summary>
    private bool Set<T>(ref T field, T value, string[]? also = null, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Changed([name, .. also ?? []]);
        return true;
    }

    private void Changed(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>Model eksikken ya da dil desteklenmezken kullanılan çevirmen: nedeni bildirir.</summary>
    private sealed class UnavailableTranslator(TranslatorStatus status) : ITextTranslator
    {
        public Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default) => throw new TranslatorException(status);
    }

    /// <summary>İlerlemeyi bağlama yakalamadan doğrudan iletir (post zaten arayüze aktarır).</summary>
    private sealed class ImmediateProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}

/// <summary>Ek bölgenin tek seferlik çevirisinin sonucu.</summary>
public enum ExtraRegionOutcome { Shown, NoText, NotConfigured, NotRunning, Busy, TranslatorUnavailable, Failed }

/// <summary>"Ekranı çevir"in sonucu; <see cref="Cleared"/>: OBS overlay'deki çeviriler kaldırıldı ya da süren iş iptal edildi.</summary>
public enum ScreenOutcome { Shown, NoText, Cleared, NotRunning, TranslatorUnavailable, Failed }
