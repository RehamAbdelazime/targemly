// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Targemly.Translation;

/// <summary>
/// A translation is safe to reuse only for the same game and previous dialogue.
/// A hash keeps the persisted JSONL cache compact even for long subtitles.
/// Changing the prompt or these rules requires a new Version.
/// </summary>
internal static class ContextualCacheKey
{
    public const string Version = "egyptian-context-v4-verifiable-roles";

    public static string For(string source, string gameScope, IReadOnlyList<AiContextLine> previous,
                             string? promptRevision = null, string? speaker = null)
    {
        // Speaker labels must affect cache identity: "I'm ready" can be feminine
        // or masculine, while "You're ready" concerns the addressee, not speaker.
        // Append markers only when given, preserving legacy anonymous keys.
        var components = new List<string> { Version, Normalized(gameScope).ToUpperInvariant(), Normalized(source) };
        foreach (var line in previous)
        {
            components.Add(Normalized(line.Source));
            if (!string.IsNullOrWhiteSpace(line.Speaker))
                components.Add("previous-speaker:" + Normalized(line.Speaker));
        }
        if (!string.IsNullOrEmpty(promptRevision)) components.Add("prompt:" + promptRevision);
        if (!string.IsNullOrWhiteSpace(speaker)) components.Add("speaker:" + Normalized(speaker));
        var serialized = JsonSerializer.Serialize(components);
        return Version + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serialized)));
    }

    // Normalize harmless OCR whitespace noise, without discarding word case, punctuation or line layout.
    internal static string Normalized(string text)
    {
        text = text.Normalize(NormalizationForm.FormC).Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var builder = new StringBuilder(lines[i].Length);
            var previousSpace = false;
            foreach (var ch in lines[i])
            {
                if (ch is ' ' or '\t')
                {
                    if (!previousSpace) builder.Append(' ');
                    previousSpace = true;
                }
                else
                {
                    builder.Append(ch);
                    previousSpace = false;
                }
            }
            lines[i] = builder.ToString().Trim();
        }
        return string.Join("\n", lines).Trim();
    }
}
