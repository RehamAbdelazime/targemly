// SPDX-License-Identifier: AGPL-3.0-only
using System.Text.Json;
using System.Text.RegularExpressions;
using Targemly.Core;

namespace Targemly.Translation;

public static class NanoPrompt
{
    public const string Instruction = "ترجم الجملة بس للمصري الطبيعي حسب السياق. حافظ على المعنى والضمائر والزمن، وراعي نوع المتكلم لو معروف. خفف الشتيمة التقيلة. اكتب الترجمة وحدها.";

    public static string Build(string source, string? context = null, string? verifiedGender = null)
    {
        var parts = new List<string> { Instruction };
        if (!string.IsNullOrWhiteSpace(context)) parts.Add("السياق: " + context.Trim());
        if (verifiedGender is "male" or "female") parts.Add("نوع المتكلم المؤكد: " + (verifiedGender == "male" ? "راجل" : "ست"));
        parts.Add("الجملة المطلوب ترجمتها: " + source.Trim());
        return string.Join("\n\n", parts);
    }

    public static string ExpectedTemplate(string prompt) =>
        "<|begin_of_text|><|ifm|im_start|>user\n" + prompt + "<|ifm|im_end|><|ifm|im_start|>assistant\n<ifm|think_faster>\n";

    public static string ReadAnswer(string json)
    {
        using var document = JsonDocument.Parse(json);
        var choice = document.RootElement.GetProperty("choices")[0];
        if (choice.GetProperty("finish_reason").GetString() != "stop")
            throw new TranslatorException(TranslatorStatus.EngineFailed);
        var result = choice.GetProperty("message").GetProperty("content").GetString()?.Trim() ?? "";
        if (result.Length == 0 || !Regex.IsMatch(result, "[\u0600-\u06ff]") ||
            result.Contains("<|") || result.Contains("<ifm|") || result.Contains("</ifm|") ||
            result.Contains("<think>") || result.Contains("</think>"))
            throw new TranslatorException(TranslatorStatus.EngineFailed);
        return StreamSafeArabic.Soften(result);
    }
}

/// <summary>Independent accepted dialogue context per pipeline/zone; one shared native runtime.</summary>
public sealed class NanoTranslator(NanoRuntime runtime, Func<string?> currentGame) : ISpeakerAwareTranslator, IDeferredDialogueTranslator
{
    private readonly object gate = new();
    private readonly Queue<string> previous = new();
    private string? lastGame;

    private void ResetForGame(string? game)
    {
        if (!string.Equals(lastGame, game, StringComparison.OrdinalIgnoreCase))
        {
            previous.Clear();
            lastGame = game;
        }
    }

    public Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default) =>
        TranslateWithSpeakerAsync(text, null, cancellationToken);

    public Task<string> TranslateWithSpeakerAsync(string text, string? speaker, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return Task.FromResult("");
        // Do not silently truncate source dialogue. The 512-token runtime rejects overlong input.
        string? context;
        var game = currentGame();
        lock (gate)
        {
            ResetForGame(game);
            context = previous.Count == 0 ? null : "Previous dialogue (context only): " + string.Join(" / ", previous);
        }
        var gender = CharacterProfiles.ForGame(game).GenderOf(speaker);
        return runtime.TranslateAsync(NanoPrompt.Build(text, context, gender), cancellationToken);
    }

    public void EnableDisplayedOnlyContext() { }

    public void CommitAcceptedDialogue(string text, string translation, string? speaker)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (gate)
        {
            ResetForGame(currentGame());
            // Context is optional and bounded, and contains source only, not guessed Arabic gender.
            if (text.Length > 180) { previous.Clear(); return; }
            previous.Enqueue(text.Trim());
            while (previous.Count > 2) previous.Dequeue();
        }
    }
}
