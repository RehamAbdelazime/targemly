// SPDX-License-Identifier: AGPL-3.0-only
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Targemly.Core;

namespace Targemly.Translation;

/// <summary>One owned, authenticated loopback llama.cpp process per capture session.
/// Never contacts a cloud provider or launches a second model.</summary>
public sealed class NanoRuntime : IDisposable
{
    private readonly string executable, model, device;
    private readonly string? expectedModelSha256;
    private readonly object gate = new();
    private readonly InferenceAdmissionGate serial = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    { Timeout = Timeout.InfiniteTimeSpan };
    private Process? process;
    private Uri? endpoint;
    private string? apiKey;
    private bool disposed, ready;

    public NanoRuntime(string executable, string model, string device, string? expectedModelSha256 = null)
    {
        this.executable = Path.GetFullPath(executable);
        this.model = Path.GetFullPath(model);
        this.device = device;
        this.expectedModelSha256 = expectedModelSha256;
    }

    private void Launch()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (process is not null) return;
            if (!File.Exists(executable) || !File.Exists(model))
                throw new TranslatorException(TranslatorStatus.NeedsDownload);

            // Allocate a loopback port, then hand it to llama.cpp. Authentication
            // protects the real server; reserving then releasing a port is not
            // proof of endpoint identity against a malicious local process.
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            endpoint = new Uri($"http://127.0.0.1:{port}/");
            apiKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = Path.GetDirectoryName(executable)!,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in new[] { "-m", model, "--host", "127.0.0.1", "--port", port.ToString(),
                "--api-key", apiKey, "--device", device, "-ngl", "99", "--fit", "off", "-c", "512",
                "-np", "1", "-t", "2", "-tb", "2", "-b", "128", "-ub", "64", "--cache-ram", "0",
                "--no-context-shift", "--jinja", "--reasoning-effort", "low", "--log-verbosity", "2" })
                start.ArgumentList.Add(arg);
            var owned = new Process { StartInfo = start };
            try
            {
                // Drain both streams, but don't retain subtitle text or the auth token in logs.
                owned.OutputDataReceived += (_, _) => { };
                owned.ErrorDataReceived += (_, _) => { };
                if (!owned.Start()) throw new InvalidOperationException("Native server did not start.");
                owned.BeginOutputReadLine();
                owned.BeginErrorReadLine();
                // Publish only a successfully launched process.
                process = owned;
            }
            catch
            {
                StopProcess(owned);
                throw;
            }
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(endpoint!, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return request;
    }

    private void RequireRunning()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (process is null || process.HasExited)
                throw new TranslatorException(TranslatorStatus.EngineFailed);
        }
    }

    private async Task VerifyModelBeforeLaunchAsync(CancellationToken ct)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (process is not null || expectedModelSha256 is null) return;
        }
        if (!File.Exists(model)) throw new TranslatorException(TranslatorStatus.NeedsDownload);
        await using var stream = new FileStream(model, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        if (!string.Equals(Convert.ToHexString(hash), expectedModelSha256, StringComparison.OrdinalIgnoreCase))
        {
            SubtitleLog.Write("Nano model integrity check failed");
            throw new TranslatorException(TranslatorStatus.EngineFailed);
        }
    }

    public async Task PrepareAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        try
        {
            using var lease = await serial.EnterAsync(InferenceWorkKind.Initialization, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            await VerifyModelBeforeLaunchAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            Launch();
            RequireRunning();
            if (ready) return; // Already verified this process and its exact template.
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                RequireRunning();
                try
                {
                    using var req = Request(HttpMethod.Get, "health");
                    using var response = await http.SendAsync(req, ct).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        // Verify the exact short template with our authenticated endpoint before use.
                        var probe = NanoPrompt.Build("Hello.");
                        using var templateReq = Request(HttpMethod.Post, "apply-template");
                        templateReq.Content = JsonContent.Create(new {
                            messages = new[] { new { role = "user", content = probe } },
                            chat_template_kwargs = new { reasoning_effort = "low", default_system_prompt = "" }
                        });
                        using var result = await http.SendAsync(templateReq, ct).ConfigureAwait(false);
                        result.EnsureSuccessStatusCode();
                        using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                        if (json.RootElement.GetProperty("prompt").GetString() != NanoPrompt.ExpectedTemplate(probe))
                            throw new TranslatorException(TranslatorStatus.EngineFailed);
                        ready = true;
                        return;
                    }
                    if (response.StatusCode is not HttpStatusCode.ServiceUnavailable)
                        throw new TranslatorException(TranslatorStatus.EngineFailed);
                }
                catch (HttpRequestException) { }
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (TranslatorException) { throw; }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException
            or System.ComponentModel.Win32Exception or IOException or JsonException or KeyNotFoundException)
        {
            SubtitleLog.Write("Nano startup failed: " + error.GetType().Name);
            throw new TranslatorException(TranslatorStatus.EngineFailed, error);
        }
    }

    public async Task<string> TranslateAsync(string prompt, CancellationToken cancellationToken,
        InferenceWorkKind kind = InferenceWorkKind.Manual)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        bool dispatched = false;
        long started = 0;
        try
        {
            long queuedAt = Stopwatch.GetTimestamp();
            using var lease = await serial.EnterAsync(kind, ct).ConfigureAwait(false);
            var waitMs = Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds;
            if (waitMs >= 10) SubtitleLog.Write($"Nano runtime queue: {waitMs:F1} ms; kind={kind}");
            ct.ThrowIfCancellationRequested();
            RequireRunning();
            if (!ready) throw new TranslatorException(TranslatorStatus.EngineFailed);
            started = Stopwatch.GetTimestamp();
            using var req = Request(HttpMethod.Post, "v1/chat/completions");
            req.Content = JsonContent.Create(new {
                messages = new[] { new { role = "user", content = prompt } },
                chat_template_kwargs = new { reasoning_effort = "low", default_system_prompt = "" },
                max_tokens = 128, temperature = 0, top_k = 1, top_p = 1, min_p = 0,
                repeat_penalty = 1, seed = 42, stream = false, cache_prompt = false
            });
            ct.ThrowIfCancellationRequested();
            dispatched = true;
            using var response = await http.SendAsync(req, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var translated = NanoPrompt.ReadAnswer(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            SubtitleLog.Write($"Nano inference: {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms; kind={kind}");
            return translated;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SubtitleLog.Write(dispatched
                ? $"Nano cancellation: HTTP dispatched; elapsed={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms; native stop unverified; kind={kind}"
                : $"Nano cancellation: before HTTP dispatch; kind={kind}");
            throw;
        }
        catch (TranslatorException) { throw; }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException or JsonException or KeyNotFoundException)
        { throw new TranslatorException(TranslatorStatus.EngineFailed, error); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            lifetime.Cancel();
            http.Dispose();
            if (process is { } owned) StopProcess(owned);
            process = null;
            ready = false;
        }
    }

    private static void StopProcess(Process owned)
    {
        try
        {
            if (!owned.HasExited)
            {
                owned.Kill(entireProcessTree: true);
                if (!owned.WaitForExit(3000)) SubtitleLog.Write("Nano process stop timed out");
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        { SubtitleLog.Write("Nano process stop failed: " + e.GetType().Name); }
        finally { owned.Dispose(); }
    }
}
