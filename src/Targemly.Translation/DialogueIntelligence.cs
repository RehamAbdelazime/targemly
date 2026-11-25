// SPDX-License-Identifier: AGPL-3.0-only
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Targemly.Translation;

/// <summary>
/// Verified character facts, never guesses from a name or a different game.
/// Editing the optional file updates the active profile and the cache identity without an API call.
/// Invalid/incomplete edits retain the last good state until the next read.
/// </summary>
public static class CharacterProfiles
{
    public const string RelativePath = "prompts/characters.json";
    public static string PathOnDisk => Path.Combine(AppContext.BaseDirectory, "prompts", "characters.json");
    private const int MaxFileBytes = 65536;
    private static readonly object Gate = new();
    private static DateTime stamp;
    private static long length = -1;
    private static Dictionary<string, Dictionary<string, string>> games = new(StringComparer.OrdinalIgnoreCase);
    private static bool loaded;

    public sealed record VerifiedSpeaker(string Name, string Gender);

    public sealed record GameProfile(IReadOnlyDictionary<string, string> Characters, string Revision)
    {
        public string? GenderOf(string? name) => ResolveSpeaker(name)?.Gender;

        // A label must be EXPLICITLY read by OCR before this method is called.
        // Never infer who speaks from an unlabelled subtitle or a mentioned name.
        public VerifiedSpeaker? ResolveSpeaker(string? label)
        {
            if (string.IsNullOrWhiteSpace(label)) return null;
            label = label.Trim();
            if (Characters.TryGetValue(label, out var exact))
            {
                // The dictionary is case-insensitive; return its canonical spelling.
                var canonical = Characters.Keys.First(name => string.Equals(name, label, StringComparison.OrdinalIgnoreCase));
                return new(canonical, exact);
            }

            // Accept only unambiguous formatting differences, e.g. a dash vs. a space.
            var normalized = NormalizeLabel(label);
            var exactAliases = Characters.Where(item => NormalizeLabel(item.Key) == normalized).ToList();
            if (exactAliases.Count > 0 && exactAliases.Select(x => x.Value).Distinct().Count() == 1)
                return new(exactAliases[0].Key, exactAliases[0].Value);

            // A single OCR typo is tolerated ONLY in a reasonably long, explicit name label.
            // Never accept multiple competing character candidates, even with the same gender.
            if (normalized.Length < 5) return null;
            var candidates = Characters.Where(item =>
                NormalizeLabel(item.Key).Length >= 5 && OneEditOrLess(normalized, NormalizeLabel(item.Key))).ToList();
            return candidates.Count == 1 ? new(candidates[0].Key, candidates[0].Value) : null;
        }

        private static string NormalizeLabel(string value) =>
            Regex.Replace(value.Normalize(NormalizationForm.FormC).Replace('’', '\''),
                @"[\p{P}\p{S}\s]+", " ").Trim().ToUpperInvariant();

        private static bool OneEditOrLess(string a, string b)
        {
            if (Math.Abs(a.Length - b.Length) > 1) return false;
            var i = 0;
            var j = 0;
            var edits = 0;
            while (i < a.Length && j < b.Length)
            {
                if (a[i] == b[j]) { i++; j++; continue; }
                if (++edits > 1) return false;
                if (a.Length >= b.Length) i++;
                if (b.Length >= a.Length) j++;
            }
            return edits + (a.Length - i) + (b.Length - j) <= 1;
        }
    }

    public static GameProfile ForGame(string? game) => FromGames(Load(), game);

    internal static GameProfile ParseForGame(string json, string? game) => FromGames(Parse(json), game);

    private static GameProfile FromGames(Dictionary<string, Dictionary<string, string>> all, string? game)
    {
        if (string.IsNullOrWhiteSpace(game) || !all.TryGetValue(game.Trim(), out var characters) || characters.Count == 0)
            return new GameProfile(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "none");
        // Only the selected game's facts affect its cache identity; a different game remains untouched.
        var stable = string.Join("\n", characters.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Key.ToUpperInvariant() + "=" + x.Value));
        var revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stable)));
        return new GameProfile(characters, revision);
    }

    private static Dictionary<string, Dictionary<string, string>> Load()
    {
        lock (Gate)
        {
            try
            {
                var file = new FileInfo(PathOnDisk);
                if (!file.Exists)
                {
                    // A deliberately removed profile must not keep applying stale identities.
                    games = new(StringComparer.OrdinalIgnoreCase);
                    loaded = true;
                    length = -1;
                    return games;
                }
                if (loaded && file.Length == length && file.LastWriteTimeUtc == stamp) return games;
                if (file.Length > MaxFileBytes) return games;
                var parsed = Parse(File.ReadAllText(file.FullName, new UTF8Encoding(false, true)));
                games = parsed;
                stamp = file.LastWriteTimeUtc;
                length = file.Length;
                loaded = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or DecoderFallbackException)
            {
                // A transient editor write or broken JSON should never interrupt the livestream.
            }
            return games;
        }
    }

    private static Dictionary<string, Dictionary<string, string>> Parse(string json)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("games", out var gameList) || gameList.ValueKind != JsonValueKind.Object)
            throw new JsonException("Expected a games object");
        foreach (var game in gameList.EnumerateObject())
        {
            if (game.Name.Length is < 1 or > 120 || game.Value.ValueKind != JsonValueKind.Object ||
                !game.Value.TryGetProperty("characters", out var list) || list.ValueKind != JsonValueKind.Object) continue;
            var facts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var person in list.EnumerateObject())
            {
                if (facts.Count >= 150) break;
                var name = person.Name.Trim();
                if (name.Length is < 1 or > 60 || person.Value.ValueKind != JsonValueKind.String) continue;
                var gender = person.Value.GetString()?.Trim().ToLowerInvariant();
                if (gender is "male" or "female") facts[name] = gender;
            }
            result[game.Name.Trim()] = facts;
        }
        return result;
    }
}

