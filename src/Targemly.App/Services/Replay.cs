// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Windows;
using Targemly.Core;

using Targemly.Shell;

namespace Targemly.App.Services;

/// <summary>
/// Geliştirme aracı: <c>Targemly.exe --replay video.mp4 --ffmpeg ffmpeg.exe --log günlük.log [--ss 60] [--t 300]</c>
/// bir oynanış videosunu görüntü kaynağı yerine kaynak olarak oynatır. Uygulamanın gerçek okuma hattı (otomatik altyazı
/// şeridi, okuyucular, temizlik, çeviri) pencere açılmadan çalışır; olanlar verilen altyazı günlüğüne yazılır. Okuma
/// hattı gerçek saatle çalıştığı için video gerçek hızında oynatılır. Kullanıcının ayarlarına, eşleştirme anahtarlarına
/// ve OBS ayarlarına dokunulmaz (ayarlar ve depo yalnız bellektedir).
/// </summary>
public static class Replay
{
    public sealed record Options(string Video, string Ffmpeg, string Log, double Start, double Length)
    {
        public static Options? Parse(string[] args)
        {
            if (args.Length == 0 || args[0] != "--replay" || args.Length < 2) return null;
            string Value(string name, string fallback)
            {
                var at = Array.IndexOf(args, name);
                return at >= 0 && at + 1 < args.Length ? args[at + 1] : fallback;
            }
            var number = System.Globalization.CultureInfo.InvariantCulture;
            return new Options(args[1], Value("--ffmpeg", "ffmpeg"), Value("--log", Path.ChangeExtension(args[1], ".replay.log")),
                double.Parse(Value("--ss", "0"), number), double.Parse(Value("--t", "0"), number));
        }
    }

