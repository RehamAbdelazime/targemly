// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Targemly.Core;

/// <summary>TV'de çevirinin oyundaki İngilizce altyazıya göre yeri.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SubtitlePlacement>))]
public enum SubtitlePlacement
{
    /// <summary>İngilizce altyazının üstüne, onu örterek.</summary>
    Cover,
    /// <summary>İngilizce altyazının hemen üstünde.</summary>
    Above,
    /// <summary>İngilizce altyazının hemen altında.</summary>
    Below,
    /// <summary>Ekranda sabit bir yükseklikte (<see cref="SubtitleStyle.BottomPercent"/>).</summary>
    Fixed,
}

/// <summary>TV'de altyazının görünümü. Eski sürümün kaydettiği ayarlarda olmayan alanlar varsayılanla dolar.</summary>
/// <param name="FontSize">36 (küçük), 46 (orta), 58 (büyük), 72 (çok büyük)</param>
/// <param name="BottomPercent">Sabit yerleşimde altyazının ekranın altından uzaklığı, yüzde.</param>
/// <param name="Background">Yazının arkasındaki siyah zeminin koyuluğu, yüzde (0: zemin yok).</param>
/// <param name="StackPrevious">
/// Hızlı konuşmada önceki satır(lar) yeni satırın üstünde kısa süre soluk kalsın mı; kapalıysa yeni satır eskisinin
/// yerine geçer. TV uygulaması 0.9.16 ve sonrası tanır.
/// </param>
public sealed record SubtitleStyle(
    int FontSize = 46,
    int BottomPercent = 7,
    SubtitlePlacement Placement = SubtitlePlacement.Cover,
    int Background = 72,
    bool Bold = false,
    SubtitleTextColor TextColor = SubtitleTextColor.White,
    bool StackPrevious = true,
    bool SpeakerColor = false);

/// <summary>TV'de altyazı yazısının rengi.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SubtitleTextColor>))]
public enum SubtitleTextColor
{
    White,
    Yellow,
    Cyan,
    Green,
    Orange,
}

[JsonConverter(typeof(JsonStringEnumConverter<ZoneTextAlignment>))]
public enum ZoneTextAlignment { Left, Center, Right }

/// <summary>Appearance only; zone geometry and timing are independent.</summary>
public sealed record ZoneAppearance(int FontSize = 32, int Background = 82,
    bool Bold = true, SubtitleTextColor TextColor = SubtitleTextColor.White,
    ZoneTextAlignment Alignment = ZoneTextAlignment.Center)
{
    public static ZoneAppearance Safe(ZoneAppearance value) => value with
    {
        FontSize = Math.Clamp(value.FontSize, 12, 96),
        Background = Math.Clamp(value.Background, 0, 100),
        TextColor = Enum.IsDefined(value.TextColor) ? value.TextColor : SubtitleTextColor.White,
        Alignment = Enum.IsDefined(value.Alignment) ? value.Alignment : ZoneTextAlignment.Center
    };
}

/// <summary>Altyazıları TV'ye ileten taraf (gerçekte <see cref="SubtitleServer"/>).</summary>
public interface ISubtitleSender
{
    /// <param name="box">Oyundaki İngilizce altyazının ekrandaki yeri (kenarlara oranla); TV çeviriyi buna göre yerleştirir.</param>
    /// <param name="paragraphs">true ise metin satır satır, sola yaslı gösterilir (görev paneli gibi başlık ve maddeli yazılar).</param>
    /// <param name="replaces">Satır az önce gösterilenin uzamış ya da düzelmiş okumasıdır (<see cref="TextMatch.IsRevision"/>); TV onu öncekinin üstüne yığmaz.</param>
    void SendSubtitle(string text, int durationMs = 15000, TextBox? box = null, bool paragraphs = false, bool replaces = false);
    void Clear();
}

public enum SubtitleEventKind { Subtitle, Clear }