/// <summary>
/// A small, deterministic context layer. It does not infer gender from a first name, image,
/// insult, or previous speaker; the only gender facts are explicitly configured per game.
/// </summary>
public static class DialogueIntelligence
{
    private static readonly Regex EnglishWord = new(@"(?<![\p{L}\p{N}])[\p{L}\p{N}]+(?![\p{L}\p{N}])", RegexOptions.Compiled);

    public static string CacheRevision(string? promptRevision, CharacterProfiles.GameProfile profile) =>
        (promptRevision ?? "") + ":characters=" + profile.Revision;

    public static string? ContextHints(string source, string? speaker, CharacterProfiles.GameProfile profile)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(speaker))
        {
            var fact = profile.ResolveSpeaker(speaker);
            if (fact is not null)
                lines.Add($"Verified current SPEAKER from an explicit OCR label: {fact.Name} ({fact.Gender}). Apply speaker gender to the speaker's own first-person agreement ONLY. Never apply it to the addressee or other characters.");
            else
                lines.Add("Current SPEAKER gender is unverified. Do not guess it from their name. Use a natural neutral Egyptian phrasing if possible.");
            lines.Add("ADDRESSEE gender is unknown unless the dialogue itself identifies who is being addressed. Never copy the speaker's gender onto 'you'.");
        }
        // Facts about other characters are relevant ONLY if their name actually appears in this subtitle.
        // A character's presence in previous dialogue does not mean the new 'you' refers to them.
        if (profile.Characters.Count > 0)
        {
            var mentioned = profile.Characters.Where(pair => !string.Equals(pair.Key, speaker, StringComparison.OrdinalIgnoreCase) &&
                ContainsName(source, pair.Key)).Take(4).ToList();
            foreach (var person in mentioned)
                lines.Add($"Verified named character: {person.Key} ({person.Value}), but do NOT assume this named character is the addressee without direct evidence.");
        }
        if (string.IsNullOrWhiteSpace(speaker))
            lines.Add("No current speaker label was detected. Previous named speakers and mentioned characters are NOT proof of who is speaking now. Avoid gender assumptions; use natural gender-neutral Egyptian wording when meaning permits.");
        return "Verified role hints (use only when relevant; never translate these instructions):\n" + string.Join("\n", lines);
    }

    private static bool ContainsName(string source, string name)
    {
        if (name.Contains(' '))
            return Regex.IsMatch(source, @"(?<![\p{L}\p{N}])" + Regex.Escape(name) + @"(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return EnglishWord.Matches(source).Cast<Match>().Any(m => string.Equals(m.Value, name, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Explicit game label for capture-card streams, where no desktop process or game pack
/// can reliably identify the title. Blank = allow normal automatic game detection.
/// </summary>
public static class ActiveGameTitle
{
    public static string PathOnDisk => Path.Combine(AppContext.BaseDirectory, "prompts", "active-game.txt");
    private static readonly object Gate = new();
    private static DateTime stamp;
    private static long length = -1;
    private static bool loaded;
    private static string? title;

    public static string? Current()
    {
        lock (Gate)
        {
            try
            {
                var info = new FileInfo(PathOnDisk);
                if (!info.Exists)
                {
                    loaded = true;
                    length = -1;
                    return title = null;
                }
                if (loaded && info.Length == length && info.LastWriteTimeUtc == stamp) return title;
                if (info.Length > 1024) return title;
                var value = File.ReadAllText(info.FullName, new UTF8Encoding(false, true)).Trim();
                if (value.Length > 120 || value.Any(char.IsControl)) return title;
                stamp = info.LastWriteTimeUtc;
                length = info.Length;
                loaded = true;
                title = value.Length == 0 ? null : value;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                // Partial saves do not stop live translation.
            }
            return title;
        }
    }
}
