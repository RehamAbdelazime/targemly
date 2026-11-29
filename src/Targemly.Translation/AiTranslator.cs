// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Targemly.Core;


namespace Targemly.Translation;

/// <summary>A previously displayed subtitle line, provided as context for translation.</summary>
public sealed record AiContextLine(string Source, string? Translation = null, string? Speaker = null);

/// <summary>Yapay zekâ hizmeti çeviremedi; yalnız durum taşır, anahtar ve hizmetin yanıt metni hiçbir yere yazılmaz.</summary>
public sealed class AiException(OnlineKeyState state) : Exception($"AI translation failed: {state}")
{
    public OnlineKeyState State { get; } = state;
}

/// <summary>
/// Builds translation requests and parses model replies. Each batch is a JSON array,
/// allowing subtitles to be cached individually without changing the order of lines.
/// </summary>
public static class AiRequest
{
    /// <summary>Bir altyazı satırına yeten çıktı sınırı; düşünen modellere de pay bırakır.</summary>
    public const int MaxOutputTokens = 512;
    /// <summary>"Ekranı çevir"in tek isteğinde çıktı sınırı: ekrandaki bütün yazılar birlikte döner.</summary>
    public const int ScreenOutputTokens = 8192;

    // A safe fallback only. All editable translation policy lives in prompts/gemini-system.txt.
    // No fixed dialogue translations, named-character heuristics or phrase replacements.
    public const string SystemPrompt =
        "Translate English game subtitles into concise, natural spoken Egyptian Arabic. " +
        "Respect meaning, tone and grammatical person, number and time. " +
        "Track speaker, addressee and third parties as independent roles. " +
        "Only use gender supplied by explicit verified role evidence; an unlabelled subtitle has unknown speaker gender. " +
        "Use a natural gender-neutral Egyptian rephrase when evidence is insufficient, without changing who did what. " +
        "Avoid graphic sexual language and harsh profanity for a public livestream while preserving meaning. " +
        "Return only Arabic text in the requested JSON array, in order, no explanation, choices, analysis or diacritics.";

    public const string MandatoryPublicStreamSafety =
        "\nNON-NEGOTIABLE PUBLIC LIVESTREAM RULE: avoid graphic sexual language and harsh insults. " +
        "Paraphrase naturally without changing meaning, grammatical person, number, speaker or addressee. " +
        "Do not infer genders from names or past dialogue; only verified role evidence counts. " +
        "Never invent plot details, and do not output an explicit translation for a named character by default.";