/// <summary>Sunucudan geçen ve bilgisayar ekranındaki altyazı penceresinin de gösterdiği olay.</summary>
/// <param name="Replaces">Satır öncekinin uzamış ya da düzelmiş okumasıdır; öncekinin üstüne yığılmaz, yerine geçer.</param>
public sealed record SubtitleEvent(SubtitleEventKind Kind, string Text = "", int DurationMs = 0, bool Paragraphs = false, bool Replaces = false)
{
    public static readonly SubtitleEvent Cleared = new(SubtitleEventKind.Clear);
}

/// <summary>
/// TV uygulamasının bağlandığı yerel Server-Sent Events sunucusu.
/// <c>GET /events</c> akışında <c>subtitle</c>, <c>clear</c> ve <c>style</c> olaylarını yayınlar.
/// </summary>
public sealed class SubtitleServer(int port = 8787, TimeSpan? pingInterval = null) : ISubtitleSender, IDisposable
{
    private sealed class Client(TcpClient tcp)
    {
        public TcpClient Tcp { get; } = tcp;
        public Stream Stream { get; } = tcp.GetStream();
        public Channel<byte[]> Outbox { get; } = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(16)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // Türkçe harfler ı gibi kaçışlarla değil olduğu gibi gönderilir.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Bağlantı canlı tutma çerçevesi: yorum satırını EventSource görmez; adlı "ping" olayını TV görür ve
    /// bir süre gelmezse yarı açık kalmış bağlantıyı kapatıp yeniden bağlanır (Mac ile aynı).
    /// </summary>
    internal const string PingFrame = ": ping\n\nevent: ping\ndata: {}\n\n";

    private readonly object gate = new();
    private readonly StableCover stableCover = new();
    private readonly List<Client> clients = [];
    private const int MaxRequests = 24;
    private int servingRequests;
    // Snapshot for OBS Browser Source reconnects. Never replay an expired caption.
    private (long ExpiresAt, SortedDictionary<string, object> Payload)? activeSubtitle;
    // Main subtitle channel only; zones keep their separate protocol.
    private long subtitleRevision;
    private TcpListener? listener;
    private Timer? pingTimer;
    private SubtitleStyle? lastStyle;
    private readonly Dictionary<int, (long ExpiresAt, SortedDictionary<string, object> Payload)> activeZoneEvents = [];
    private readonly Dictionary<int, ZoneAppearance> zoneStyles = [];
    /// <summary>GET ile verilen dosyalar: dublaj sesleri ve seslendirme modelinin ses örnekleri.</summary>

    /// <summary>Number of OBS/browser overlay connections changed.</summary>
    public event Action<int>? ClientsChanged;

    /// <summary>
    /// Altyazı ve temizleme olayları gönderildiği anda buraya da verilir (çağıranın iş parçacığında). Bilgisayar
    /// ekranındaki pencere TV'ye gidenin aynısını gösterir; sunucu başlamamış olsa da çalışır.
    /// </summary>
    public event Action<SubtitleEvent>? EventSent;

    /// <summary>false ise altyazı olayları TV'lere gitmez (altyazı yalnız bilgisayar ekranında); OBS katmanı almaya devam eder.</summary>

    public int ConnectedClients
    {
        get { lock (gate) return clients.Count; }
    }

    /// <summary>OBS'de "Tarayıcı kaynağı" olarak eklenen altyazı katmanı (<c>GET /obs</c>; Mac ile aynı dosya).</summary>
    public static byte[] ObsOverlay { get; } = LoadObsOverlay();

