// SPDX-License-Identifier: AGPL-3.0-only
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Targemly.Core;
using Targemly.Translation;

namespace Targemly.App.Services;

/// <summary>Offline, isolated stage benchmarks. No game capture, OBS server,
/// settings writes, history, cloud fallback or source stabilization.</summary>
internal static class StageBenchmark
{
    private sealed record Fixture(string Id, string Image, string Expected, string Color,
        double MediaSeconds, string Notes, string? TranslationSource, string? Context);
    private sealed record Manifest(int Version, string SourceSha256, int[] Crop, Fixture[] Cases);
    private sealed record OcrResult(string Id, string Color, string Reader, string Expected, string? Actual,
        int ExpectedCharacters, int? Edits, bool Missing, bool FalsePositive, double Ms, string? Error);
    private sealed record NanoResult(string Id, string Source, string? Context, string Notes, string? Actual,
        double Ms, string? Error);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static async void Run(Application app, string mode, string input, string output)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        int exit = 1;
        try
        {
            var path = Path.GetFullPath(input);
            var target = Path.GetFullPath(output);
            if (File.Exists(target)) throw new IOException("Output already exists; choose a new report path.");
            var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(path)) ??
                throw new InvalidDataException("Missing benchmark manifest.");
            if (manifest.Version != 1 || manifest.Cases is not { Length: > 0 } ||
                manifest.Cases.Any(c => string.IsNullOrWhiteSpace(c.Id) || c.Expected is null) ||
                manifest.Cases.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != manifest.Cases.Length)
                throw new InvalidDataException("Invalid benchmark manifest.");
            var metadata = new {
                assembly = typeof(StageBenchmark).Assembly.GetName().Version?.ToString(),
                executableSha256 = Hash(Environment.ProcessPath!),
                manifestSha256 = Hash(path), sourceSha256 = manifest.SourceSha256, crop = manifest.Crop,
                os = Environment.OSVersion.ToString(), processors = Environment.ProcessorCount,
                dictionaryAvailable = SubtitlePipeline.ExtraWordCheck is not null,
                utc = DateTimeOffset.UtcNow
            };
            object report;
            if (mode == "--benchmark-ocr")
            {
                var results = await Task.Run(() => ReadImages(manifest, Path.GetDirectoryName(path)!));
                var summary = results.GroupBy(r => new { r.Reader, r.Color }).Select(g =>
                {
                    var text = g.Where(r => r.ExpectedCharacters > 0).ToArray();
                    int total = text.Sum(r => r.ExpectedCharacters);
                    bool valid = text.All(r => r.Edits is not null);
                    return new {
                        g.Key.Reader, g.Key.Color, samples = g.Count(),
                        errors = g.Count(r => r.Error is not null), missing = g.Count(r => r.Missing),
                        falsePositives = g.Count(r => r.FalsePositive),
                        exactMatches = g.Count(r => r.Edits == 0),
                        characterErrorRate = total > 0 && valid ? (double?)text.Sum(r => r.Edits!.Value) / total : null
                    };
                }).ToArray();
                report = new { mode, metadata, summary, results };
                exit = results.Any(r => r.Error is not null) ? 1 : 0;
            }
            else
            {
                if (!NanoAssets.IsInstalled) throw new InvalidOperationException("Nano assets not installed.");
                var runtimeHash = Hash(NanoAssets.Executable);
                using var runtime = new NanoRuntime(NanoAssets.Executable, NanoAssets.Model, NanoAssets.Device(), NanoAssets.BaselineSha256);
                await runtime.PrepareAsync();
                // Exclude startup and one explicit warm-up from case timings.
                await runtime.TranslateAsync(NanoPrompt.Build("Hello."), CancellationToken.None);
                var results = new List<NanoResult>();
                foreach (var fixture in manifest.Cases)
                {
                    var source = fixture.TranslationSource ?? fixture.Expected;
                    if (string.IsNullOrWhiteSpace(source)) continue;
                    // Test without context and with explicitly specified context
                    // independently; no inferred or previously accepted outputs.
                    foreach (var context in string.IsNullOrWhiteSpace(fixture.Context)
                        ? new string?[] { null } : new string?[] { null, fixture.Context })
                    {
                        var started = Stopwatch.GetTimestamp();
                        string? actual = null, error = null;
                        try
                        {
                            actual = await runtime.TranslateAsync(NanoPrompt.Build(source,
                                context is null ? null : "Previous dialogue (context only; do not translate or repeat): " + context),
                                CancellationToken.None);
                        }
                        catch (Exception failure) { error = failure.GetType().Name; }
                        results.Add(new(fixture.Id, source, context, fixture.Notes, actual,
                            Stopwatch.GetElapsedTime(started).TotalMilliseconds, error));
                    }
                }
                report = new { mode, metadata, runtimeHash, modelSha256 = NanoAssets.BaselineSha256,
                    device = NanoAssets.Device(), prompt = NanoPrompt.Instruction,
                    semanticReviewRequired = true, results };
                exit = results.Any(r => r.Error is not null) ? 1 : 0;
            }
            // Never overwrite an existing report or fixture, even after a race.
            using var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
            await JsonSerializer.SerializeAsync(file, report, Json);
        }
        catch (Exception failure)
        {
            // Benchmark is headless; startup failures are not silently reported as a successful run.
            try { File.WriteAllText(output + ".error.txt", failure.GetType().Name + ": " + failure.Message); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            exit = 1;
        }
        app.Shutdown(exit);
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static Frame LoadImage(string directory, string path)
    {
        using var stream = File.OpenRead(Path.GetFullPath(Path.Combine(directory, path)));
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var converted = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
        var frame = Frame.Blank(converted.PixelWidth, converted.PixelHeight);
        converted.CopyPixels(frame.Pixels, frame.Stride, 0);
        // WinRT expects premultiplied BGRA; fixtures are opaque PNGs.
        return frame;
    }

    private static List<OcrResult> ReadImages(Manifest manifest, string directory)
    {
        var results = new List<OcrResult>();
        var services = new LiveServices { HistoryFile = null };
        var normal = WindowsOcrReader.Create("en") ?? throw new InvalidOperationException("English Windows OCR unavailable.");
        var color = WindowsOcrReader.Create("en") ?? throw new InvalidOperationException("English Windows OCR unavailable.");
        color.RecoverColoredSubtitles = true;
        var frames = manifest.Cases.Select(c => (Case: c, Image: LoadImage(directory, c.Image))).ToArray();
        var ppDirectory = Path.Combine(AppPaths.Models, "ppocr");
        using var direct = PpOcrReader.IsInstalled(ppDirectory)
            ? new PpOcrReader(ppDirectory, "en") { Score = SubtitlePipeline.ExtraReadingScore ?? OcrNoise.Score }
            : null;
        // Warm up each path on the same fixture, without counting this as a sample.
        normal.ReadLines(frames[0].Image, false);
        color.ReadLines(frames[0].Image, false);
        var warm = services.MakeSubtitleReader("en") ?? throw new InvalidOperationException("Subtitle reader unavailable.");
        warm.ReadLines(frames[0].Image, false);
        direct?.ReadLines(frames[0].Image, false);
        foreach (var (fixture, image) in frames)
        {
            var production = services.MakeSubtitleReader("en") ?? throw new InvalidOperationException("Subtitle reader unavailable.");
            if (production is HybridReader hybrid) hybrid.RequireFreshEvidence = true;
            var readers = new List<(string Name, ITextReader Reader)> {
                ("windows-legacy", normal), ("windows-color", color),
                (production is HybridReader ? "hybrid" : "production-windows-only", production) };
            if (direct is not null)
            {
                readers.Add(("ppocr-direct", direct));
                var trial = services.MakeSubtitleReader("en");
                if (trial is HybridReader recovery)
                {
                    recovery.RequireFreshEvidence = true;
                    recovery.ProbeIncompleteDialogue = true;
                    readers.Add(("hybrid-recovery-trial", recovery));
                }
            }
            foreach (var (name, reader) in readers)
            {
                var started = Stopwatch.GetTimestamp();
                string? actual = null, error = null;
                try { actual = reader.ReadLines(image, false).Text; }
                catch (Exception failure) { error = failure.GetType().Name; }
                double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                int chars = BenchmarkText.Normalize(fixture.Expected).Length;
                int? edits = actual is null ? null : BenchmarkText.EditDistance(fixture.Expected, actual);
                results.Add(new(fixture.Id, fixture.Color, name, fixture.Expected, actual, chars, edits,
                    chars > 0 && actual is not null && string.IsNullOrWhiteSpace(actual),
                    chars == 0 && !string.IsNullOrWhiteSpace(actual), ms, error));
            }
        }
        return results;
    }
}
