// SPDX-License-Identifier: AGPL-3.0-only



namespace Targemly.Core;

/// <summary>Bir satırı oyun dilinden hedef dile çevirir (cihaz üstünde).</summary>
public enum InferenceWorkKind { Initialization, LiveDialogue, Manual, LiveZone }

public interface ITextTranslator
{
    Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>
    /// Çevirmen <see cref="Prefetch"/> destekliyor mu. Destekleyen (ör. çevrimiçi) çevirmende okuma hattı satırı ilk
    /// karede çevirmeye başlar; temiz okunmayan satırı TV'ye ancak sonraki kare doğrulayınca gönderir: altyazı
    /// belirirken okunan bozuk ilk kare ekrana hiç çıkmaz, bekleme de çeviri süresine gizlenir.
    /// </summary>
    bool Prefetches => false;

    /// <summary>Satırın çevirisini arka planda başlatır; aynı metin için sonraki <see cref="TranslateAsync"/> onu bekler.</summary>
    void Prefetch(string text) { }

    /// <summary>
    /// <see cref="TranslateAllAsync"/> bütün metinleri tek istekte çevirir (yapay zekâ); öyleyse "ekranı çevir" parça
    /// parça istek göndermez.
    /// </summary>
    bool TranslatesTogether => false;

    /// <summary>
    /// Birbirinden bağımsız metinleri ("ekranı çevir"deki menü satırları, görev yazıları) aynı sırada çevirir.
    /// Varsayılan: sırayla tek tek.
    /// </summary>
    async Task<IReadOnlyList<string>> TranslateAllAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken = default)
    {
        var result = new List<string>(texts.Count);
        foreach (var text in texts) result.Add(await TranslateAsync(text, cancellationToken).ConfigureAwait(false));
        return result;
    }
}

/// <summary>
/// Optional translation contract: a speaker label is context, not a translatable word.
/// The default ITextTranslator contract remains unchanged for all other engines.
/// </summary>
public interface ISpeakerAwareTranslator : ITextTranslator
{
    Task<string> TranslateWithSpeakerAsync(string text, string? speaker, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional protocol for translators whose dialogue context must only contain
/// subtitles the live pipeline has actually accepted and shown.
/// </summary>
public interface IDeferredDialogueTranslator
{
    void EnableDisplayedOnlyContext();
    void CommitAcceptedDialogue(string text, string translation, string? speaker);
    void ResetDialogueContext() { }
}

/// <summary>Live subtitle wrapper receives this only after the pipeline displayed its result.</summary>
public interface IAcceptedSubtitleContext
{
    void CommitAcceptedSubtitle(string source, string translation);
    void ResetAcceptedContext() { }
}

public enum TranslatorStatus
{
    Ready,
    /// <summary>Çeviri modeli henüz indirilmedi.</summary>
    NeedsDownload,
    /// <summary>Bu dil çifti desteklenmiyor.</summary>
    Unsupported,
    /// <summary>
    /// Model kurulu ama cihaz üstü çeviri motoru bu bilgisayarda açılamadı (ör. ONNX Runtime'ın yerel DLL'i
    /// yüklenemedi). Kullanıcı çevrimiçi bir motor seçebilir; oyun paketleri çalışmayı sürdürür.
    /// </summary>
    EngineFailed,
}

/// <summary>Kullanıcının düzeltebileceği çeviri hatası (model eksik, dil desteklenmiyor, motor açılamadı).</summary>
public sealed class TranslatorException(TranslatorStatus status, Exception? innerException = null)
    : Exception($"Translator not available: {status}", innerException)
{
    public TranslatorStatus Status { get; } = status;
}

/// <summary>
/// Çevrimiçi çeviri anahtarı (DeepL ya da yapay zekâ hizmeti) denendiğinde ne çıktı. <c>ModelRejected</c>: hizmet model
/// adını kabul etmedi (yalnız yapay zekâ hizmetlerinde).
/// </summary>
public enum OnlineKeyState { Valid, Invalid, QuotaExceeded, Unreachable, ModelRejected }

/// <param name="Used">Bu ay kullanılan karakter (geçerli anahtarda).</param>
/// <param name="Limit">Aylık sınır.</param>
public sealed record OnlineKeyCheck(OnlineKeyState State, long Used = 0, long Limit = 0);