    private static byte[] LoadObsOverlay()
    {
        using var stream = typeof(SubtitleServer).Assembly.GetManifestResourceStream("obs-overlay.html");
        if (stream is null) return [];
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    /// <summary>Sunucuyu başlatır ve dinlenen portu döner (<c>port: 0</c> ise rastgele seçilen port).</summary>
    public Task<int> StartAsync() => Task.FromResult(Start());

    public int Start()
    {
        lock (gate)
        {
            if (listener is { } existing)
                return ((IPEndPoint)existing.LocalEndpoint).Port;
            var started = new TcpListener(IPAddress.Loopback, port);
            started.Start();
            listener = started;
            _ = AcceptLoop(started);
            var every = pingInterval ?? TimeSpan.FromSeconds(15);
            pingTimer = new Timer(_ =>
            {
                lock (gate)
                    if (ReferenceEquals(listener, started)) Broadcast(PingFrame);
            }, null, every, every);
            return ((IPEndPoint)started.LocalEndpoint).Port;
        }
    }

    public void Stop()
    {
        List<Client> closing;
        lock (gate)
        {
            pingTimer?.Dispose();
            pingTimer = null;
            listener?.Stop();
            listener = null;
            // A stopped session must not replay its last caption when restarted.
            activeSubtitle = null;
            activeZoneEvents.Clear();
            closing = [.. clients];
            clients.Clear();
        }
        foreach (var client in closing) CloseClient(client);
    }

    public void Dispose() => Stop();

    /// <param name="paragraphs">true ise metin satır satır, sola yaslı gösterilir (görev paneli gibi başlık ve maddeli yazılar).</param>
    /// <param name="replaces">TV satırı öncekinin üstüne yığmaz, yerine koyar (<c>replace</c> alanı; eski TV uygulamaları yok sayar).</param>
    public void SendSubtitle(string text, int durationMs = 15000, TextBox? box = null, bool paragraphs = false, bool replaces = false)
    {
        // LAST OUTPUT GATE: even cached text, local fallback, manual screen
        // translation, and direct server callers cannot bypass stream safety.
        text = PublicStreamTextGuard.Sanitize(text);
        var json = new SortedDictionary<string, object>
        {
            ["duration"] = durationMs,
            ["text"] = text,
        };
        if (paragraphs) json["paragraphs"] = true;
        if (replaces) json["replace"] = true;
        lock (gate)
        {
            var style = lastStyle;
            // Örtme yerleşiminde zemin tek parça olsun diye kutu çevirinin sığacağı kadar büyütülür.
            if (box is { } b)
            {
                var cover = style is { Placement: SubtitlePlacement.Cover } && !paragraphs;
                // Zemin satırdan satıra zıplamasın, aynı altyazıda daralmasın (StableCover).
                json["box"] = BoxJson(cover ? stableCover.Next(CoverFit.Box(b, text, style!.FontSize), newLine: !replaces) : b);
            }
            var sentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            json["at"] = sentAt;
            json["expiresAt"] = sentAt + durationMs;
            json["revision"] = ++subtitleRevision;
            activeSubtitle = (sentAt + durationMs, json);
            Broadcast(Frame("subtitle", json));
        }
        EventSent?.Invoke(new SubtitleEvent(SubtitleEventKind.Subtitle, text, durationMs, paragraphs, replaces));
    }

    /// <summary>Dört basamağa yuvarlanır (decimal: JSON'da 0.8 olarak yazılsın).</summary>
    /// Bölme sondaki sıfırları atar (0.8750 → 0.875).
    private static decimal Round(double value) =>
        Math.Round((decimal)Math.Clamp(value, 0, 1), 4) / 1.000000000000000000000000000000000m;

    public void Clear()
    {
        lock (gate)
        {
            activeSubtitle = null;
            Broadcast(Frame("clear", new SortedDictionary<string, object> { ["revision"] = ++subtitleRevision }));
        }
        EventSent?.Invoke(SubtitleEvent.Cleared);
    }

    /// <summary>
    /// "Ekranı çevir" sonuçları: <c>screen</c> olayı her çeviriyi yazının yeri (<c>box</c>), tipik satır yüksekliği
    /// (<c>line</c>, ekrana oranla) ve çok parçalıysa <c>paragraphs</c> ile taşır. TV öncekinin yerine bunları koyar.
    /// </summary>
    public void SendScreen(IReadOnlyList<ScreenTranslation.Item> items, int durationMs)
    {
        var list = items.Select(item =>
        {
            var json = new SortedDictionary<string, object>
            {
                ["box"] = BoxJson(item.Box),
                ["line"] = Round(item.LineHeight),
                ["text"] = PublicStreamTextGuard.Sanitize(item.Translation),
            };
            if (item.Paragraphs) json["paragraphs"] = true;
            return json;
        }).ToList();
        Broadcast(Frame("screen", new SortedDictionary<string, object> { ["duration"] = durationMs, ["items"] = list }));
    }

    /// <summary>TV'deki "ekranı çevir" çevirilerini kaldırır (altyazıya dokunmaz).</summary>
    /// <summary>Independent multi-zone text event. The OBS overlay owns a separate DOM
    /// element and expiry timer for each slot; updating a mission never replaces dialogue.</summary>
    public void SendZone(int slot, string text, int durationMs, TextBox box, string kind = "Other")
    {
        if (slot is < 2 or > 4) return;
        text = PublicStreamTextGuard.Sanitize(text);
        int duration = Math.Clamp(durationMs, 1200, 30000);
        var payload = new SortedDictionary<string, object>
        {
            ["slot"] = slot,
            ["text"] = text,
            ["duration"] = duration,
            ["box"] = BoxJson(box),
            ["kind"] = kind,
        };
        lock (gate)
        {
            activeZoneEvents[slot] = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + duration, payload);
            Broadcast(Frame("zone", payload));
        }
    }

