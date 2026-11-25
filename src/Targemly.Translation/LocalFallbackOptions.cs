// SPDX-License-Identifier: AGPL-3.0-only
using System.Text.Json;
using Targemly.Core;

namespace Targemly.Translation;

/// <summary>
/// Optional low-cost local Egyptian fallback; disabled until an Ollama model is installed.
/// Reading errors never prevent Gemini from starting. Change takes effect on next app start.
/// </summary>
public sealed record LocalFallbackOptions
{
    public bool Enabled { get; init; } = false;
    public string Model { get; init; } = "qwen3:4b-instruct";
    public string Endpoint { get; init; } = LocalAiServer.OllamaUrl;
    public int TimeoutMs { get; init; } = 3000;
    // Default off: GTX routinely returns MSA/literal translations during livestreams.
    // Experienced users may opt in by setting allowGtx=true explicitly.
    public bool AllowGtx { get; init; } = false;

    public static string PathOnDisk => Path.Combine(AppContext.BaseDirectory, "prompts", "local-fallback.json");

    public static LocalFallbackOptions Load(string? path = null)
    {
        try
        {
            path ??= PathOnDisk;
            var file = new FileInfo(path);
            if (!file.Exists || file.Length is < 2 or > 8192) return new();
            var settings = JsonSerializer.Deserialize<LocalFallbackOptions>(File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (settings is null) return new();
            // A local fallback must never send game subtitles to a third-party host
            // disguised as a local server.
            var server = LocalAiServer.Create(settings.Endpoint, settings.Model);
            if (server is null || server.BaseUrl.Host is not ("localhost" or "127.0.0.1" or "::1"))
                return new LocalFallbackOptions { AllowGtx = settings.AllowGtx };
            return settings with
            {
                Model = settings.Model.Trim(),
                Endpoint = server.BaseUrl.AbsoluteUri.TrimEnd('/'),
                TimeoutMs = Math.Clamp(settings.TimeoutMs, 1000, 8000)
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                      or ArgumentException or NotSupportedException)
        {
            return new();
        }
    }
}
