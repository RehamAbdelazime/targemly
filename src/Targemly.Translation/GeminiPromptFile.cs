// SPDX-License-Identifier: AGPL-3.0-only
using System.Security.Cryptography;
using System.Text;

namespace Targemly.Translation;

/// <summary>
/// The user-editable Gemini instructions. The executable checks file metadata whenever
/// a translation starts, but only reads/hashes the file after a change. The previous
/// valid prompt is retained if a text editor temporarily locks or truncates the file.
/// Missing / invalid files fall back to the original built-in prompt.
/// </summary>
public static class GeminiPromptFile
{
    public const string RelativePath = "prompts/gemini-system.txt";
    public const int MaxCharacters = 32_768;
    private static readonly object Gate = new();

    public sealed record PromptSnapshot(string Text, string CacheRevision);

    public static PromptSnapshot Default { get; } = new(AiRequest.SystemPrompt, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AiRequest.SystemPrompt))));
    private static PromptSnapshot active = Default;
    private static string? knownPath;
    private static DateTime knownWriteTime;
    private static long knownLength = -1;
    public static string PathOnDisk => Path.Combine(AppContext.BaseDirectory, "prompts", "gemini-system.txt");

    public static PromptSnapshot Current()
    {
        var path = PathOnDisk;
        lock (Gate)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    knownPath = path;
                    knownLength = -1;
                    knownWriteTime = default;
                    return active = Default;
                }
                if (knownPath == path && knownWriteTime == info.LastWriteTimeUtc && knownLength == info.Length)
                    return active;
                // Update metadata only after a complete read: transient editor locks
                // will be retried on the next subtitle instead of losing the prompt.
                var next = Read(path);
                if (next is null) return active;
                knownPath = path;
                knownWriteTime = info.LastWriteTimeUtc;
                knownLength = info.Length;
                return active = next;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return active;
            }
        }
    }

    /// <summary>Read once from a path; null indicates an invalid/unfinished edit.</summary>
    internal static PromptSnapshot? Read(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 128 * 1024) return null;
            var content = File.ReadAllText(path, new UTF8Encoding(false, true)).Trim().Replace("\r\n", "\n");
            if (content.Length is 0 or > MaxCharacters) return null;
            if (content == AiRequest.SystemPrompt) return Default;
            // Stable fingerprint makes old translations ineligible after prompt edits;
            // reverting to exactly the old text restores the existing cache entries.
            var revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
            return new PromptSnapshot(content, revision);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return null;
        }
    }
}