    public void SendZoneStyle(int slot, ZoneAppearance? appearance)
    {
        if (slot is < 2 or > 4) return;
        lock (gate)
        {
            if (appearance is null)
            {
                if (!zoneStyles.Remove(slot)) return;
            }
            else
            {
                appearance = ZoneAppearance.Safe(appearance);
                if (zoneStyles.TryGetValue(slot, out var old) && old == appearance) return;
                zoneStyles[slot] = appearance;
            }
            Broadcast(ZoneStyleFrame(slot, appearance));
        }
    }

    private static string ZoneStyleFrame(int slot, ZoneAppearance? appearance)
    {
        var payload = new SortedDictionary<string, object> { ["slot"] = slot };
        if (appearance is not null)
        {
            payload["fontSize"] = appearance.FontSize;
            payload["background"] = appearance.Background;
            payload["bold"] = appearance.Bold;
            payload["textColor"] = appearance.TextColor.ToString().ToLowerInvariant();
            payload["alignment"] = appearance.Alignment.ToString().ToLowerInvariant();
        }
        else payload["reset"] = true;
        return Frame("zone-style", payload);
    }

    public void ClearZone(int slot)
    {
        if (slot is < 2 or > 4) return;
        lock (gate)
        {
            activeZoneEvents.Remove(slot);
            Broadcast(Frame("zone-clear", new SortedDictionary<string, object> { ["slot"] = slot }));
        }
    }

    public void ClearZones()
    {
        lock (gate)
        {
            activeZoneEvents.Clear();
            Broadcast(Frame("zones-clear", new SortedDictionary<string, object>()));
        }
    }

    public void ClearScreen() => Broadcast(Frame("screen-clear", new SortedDictionary<string, object>()));

    private static SortedDictionary<string, object> BoxJson(TextBox b) => new()
    {
        ["bottom"] = Round(b.Bottom), ["left"] = Round(b.Left), ["right"] = Round(b.Right), ["top"] = Round(b.Top),
    };

    public void SendStyle(SubtitleStyle style)
    {
        lock (gate)
        {
            if (lastStyle == style) return;
            lastStyle = style;
            Broadcast(StyleFrame(style));
        }
    }

    // --- Bağlantılar ---

    private async Task AcceptLoop(TcpListener listener)
    {
        while (true)
        {
            TcpClient tcp;
            try { tcp = await listener.AcceptTcpClientAsync(); }
            catch { return; }
            if (Interlocked.Increment(ref servingRequests) > MaxRequests)
            {
                tcp.Dispose();
                Interlocked.Decrement(ref servingRequests);
                continue;
            }
            _ = Serve(tcp, listener);
        }
    }

