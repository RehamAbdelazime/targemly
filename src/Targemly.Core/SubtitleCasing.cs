// SPDX-License-Identifier: AGPL-3.0-only

namespace Targemly.Core;

public static class SubtitleCasing
{
    /// <summary>
    /// Kaynak normal yazılmışken çevirmenin bütünüyle büyük harfle döndürdüğü çeviri ("No..." → "HAYIR...") normal
    /// yazıma çevrilir: küçük harf, ilk harf büyük. Kaynak da büyük harfle yazılmışsa (bağırma, başlık) dokunulmaz.
    /// </summary>
    public static string FixShouting(string source, string translation)
    {
        var sourceLetters = source.Where(char.IsLetter).ToList();
        var letters = translation.Where(char.IsLetter).ToList();
        if (letters.Count < 3 || !letters.All(char.IsUpper) || sourceLetters.Count == 0 || sourceLetters.All(char.IsUpper)) return translation;
        var lower = translation.ToLowerInvariant();
        var first = lower.IndexOf(lower.First(char.IsLetter));
        return lower[..first] + char.ToUpperInvariant(lower[first]) + lower[(first + 1)..];
    }
}
