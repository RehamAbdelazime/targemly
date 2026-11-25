// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Targemly.Core;

namespace Targemly.Translation;

/// <summary>
/// Topluluk veya kullanıcı tarafından sağlanan bir oyun yaması.
/// </summary>
public sealed class GamePatch
{
    public string Id { get; }
    public string GameName { get; }
    public string Source { get; }
    public int Count => Subtitles.Count;
    public Dictionary<string, string> Subtitles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> StrippedSubtitles { get; } = new(StringComparer.OrdinalIgnoreCase);

    public GamePatch(string id, string gameName, string source, IDictionary<string, string> entries)
    {
        Id = id;
        GameName = gameName;
        Source = source;
        foreach (var (k, v) in entries)
        {
            if (string.IsNullOrWhiteSpace(k) || string.IsNullOrWhiteSpace(v)) continue;
            var normKey = Normalize(k);
            Subtitles[normKey] = v.Trim();
            var stripped = StripPunctuation(normKey);
            if (stripped.Length > 0 && !StrippedSubtitles.ContainsKey(stripped))
            {
                StrippedSubtitles[stripped] = v.Trim();
            }
        }
    }

    private static string Normalize(string text) =>
        Regex.Replace(text.Trim(), @"\s+", " ");

    private static string StripPunctuation(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c) || char.IsWhiteSpace(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return Normalize(sb.ToString());
    }
}

/// <summary>
/// Targemly Community Game Patch Manager (0 ms Gecikme, %100 İnsan Çevirisi).
/// Açılışta resmi depodan ve yerel klasörlerden yamaları otomatik günceller ve SubtitlePipeline'a bağlar.
/// </summary>
public sealed class CommunityPatchManager
{
    private static readonly Lazy<CommunityPatchManager> LazyInstance = new(() => new CommunityPatchManager());
    public static CommunityPatchManager Shared => LazyInstance.Value;

    private readonly object _gate = new();
    private readonly List<GamePatch> _patches = [];
    private readonly GamePackLibrary _packLibrary;
    private string? _selectedGameId;
    private string _cachedSummary = "✅ Topluluk oyun yamaları hazır (0ms)";
    public bool IsEnabled { get; set; } = true;

    public event Action? PatchesUpdated;

    public string PatchesDirectory { get; }
    public IReadOnlyList<GamePatch> Patches { get { lock (_gate) return [.. _patches]; } }

    /// <summary>
    /// Kullanıcının elle seçtiği oyun (paket ya da yama kimliği); null ise otomatik. Seçim diske yazılır, açılışta
    /// geri okunur. Seçili oyunun paketi ilk satırdan itibaren kullanılır; başka oyunların paketleri aranmaz.
    /// </summary>
    public string? SelectedGameId
    {
        get => _selectedGameId;
        set
        {
            value = string.IsNullOrWhiteSpace(value) ? null : value;
            if (_selectedGameId == value) return;
            _selectedGameId = value;
            _packLibrary.Pinned = value;
            try
            {
                if (value is null) File.Delete(SelectionFile);
                else File.WriteAllText(SelectionFile, value);
            }
            catch { }
            PatchesUpdated?.Invoke();
        }
    }

    /// <summary>Paketler arka planda yüklendi mi (arayüz listeyi ancak o zaman ister; yoksa yükleme beklenirdi).</summary>
    public bool PacksReady { get; private set; }

    /// <summary>%LOCALAPPDATA%\[legacy-folder]\selected-game.txt</summary>
    private static string SelectionFile =>
        Path.Combine(AppDataPaths.Data, "selected-game.txt");

