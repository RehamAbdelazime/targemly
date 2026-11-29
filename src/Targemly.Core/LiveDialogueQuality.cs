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