    private async Task Serve(TcpClient tcp, TcpListener owner)
    {
        try
        {
            EnableKeepAlive(tcp.Client);
            // Altyazı çerçeveleri küçüktür; Nagle beklemesi her satırı TV'ye geç ulaştırmasın.
            tcp.NoDelay = true;
            var stream = tcp.GetStream();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var headers = await ReadHeaders(stream, timeout.Token);
            if (headers is null || !HasLocalHost(headers, ((IPEndPoint)tcp.Client.LocalEndPoint!).Port))
            {
                await RespondAndClose(tcp, "400 Bad Request");
                return;
            }
            var parts = headers[0].Split(' ');
            var method = parts.Length > 0 ? parts[0] : "";
            var target = parts.Length > 1 ? parts[1] : "";
            var path = target.Split('?')[0];

            if (method == "OPTIONS")
            {
                var optionsHead = "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n";
                await tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes(optionsHead));
                tcp.Dispose();
            }
            else if (method == "GET" && path == "/events") await OpenStream(tcp, owner);
            else if (method == "GET" && path == "/obs") await RespondAndClose(tcp, ObsOverlay, "text/html; charset=utf-8");
            else await RespondAndClose(tcp, "404 Not Found");
        }
        catch
        {
            tcp.Dispose();
        }
        finally
        {
            Interlocked.Decrement(ref servingRequests);
        }
    }

