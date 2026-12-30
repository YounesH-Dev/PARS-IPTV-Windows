using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ParsIptvWin.Services;

public sealed class ProxyConfig
{
    public bool Enabled { get; set; } = false;
    public string Type { get; set; } = "socks5"; // "socks5" or "http"
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 10808;
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";

    public bool IsValid => Enabled && !string.IsNullOrWhiteSpace(Host) && Port is > 0 and <= 65535;
    public bool IsSocks5 => string.Equals(Type, "socks5", StringComparison.OrdinalIgnoreCase);

    public string BuildNetProxyUri()
    {
        var scheme = IsSocks5 ? "socks5" : "http";
        return $"{scheme}://{Host.Trim()}:{Port}";
    }

    public string BuildHttpProxyUrlWithAuth()
    {
        var h = Host.Trim();
        if (!string.IsNullOrEmpty(Username))
        {
            var u = Uri.EscapeDataString(Username);
            var p = Uri.EscapeDataString(Password ?? "");
            return $"http://{u}:{p}@{h}:{Port}";
        }
        return $"http://{h}:{Port}";
    }
}

/// <summary>
/// Manages persistent HTTP & SOCKS5 proxy settings and runs an in-process local
/// HTTP-CONNECT -> SOCKS5 bridge so libmpv/FFmpeg seamlessly streams through SOCKS5
/// (with remote DNS resolution and optional RFC 1929 username/password auth).
/// </summary>
public static class ProxyManager
{
    private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PARS-IPTV");

    private static readonly string SettingsFile = Path.Combine(SettingsDir, "proxy_settings.json");

    private static readonly object SyncLock = new();
    private static LocalSocks5Bridge? _socksBridge;

    public static ProxyConfig Current { get; private set; } = Load();
    public static string EffectiveMpvProxyUrl { get; private set; } = "";

    public static ProxyConfig Load()
    {
        try
        {
            if (File.Exists(SettingsFile))
            {
                var json = File.ReadAllText(SettingsFile, Encoding.UTF8);
                var cfg = JsonSerializer.Deserialize<ProxyConfig>(json);
                if (cfg != null)
                {
                    cfg.Type = string.Equals(cfg.Type, "http", StringComparison.OrdinalIgnoreCase) ? "http" : "socks5";
                    return cfg;
                }
            }
        }
        catch { }
        return new ProxyConfig();
    }

    public static void SaveAndApply(ProxyConfig cfg)
    {
        cfg.Type = string.Equals(cfg.Type, "http", StringComparison.OrdinalIgnoreCase) ? "http" : "socks5";
        cfg.Host = (cfg.Host ?? "").Trim();

        try
        {
            Directory.CreateDirectory(SettingsDir);
            var json = JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsFile, json, Encoding.UTF8);
        }
        catch { }

        Apply(cfg);
    }

    public static void Apply(ProxyConfig cfg)
    {
        lock (SyncLock)
        {
            Current = cfg;
            StopBridgeLocked();

            if (!cfg.IsValid)
            {
                EffectiveMpvProxyUrl = "";
                HttpHelper.ApplyProxy(null);
                return;
            }

            HttpHelper.ApplyProxy(cfg);

            if (cfg.IsSocks5)
            {
                try
                {
                    _socksBridge = new LocalSocks5Bridge(cfg.Host, cfg.Port, cfg.Username, cfg.Password);
                    _socksBridge.Start();
                    EffectiveMpvProxyUrl = $"http://127.0.0.1:{_socksBridge.LocalPort}";
                }
                catch
                {
                    EffectiveMpvProxyUrl = "";
                }
            }
            else
            {
                EffectiveMpvProxyUrl = cfg.BuildHttpProxyUrlWithAuth();
            }
        }
    }

    public static void Shutdown()
    {
        lock (SyncLock)
        {
            StopBridgeLocked();
        }
    }

    private static void StopBridgeLocked()
    {
        if (_socksBridge != null)
        {
            try { _socksBridge.Dispose(); } catch { }
            _socksBridge = null;
        }
    }

    public static async Task<(bool Ok, string Message)> TestProxyAsync(ProxyConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.Host) || cfg.Port is <= 0 or > 65535)
            return (false, "آدرس سرور یا پورت نامعتبر است.");

        var sw = Stopwatch.StartNew();
        try
        {
            var webProxy = new WebProxy(cfg.BuildNetProxyUri());
            if (!string.IsNullOrEmpty(cfg.Username))
                webProxy.Credentials = new NetworkCredential(cfg.Username, cfg.Password ?? "");

            using var handler = new SocketsHttpHandler
            {
                UseProxy = true,
                Proxy = webProxy,
                ConnectTimeout = TimeSpan.FromSeconds(8),
                AllowAutoRedirect = true
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(HttpHelper.UserAgent);

            using var resp = await client.GetAsync("https://www.google.com/generate_204", HttpCompletionOption.ResponseHeadersRead);
            sw.Stop();
            if ((int)resp.StatusCode is >= 200 and < 400)
                return (true, $"اتصال موفق از طریق {cfg.Type.ToUpperInvariant()} ({sw.ElapsedMilliseconds} میلی‌ثانیه)");

            return (false, $"پراکسی پاسخ داد ولی کد وضعیت {(int)resp.StatusCode} دریافت شد.");
        }
        catch (Exception ex)
        {
            sw.Stop();
            var root = ex.InnerException?.Message ?? ex.Message;
            return (false, $"خطا در اتصال به پراکسی: {root}");
        }
    }
}