    public static void Run(Application app, Options options)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        // A replay must never append diagnostic text to the input video or a
        // production subtitle history/log. Use a separate output location.
        var logPath = Path.GetFullPath(options.Log);
        if (string.Equals(logPath, Path.GetFullPath(options.Video), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(logPath, Path.GetFullPath(SubtitleLog.DefaultPath), StringComparison.OrdinalIgnoreCase) ||
            File.Exists(logPath) || File.Exists(logPath + ".1"))
        {
            app.Shutdown(2);
            return;
        }
        // Fingerprint the actual video, not its filename. A report cannot
        // accidentally compare traces from two different game recordings.
        string videoHash;
        try
        {
            using var video = File.OpenRead(options.Video);
            videoHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(video));
            using var reserved = new FileStream(logPath, FileMode.CreateNew, FileAccess.Write);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            app.Shutdown(2);
            return;
        }
        SubtitleLog.Enable(logPath, preserveReplayTrace: true);
        SubtitleLog.Write(FormattableString.Invariant($"replay start: engine=NanoLocal; sha256={videoHash}; start={options.Start:0.###}; length={options.Length:0.###}; clock={Environment.TickCount64}"));
        var session = new VideoStreamSession(options);
        LiveServices.ReplayStream = () => session;
        var controller = new AppController(new LiveServices { HistoryFile = null }, new MemoryStore(), new MemorySettings(), new NoSleepGuard(),
            Localizer.Current, action => app.Dispatcher.BeginInvoke(action)) { TraceLiveObservations = true };
        var settings = controller.Settings;
        SubtitleLog.Write($"replay settings: autoRegion={settings.AutoRegion}; region={settings.Region}; source={settings.SourceLanguage}; target={settings.TargetLanguage}; capture={settings.CapturePerformance}");
        var ended = false;
        async Task FinishAsync(int exitCode)
        {
            if (ended) return;
            ended = true;
            try
            {
                if (exitCode == 0)
                    await controller.WaitForReplayDrainAsync().WaitAsync(TimeSpan.FromMilliseconds(FrameGate.DefaultStuckAfterMs));
            }
            catch (TimeoutException)
            {
                SubtitleLog.Write("replay failed: drain watchdog expired");
                exitCode = 1;
            }
            finally
            {
                try { controller.Dispose(); }
                catch (Exception error)
                {
                    SubtitleLog.Write($"replay cleanup failed: {error.GetType().Name}");
                    exitCode = 1;
                }
                LiveServices.ReplayStream = null;
                SubtitleLog.Write($"replay end: exit={exitCode}; clock={Environment.TickCount64}");
                if (!SubtitleLog.TryFlush()) exitCode = 1;
                app.Shutdown(exitCode);
            }
        }
        session.Ended += () => app.Dispatcher.BeginInvoke(new Action(() => _ = FinishAsync(session.ExitCode)));
        _ = StartAsync(controller, FinishAsync);
    }

    private static async Task StartAsync(AppController controller, Func<int, Task> finish)
    {
        try
        {
            await controller.StartAsync();
            if (!controller.IsRunning || controller.OcrMissing || controller.TranslatorStatus != TranslatorStatus.Ready)
            {
                SubtitleLog.Write($"replay startup failed: running={controller.IsRunning}; OCR missing={controller.OcrMissing}; engine={controller.TranslatorStatus}");
                await finish(1);
                return;
            }
            SubtitleLog.Write($"replay: server http://127.0.0.1:{controller.ServerPort}");
        }
        catch (Exception error)
        {
            SubtitleLog.Write($"replay startup failed: {error.GetType().Name}");
            await finish(1);
        }
    }

    private sealed class MemoryStore : IAppStore
    {
        private readonly Dictionary<string, object?> values = [];
        public void Save<T>(string key, T value) => values[key] = value;
        public T? Load<T>(string key) => values.TryGetValue(key, out var value) && value is T typed ? typed : default;
        public void Remove(string key) => values.Remove(key);
    }

    private sealed class MemorySettings : ISettingsStore
    {
        // Altyazı görünümü (yerleşim, boy, zemin) kullanıcınınkiyle aynı olsun diye ayar dosyasından okunur; dosyaya
        // hiçbir şey yazılmaz.
        // Preserve crop, automatic-region mode and style. Isolate the main
        // subtitle path by disabling live zones in replay only; no saved changes.
        private UserSettings settings = new FileSettingsStore().Load() with
        {
            Engine = TranslationEngine.NanoLocal,
            TranslationEngineChosen = true,
            VideoSource = VideoSourceType.DesktopScreen,
            LiveZones = []
        };
        public UserSettings Load() => settings;
        public void Save(UserSettings value) => settings = value;
    }

    private sealed class NoSleepGuard : ISleepGuard
    {
        public void Begin() { }
        public void End() { }
    }

    /// <summary>Videoyu ffmpeg ile gerçek hızında çözüp kareleri (1920x1080, saniyede 15) akış gibi verir.</summary>
    private sealed class VideoStreamSession(Options options) : IStreamSession
    {
        private const int Width = 1920, Height = 1080, Fps = 15;
        public event Action<Frame>? FrameReceived;
        public event Action<SessionState>? StateChanged;
        public event Action? Ended;
        private Process? process;
        public int ExitCode { get; private set; } = 1;

        public void Start()
        {
            StateChanged?.Invoke(SessionState.Connecting);
            var number = System.Globalization.CultureInfo.InvariantCulture;
            var info = new ProcessStartInfo(options.Ffmpeg)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = false,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in new[] { "-v", "error", "-nostdin", "-re", "-ss", options.Start.ToString(number) })
                info.ArgumentList.Add(argument);
            if (options.Length > 0)
            {
                info.ArgumentList.Add("-t");
                info.ArgumentList.Add(options.Length.ToString(number));
            }
            foreach (var argument in new[]
                     {
                         "-i", options.Video, "-an", "-vf",
                         $"fps={Fps},scale={Width}:{Height}:force_original_aspect_ratio=decrease,pad={Width}:{Height}:(ow-iw)/2:(oh-ih)/2",
                         "-f", "rawvideo", "-pix_fmt", "bgra", "-",
                     })
                info.ArgumentList.Add(argument);
            process = Process.Start(info)!;
            new Thread(ReadLoop) { IsBackground = true, Name = "replay" }.Start();
        }

        private void ReadLoop()
        {
            try
            {
                var stream = process!.StandardOutput.BaseStream;
                var size = Width * Height * 4;
                var count = 0;
                while (true)
                {
                    var pixels = new byte[size];
                    var read = 0;
                    while (read < size)
                    {
                        var got = stream.Read(pixels, read, size - read);
                        if (got <= 0) break;
                        read += got;
                    }
                    if (read < size) break;
                    if (count == 0) StateChanged?.Invoke(SessionState.Streaming);
                    // Correlate each delivered frame with the pipeline monotonic
                    // observation clock, not only a coarse wall-clock marker.
                    SubtitleLog.Write(FormattableString.Invariant($"replay frame: index={count}; media={options.Start + ((double)count / Fps):0.000}; capture={Environment.TickCount64}"));
                    count++;
                    FrameReceived?.Invoke(new Frame(pixels, Width, Height, Width * 4));
                }
                process!.WaitForExit();
                ExitCode = process.ExitCode;
                SubtitleLog.Write($"replay decode end: frames={count}; exit={ExitCode}");
                if (count == 0) ExitCode = 1;
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
            {
                SubtitleLog.Write($"replay decode failed: {error.GetType().Name}");
            }
            Ended?.Invoke();
        }

        public void Stop()
        {
            try { if (process is { HasExited: false }) process.Kill(); } catch (InvalidOperationException) { }
        }

        public void ReconnectNow() { }

        public void Dispose() => process?.Dispose();
    }
}
