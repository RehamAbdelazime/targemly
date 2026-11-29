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
    /// <summary>
    /// 1, 2 ya da 3 numaralı ek bölgeyi şimdi bir kez okuyup çevirir; sonuç ayardaki yere (TV, bilgisayar ya da ikisi) gider
    /// (görev paneli gibi yazılar için). Çeviri sürmüyorsa, bölge kapalıysa ya da önceki istek bitmediyse hiçbir şey yapılmaz.
    /// </summary>
    public async Task<ExtraRegionOutcome> TranslateExtraRegionAsync(int slot)
    {
        if (settings.ExtraRegion(slot) is not { } region) return ExtraRegionOutcome.NotConfigured;
        if (lastFrame is not { } frame) return ExtraRegionOutcome.NotRunning;
        var target = settings.ExtraTarget(slot);
        return (await RunRegionAsync(frame, region, target != ResultTarget.Pc, target != ResultTarget.Overlay)).Outcome;
    }

    /// <summary>
    /// Serbest alan (Num 5): verilen karedeki alanı bir kez okuyup çevirir. Sonuç, ayardaki hedefe göre TV'ye de gönderilir;
    /// bilgisayarda gösterilmek üzere her durumda döner (serbest alan penceresi kendisi gösterir).
    /// </summary>
    public Task<(ExtraRegionOutcome Outcome, RegionTranslation.Result? Result)> TranslateAreaAsync(Frame frame, CropRegion region) =>
        RunRegionAsync(frame, region, settings.FreeAreaTarget != ResultTarget.Pc, false);

    private async Task<(ExtraRegionOutcome Outcome, RegionTranslation.Result? Result)> RunRegionAsync(Frame frame, CropRegion region, bool toOverlay, bool toPcPopup)
    {
        if (!isRunning || activeReader is null || disposed) return (ExtraRegionOutcome.NotRunning, null);
        using var work = new CancellationTokenSource();
        int generation;
        lock (manualWorkGate)
        {
            if (regionWork is not null) return (ExtraRegionOutcome.Busy, null);
            regionWork = work;
            generation = manualGeneration;
        }
        try
        {
            RegionTranslation.Result? result;
            try
            {
                // HybridReader has mutable per-stream state and is not thread-safe.
                // Manual OCR gets its own reader; the heavyweight model remains shared.
                var reader = services.MakeSubtitleReader(settings.SourceLanguage);
                if (reader is null) return (ExtraRegionOutcome.NotRunning, null);
                result = await RegionTranslation.TranslateOnceAsync(frame, region, reader, MakeTranslator(), work.Token);
            }
            catch (OperationCanceledException) when (work.IsCancellationRequested)
            {
                return (ExtraRegionOutcome.NotRunning, null);
            }
            catch (TranslatorException error)
            {
                if (work.IsCancellationRequested) return (ExtraRegionOutcome.NotRunning, null);
                post(() => { if (IsManualGeneration(generation)) TranslatorStatus = error.Status; });
                return (ExtraRegionOutcome.TranslatorUnavailable, null);
            }
            catch
            {
                return (ExtraRegionOutcome.Failed, null);
            }
            lock (manualWorkGate)
            {
                if (work.IsCancellationRequested || !ReferenceEquals(regionWork, work) || disposed)
                    return (ExtraRegionOutcome.NotRunning, null);
                if (result is null)
                {
                    var message = text["No text found in this area."];
                    if (toOverlay)
                    {
                        server.SendStyle(settings.Style);
                        server.SendSubtitle(message, 2500, new TextBox(region.Left, region.Top, region.Right, region.Bottom));
                    }
                    if (toPcPopup) post(() => { if (IsManualGeneration(generation)) PcResultReady?.Invoke(message, 2500); });
                    return (ExtraRegionOutcome.NoText, null);
                }
                result = result with { Translation = PublicStreamTextGuard.Sanitize(result.Translation) };
                var milliseconds = RegionTranslation.DisplayMilliseconds(result.Translation);
                if (toOverlay)
                {
                    server.SendStyle(settings.Style);
                    server.SendSubtitle(result.Translation, milliseconds, result.Box, result.Structured);
                }
                post(() =>
                {
                    if (!IsManualGeneration(generation)) return;
                    LastSource = result.Source;
                    LastTranslation = result.Translation;
                    if (toPcPopup) PcResultReady?.Invoke(result.Translation, milliseconds);
                });
                return (ExtraRegionOutcome.Shown, result);
            }
        }
        finally
        {
            lock (manualWorkGate)
                if (ReferenceEquals(regionWork, work)) regionWork = null;
        }
    }

    /// <summary>
    /// Num 9: oyunun şu anki karesinin tamamını bir kez okur, her yazı grubunu ayrı çevirip TV'de kendi yerine koyar.
    /// Çeviriler hazırlandıkça TV'ye gider. Çeviri sürerken ya da çeviriler TV'deyken yeniden basmak onları kaldırır.
    /// </summary>
    public async Task<ScreenOutcome> TranslateScreenAsync()
    {
        if (!isRunning || activeReader is null || disposed || lastFrame is not { } frame) return ScreenOutcome.NotRunning;
        using var work = new CancellationTokenSource();
        int generation;
        lock (manualWorkGate)
        {
            if (screenWork is { } running)
            {
                screenWork = null;
                running.Cancel();
                HideScreen();
                return ScreenOutcome.Cleared;
            }
            if (DateTime.UtcNow < screenShownUntil)
            {
                HideScreen();
                return ScreenOutcome.Cleared;
            }
            screenWork = work;
            generation = manualGeneration;
            server.SendStyle(settings.Style);
            server.SendSubtitle(text["Translating the screen…"], 2500);
        }
        bool IsCurrent() => !disposed && ReferenceEquals(screenWork, work) && !work.IsCancellationRequested;
        try
        {
            var reader = services.MakeSubtitleReader(settings.SourceLanguage);
            if (reader is null) return ScreenOutcome.NotRunning;
            var translator = MakeTranslator();
            var items = await ScreenTranslation.TranslateAsync(frame, reader, translator, shown =>
            {
                lock (manualWorkGate)
                {
                    if (!IsCurrent()) return;
                    var duration = ScreenTranslation.DisplayMilliseconds(shown);
                    server.SendScreen(shown, duration);
                    screenShownUntil = DateTime.UtcNow.AddMilliseconds(duration);
                }
            }, work.Token);
            lock (manualWorkGate)
            {
                if (!IsCurrent()) return ScreenOutcome.Cleared;
                server.Clear();
                if (items.Count == 0)
                {
                    server.SendSubtitle(text["No text found on the screen."], 2500);
                    return ScreenOutcome.NoText;
                }
                return ScreenOutcome.Shown;
            }
        }
        catch (OperationCanceledException)
        {
            return ScreenOutcome.Cleared;
        }
        catch (TranslatorException error)
        {
            lock (manualWorkGate)
            {
                if (!IsCurrent()) return ScreenOutcome.Cleared;
                post(() => { if (IsManualGeneration(generation)) TranslatorStatus = error.Status; });
                ShowScreenFailure(error);
                return ScreenOutcome.TranslatorUnavailable;
            }
        }
        catch (Exception error)
        {
            lock (manualWorkGate)
            {
                if (!IsCurrent()) return ScreenOutcome.Cleared;
                SubtitleLog.Write("Screen translation failed: " + error.GetType().Name);
                ShowScreenFailure(error);
                return ScreenOutcome.Failed;
            }
        }
        finally
        {
            lock (manualWorkGate)
                if (ReferenceEquals(screenWork, work)) screenWork = null;
        }
    }

    private bool IsManualGeneration(int generation)
    {
        lock (manualWorkGate) return !disposed && manualGeneration == generation;
    }

    private void InvalidateManualWork()
    {
        lock (manualWorkGate)
        {
            manualGeneration++;
            var hadScreen = screenWork is not null || DateTime.UtcNow < screenShownUntil;
            screenWork?.Cancel();
            screenWork = null;
            regionWork?.Cancel();
            regionWork = null;
            screenShownUntil = default;
            if (hadScreen) server.ClearScreen();
        }
    }

    /// <summary>Ekran çevrilemedi: nedeni TV'de birkaç saniye görünür, sessizce kaybolmaz (CouchSubs 26edd77).</summary>
    private void ShowScreenFailure(Exception error)
    {
        server.Clear();
        var reason = (error as TranslatorException)?.Status switch
        {
            TranslatorStatus.NeedsDownload => "ücretsiz çeviri modeli henüz inmedi.",
            TranslatorStatus.EngineFailed => "ücretsiz çeviri başlatılamadı.",
            _ => "bir sorun oldu, yeniden dene.",
        };
        server.SendSubtitle($"Ekran çevrilemedi: {reason}", 6000);
    }

    private void HideScreen()
    {
        screenShownUntil = default;
        server.ClearScreen();
        server.Clear();
    }
}
