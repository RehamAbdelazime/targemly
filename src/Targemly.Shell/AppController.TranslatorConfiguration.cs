// SPDX-License-Identifier: AGPL-3.0-only

using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Targemly.Core;



using Targemly.Translation;

namespace Targemly.Shell;

public sealed partial class AppController
{
    private ITextTranslator MakeTranslator(InferenceWorkKind kind = InferenceWorkKind.Manual)
    {
        if (NanoLocalEnabled)
            return services.MakeNanoLocalTranslator(kind) ?? new UnavailableTranslator(TranslatorStatus.EngineFailed);
        if (store.Load<string>(StoreKeys.GeminiKey) is { Length: > 0 } key &&
            services.MakeGeminiTranslator(key, null, settings.SourceLanguage, settings.TargetLanguage) is { } gemini)
            return gemini;
        // Never fall back straight to GTX when the Gemini key has not been configured.
        return new UnavailableTranslator(TranslatorStatus.EngineFailed);
    }

    /// <summary>Kayıtlı bir Google Gemini anahtarı var mı.</summary>
    public bool NanoLocalEnabled => settings.Engine == TranslationEngine.NanoLocal;
    public bool CanSelectEngine => services.SupportsNanoLocal;
    public bool SelectTranslationEngine(TranslationEngine engine)
    {
        if (!CanSelectEngine || isRunning || isStarting || engine is not (TranslationEngine.NanoLocal or TranslationEngine.Gemini)) return false;
        Settings = settings with { Engine = engine, TranslationEngineChosen = true };
        RefreshTranslatorStatus();
        return true;
    }
    public void RefreshNanoInstallation()
    {
        Changed(nameof(NanoLocalInstalled));
        if (NanoLocalEnabled && !isRunning && !isStarting) RefreshTranslatorStatus();
    }
    public bool NanoLocalInstalled => services.NanoLocalInstalled;
    public bool HasGeminiKey => store.Load<string>(StoreKeys.GeminiKey) is { Length: > 0 };

    /// <summary>Gemini anahtarını dener; geçerliyse kaydeder ve Gemini'yi aktif model yapar.</summary>
    public async Task<OnlineKeyCheck> SetGeminiKeyAsync(string key)
    {
        if (NanoLocalEnabled || isRunning || isStarting) return new OnlineKeyCheck(OnlineKeyState.ModelRejected);
        key = key.Trim();
        var check = await services.CheckGeminiKeyAsync(key);
        if (check.State is OnlineKeyState.Valid or OnlineKeyState.QuotaExceeded)
        {
            store.Save(StoreKeys.GeminiKey, key);
            Changed(nameof(HasGeminiKey));
            Settings = settings with { Engine = TranslationEngine.Gemini, TranslationEngineChosen = true, OnlineTranslation = true };
            if (isRunning) MakePipeline();
            RefreshTranslatorStatus();
        }
        return check;
    }

    public void RemoveGeminiKey()
    {
        store.Remove(StoreKeys.GeminiKey);
        Changed(nameof(HasGeminiKey));
        // Keep Gemini selected. Without its key, translation stops rather than silently using GTX.
        if (isRunning) MakePipeline();
        RefreshTranslatorStatus();
    }

    private void RefreshTranslatorStatus()
    {
        if (NanoLocalEnabled)
        {
            TranslatorStatus = NanoLocalInstalled ? TranslatorStatus.Ready : TranslatorStatus.NeedsDownload;
            return;
        }
        TranslatorStatus = settings.Engine == TranslationEngine.Gemini && !HasGeminiKey
            ? TranslatorStatus.EngineFailed : TranslatorStatus.Ready;
    }
}
