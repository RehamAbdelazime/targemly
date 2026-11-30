// SPDX-License-Identifier: AGPL-3.0-only
namespace Targemly.Core;

/// <summary>Character error rate input: collapse layout whitespace and case,
/// but preserve punctuation, contractions, digits and word boundaries.</summary>
public static class BenchmarkText
{
    public static string Normalize(string text) => string.Join(' ', text
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
    public static int EditDistance(string expected, string actual)
    {
        var a = Normalize(expected);
        var b = Normalize(actual);
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        var next = new int[b.Length + 1];
        for (int i = 1; i <= a.Length; i++)
        {
            next[0] = i;
            for (int j = 1; j <= b.Length; j++)
                next[j] = Math.Min(Math.Min(previous[j] + 1, next[j - 1] + 1),
                    previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (previous, next) = (next, previous);
        }
        return previous[b.Length];
    }
}