    private static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Kullanıcı iletisi: önceki satırlar (yalnız bağlam) ve çevrilecek cümleler.</summary>
    public static string UserMessage(IReadOnlyList<string> sentences, IReadOnlyList<AiContextLine> context, string? game = null, string? speaker = null, string? roleHints = null)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(game)) parts.Add($"Game: {game}");
        // Separate speaker identity from the addressee: an insult does not imply gender.
        if (!string.IsNullOrWhiteSpace(speaker)) parts.Add($"Current speaker (NOT necessarily the person addressed): {speaker.Trim()}");
        if (context.Count > 0)
        {
            var lines = new List<string> { "Previous subtitles, for context only (do not translate them again):" };
            foreach (var line in context)
            {
                if (!string.IsNullOrWhiteSpace(line.Speaker)) lines.Add($"Speaker: {line.Speaker}");
                lines.Add($"English: {line.Source}");
                // Do not feed an older Arabic translation back as grammatical truth:
                // old cache/history can contain incorrect speaker gender.
            }
            parts.Add(string.Join("\n", lines));
        }
        if (!string.IsNullOrWhiteSpace(roleHints)) parts.Add(roleHints);
        var list = new JsonArray([.. sentences.Select(s => (JsonNode?)JsonValue.Create(s))]).ToJsonString(Compact);
        parts.Add($"Translate each string in this JSON array into natural Egyptian Arabic. Reply with only a JSON array of {sentences.Count} " +
                  $"Arabic strings in the same order.\n{list}");
        return string.Join("\n\n", parts);
    }

    /// <summary>Yerel modelin sıcaklığı: çeviri tutarlı olsun, yine de doğal kalsın.</summary>
    public const double LocalTemperature = 0.2;

    /// <summary>Hizmete giden HTTP isteği. <paramref name="server"/>: yerel modelin sunucusu (verilmezse Ollama'nın varsayılan adresi).</summary>
    public static HttpRequestMessage Build(AiProvider provider, string key, AiModel model, IReadOnlyList<string> sentences,
                                           IReadOnlyList<AiContextLine> context, string? game = null, LocalAiServer? server = null,
                                           int maxOutputTokens = MaxOutputTokens, string? systemPrompt = null, string? speaker = null, string? roleHints = null)
    {
        key = key.Trim();
        var user = UserMessage(sentences, context, game, speaker, roleHints);
        HttpRequestMessage request;
        JsonObject body;
        switch (provider)
        {
            case AiProvider.Gemini:
                // https://ai.google.dev/api/generate-content (aistudio.google.com/api-reference/generate-content):
                // POST /v1beta/models/{model}:generateContent, anahtar "x-goog-api-key" başlığında.
                // Gemini 3.6 Flash ve sonrası temperature'ı yok sayıyor; düşünme düzeyi listedeki modelle gelir.
                request = new HttpRequestMessage(HttpMethod.Post,
                    $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model.Id)}:generateContent");
                request.Headers.Add("x-goog-api-key", key);
                body = new JsonObject
                {
                    ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = (systemPrompt ?? GeminiPromptFile.Current().Text) + MandatoryPublicStreamSafety }) },
                    ["contents"] = new JsonArray(new JsonObject
                    {
                        ["role"] = "user",
                        ["parts"] = new JsonArray(new JsonObject { ["text"] = user }),
                    }),
                    ["generationConfig"] = new JsonObject { ["maxOutputTokens"] = maxOutputTokens },
                };
                if (model.Thinking is { } level) body["generationConfig"]!["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = level };
                break;
            case AiProvider.OpenAi:
                // https://platform.openai.com/docs/api-reference/chat/create (developers.openai.com/api/reference):
                // POST /v1/chat/completions, "Authorization: Bearer"; "developer" iletisi yönergedir.
                request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions");
                request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
                body = new JsonObject
                {
                    ["model"] = model.Id,
                    ["messages"] = new JsonArray(
                        new JsonObject { ["role"] = "developer", ["content"] = SystemPrompt + MandatoryPublicStreamSafety },
                        new JsonObject { ["role"] = "user", ["content"] = user }),
                    ["max_completion_tokens"] = maxOutputTokens,
                };
                if (model.Effort is { } effort) body["reasoning_effort"] = effort;
                break;
            case AiProvider.Local:
                // Ollama ve LM Studio'nun OpenAI uyumlu Chat Completions'ı: POST {adres}/chat/completions. Yalnız iki
                // sunucunun da tanıdığı alanlar gider ("developer" rolü, reasoning_effort, max_completion_tokens gitmez).
                // Anahtar isteğe bağlıdır; boşsa Authorization başlığı hiç eklenmez.
                var local = server ?? LocalAiServer.Create(LocalAiServer.OllamaUrl, model.Id)!;
                request = new HttpRequestMessage(HttpMethod.Post, local.ChatUrl);
                if (key.Length > 0) request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
                body = new JsonObject
                {
                    ["model"] = model.Id,
                    ["messages"] = new JsonArray(
                        new JsonObject { ["role"] = "system", ["content"] = (systemPrompt ?? GeminiPromptFile.Current().Text) + MandatoryPublicStreamSafety },
                        new JsonObject { ["role"] = "user", ["content"] = user }),
                    ["temperature"] = LocalTemperature,
                    ["max_tokens"] = maxOutputTokens,
                    ["stream"] = false,
                };
                break;
            default:
                // https://docs.anthropic.com/en/api/messages (platform.claude.com/docs/en/api/messages): POST /v1/messages,
                // "x-api-key" ve "anthropic-version". Yeni modellerde temperature gönderilmez; effort ve düşünme listedeki
                // modelle gelir (platform.claude.com/docs/en/build-with-claude/effort).
                request = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
                request.Headers.Add("x-api-key", key);
                request.Headers.Add("anthropic-version", "2023-06-01");
                body = new JsonObject
                {
                    ["model"] = model.Id,
                    ["max_tokens"] = maxOutputTokens,
                    ["system"] = SystemPrompt + MandatoryPublicStreamSafety,
                    ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = user }),
                };
                if (model.Effort is { } claudeEffort) body["output_config"] = new JsonObject { ["effort"] = claudeEffort };
                if (model.Thinking is { } thinking) body["thinking"] = new JsonObject { ["type"] = thinking };
                break;
        }
        request.Content = new StringContent(body.ToJsonString(Compact), Encoding.UTF8, "application/json");
        return request;
    }

    /// <summary>Yanıttaki düz metin (düşünme bölümleri atlanır).</summary>
    public static string Text(AiProvider provider, string json)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException) { throw new AiException(OnlineKeyState.Unreachable); }
        string? text = null;
        try
        {
            switch (provider)
            {
                case AiProvider.Gemini:
                    // candidates[0].content.parts[].text; "thought": true olan parçalar düşünmedir.
                    var parts = root?["candidates"]?.AsArray().FirstOrDefault()?["content"]?["parts"]?.AsArray();
                    text = parts is null ? null : string.Concat(parts
                        .Where(p => p?["thought"]?.GetValueKind() is not JsonValueKind.True)
                        .Select(p => p?["text"]?.GetValue<string>() ?? ""));
                    break;
                case AiProvider.OpenAi or AiProvider.Local:
                    text = root?["choices"]?.AsArray().FirstOrDefault()?["message"]?["content"]?.GetValue<string>();
                    break;
                default:
                    var blocks = root?["content"]?.AsArray();
                    text = blocks is null ? null : string.Concat(blocks
                        .Where(b => b?["type"]?.GetValue<string>() == "text")
                        .Select(b => b?["text"]?.GetValue<string>() ?? ""));
                    break;
            }
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException)
        {
            throw new AiException(OnlineKeyState.Unreachable);
        }
        if (string.IsNullOrWhiteSpace(text)) throw new AiException(OnlineKeyState.Unreachable);
        return text;
    }

    /// <summary>Yanıttaki JSON dizisi; tek cümlede model diziyi unutup düz metin dönerse o metin alınır.</summary>
    public static string[] Translations(string text, int count)
    {
        var trimmed = text.Trim();
        // Düşünen yerel modeller (ör. Qwen3, DeepSeek-R1) yanıtın başına <think>…</think> koyar; yalnız sonrası alınır.
        var thought = trimmed.LastIndexOf("</think>", StringComparison.Ordinal);
        if (thought >= 0) trimmed = trimmed[(thought + "</think>".Length)..].Trim();
        // ```json … ``` çitini at.
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
            trimmed = string.Join("\n", trimmed.Split('\n').Skip(1).Where(l => !l.StartsWith("```", StringComparison.Ordinal))).Trim();
        int start = trimmed.IndexOf('['), end = trimmed.LastIndexOf(']');
        if (start >= 0 && end > start)
        {
            try
            {
                if (JsonNode.Parse(trimmed[start..(end + 1)]) is JsonArray array && array.All(n => n?.GetValueKind() == JsonValueKind.String))
                {
                    if (array.Count != count) throw new AiException(OnlineKeyState.Unreachable);
                    return [.. array.Select(n => n!.GetValue<string>().Trim())];
                }
            }
            catch (JsonException) { /* dizi değil; düz metin olabilir */ }
        }
        if (UnquotedList(trimmed, count) is { } list) return list;
        if (count != 1) throw new AiException(OnlineKeyState.Unreachable);
        return [trimmed.Trim('"', '“', '”')];
    }

    /// <summary>
    /// Tırnaksız dizi: bazı yerel modeller JSON istense de <c>[Hareket etmemiz lazım.]</c> ya da
    /// <c>[Satır bir., Satır iki.]</c> döndürür. Yalnız bütün yanıt köşeli parantez içindeyse ve öğe sayısı tam tutuyorsa
    /// alınır; tutmazsa null (hat her zamanki geri dönüşe gider). Cümle içi virgülde yanlış bölmemek için sıra: satır sonu,
    /// cümle sonu işaretinden (. ! ? … ") sonra gelen virgül, en son düz virgül.
    /// </summary>
    internal static string[]? UnquotedList(string text, int count)
    {
        if (count < 1 || text.Length < 2 || !text.StartsWith('[') || !text.EndsWith(']')) return null;
        var inner = text[1..^1];
        IEnumerable<string[]> candidates = count == 1 ? [[inner]] :
        [
            [.. inner.Split('\n').Where(line => line.Trim().Length > 0)],
            SentenceSplit(inner),
            inner.Split(','),
        ];
        foreach (var parts in candidates)
        {
            var items = parts.Select(CleanItem).ToArray();
            if (items.Length == count && items.All(item => item.Length > 0)) return items;
        }
        return null;
    }

    private static string CleanItem(string item)
    {
        var value = item.Trim();
        if (value.EndsWith(',')) value = value[..^1];
        return value.Trim().Trim('"', '“', '”').Trim();
    }

    /// <summary>Cümle sonu işaretinden (. ! ? … " ”) hemen sonra gelen virgüllerden böler; işaret öğede kalır.</summary>
    private static string[] SentenceSplit(string text)
    {
        var parts = new List<string>();
        var start = 0;
        var last = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == ',' && last is '.' or '!' or '?' or '…' or '"' or '”')
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
            if (!char.IsWhiteSpace(c)) last = c;
        }
        parts.Add(text[start..]);
        return [.. parts];
    }

    /// <summary>Başarısız HTTP yanıtının anlamı. Gövde yalnız tanınan hata kodları için okunur, hiçbir yere yazılmaz.</summary>
    public static OnlineKeyState Failure(HttpStatusCode status, string body)
    {
        var message = body.ToLowerInvariant();
        return (int)status switch
        {
            401 or 403 => OnlineKeyState.Invalid,
            402 or 429 => OnlineKeyState.QuotaExceeded,
            400 when message.Contains("api_key_invalid") || message.Contains("api key not valid") => OnlineKeyState.Invalid,
            400 when message.Contains("credit balance") || message.Contains("insufficient_quota") => OnlineKeyState.QuotaExceeded,
            400 or 404 => OnlineKeyState.ModelRejected,
            _ => OnlineKeyState.Unreachable,
        };
    }

    /// <summary>
    /// 429 yalnız dakikalık sınırdan geldiyse onun ayrıntısı; gün sınırı, bakiye ya da tanınmayan 429 için null (bunlar
    /// <see cref="OnlineKeyState.QuotaExceeded"/> olarak kullanıcıya gösterilir). Gemini'nin hata gövdesinde error.details[]
    /// içinde google.rpc.QuotaFailure (violations[].quotaId, ör. "GenerateRequestsPerMinutePerProjectPerModel-FreeTier",
    /// quotaValue "15") ve google.rpc.RetryInfo (retryDelay "37s") bulunur.
    /// </summary>
    public static AiRateLimit? RateLimit(HttpStatusCode status, string body)
    {
        if ((int)status != 429) return null;
        JsonArray? details;
        try { details = JsonNode.Parse(body)?["error"]?["details"] as JsonArray; }
        catch (JsonException) { return null; }
        if (details is null) return null;
        try
        {
            var violations = details.SelectMany(d => d?["violations"] as IEnumerable<JsonNode?> ?? []).OfType<JsonNode>().ToList();
            var ids = violations.Select(v => v["quotaId"]?.GetValueKind() == JsonValueKind.String ? v["quotaId"]!.GetValue<string>() : null)
                .OfType<string>().ToList();
            // Günlük sınır doldu: dakikalık beklemeyle geçmez, kullanıcı bilmeli.
            if (ids.Any(id => id.Contains("PerDay", StringComparison.Ordinal)) || !ids.Any(id => id.Contains("PerMinute", StringComparison.Ordinal)))
                return null;
            TimeSpan? retry = null;
            var delay = details.Select(d => d?["retryDelay"]).FirstOrDefault(n => n?.GetValueKind() == JsonValueKind.String)?.GetValue<string>();
            if (delay is not null && double.TryParse(delay.TrimEnd('s'), System.Globalization.NumberStyles.Float,
                                                     System.Globalization.CultureInfo.InvariantCulture, out var seconds))
                retry = TimeSpan.FromSeconds(seconds);
            // İstek sınırı (token sınırı değil).
            int? perMinute = null;
            var requests = violations.FirstOrDefault(v => v["quotaId"]?.GetValueKind() == JsonValueKind.String
                                                          && v["quotaId"]!.GetValue<string>().Contains("Requests", StringComparison.Ordinal));
            var value = requests?["quotaValue"];
            if (value?.GetValueKind() == JsonValueKind.String && int.TryParse(value.GetValue<string>(), out var parsed) && parsed > 0) perMinute = parsed;
            else if (value?.GetValueKind() == JsonValueKind.Number && value.GetValue<int>() > 0) perMinute = value.GetValue<int>();
            return new AiRateLimit(retry, perMinute);
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>
/// Hizmetin bildirdiği dakikalık istek sınırı aşımı (429). Gün sınırından farklı olarak kısa sürer; kullanıcıya hata
/// gösterilmez, birkaç saniye o satırlar yerel çeviriyle çevrilir.
/// </summary>
/// <param name="RetryAfter">Hizmetin önerdiği bekleme ("retryDelay"); yoksa null.</param>
/// <param name="RequestsPerMinute">Hizmetin bildirdiği dakikalık istek sınırı ("quotaValue"); yoksa null.</param>
public sealed record AiRateLimit(TimeSpan? RetryAfter = null, int? RequestsPerMinute = null);

/// <summary>Hizmet dakikalık sınırın aşıldığını bildirdi; kullanıcıya hata olarak gösterilmez.</summary>
internal sealed class AiRateLimitedException(AiRateLimit limit) : Exception("AI translation rate limited")
{
    public AiRateLimit Limit { get; } = limit;
}

/// <summary>
/// İsteğe bağlı yapay zekâ çevirisi: kullanıcının kendi Gemini, OpenAI ya da Claude anahtarıyla (Mac'teki
/// AITranslationCore ile aynı). Altyazı cümle cümle, konuşmacı adları çevrilmeden gönderilir; son gösterilen 3 satır ve
/// çevirileri bağlam olarak eklenir. Hizmete ulaşılamazsa, kota biterse ya da zaman aşımı olursa o satır cihaz üstü
/// modelle çevrilir ve bir dakika hizmet denenmez. Yerel çeviriler bu motorun önbelleğine yazılmaz.
/// Bir altyazının çevrilmemiş bütün cümleleri tek istekte gider. Ücretsiz katmanın dakikalık sınırı için model listesindeki
/// <c>requestsPerMinute</c> kadar istek hakkı vardır; hak bitince o satır sessizce (hata göstermeden) yerel çeviriyle çevrilir.
/// </summary>
public sealed class AiTranslator : ISpeakerAwareTranslator, IOnlineTranslator, IDeferredDialogueTranslator
{
    /// <summary>Bağlama giden önceki satır sayısı.</summary>
    internal const int ContextLines = 3;
    /// <summary>Hata sonrası bu süre hizmet denenmez.</summary>
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);
    /// <summary>Dakikalık sınır aşılınca en çok bu kadar beklenir (hizmet bekleme önermezse de bu kadar).</summary>
    public static readonly TimeSpan RateLimitPause = TimeSpan.FromSeconds(20);
    /// <summary>Denemede çevrilen örnek satır.</summary>
    public const string Sample = "KRATOS: We go now. Stay close, boy.";

    /// <summary>Bulut hizmetinde beklenen en uzun süre.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    /// <summary>
    /// Yerel modelde beklenen en uzun süre: bilgisayardaki model buluttan yavaştır ve bir süre boşta kalınca belleğe
    /// yeniden yüklenir. Yine de sınırlıdır: çeviriler sırayla gider, bir satır bütün sırayı bekletmesin; ekrandan çoktan
    /// kalkmış satırın geç gelen çevirisini hat zaten göstermez.
    /// </summary>
    public static readonly TimeSpan LocalTimeout = TimeSpan.FromSeconds(15);
    /// <summary>"Bağlantıyı dene"de yerel model için beklenen süre: ilk istek modeli belleğe yükler, uzun sürebilir.</summary>
    public static readonly TimeSpan LocalTestTimeout = TimeSpan.FromSeconds(90);

    // Kısa zaman aşımı: altyazı birkaç saniye ekranda kalır, geç gelen çeviri işe yaramaz.
    private static readonly Lazy<HttpClient> SharedClient = new(() => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = AiTranslator.Timeout });
    private static readonly Lazy<HttpClient> LocalClient = new(() => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = LocalTimeout });
    private static readonly Lazy<HttpClient> LocalTestClient = new(() => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = LocalTestTimeout });

    /// <summary>Hizmete uygun zaman aşımıyla paylaşılan istemci.</summary>
    public static HttpClient ClientFor(AiProvider provider) => provider.IsLocal() ? LocalClient.Value : SharedClient.Value;

    /// <summary>"Ekranı çevir"de bulut hizmetinde beklenen en uzun süre: bütün ekranın çevirisi tek yanıtta gelir.</summary>
    public static readonly TimeSpan ScreenTimeout = TimeSpan.FromSeconds(30);
    /// <summary>Bir istekte giden en çok parça; kalabalık ekran birkaç isteğe bölünür.</summary>
    public const int ScreenBatch = 40;
    private static readonly Lazy<HttpClient> ScreenClient = new(() => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = ScreenTimeout });

    private readonly string _key;
    private readonly ITextTranslator? _fallback;
    private readonly HttpClient _http;
    /// <summary>"Ekranı çevir"in uzun yanıtlı tek isteği için daha uzun bekleyen istemci.</summary>
    private readonly HttpClient _screenHttp;
    private readonly TranslationCache _cache;
    private readonly TranslationCache _anonymousCache;
    public const string CacheKeyVersion = ContextualCacheKey.Version;
    private readonly RequestBudget? _budget;
    private readonly ConcurrentDictionary<string, byte> _names = new(StringComparer.Ordinal);
    private readonly List<AiContextLine> _recent = [];
    private bool _displayedOnlyContext;

    /// <summary>The live pipeline must opt in; direct API callers retain current behavior.</summary>
    public void EnableDisplayedOnlyContext()
    {
        _displayedOnlyContext = true;
        // The Gemini backup is a separate translator with its own recent-turn list.
        // It must obey the same acceptance lifecycle; otherwise a rejected fallback
        // result still pollutes the context of subsequent dialogue.
        if (_fallback is IDeferredDialogueTranslator deferred)
            deferred.EnableDisplayedOnlyContext();
    }

    /// <summary>Only accepted, current, displayed output may enter dialogue context.</summary>
    public void CommitAcceptedDialogue(string text, string translation, string? speaker)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(translation)) return;
        // On a game change, TranslateCoreAsync will reset the scope/revision.
        lock (_recent)
        {
            var index = _recent.FindLastIndex(line => line.Source == text && line.Speaker == speaker);
            if (index >= 0) _recent.RemoveAt(index);
            _recent.Add(new AiContextLine(text, translation, speaker));
            if (_recent.Count > ContextLines) _recent.RemoveAt(0);
        }
    }
    private readonly Func<string?>? _game;
    private readonly Func<string?, CharacterProfiles.GameProfile> _profileLookup;
    // Without a detected game, isolate ambiguous subtitles to this translator session.
    // Never accidentally reuse the same English phrase in a different unidentified game.
    private readonly string _anonymousGameScope = "session:" + Guid.NewGuid().ToString("N");
    private string? _recentScope;
    private string? _recentPromptRevision;
    private DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;
    private OnlineKeyState? _failure;

    /// <param name="model">Kayıtlı model kimliği; listede yoksa varsayılan model.</param>
    /// <param name="cache">Kalıcı önbellek; verilmezse yalnız bellekte tutulur.</param>
    /// <param name="budget">
    /// Dakikalık istek hakkı; null ise modelin uygulama genelindeki ortak hakkı (Google sınırı proje ve model başına sayar;
    /// çeviri hattı yeniden kurulsa da hak sıfırlanmaz). Modelin sınırı yoksa hak da yoktur.
    /// </param>
    /// <param name="server">Yerel modelin sunucusu (yalnız <see cref="AiProvider.Local"/>; verilmezse Ollama'nın varsayılan adresi).</param>
    /// <param name="http">Verilmezse hizmete uygun zaman aşımıyla paylaşılan istemci (yerel model daha uzun bekler).</param>
    /// <param name="game">
    /// Oynanan oyunun adı (ör. eşleşen oyun paketinin başlığı); her istekte sorulur, null ya da boşsa istemde oyun satırı olmaz.
    /// </param>
    public AiTranslator(AiProvider provider, string key, string? model, ITextTranslator? fallback, HttpClient? http = null,
                        TranslationCache? cache = null, RequestBudget? budget = null, LocalAiServer? server = null,
                        Func<string?>? game = null, HttpClient? screenHttp = null,
                        Func<string?, CharacterProfiles.GameProfile>? profileLookup = null)
    {
        _game = game;
        _profileLookup = profileLookup ?? CharacterProfiles.ForGame;
        Provider = provider;
        Model = provider.Model(model);
        Server = provider.IsLocal() ? server ?? LocalAiServer.Create(LocalAiServer.OllamaUrl, Model.Id) : null;
        _key = key.Trim();
        _fallback = fallback;
        _http = http ?? ClientFor(provider);
        _screenHttp = screenHttp ?? http ?? (provider.IsLocal() ? LocalTestClient.Value : ScreenClient.Value);
        _cache = cache ?? new TranslationCache(limit: TranslationCache.HybridMemoryLimit);
        _anonymousCache = new TranslationCache(limit: TranslationCache.HybridMemoryLimit, engine: _cache.Engine);
        _budget = budget ?? RequestBudget.Shared(provider, Model);
    }

    private string? CurrentGame() => ActiveGameTitle.Current() ?? _game?.Invoke();

    public AiProvider Provider { get; }
    public AiModel Model { get; }
    /// <summary>Yerel modelin sunucusu; bulut hizmetlerinde null.</summary>
    public LocalAiServer? Server { get; }

    /// <summary>Son hata; çeviri düzgün gidiyorsa null.</summary>
    public OnlineKeyState? LastError => _failure;

    /// <summary>Son satır dakikalık sınır yüzünden yerel çeviriyle çevrildi (hata sayılmaz, bildirilmez).</summary>
    public bool LastLineWasRateLimited { get; private set; }

    public event Action<OnlineKeyState?>? FailureChanged;

    public Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default) =>
        TranslateWithSpeakerAsync(text, null, cancellationToken);

    /// <summary>Receive the speaker separately so the model can choose first-person gender without translating the name.</summary>
    public Task<string> TranslateWithSpeakerAsync(string text, string? speaker, CancellationToken cancellationToken = default) =>
        TranslateCoreAsync(text, speaker, cancellationToken);

    private async Task<string> TranslateCoreAsync(string text, string? speaker, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        // The game and prior dialogue participate in the key: "heat" in a chase is not weather.
        var game = CurrentGame();
        var scope = string.IsNullOrWhiteSpace(game) ? _anonymousGameScope : "game:" + game.Trim().ToUpperInvariant();
        var activeCache = string.IsNullOrWhiteSpace(game) ? _anonymousCache : _cache;
        // Capture the prompt once: request and cache key must refer to the SAME version.
        var prompt = Provider is AiProvider.Gemini or AiProvider.Local ? GeminiPromptFile.Current() : null;
        var profile = _profileLookup(game);
        var promptRevision = DialogueIntelligence.CacheRevision(prompt?.CacheRevision, profile);
        // A character profile only resolves an EXPLICIT OCR speaker label.
        // This canonical label is used consistently for hints, conversation context
        // and the cache key (case and minor OCR glitches must not create new people).
        var verified = profile.ResolveSpeaker(speaker);
        speaker = verified?.Name ?? speaker;
        List<AiContextLine> context;
        lock (_recent)
        {
            if (_recentScope != scope || _recentPromptRevision != promptRevision)
            {
                _recent.Clear();
                _recentScope = scope;
                _recentPromptRevision = promptRevision;
            }
            context = [.. _recent];
            // The current OCR sentence cannot be its own context. A repeated
            // line is translated in the same explicit-speaker context.
            if (_recent.Count > 0 && _recent[^1].Source == text && _recent[^1].Speaker == speaker)
                context.RemoveAt(context.Count - 1);
        }
        // Add dialogue context only AFTER translation succeeds. A cancelled
        // OCR fragment must never become factual context for the next speaker.
        var roleHints = DialogueIntelligence.ContextHints(text, speaker, profile);
        // Live output must always be context-driven. Old verified packs and editorial
        // phrase lists remain on disk as user archives, but never override the model.
        // This is intentional: the same English text may need different role agreement.
        var wholeKey = ContextualCacheKey.For(text, scope, context, promptRevision, speaker);
        if (activeCache.TryGet(wholeKey, out var cached)) return Remember(cached, text, context, speaker);
        // A successful backup Gemini translation is still a quality Gemini result.
        // Read its separate cache BEFORE consuming another primary-model API call.
        if (TryGetBackupCache(text, context, promptRevision, out var backupCached, speaker)) return Remember(backupCached, text, context, speaker);
        if (DateTimeOffset.UtcNow < _pausedUntil) return Remember(await FallbackAsync(text, cancellationToken, speaker).ConfigureAwait(false), text, context, speaker);

        var pieces = SubtitleSegmenter.Split(text);
        foreach (var name in pieces.Select(SubtitleSegmenter.LabelName).OfType<string>())
            foreach (var word in name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 2))
                _names[word.ToLowerInvariant()] = 0;
        var names = _names.Keys.ToHashSet(StringComparer.Ordinal);
        // Reuse fragments only in the same game and dialogue; never a globally cached word.
        var pieceKeys = pieces.Select(p => ContextualCacheKey.For(p.Text, scope, context, promptRevision, speaker)).ToList();
        var translations = pieces.Select((p, i) => p.Translate && activeCache.TryGet(pieceKeys[i], out var known) ? known : null).ToList();
        var missing = Enumerable.Range(0, pieces.Count).Where(i => pieces[i].Translate && translations[i] is null).ToList();
        var sources = missing.Select(i => SubtitleSegmenter.NormalizeCase(pieces[i].Text, names)).ToList();
        // Dakikalık hak bittiyse istek gönderilmez; satır sessizce yerel çeviriyle çevrilir (hata değildir).
        LastLineWasRateLimited = sources.Count > 0 && _budget is { } budget && !budget.TryTake();
        if (LastLineWasRateLimited) return Remember(await FallbackAsync(text, cancellationToken, speaker).ConfigureAwait(false), text, context, speaker);

        string[] translated;
        try
        {
            translated = sources.Count == 0 ? [] : await RequestAsync(sources, context, game, prompt?.Text, cancellationToken, speaker, roleHints).ConfigureAwait(false);
            Report(null);
        }
        catch (AiRateLimitedException limited) when (!cancellationToken.IsCancellationRequested)
        {
            // Dakikalık sınır: kısa beklenir, ana ekranda uyarı çıkmaz; hizmet daha düşük sınır bildirdiyse ona inilir.
            if (limited.Limit.RequestsPerMinute is { } perMinute) _budget?.Lower(perMinute);
            var pause = limited.Limit.RetryAfter is { } retry && retry < RateLimitPause ? retry : RateLimitPause;
            if (pause < TimeSpan.FromSeconds(1)) pause = TimeSpan.FromSeconds(1);
            LastLineWasRateLimited = true;
            _pausedUntil = DateTimeOffset.UtcNow + pause;
            return Remember(await FallbackAsync(text, cancellationToken, speaker).ConfigureAwait(false), text, context, speaker);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or AiException
                                      && !cancellationToken.IsCancellationRequested)
        {
            Report(error is AiException ai ? ai.State : OnlineKeyState.Unreachable);
            _pausedUntil = DateTimeOffset.UtcNow + RetryAfter;
            return Remember(await FallbackAsync(text, cancellationToken, speaker).ConfigureAwait(false), text, context, speaker);
        }
        for (var i = 0; i < missing.Count; i++)
        {
            translations[missing[i]] = translated[i];
            activeCache.Store(pieceKeys[missing[i]], translated[i]);
        }

        var builder = new StringBuilder();
        for (var i = 0; i < pieces.Count; i++) builder.Append(translations[i] ?? pieces[i].Text);
        var result = builder.ToString();
        activeCache.Store(wholeKey, result);
        return Remember(result, text, context, speaker);
    }

    public bool TranslatesTogether => true;

    /// <summary>
    /// "Ekranı çevir": birbirinden bağımsız parçalar (menü satırı, görev yazısı...) tek istekte, aynı sırada çevrilir.
    /// Parça başına istek gitseydi kalabalık bir ekran Gemini'nin dakikalık hakkını (15) ilk saniyelerde bitirir, kalan
    /// parçalar yerel çeviriye düşerdi; yerel model kurulu değilse ekranın hiçbir yazısı çevrilmezdi. Bu tek istek
    /// kullanıcının tuşa basmasıyla gider: ortak hak o an bitmiş olsa da gönderilir (hakkı sayılır). Hata ya da dakikalık
    /// sınırda parçalar yerel çeviriyle çevrilir; o da yoksa hata yukarı çıkar ve ekranda gösterilir (Mac ile aynı).
    /// </summary>
    public async Task<IReadOnlyList<string>> TranslateAllAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(texts);
        var game = CurrentGame();
        var scope = string.IsNullOrWhiteSpace(game) ? _anonymousGameScope : "game:" + game.Trim().ToUpperInvariant();
        var activeCache = string.IsNullOrWhiteSpace(game) ? _anonymousCache : _cache;
        var prompt = Provider is AiProvider.Gemini or AiProvider.Local ? GeminiPromptFile.Current() : null;
        var profile = _profileLookup(game);
        var promptRevision = DialogueIntelligence.CacheRevision(prompt?.CacheRevision, profile);
        var cacheKeys = texts.Select(text => ContextualCacheKey.For(text, scope, [], promptRevision)).ToArray();
        // Screen translations also use dynamic model output or context-scoped cache,
        // never seeded phrasebooks or hardcoded source-to-target replacements.
        string?[] results = texts.Select((text, i) =>
            activeCache.TryGet(cacheKeys[i], out var known) ? known : null).ToArray();
        for (var i = 0; i < texts.Count; i++)
            if (results[i] is null && TryGetBackupCache(texts[i], [], promptRevision, out var backupCached)) results[i] = backupCached;
        var missing = Enumerable.Range(0, texts.Count).Where(i => results[i] is null).ToList();
        var failed = DateTimeOffset.UtcNow < _pausedUntil;
        for (var start = 0; start < missing.Count && !failed; start += ScreenBatch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = missing.Skip(start).Take(ScreenBatch).ToList();
            _budget?.TryTake();
            LastLineWasRateLimited = false;
            try
            {
                var sentences = chunk.Select(i => texts[i]).ToList();
                using var request = AiRequest.Build(Provider, _key, Model, sentences, [], game, Server, maxOutputTokens: AiRequest.ScreenOutputTokens, systemPrompt: prompt?.Text);
                using var response = await _screenHttp.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    if (AiRequest.RateLimit(response.StatusCode, body) is { } limit) throw new AiRateLimitedException(limit);
                    throw new AiException(AiRequest.Failure(response.StatusCode, body));
                }
                var translated = AiRequest.Translations(AiRequest.Text(Provider, body), sentences.Count);
                if (translated.Any(string.IsNullOrWhiteSpace)) throw new AiException(OnlineKeyState.Unreachable);
                Report(null);
                for (var i = 0; i < chunk.Count; i++)
                {
                    results[chunk[i]] = translated[i];
                    activeCache.Store(cacheKeys[chunk[i]], translated[i]);
                }
            }
            catch (AiRateLimitedException limited) when (!cancellationToken.IsCancellationRequested)
            {
                if (limited.Limit.RequestsPerMinute is { } perMinute) _budget?.Lower(perMinute);
                var pause = limited.Limit.RetryAfter is { } retry && retry < RateLimitPause ? retry : RateLimitPause;
                if (pause < TimeSpan.FromSeconds(1)) pause = TimeSpan.FromSeconds(1);
                LastLineWasRateLimited = true;
                _pausedUntil = DateTimeOffset.UtcNow + pause;
                failed = true;
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException or AiException
                                          && !cancellationToken.IsCancellationRequested)
            {
                Report(error is AiException ai ? ai.State : OnlineKeyState.Unreachable);
                _pausedUntil = DateTimeOffset.UtcNow + RetryAfter;
                failed = true;
            }
        }
        // Preserve the batch path for the backup Gemini model: do not turn one failed
        // screen request into dozens of individual API calls and exhaust its quota.
        var unresolved = Enumerable.Range(0, texts.Count).Where(i => results[i] is null).ToList();
        if (unresolved.Count > 0 && _fallback is { TranslatesTogether: true } batchFallback)
        {
            var backup = await batchFallback.TranslateAllAsync(
                unresolved.Select(i => texts[i]).ToList(), cancellationToken).ConfigureAwait(false);
            if (backup.Count != unresolved.Count) throw new TranslatorException(TranslatorStatus.EngineFailed);
            for (var i = 0; i < unresolved.Count; i++) results[unresolved[i]] = backup[i];
        }
        else
        {
            foreach (var index in unresolved)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results[index] = await FallbackAsync(texts[index], cancellationToken).ConfigureAwait(false);
            }
        }
        // Neither GTX nor any other lower-quality fallback is written to the Gemini cache.
        return [.. results.Select(result => StreamSafeArabic.Soften(result ?? ""))];
    }


    /// <summary>Gösterilen satırın çevirisi sonraki satırların bağlamına girer.</summary>
    private string Remember(string translation, string text, IReadOnlyList<AiContextLine>? context = null, string? speaker = null)
    {
        // No lexical rewrite of generated or cached Egyptian Arabic. The external
        // prompt supplies tone policy; hardcoded replacement previously corrupted
        // meaning, gender agreement and the preserved user history.
        translation = StreamSafeArabic.Soften(translation);
        if (!_displayedOnlyContext) CommitAcceptedDialogue(text, translation, speaker);
        return translation;
    }

    private void Report(OnlineKeyState? state)
    {
        if (_failure == state) return;
        _failure = state;
        FailureChanged?.Invoke(state);
    }

    private async Task<string> FallbackAsync(string text, CancellationToken cancellationToken, string? speaker = null)
    {
        if (_fallback is null)
            throw new TranslatorException(Provider == AiProvider.Gemini
                ? TranslatorStatus.EngineFailed : TranslatorStatus.NeedsDownload);

        // Keep the same preceding dialogue when failing over from one Gemini model
        // to another. A new translator instance otherwise only knows lines that it
        // previously translated, losing context after a primary-model failure.
        if (Provider == AiProvider.Gemini && _fallback is AiTranslator backup)
            backup.CopyRecentContextFrom(this);
        // Gemini backup receives the same speaker as primary; GTX remains the final fallback.
        if (_fallback is ISpeakerAwareTranslator aware)
            return await aware.TranslateWithSpeakerAsync(text, speaker, cancellationToken).ConfigureAwait(false);
        return await _fallback.TranslateAsync(text, cancellationToken).ConfigureAwait(false);
    }

    private bool TryGetBackupCache(string text, IReadOnlyList<AiContextLine> context, string? promptRevision, out string translation, string? speaker = null)
    {
        if (Provider == AiProvider.Gemini && _fallback is AiTranslator backup && backup.Provider == AiProvider.Gemini)
            return backup.TryGetCacheForContext(text, context, promptRevision, out translation, speaker);
        translation = string.Empty;
        return false;
    }

    private bool TryGetCacheForContext(string text, IReadOnlyList<AiContextLine> context, string? promptRevision, out string translation, string? speaker = null)
    {
        var game = CurrentGame();
        var scope = string.IsNullOrWhiteSpace(game) ? _anonymousGameScope : "game:" + game.Trim().ToUpperInvariant();
        var cache = string.IsNullOrWhiteSpace(game) ? _anonymousCache : _cache;
        return cache.TryGet(ContextualCacheKey.For(text, scope, context, promptRevision, speaker), out translation);
    }

    private void CopyRecentContextFrom(AiTranslator source)
    {
        List<AiContextLine> snapshot;
        lock (source._recent) snapshot = [.. source._recent];
        var game = CurrentGame();
        var scope = string.IsNullOrWhiteSpace(game) ? _anonymousGameScope : "game:" + game.Trim().ToUpperInvariant();
        lock (_recent)
        {
            _recentScope = scope;
            var prompt = Provider is AiProvider.Gemini or AiProvider.Local ? GeminiPromptFile.Current().CacheRevision : null;
            _recentPromptRevision = DialogueIntelligence.CacheRevision(prompt, _profileLookup(game));
            _recent.Clear();
            _recent.AddRange(snapshot);
        }
    }

    private async Task<string[]> RequestAsync(List<string> sentences, List<AiContextLine> context, string? game,
        string? systemPrompt, CancellationToken cancellationToken, string? speaker = null, string? roleHints = null)
    {
        using var request = AiRequest.Build(Provider, _key, Model, sentences, context, game, Server,
            systemPrompt: systemPrompt, speaker: speaker, roleHints: roleHints);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            if (AiRequest.RateLimit(response.StatusCode, body) is { } limit) throw new AiRateLimitedException(limit);
            throw new AiException(AiRequest.Failure(response.StatusCode, body));
        }
        var translated = AiRequest.Translations(AiRequest.Text(Provider, body), sentences.Count);
        if (translated.Any(string.IsNullOrWhiteSpace)) throw new AiException(OnlineKeyState.Unreachable);
        return translated;
    }

    /// <summary>
    /// Ayarlardaki "Dene" ve "Bağlantıyı dene": örnek satırı çevirir; çeviri ya da hatanın türü döner. Yerel modelde
    /// anahtar isteğe bağlıdır ve model belleğe yüklenirken uzun beklenir.
    /// </summary>
    public static async Task<AiTestResult> TestAsync(AiProvider provider, string key, string? model, HttpClient? http = null,
                                                     CancellationToken cancellationToken = default, LocalAiServer? server = null)
    {
        key = key.Trim();
        if (key.Length == 0 && !provider.IsLocal()) return new(OnlineKeyState.Invalid);
        http ??= provider.IsLocal() ? LocalTestClient.Value : SharedClient.Value;
        // Deneme tek istektir; çeviri hattının dakikalık hakkından yemez.
        var translator = new AiTranslator(provider, key, model, new FailingTranslator(), http, budget: new RequestBudget(int.MaxValue),
                                          server: server);
        try
        {
            return new(OnlineKeyState.Valid, await translator.TranslateAsync(Sample, cancellationToken).ConfigureAwait(false));
        }
        catch (FailedException)
        {
            // Dakikalık sınıra takıldıysa anahtar geçerlidir ama şu an sınırdadır.
            return new(translator.LastError ?? (translator.LastLineWasRateLimited ? OnlineKeyState.QuotaExceeded : OnlineKeyState.Unreachable));
        }
    }

    /// <summary>Denemede yerel çeviriye düşülmez; hata olduğu gibi gösterilir.</summary>
    private sealed class FailingTranslator : ITextTranslator
    {
        public Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default) => throw new FailedException();
    }

    private sealed class FailedException : Exception;
}
