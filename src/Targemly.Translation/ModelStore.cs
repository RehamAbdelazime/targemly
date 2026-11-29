// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Targemly.Translation;

/// <summary>İndirilecek tek model dosyası: adı, kaynağı, beklenen boyutu ve SHA-256 özeti.</summary>
public sealed record ModelFile(string Name, Uri Url, long Size, string Sha256);

/// <summary>
/// Çeviri modelinin diskteki yeri ve indirilmesi. Dosyalar önce <c>.part</c> olarak iner, özet tutarsa
/// asıl adına taşınır; böylece asıl adla duran her dosya doğrulanmıştır ve yarım iniş kurulu sayılmaz.
/// Kesilen iniş, sunucu izin verirse kaldığı yerden sürer.
/// </summary>
public sealed class ModelStore
{
    private const string PartSuffix = ".part";

    /// <summary>Uzun süre veri gelmezse bağlantı takılmış sayılır; iniş yeniden denenebilsin diye hata verir.</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private static readonly Lazy<HttpClient> SharedClient = new(() =>
        // Büyük dosyada toplam süre sınırı anlamsız; takılmayı StallTimeout yakalar.
        new HttpClient { Timeout = Timeout.InfiniteTimeSpan });

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _downloadGate = new(1, 1);

    public ModelStore(string installDirectory, IReadOnlyList<ModelFile> files, HttpClient? httpClient = null)
    {
        InstallDirectory = Path.GetFullPath(installDirectory);
        Files = files.ToArray();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Files)
        {
            if (!names.Add(PathOf(file.Name)) || file.Size <= 0 ||
                file.Url.Scheme != Uri.UriSchemeHttps || file.Sha256.Length != 64 ||
                !file.Sha256.All(Uri.IsHexDigit))
                throw new ArgumentException("Invalid model manifest.", nameof(files));
        }
        _http = httpClient ?? SharedClient.Value;
    }

    public string InstallDirectory { get; }
    public IReadOnlyList<ModelFile> Files { get; }
    public long TotalBytes => Files.Sum(f => f.Size);

    /// <summary>Tüm dosyalar asıl adlarıyla ve doğru boyutta duruyorsa kurulu.</summary>
    public bool IsInstalled => Files.All(IsFileInstalled);

    public string PathOf(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || Path.IsPathRooted(fileName) ||
            fileName.Contains(':') || fileName.Split('/', '\\').Any(part => part is "." or ".."))
            throw new ArgumentException("Invalid model file name.", nameof(fileName));
        var path = Path.GetFullPath(Path.Combine(InstallDirectory, fileName));
        var root = Path.TrimEndingDirectorySeparator(InstallDirectory) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("Model path escapes installation directory.", nameof(fileName));
        return path;
    }

    public static void VerifyFile(string path, ModelFile file)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length != file.Size ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(stream)), file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Model integrity check failed: " + file.Name);
    }

    private bool IsVerified(ModelFile file)
    {
        if (!IsFileInstalled(file)) return false;
        try { VerifyFile(PathOf(file.Name), file); return true; }
        catch (InvalidDataException) { return false; }
    }

    private bool IsFileInstalled(ModelFile file)
    {
        var info = new FileInfo(PathOf(file.Name));
        return info.Exists && info.Length == file.Size;
    }

    /// <summary>Eksik dosyaları indirir; ilerleme 0–1 arası toplam bayt oranıdır.</summary>
    /// <exception cref="InvalidDataException">İnen dosyanın boyutu ya da özeti tutmadı.</exception>
    public async Task DownloadAsync(IProgress<double>? progress, CancellationToken ct)
    {
        await _downloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(InstallDirectory);
            var reporter = new ProgressReporter(progress, TotalBytes);
            foreach (var file in Files)
            {
                if (IsVerified(file))
                {
                    reporter.Add(file.Size);
                    continue;
                }
                await DownloadFileAsync(file, reporter, ct).ConfigureAwait(false);
            }
            reporter.Complete();
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    private async Task DownloadFileAsync(ModelFile file, ProgressReporter reporter, CancellationToken ct)
    {
        var finalPath = PathOf(file.Name);
        var partPath = finalPath + PartSuffix;
        // Dosya adı alt klasör içerebilir ("voices/male_1.wav").
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        var existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        if (existing > file.Size)
        {
            File.Delete(partPath);
            existing = 0;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (existing > 0 && existing < file.Size)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
            request.Headers.Range = new RangeHeaderValue(existing, null);
            using var response = await SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                var range = response.Content.Headers.ContentRange;
                if (range is null || range.Unit != "bytes" || range.From != existing ||
                    range.To != file.Size - 1 || range.Length != file.Size)
                    throw new InvalidDataException("Invalid model download range.");
                // Önceki inişin baytları da özete girmeli.
                await HashExistingAsync(partPath, hash, ct).ConfigureAwait(false);
                reporter.Add(existing);
                await WriteBodyAsync(response, partPath, FileMode.Append, hash, reporter, file.Size, ct).ConfigureAwait(false);
            }
            else
            {
                // Sunucu kaldığı yerden vermiyorsa baştan.
                response.EnsureSuccessStatusCode();
                await WriteBodyAsync(response, partPath, FileMode.Create, hash, reporter, file.Size, ct).ConfigureAwait(false);
            }
        }
        else if (existing == file.Size)
        {
            await HashExistingAsync(partPath, hash, ct).ConfigureAwait(false);
            reporter.Add(existing);
        }
        else
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
            using var response = await SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await WriteBodyAsync(response, partPath, FileMode.Create, hash, reporter, file.Size, ct).ConfigureAwait(false);
        }

        var length = new FileInfo(partPath).Length;
        var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
        if (length != file.Size || !string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            // Bozuk parçayı tutmak, sonraki denemede de aynı hatayı verirdi.
            File.Delete(partPath);
            throw new InvalidDataException(
                $"{file.Name}: expected {file.Size} bytes / {file.Sha256}, got {length} bytes / {actual}");
        }
        ct.ThrowIfCancellationRequested();
        File.Move(partPath, finalPath, overwrite: true);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(StallTimeout);
        try
        {
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri is { } uri && uri.Scheme != Uri.UriSchemeHttps)
            {
                response.Dispose();
                throw new InvalidDataException("Insecure model download redirect.");
            }
            return response;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Model download headers timed out");
        }
    }

    private static async Task HashExistingAsync(string path, IncrementalHash hash, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, true);
        var buffer = new byte[1 << 16];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            hash.AppendData(buffer, 0, read);
    }

    private static async Task WriteBodyAsync(HttpResponseMessage response, string partPath, FileMode mode,
        IncrementalHash hash, ProgressReporter reporter, long expectedSize, CancellationToken ct)
    {
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(partPath, mode, FileAccess.Write, FileShare.None, 1 << 16, true);
        var remaining = expectedSize - output.Length;
        if (response.Content.Headers.ContentLength is { } declared && declared > remaining)
            throw new InvalidDataException("Model download exceeds manifest size.");
        var buffer = new byte[1 << 16];
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (true)
        {
            stall.CancelAfter(StallTimeout);
            int read;
            try
            {
                read = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("Model download stalled");
            }
            if (read == 0) break;
            if (read > remaining) throw new InvalidDataException("Model download exceeds manifest size.");
            remaining -= read;
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            reporter.Add(read);
        }
    }

    /// <summary>Arayüzü boğmamak için ilerlemeyi yalnızca binde bir değiştiğinde bildirir.</summary>
    private sealed class ProgressReporter(IProgress<double>? progress, long total)
    {
        private long _done;
        private double _lastReported = -1;

        public void Add(long bytes)
        {
            _done += bytes;
            if (progress is null || total <= 0) return;
            var value = Math.Min(1.0, (double)_done / total);
            if (value - _lastReported < 0.001) return;
            _lastReported = value;
            progress.Report(value);
        }

        public void Complete()
        {
            if (_lastReported < 1.0) progress?.Report(1.0);
        }
    }
}

