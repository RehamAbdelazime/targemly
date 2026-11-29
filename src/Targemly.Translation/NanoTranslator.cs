// SPDX-License-Identifier: AGPL-3.0-only
using System.Text.Json;
using System.Text.RegularExpressions;
using Targemly.Core;

namespace Targemly.Translation;

public static class NanoPrompt
{
    public const string Instruction = "ترجم النص المطلوب كله للمصري الطبيعي من غير حذف أو إضافة. حافظ على مين عمل الفعل ومين وقع عليه الفعل، والمعنى والنفي والضمائر والزمن. السياق للفهم فقط، لا تترجمه ولا تخترع تفاصيل منه. راعي نوع المتكلم لو معروف وخفف الشتيمة التقيلة. اكتب الترجمة وحدها.";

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
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
            throw new TranslatorException(TranslatorStatus.EngineFailed);
        var choice = choices[0];
        if (choice.ValueKind != JsonValueKind.Object ||
            !choice.TryGetProperty("finish_reason", out var finish) || finish.ValueKind != JsonValueKind.String ||
            finish.GetString() != "stop" ||
            !choice.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
            !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
            throw new TranslatorException(TranslatorStatus.EngineFailed);
        var result = content.GetString()?.Trim() ?? "";
        if (result.Length == 0 || !Regex.IsMatch(result, "[\u0600-\u06ff]") ||
            result.Contains("<|") || result.Contains("<ifm|") || result.Contains("</ifm|") ||
            result.Contains("<think>") || result.Contains("</think>"))
            throw new TranslatorException(TranslatorStatus.EngineFailed);
        return StreamSafeArabic.Soften(result);
    }
}

/// <summary>Independent accepted dialogue context per pipeline/zone; one shared native runtime.</summary>
public sealed class NanoTranslator(NanoRuntime runtime, Func<string?> currentGame, InferenceWorkKind kind = InferenceWorkKind.Manual) : ISpeakerAwareTranslator, IDeferredDialogueTranslator
{
    private readonly object gate = new();
    private readonly Queue<(string Text, long At)> previous = new();
    private const long ContextLifetimeMs = 8000;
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
            var now = Environment.TickCount64;
            while (previous.TryPeek(out var old) && now - old.At > ContextLifetimeMs) previous.Dequeue();
            // Do not send an identical/revised copy of the target as dialogue context.
            var normalized = TextMatch.Normalize(text);
            var relevant = previous.Select(p => p.Text).Where(p =>
            {
                var prior = TextMatch.Normalize(p);
                return prior.Length > 0 && normalized.Length > 0 && prior != normalized &&
                    !normalized.StartsWith(prior, StringComparison.Ordinal) && !prior.StartsWith(normalized, StringComparison.Ordinal);
            }).TakeLast(1).ToArray();
            context = relevant.Length == 0 ? null : "Previous dialogue (context only; do not translate or repeat): " + relevant[0];
        }
        // An unlabeled subtitle has no verified speaker. Avoid file metadata,
        // profile sorting and SHA256 work on the usual speakerless path.
        var gender = string.IsNullOrWhiteSpace(speaker) ? null : CharacterProfiles.ForGame(game).GenderOf(speaker);
        return runtime.TranslateAsync(NanoPrompt.Build(text, context, gender), cancellationToken, kind);
    }

    public void EnableDisplayedOnlyContext() { }

    public void ResetDialogueContext()
    {
        lock (gate)
        {
            previous.Clear();
            lastGame = null;
        }
    }

    public void CommitAcceptedDialogue(string text, string translation, string? speaker)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (gate)
        {
            ResetForGame(currentGame());
            // Context is optional and bounded, and contains source only, not guessed Arabic gender.
            if (text.Length > 180) { previous.Clear(); return; }
            var clean = text.Trim();
            if (previous.Count > 0 && previous.Last().Text == clean) return;
            previous.Enqueue((clean, Environment.TickCount64));
            while (previous.Count > 2) previous.Dequeue();
        }
    }
}