    /// <summary>Elle seçilebilen oyunlar (paketler ve yüklenen yamalar): (kimlik, ad, hazır satır sayısı), ada göre sıralı.</summary>
    public IReadOnlyList<(string Id, string Title, int Lines)> Games
    {
        get
        {
            var packs = _packLibrary.Packs.Select(p => (p.Id, p.Title, p.Entries));
            List<(string Id, string Title, int Lines)> patches;
            lock (_gate) patches = [.. _patches.Select(p => (p.Id, p.GameName, p.Count))];
            return [.. packs.Concat(patches).DistinctBy(g => g.Id).OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)];
        }
    }

    /// <summary>Optional selected game title passed to the translator for context.</summary>
    public string? PlayedGameTitle => PacksReady ? _packLibrary.ScopeTitle : null;

    /// <summary>Game pack detected by existing subtitle matching.</summary>
    public string? DetectedGameId => _packLibrary.Detected;

    /// <summary>True when a game or pack is explicitly selected or detected by text.</summary>
    public bool GameKnown => _selectedGameId is not null || _packLibrary.Detected is not null;

    /// <summary>True when the selected game is a packaged translation rather than an external patch.</summary>
    private bool SelectedIsPack => _selectedGameId is { } id && _packLibrary.Packs.Any(p => p.Id == id);

    public CommunityPatchManager()
    {
        PatchesDirectory = Path.Combine(AppDataPaths.Data, "patches");
        _packLibrary = new GamePackLibrary(GamePackLibrary.EmbeddedPacks, GamePackLibrary.UserDirectory, GetPatchSearchDirectories);
        try
        {
            Directory.CreateDirectory(PatchesDirectory);
            if (File.Exists(SelectionFile) && File.ReadAllText(SelectionFile).Trim() is { Length: > 0 } saved)
                _packLibrary.Pinned = _selectedGameId = saved;
        }
        catch { }

        // İlk yüklemeyi hızlı yap, ağır paket çözümlemesini arka plana devret
        Reload();
        Task.Run(() =>
        {
            try
            {
                _packLibrary.WarmUp();
                PacksReady = true;
                UpdateSummaryCache();
                PatchesUpdated?.Invoke();
            }
            catch { }
        });
    }

    private IEnumerable<string> GetPatchSearchDirectories() =>
    [
        PatchesDirectory,
        Path.Combine(AppContext.BaseDirectory, "patches"),
        Path.Combine(Directory.GetCurrentDirectory(), "patches"),
        Path.Combine(AppContext.BaseDirectory, "yamalar"),
        Path.Combine(Directory.GetCurrentDirectory(), "yamalar"),
    ];

    /// <summary>
    /// UI ve kullanıcı için özet metin: "✅ Desteklenen Oyunlar: GTA V, RDR 2, Elden Ring..."
    /// UI thread'i asla dondurmaz, önbellekten 0 gecikmeyle döner.
    /// </summary>
    public string GetStatusSummary()
    {
        if (!IsEnabled)
        {
            return "⏸️ Topluluk oyun yamaları devre dışı. Yapay zeka çevirisi aktif.";
        }
        lock (_gate)
        {
            return _cachedSummary;
        }
    }

    private void UpdateSummaryCache()
    {
        lock (_gate)
        {
            var builtInCount = _packLibrary.Packs.Count;
            var patchCount = _patches.Count;
            if (patchCount == 0 && builtInCount == 0)
            {
                _cachedSummary = "مفيش ملف ترجمة محمل حاليا. هيتم استخدام محرك الترجمة.";
                return;
            }

            var gameNames = _packLibrary.Packs.Select(p => p.Title)
                .Concat(_patches.Select(p => p.GameName))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var totalLines = _packLibrary.Packs.Sum(p => p.Entries) + _patches.Sum(p => p.Count);
            var namesText = string.Join(", ", gameNames.Take(7));
            if (gameNames.Count > 7) namesText += " وغيرها";

            _cachedSummary = $"✅ ملفات الألعاب: {namesText} ({totalLines:N0} سطر جاهز)";
        }
    }

    /// <summary>
    /// Hem yerel paketleri (%LOCALAPPDATA%\[legacy-folder]\packs ve patches/) hem uzak repoyu tarar.
    /// </summary>
    public Task<(bool Success, string Message)> ScanAndReloadAsync()
    {
        Reload();
        UpdateSummaryCache();
        PatchesUpdated?.Invoke();
        lock (_gate)
        {
            var count = _packLibrary.Packs.Count + _patches.Count;
            var totalLines = _packLibrary.Packs.Sum(p => p.Entries) + _patches.Sum(p => p.Count);
            return Task.FromResult((true, $"✅ تم فحص {count} ملف لعبة ({totalLines:N0} سطر ترجمة جاهز)."));
        }
    }

    /// <summary>
    /// Yerel diskteki tüm yamaları (yerel proje dizini, AppData, paketler) yükler.
    /// </summary>
    public void Reload()
    {
        lock (_gate)
        {
            _patches.Clear();
            _packLibrary.Reload();

            // 1. Proje içindeki patches/ ve yamalar/ klasörleri
            var searchPaths = GetPatchSearchDirectories().ToList();

            var loadedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var dir in searchPaths)
            {
                if (!Directory.Exists(dir)) continue;
                try
                {
                    foreach (var file in Directory.EnumerateFiles(dir, "*.*", SearchOption.TopDirectoryOnly))
                    {
                        var ext = Path.GetExtension(file).ToLowerInvariant();
                        if (ext is not (".json" or ".txt" or ".srt")) continue;
                        if (file.EndsWith("package.json", StringComparison.OrdinalIgnoreCase)) continue;

                        var fileName = Path.GetFileName(file);
                        if (loadedFiles.Contains(fileName)) continue;

                        try
                        {
                            var patch = LoadFromFile(file);
                            if (patch != null && patch.Count > 0)
                            {
                                _patches.Add(patch);
                                loadedFiles.Add(fileName);
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
            UpdateSummaryCache();
        }

        PatchesUpdated?.Invoke();
    }

    /// <summary>
    /// Kullanıcının dosya seçiciden yüklediği yama dosyasını içeri aktarır.
    /// </summary>
    public (bool Success, int Count, string Message) ImportFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return (false, 0, "Dosya bulunamadı.");
            var patch = LoadFromFile(filePath);
            if (patch == null || patch.Count == 0) return (false, 0, "Yama dosyasında geçerli replik bulunamadı.");

            // Kalıcı klasöre kopyala
            var destPath = Path.Combine(PatchesDirectory, Path.GetFileName(filePath));
            File.Copy(filePath, destPath, true);

            Reload();
            return (true, patch.Count, $"'{patch.GameName}' için {patch.Count} replik başarıyla yüklendi!");
        }
        catch (Exception ex)
        {
            return (false, 0, $"Yükleme hatası: {ex.Message}");
        }
    }

    /// <summary>
    /// Okunan İngilizce satırı aktif oyun yamalarında (0ms) arar.
    /// </summary>
    public PackMatch? Match(string text)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();

        // 1. Gömülü/kullanıcı GamePackLibrary'de ara (elle bir yama seçildiyse paketlere bakılmaz)
        if ((_selectedGameId is null || SelectedIsPack) && PackLookup.Match(_packLibrary, trimmed) is { } packMatch)
        {
            return packMatch;
        }
        // Elle seçilen oyun bir paketse yamalara bakılmaz.
        if (SelectedIsPack) return null;

        // 2. Yüklü topluluk yamalarında (Community Patches) ara
        lock (_gate)
        {
            if (_patches.Count == 0) return null;

            var activePatches = string.IsNullOrEmpty(_selectedGameId)
                ? _patches
                : _patches.Where(p => p.Id == _selectedGameId).ToList();

            if (activePatches.Count == 0) activePatches = _patches;

            // A. Tam normalleştirilmiş eşleşme
            var norm = Regex.Replace(trimmed, @"\s+", " ");
            foreach (var patch in activePatches)
            {
                if (patch.Subtitles.TryGetValue(norm, out var tr))
                    return new PackMatch(tr);
            }

            // B. Noktalama ve harf dışı temizlenmiş eşleşme
            var stripped = StripPunctuation(norm);
            if (stripped.Length >= 3)
            {
                foreach (var patch in activePatches)
                {
                    if (patch.StrippedSubtitles.TryGetValue(stripped, out var tr))
                        return new PackMatch(tr);
                }
            }

            // C. Konuşmacı etiketi ayrıştırması ("LOGAN: We need the keys!" -> "LOGAN: Anahtarları bulmamız gerek.")
            int colonIndex = trimmed.IndexOf(':');
            if (colonIndex > 0 && colonIndex <= 30 && !trimmed[..colonIndex].Contains('\n'))
            {
                var speaker = trimmed[..colonIndex].Trim();
                var dialogue = trimmed[(colonIndex + 1)..].Trim();
                var normDialogue = Regex.Replace(dialogue, @"\s+", " ");
                var strippedDialogue = StripPunctuation(normDialogue);

                foreach (var patch in activePatches)
                {
                    if (patch.Subtitles.TryGetValue(normDialogue, out var tr) ||
                        (strippedDialogue.Length >= 3 && patch.StrippedSubtitles.TryGetValue(strippedDialogue, out tr)))
                    {
                        return new PackMatch($"{speaker}: {tr}");
                    }
                }
            }

            // D. Kelime bazlı örtüşme (Fuzzy Match - %75 benzerlik, OCR bozulmalarına karşı)
            var words = stripped.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 2).ToList();
            if (words.Count >= 3)
            {
                double bestScore = 0.0;
                string? bestTr = null;

                foreach (var patch in activePatches)
                {
                    foreach (var (k, v) in patch.StrippedSubtitles)
                    {
                        var kWords = k.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 2).ToHashSet();
                        if (kWords.Count == 0) continue;

                        int common = words.Count(w => kWords.Contains(w));
                        double score = (double)common / Math.Max(words.Count, kWords.Count);
                        if (score >= 0.75 && score > bestScore)
                        {
                            bestScore = score;
                            bestTr = v;
                        }
                    }
                }

                if (bestTr != null)
                {
                    return new PackMatch(bestTr);
                }
            }
        }

        return null;
    }

    private static string StripPunctuation(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c) || char.IsWhiteSpace(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return Regex.Replace(sb.ToString().Trim(), @"\s+", " ");
    }

    private static GamePatch? LoadFromFile(string filePath)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        var fileNameWithoutExt = Path.GetFileNameWithoutExtension(filePath);
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string gameName = CleanGameName(fileNameWithoutExt);

        if (ext == ".json")
        {
            var text = File.ReadAllText(filePath, Encoding.UTF8);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("format", out var fmt) && fmt.ValueKind == JsonValueKind.Number)
                {
                    // GamePack formatı (format 1 veya 2); _packLibrary tarafından fuzzy indeksleriyle birlikte yüklenir
                    return null;
                }

                if (root.TryGetProperty("game", out var g) && g.ValueKind == JsonValueKind.String)
                {
                    gameName = g.GetString() ?? gameName;
                }

                if (root.TryGetProperty("subtitles", out var subs) && subs.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in subs.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String)
                            entries[prop.Name] = prop.Value.GetString() ?? "";
                    }
                }
                else if (root.TryGetProperty("entries", out var ents) && ents.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in ents.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String)
                            entries[prop.Name] = prop.Value.GetString() ?? "";
                    }
                }
                else
                {
                    // Düz Key: Value nesnesi
                    foreach (var prop in root.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String)
                            entries[prop.Name] = prop.Value.GetString() ?? "";
                    }
                }
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in root.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        string? en = null, ar = null;
                        if (item.TryGetProperty("en", out var enProp)) en = enProp.GetString();
                        if (item.TryGetProperty("ar", out var arProp)) ar = arProp.GetString();
                        if (en != null && ar != null) entries[en] = ar;
                    }
                }
            }
        }
        else if (ext is ".txt" or ".srt")
        {
            var lines = File.ReadAllLines(filePath, Encoding.UTF8);
            foreach (var line in lines)
            {
                var lineText = line.Trim();
                if (string.IsNullOrWhiteSpace(lineText) || lineText.StartsWith('#')) continue;

                if (lineText.Contains('='))
                {
                    var parts = lineText.Split(['='], 2);
                    if (parts.Length == 2 && parts[0].Trim().Length > 0 && parts[1].Trim().Length > 0)
                        entries[parts[0].Trim()] = parts[1].Trim();
                }
                else if (lineText.Contains('\t'))
                {
                    var parts = lineText.Split(['\t'], 2);
                    if (parts.Length == 2 && parts[0].Trim().Length > 0 && parts[1].Trim().Length > 0)
                        entries[parts[0].Trim()] = parts[1].Trim();
                }
            }
        }

        if (entries.Count == 0) return null;
        return new GamePatch(fileNameWithoutExt, gameName, filePath, entries);
    }

    private static string CleanGameName(string name)
    {
        return name.Replace('_', ' ')
            .Replace('-', ' ')
            .Replace("community pack", "", StringComparison.OrdinalIgnoreCase)
            .Replace("slang", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
    }
}
