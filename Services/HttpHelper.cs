using System.Net;
using System.Net.Http;

namespace ParsIptvWin.Services;

public static class HttpHelper
{
    public const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    public static HttpClient Client { get; private set; } = CreateClient(null);

    public static void ApplyProxy(ProxyConfig? cfg)
    {
        var next = CreateClient(cfg);
        var old = Client;
        Client = next;
        // Let in-flight requests finish gracefully without hard-disposing mid-read
        _ = Task.Delay(5000).ContinueWith(_ => { try { old.Dispose(); } catch { } });
    }

    private static HttpClient CreateClient(ProxyConfig? cfg)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };

        if (cfg != null && cfg.IsValid)
        {
            var webProxy = new WebProxy(cfg.BuildNetProxyUri());
            if (!string.IsNullOrEmpty(cfg.Username))
                webProxy.Credentials = new NetworkCredential(cfg.Username, cfg.Password ?? "");
            handler.UseProxy = true;
            handler.Proxy = webProxy;
        }
        else
        {
            handler.UseProxy = true;
        }

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }
}
