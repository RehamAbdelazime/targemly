// SPDX-License-Identifier: AGPL-3.0-only

namespace Targemly.Core;

/// <summary>
/// Conservative rescue for visible dialogue damaged by one or two OCR words.
/// Never translates screen furniture just because a string has letters: the
/// line still needs conversational punctuation and at least two recognized
/// ordinary words. No network or model calls are made here.
/// </summary>
public static class LiveDialogueQuality
{
    /// <summary>Reject fragmented glyph sequences, not legitimate unknown
    /// names or single-word interjections. Do not let punctuation alone certify
    /// an unreadable input as a sentence.</summary>
    public static bool IsSeverelyCorrupt(string text, Func<string, bool>? isWord = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(token => token.Trim('.', ',', '!', '?', '…', ':', ';', '"', '\'', '“', '”', '‘', '’', '(', ')', '[', ']'))
            .Where(token => token.Length > 0).ToArray();
        if (words.Length == 0) return true;
        int letterWords = words.Count(word => word.Any(char.IsLetter));
        int fragments = words.Count(word => word.Length == 1 && char.IsLetter(word[0]) &&
            !word.Equals("I", StringComparison.OrdinalIgnoreCase) && !word.Equals("a", StringComparison.OrdinalIgnoreCase));
        if (fragments >= 2 && fragments * 2 >= letterWords) return true;
        if (words.Length >= 2 && letterWords == 0) return true;
        if (words.Length >= 3 && words[0].All(char.IsDigit) && fragments > 0 &&
            !words.Any(word => word.Count(char.IsLetter) >= 3 && (isWord?.Invoke(word) ?? word.All(char.IsLetter)))) return true;
        if (words.Length == 1 && isWord is not null && words[0].Length >= 3 &&
            !words[0].All(char.IsUpper) && !isWord(words[0]) &&
            !SubtitleStabilizer.IsKnownShortSpeech(text)) return true;
        return OcrNoise.LooksGarbled(text) && !IsRecoverable(text, isWord, allowUnpunctuated: true);
    }

    public static bool IsRecoverable(string text, Func<string, bool>? isWord, bool allowUnpunctuated = false)
    {
        if (isWord is null || string.IsNullOrWhiteSpace(text)) return false;
        var value = text.Trim();
        if (value.Length < 9 || value.Length > 350) return false;
        if (!allowUnpunctuated && !(SubtitleStabilizer.EndsSentence(value) || value.EndsWith(",", StringComparison.Ordinal))) return false;
        var tokens = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length is < 3 or > 50) return false;
        var words = tokens.Select(token => token.Trim('"', '\'', '.', ',', ';', ':', '!', '?', '…', '“', '”', '(', ')', '’'))
            .Where(token => token.Any(char.IsLetter)).ToArray();
        if (words.Length < 3) return false;
        var recognized = words.Count(word =>
            word.Length == 1 && (word.Equals("I", StringComparison.OrdinalIgnoreCase) ||
                                 word.Equals("a", StringComparison.OrdinalIgnoreCase)) ||
            isWord(word) ||
            (word.Contains('\'') && word.Split('\'').Any(part => part.Length > 1 && isWord(part))));
        // 3 real English words in a 6-word caption are enough to rescue an OCR
        // mistake; 1 word among 6 gibberish tokens is not.
        return recognized >= 2 && recognized * 2 >= words.Length;
    }
}
