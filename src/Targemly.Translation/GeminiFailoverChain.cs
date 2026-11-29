// SPDX-License-Identifier: AGPL-3.0-only

using Targemly.Core;

namespace Targemly.Translation;

/// <summary>
/// Production chain: context-scoped cache -> Gemini Flash-Lite -> Gemini Flash -> optional local Ollama -> optional Google GTX.
/// Every Gemini model owns an independent request budget, cooldown and cache namespace;
/// the GTX output is never stored in either Gemini cache.
/// </summary>
public static class GeminiFailoverChain
{
    public static readonly TimeSpan PrimaryLineTimeout = TimeSpan.FromMilliseconds(2500);
    public static readonly TimeSpan BackupLineTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan GtxTotalTimeout = TimeSpan.FromSeconds(3);
    // A local model is tried only on Gemini failure; never competes with OBS/GPU
    // while Gemini and the caches are responding normally.
    public static readonly TimeSpan PrimaryScreenTimeout = TimeSpan.FromSeconds(18);
    public static readonly TimeSpan BackupScreenTimeout = TimeSpan.FromSeconds(18);

    // Reused HTTP connections; using two clients lets each model have its own deadline.
    private static readonly Lazy<HttpClient> PrimaryClient = new(() => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = PrimaryLineTimeout });
    private static readonly Lazy<HttpClient> BackupClient = new(() => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = BackupLineTimeout });
    private static readonly Lazy<HttpClient> PrimaryScreenClient = new(() => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = PrimaryScreenTimeout });
    private static readonly Lazy<HttpClient> BackupScreenClient = new(() => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = BackupScreenTimeout });

    public static AiTranslator Create(string key, string cacheDirectory, string sourceLanguage, string targetLanguage,
                                      Func<string?>? game = null, bool allowLegacyFallbacks = true) =>
        CreateCore(key, cacheDirectory, sourceLanguage, targetLanguage, game,
            PrimaryClient.Value, BackupClient.Value, PrimaryScreenClient.Value, BackupScreenClient.Value,
            localOptions: allowLegacyFallbacks ? LocalFallbackOptions.Load() : new LocalFallbackOptions());

    // Injected transports are for deterministic unit tests; no real network calls needed.
    internal static AiTranslator CreateCore(string key, string cacheDirectory, string sourceLanguage, string targetLanguage,
        Func<string?>? game, HttpClient primaryHttp, HttpClient backupHttp,
        HttpClient primaryScreenHttp, HttpClient backupScreenHttp,
        ITextTranslator? lastResort = null, Func<AiModel, TranslationCache>? cacheFactory = null,
        RequestBudget? primaryBudget = null, RequestBudget? backupBudget = null,
        LocalFallbackOptions? localOptions = null, HttpClient? localHttp = null)
    {
        var first = AiProvider.Gemini.DefaultModel();
        var second = AiProvider.Gemini.Models().FirstOrDefault(m => m.Id != first.Id);
        TranslationCache CacheFor(AiModel model) => cacheFactory?.Invoke(model) ??
            TranslationCache.Shared(cacheDirectory,
                $"{AiTranslator.CacheKeyVersion}-{AiProvider.Gemini.EngineId(model.Id)}", sourceLanguage, targetLanguage);

        // In tests, the injected last-resort translator wins. In production,
        // local is opt-in and GTX may be disabled to avoid MSA/mixed dialects.
        var options = localOptions ?? new LocalFallbackOptions();
        ITextTranslator? fallback = lastResort ?? (options.AllowGtx
            ? new GoogleGtxTranslator(sourceLanguage, targetLanguage, GtxTotalTimeout) : null);
        if (options.Enabled && LocalAiServer.Create(options.Endpoint, options.Model) is { } server)
        {
            var localTransport = localHttp ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMilliseconds(options.TimeoutMs) };
            var localBatchTransport = localHttp ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(12) };
            // No local result is ever stored under a Gemini cache namespace.
            var localCache = TranslationCache.Shared(cacheDirectory,
                $"{AiTranslator.CacheKeyVersion}-{server.EngineId}", sourceLanguage, targetLanguage);
            fallback = new AiTranslator(AiProvider.Local, "", options.Model, fallback,
                http: localTransport, screenHttp: localBatchTransport,
                cache: localCache, game: game, server: server);
        }
        if (second is not null)
        {
            fallback = new AiTranslator(AiProvider.Gemini, key, second.Id, fallback,
                http: backupHttp, screenHttp: backupScreenHttp, cache: CacheFor(second),
                budget: backupBudget, game: game);
        }

        return new AiTranslator(AiProvider.Gemini, key, first.Id, fallback,
            http: primaryHttp, screenHttp: primaryScreenHttp, cache: CacheFor(first),
            budget: primaryBudget, game: game);
    }
}
