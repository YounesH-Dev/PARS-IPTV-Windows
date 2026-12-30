using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using SkiaSharp;
using Svg.Skia;

namespace ParsIptvWin.Services;

public static class LogoLoaderService
{
    private static readonly string CacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PARS-IPTV",
        "LogoCache"
    );

    private static readonly HttpClient LogoHttp = CreateLogoClient();

    private static HttpClient CreateLogoClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        return client;
    }

    public static async Task<BitmapSource?> LoadLogoAsync(string url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;

        try { Directory.CreateDirectory(CacheDir); } catch { }

        var cachePath = Path.Combine(CacheDir, ComputeHash(url) + ".png");
        if (File.Exists(cachePath))
        {
            try
            {
                var cachedBytes = await File.ReadAllBytesAsync(cachePath, ct);
                var bmp = BytesToWpfBitmap(cachedBytes);
                if (bmp != null) return bmp;
            }
            catch { }
        }

        byte[]? raw = await DownloadWithRetryAsync(url, ct);
        if (raw == null || raw.Length < 16) return null;

        byte[]? pngBytes = DecodeToPngBytes(raw, url);
        if (pngBytes == null || pngBytes.Length == 0) return null;

        try { await File.WriteAllBytesAsync(cachePath, pngBytes, ct); } catch { }
        return BytesToWpfBitmap(pngBytes);
    }

    private static async Task<byte[]?> DownloadWithRetryAsync(string url, CancellationToken ct)
    {
        var isWikimedia = url.Contains("wikimedia.org", StringComparison.OrdinalIgnoreCase);
        var userAgents = isWikimedia
            ? new[]
            {
                "PARS-IPTV/2.1 (Windows; +https://github.com/YounesH-Dev/PARS-IPTV-Windows)",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
            }
            : new[]
            {
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
                "PARS-IPTV/2.1 (Windows)"
            };

        for (int attempt = 0; attempt < userAgents.Length; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", userAgents[attempt]);
                req.Headers.TryAddWithoutValidation("Accept", "image/webp,image/apng,image/svg+xml,image/png,image/jpeg,image/*;q=0.8,*/*;q=0.5");
                using var resp = await LogoHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (resp.IsSuccessStatusCode)
                {
                    var data = await resp.Content.ReadAsByteArrayAsync(ct);
                    if (data.Length >= 16) return data;
                }
            }
            catch
            {
            }

            if (attempt + 1 < userAgents.Length)
            {
                try { await Task.Delay(350, ct); } catch { break; }
            }
        }
        return null;
    }

    private static byte[]? DecodeToPngBytes(byte[] raw, string url)
    {
        try
        {
            bool looksLikeSvg = url.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) || LooksLikeSvgBytes(raw);
            if (looksLikeSvg)
            {
                return RenderSvgToPng(raw);
            }

            using var skBitmap = SKBitmap.Decode(raw);
            if (skBitmap == null || skBitmap.Width <= 0 || skBitmap.Height <= 0)
            {
                // Fallback: try SVG just in case extension was omitted
                return RenderSvgToPng(raw);
            }

            const int maxDim = 128;
            SKBitmap finalBmp = skBitmap;
            SKBitmap? resized = null;
            if (skBitmap.Width > maxDim || skBitmap.Height > maxDim)
            {
                float scale = Math.Min((float)maxDim / skBitmap.Width, (float)maxDim / skBitmap.Height);
                int nw = Math.Max(1, (int)Math.Round(skBitmap.Width * scale));
                int nh = Math.Max(1, (int)Math.Round(skBitmap.Height * scale));
                resized = skBitmap.Resize(new SKImageInfo(nw, nh), SKFilterQuality.High);
                if (resized != null) finalBmp = resized;
            }

            try
            {
                using var image = SKImage.FromBitmap(finalBmp);
                using var encoded = image.Encode(SKEncodedImageFormat.Png, 95);
                return encoded?.ToArray();
            }
            finally
            {
                resized?.Dispose();
            }
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? RenderSvgToPng(byte[] raw)
    {
        try
        {
            using var ms = new MemoryStream(raw);
            using var svg = new SKSvg();
            if (svg.Load(ms) == null || svg.Picture == null) return null;

            var bounds = svg.Picture.CullRect;
            if (bounds.Width <= 0 || bounds.Height <= 0) return null;

            const int canvasSize = 128;
            const float pad = 8f;
            float avail = canvasSize - pad * 2;
            float scale = Math.Min(avail / bounds.Width, avail / bounds.Height);
            float dx = (canvasSize - bounds.Width * scale) / 2f - bounds.Left * scale;
            float dy = (canvasSize - bounds.Height * scale) / 2f - bounds.Top * scale;

            using var bmp = new SKBitmap(canvasSize, canvasSize, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var canvas = new SKCanvas(bmp);
            canvas.Clear(SKColors.Transparent);
            canvas.Translate(dx, dy);
            canvas.Scale(scale);
            canvas.DrawPicture(svg.Picture);
            canvas.Flush();

            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 95);
            return data?.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static bool LooksLikeSvgBytes(byte[] raw)
    {
        int len = Math.Min(raw.Length, 256);
        var head = Encoding.UTF8.GetString(raw, 0, len).TrimStart();
        return head.StartsWith("<svg", StringComparison.OrdinalIgnoreCase)
            || (head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) && head.Contains("<svg", StringComparison.OrdinalIgnoreCase));
    }

    private static BitmapSource? BytesToWpfBitmap(byte[] pngBytes)
    {
        try
        {
            using var ms = new MemoryStream(pngBytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static string ComputeHash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes)[..24].ToLowerInvariant();
    }
}