    /// <summary>Başlıkların sonuna (boş satır) kadar okur, ilk satırı döner. 64 KB'yi aşan istek kapatılır.</summary>
    private static async Task<string[]?> ReadHeaders(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var head = new MemoryStream();
        while (head.Length < 65536)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (count == 0) return null;
            head.Write(buffer, 0, count);
            var text = Encoding.ASCII.GetString(head.GetBuffer(), 0, (int)head.Length);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end >= 0) return end <= 65536 ? text[..end].Split("\r\n") : null;
        }
        return null;
    }

    // A DNS-rebound website can reach loopback with its own Host header.
    // Accept only local browser addresses; no CORS or remote binding is enabled.
    internal static bool HasLocalHost(string[] headers, int port)
    {
        string? host = null;
        foreach (var line in headers.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0 || !line[..colon].Trim().Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
            if (host is not null) return false;
            host = line[(colon + 1)..].Trim();
        }
        return host is not null && (host.Equals($"localhost:{port}", StringComparison.OrdinalIgnoreCase) ||
            host.Equals($"127.0.0.1:{port}", StringComparison.Ordinal) ||
            host.Equals($"[::1]:{port}", StringComparison.Ordinal) ||
            (port == 80 && (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1")));
    }

    private static async Task RespondAndClose(TcpClient tcp, byte[] data, string type)
    {
        var head = $"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nCache-Control: no-cache\r\n" +
                   $"Content-Length: {data.Length}\r\nConnection: close\r\n\r\n";
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(data);
        tcp.Dispose();
    }

    private static async Task RespondAndClose(TcpClient tcp, string status, string body = "")
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var head = $"HTTP/1.1 {status}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        if (bodyBytes.Length > 0)
        {
            await stream.WriteAsync(bodyBytes);
        }
        tcp.Dispose();
    }

    private async Task OpenStream(TcpClient tcp, TcpListener owner)
    {
        var head = new StringBuilder()
            .Append("HTTP/1.1 200 OK\r\n")
            .Append("Content-Type: text/event-stream; charset=utf-8\r\n")
            .Append("Cache-Control: no-cache, no-transform\r\n")
            .Append("Connection: keep-alive\r\n")
            .Append("")
            .Append("")
            .Append("\r\n")
            .Append("retry: 2000\n\n")
            .Append(": ping\n\n");
        var client = new Client(tcp);
        // Register the client and take its snapshot atomically. Subsequent
        // events queue in FIFO order until the initial HTTP response is written.
        lock (gate)
        {
            if (!ReferenceEquals(listener, owner))
            {
                CloseClient(client);
                return;
            }
            if (lastStyle is { } style) head.Append(StyleFrame(style));
            foreach (var entry in zoneStyles.OrderBy(item => item.Key))
                head.Append(ZoneStyleFrame(entry.Key, entry.Value));
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var entry in activeZoneEvents.OrderBy(item => item.Key))
                if (entry.Value.ExpiresAt > now)
                {
                    var zonePayload = new SortedDictionary<string, object>(entry.Value.Payload)
                    {
                        ["duration"] = (int)Math.Max(100, entry.Value.ExpiresAt - now),
                    };
                    head.Append(Frame("zone", zonePayload));
                }
            if (activeSubtitle is { } live && live.ExpiresAt > now)
            {
                var payload = new SortedDictionary<string, object>(live.Payload)
                {
                    ["duration"] = (int)Math.Max(100, live.ExpiresAt - now),
                };
                head.Append(Frame("subtitle", payload));
            }
            else
            {
                // An empty snapshot is authoritative too. A browser that missed
                // a clear while disconnected must not retain its previous text.
                head.Append(Frame("clear", new SortedDictionary<string, object> { ["revision"] = subtitleRevision }));
            }
            clients.Add(client);
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await client.Stream.WriteAsync(Encoding.UTF8.GetBytes(head.ToString()), timeout.Token);
        }
        catch
        {
            Remove(client);
            return;
        }
        var writer = WriteLoop(client);
        try
        {
            ClientsChanged?.Invoke(ConnectedClients);
            await WatchForClose(client);
        }
        finally
        {
            Remove(client);
            await writer.ConfigureAwait(false);
        }
    }

    /// <summary>İstemci bağlantıyı kapattığında listeden çıkarır.</summary>
    private async Task WatchForClose(Client client)
    {
        var buffer = new byte[1024];
        try
        {
            while (await client.Stream.ReadAsync(buffer) > 0) { }
        }
        catch { }
        Remove(client);
    }

    private void Remove(Client client)
    {
        int count;
        lock (gate)
        {
            if (!clients.Remove(client)) return;
            count = clients.Count;
        }
        CloseClient(client);
        ClientsChanged?.Invoke(count);
    }

    private static void CloseClient(Client client)
    {
        client.Outbox.Writer.TryComplete();
        client.Tcp.Dispose();
    }

    private void Broadcast(string frame)
    {
        lock (gate)
        {
            if (clients.Count == 0) return;
            var bytes = Encoding.UTF8.GetBytes(frame);
            foreach (var client in clients)
            {
                // Never wait for a slow browser while holding the state lock.
                // Disconnect on overflow; reconnect receives the latest snapshot.
                if (!client.Outbox.Writer.TryWrite(bytes)) CloseClient(client);
            }
        }
    }

    private async Task WriteLoop(Client client)
    {
        try
        {
            await foreach (var bytes in client.Outbox.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await client.Stream.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            Remove(client);
        }
    }

    /// <summary>Sessizce kaybolan TV'ler (fişten çekme, Wi-Fi kopması) TCP canlılık denetimiyle fark edilir.</summary>
    private static void EnableKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (SocketException) { }
    }

    /// <summary>
    /// Örtme yerleşiminde TV iki zemin çizer: İngilizce altyazıyı örten kutu ve çevirinin kendi zemini. Boyları farklı
    /// olduğu için arkada iki ayrı çubuk görünüyordu. Çevirinin kendi zemini kapatılır (yalnız örtü kalır), önceki
    /// satır da üstüne yığılmaz; örtü kutusu çeviriye göre büyütülür (<see cref="CoverFit"/>).
    /// </summary>
    private static string StyleFrame(SubtitleStyle style) =>
        Frame("style", new SortedDictionary<string, object>
        {
            ["background"] = style.Placement == SubtitlePlacement.Cover ? 0 : Math.Clamp(style.Background, 0, 100),
            ["bold"] = style.Bold,
            ["bottomPercent"] = style.BottomPercent,
            ["fontSize"] = style.FontSize,
            ["placement"] = style.Placement.ToString().ToLowerInvariant(),
            // Konuşmacı adının rengi ("" kapalı): yazı sarıysa ad açık mavi, değilse sarı yazılır (yeni TV uygulaması).
            ["speakerColor"] = !style.SpeakerColor ? "" : style.TextColor == SubtitleTextColor.Yellow ? "#64D2FF" : "#FFD60A",
            ["stackPrevious"] = style.StackPrevious && style.Placement != SubtitlePlacement.Cover,
            ["textColor"] = style.TextColor.ToString().ToLowerInvariant(),
        });

    private static string Frame(string name, SortedDictionary<string, object> json) =>
        $"event: {name}\ndata: {JsonSerializer.Serialize(json, JsonOptions)}\n\n";
}