/// <summary>
/// Lightweight local HTTP/HTTPS proxy server that forwards every request over an upstream SOCKS5 proxy.
/// </summary>
internal sealed class LocalSocks5Bridge : IDisposable
{
    private readonly string _socksHost;
    private readonly int _socksPort;
    private readonly string _username;
    private readonly string _password;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();

    public int LocalPort { get; private set; }

    public LocalSocks5Bridge(string socksHost, int socksPort, string? username, string? password)
    {
        _socksHost = socksHost.Trim();
        _socksPort = socksPort;
        _username = username ?? "";
        _password = password ?? "";
        _listener = new TcpListener(IPAddress.Loopback, 0);
    }

    public void Start()
    {
        _listener.Start();
        LocalPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var clientStream = client.GetStream();

                var headerBytes = await ReadHttpHeadersAsync(clientStream, ct);
                if (headerBytes == null || headerBytes.Length == 0) return;

                var headerText = Encoding.ASCII.GetString(headerBytes);
                var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
                if (lines.Length == 0) return;

                var reqParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                if (reqParts.Length < 3) return;

                var method = reqParts[0].ToUpperInvariant();
                var target = reqParts[1];
                var version = reqParts[2];

                string destHost;
                int destPort;
                bool isConnect = method == "CONNECT";
                byte[]? rewrittenRequest = null;

                if (isConnect)
                {
                    var colonIdx = target.LastIndexOf(':');
                    if (colonIdx <= 0 || !int.TryParse(target[(colonIdx + 1)..], out destPort))
                        return;
                    destHost = target[..colonIdx].Trim('[', ']');
                }
                else
                {
                    if (!Uri.TryCreate(target, UriKind.Absolute, out var uri))
                        return;
                    destHost = uri.Host;
                    destPort = uri.Port > 0 ? uri.Port : 80;

                    var sb = new StringBuilder();
                    sb.Append($"{method} {uri.PathAndQuery} {version}\r\n");
                    for (int i = 1; i < lines.Length; i++)
                    {
                        var l = lines[i];
                        if (string.IsNullOrEmpty(l)) break;
                        if (l.StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase)) continue;
                        if (l.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase)) continue;
                        sb.Append(l).Append("\r\n");
                    }
                    sb.Append("\r\n");
                    rewrittenRequest = Encoding.ASCII.GetBytes(sb.ToString());
                }

                using var upstream = await ConnectViaSocks5Async(destHost, destPort, ct);
                if (upstream == null)
                {
                    var err = Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await clientStream.WriteAsync(err, ct);
                    return;
                }

                upstream.NoDelay = true;
                var upstreamStream = upstream.GetStream();

                if (isConnect)
                {
                    var ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                    await clientStream.WriteAsync(ok, ct);
                }
                else if (rewrittenRequest != null)
                {
                    await upstreamStream.WriteAsync(rewrittenRequest, ct);
                }

                using var linkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var t1 = RelayAsync(clientStream, upstreamStream, linkCts);
                var t2 = RelayAsync(upstreamStream, clientStream, linkCts);
                await Task.WhenAny(t1, t2);
                linkCts.Cancel();
            }
            catch { }
        }
    }

    private static async Task RelayAsync(Stream src, Stream dst, CancellationTokenSource cts)
    {
        try
        {
            await src.CopyToAsync(dst, 32768, cts.Token);
        }
        catch { }
    }

    private static async Task<byte[]?> ReadHttpHeadersAsync(Stream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[1];
        int matched = 0;
        while (ms.Length < 32768)
        {
            int n = await stream.ReadAsync(buf.AsMemory(0, 1), ct);
            if (n == 0) return null;
            byte b = buf[0];
            ms.WriteByte(b);
            if ((matched == 0 || matched == 2) && b == '\r') matched++;
            else if ((matched == 1 || matched == 3) && b == '\n') matched++;
            else matched = (b == '\r') ? 1 : 0;

            if (matched == 4) return ms.ToArray();
        }
        return null;
    }

    private async Task<TcpClient?> ConnectViaSocks5Async(string destHost, int destPort, CancellationToken ct)
    {
        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(_socksHost, _socksPort, ct);
            var s = tcp.GetStream();

            bool useAuth = !string.IsNullOrEmpty(_username);
            byte[] greeting = useAuth
                ? new byte[] { 0x05, 0x02, 0x00, 0x02 }
                : new byte[] { 0x05, 0x01, 0x00 };
            await s.WriteAsync(greeting, ct);

            var resp = new byte[2];
            await ReadExactAsync(s, resp, 2, ct);
            if (resp[0] != 0x05) { tcp.Dispose(); return null; }

            if (resp[1] == 0x02)
            {
                if (!useAuth) { tcp.Dispose(); return null; }
                var uBytes = Encoding.UTF8.GetBytes(_username);
                var pBytes = Encoding.UTF8.GetBytes(_password);
                var authReq = new byte[3 + uBytes.Length + pBytes.Length];
                authReq[0] = 0x01;
                authReq[1] = (byte)uBytes.Length;
                Buffer.BlockCopy(uBytes, 0, authReq, 2, uBytes.Length);
                authReq[2 + uBytes.Length] = (byte)pBytes.Length;
                Buffer.BlockCopy(pBytes, 0, authReq, 3 + uBytes.Length, pBytes.Length);
                await s.WriteAsync(authReq, ct);

                var authResp = new byte[2];
                await ReadExactAsync(s, authResp, 2, ct);
                if (authResp[1] != 0x00) { tcp.Dispose(); return null; }
            }
            else if (resp[1] != 0x00)
            {
                tcp.Dispose();
                return null;
            }

            // CONNECT request with ATYP = 0x03 (Domain Name for remote DNS resolution)
            var hostBytes = Encoding.ASCII.GetBytes(destHost);
            if (hostBytes.Length > 255) { tcp.Dispose(); return null; }

            var req = new byte[4 + 1 + hostBytes.Length + 2];
            req[0] = 0x05; // VER
            req[1] = 0x01; // CMD = CONNECT
            req[2] = 0x00; // RSV
            req[3] = 0x03; // ATYP = DOMAINNAME
            req[4] = (byte)hostBytes.Length;
            Buffer.BlockCopy(hostBytes, 0, req, 5, hostBytes.Length);
            req[5 + hostBytes.Length] = (byte)((destPort >> 8) & 0xFF);
            req[6 + hostBytes.Length] = (byte)(destPort & 0xFF);
            await s.WriteAsync(req, ct);

            var repHdr = new byte[4];
            await ReadExactAsync(s, repHdr, 4, ct);
            if (repHdr[0] != 0x05 || repHdr[1] != 0x00) { tcp.Dispose(); return null; }

            int addrLen = repHdr[3] switch
            {
                0x01 => 4,
                0x04 => 16,
                0x03 => await ReadByteAsync(s, ct),
                _ => -1
            };
            if (addrLen < 0) { tcp.Dispose(); return null; }

            var drain = new byte[addrLen + 2];
            await ReadExactAsync(s, drain, drain.Length, ct);
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            return null;
        }
    }

    private static async Task ReadExactAsync(Stream s, byte[] buf, int count, CancellationToken ct)
    {
        int offset = 0;
        while (offset < count)
        {
            int n = await s.ReadAsync(buf.AsMemory(offset, count - offset), ct);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
    }

    private static async Task<int> ReadByteAsync(Stream s, CancellationToken ct)
    {
        var b = new byte[1];
        await ReadExactAsync(s, b, 1, ct);
        return b[0];
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}
