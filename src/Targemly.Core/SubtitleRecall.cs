// SPDX-License-Identifier: AGPL-3.0-only
namespace Targemly.Core;

/// <summary>Session-local subtitle recall, not a persistent translation cache.
/// Access is serialized by the owning pipeline gate.</summary>
internal sealed class SubtitleRecall(int capacity, int rereadWithinMs)
{
    internal readonly record struct Entry(int Number, string Source, string? Translation);
    private readonly List<Entry> pairs = [];
    private readonly Dictionary<string, long> shownAt = [];

    public Entry? Find(string source)
    {
        int index = pairs.FindLastIndex(pair => pair.Source == source);
        return index < 0 ? null : pairs[index];
    }

    public bool WasRecentlyShown(string normalizedBare, long now, Func<string, string?> withoutSpeaker) =>
        shownAt.Any(entry => now - entry.Value < rereadWithinMs &&
            withoutSpeaker(entry.Key) is { } spoken && TextMatch.Normalize(spoken) == normalizedBare);

    public void Remember(int number, string source, string? translation, long now)
    {
        shownAt[source] = now;
        foreach (var old in shownAt.Where(entry => now - entry.Value > rereadWithinMs * 3L).Select(entry => entry.Key).ToList())
            shownAt.Remove(old);
        pairs.RemoveAll(pair => pair.Source == source);
        pairs.Add(new Entry(number, source, translation));
        if (pairs.Count > capacity) pairs.RemoveAt(0);
    }

    public void Clear()
    {
        pairs.Clear();
        shownAt.Clear();
    }
}
