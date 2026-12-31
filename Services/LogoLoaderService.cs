using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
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
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
    }

    public static async Task<BitmapSource?> LoadOrGenerateLogoAsync(
        string? url, string name, string group, bool isRadio, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(url))
        {
            var remote = await LoadLogoAsync(url, ct).ConfigureAwait(false);
            if (remote != null) return remote;
        }

        // Always provide a crisp vector badge for radios (and any TV channel missing a remote logo)
        return CreateBrandedFallbackLogo(name, group, isRadio);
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
                var cachedBytes = await File.ReadAllBytesAsync(cachePath, ct).ConfigureAwait(false);
                var bmp = BytesToWpfBitmap(cachedBytes);
                if (bmp != null) return bmp;
            }
            catch { }
        }

        byte[]? raw = await DownloadWithRetryAsync(url, ct).ConfigureAwait(false);
        if (raw == null || raw.Length < 16) return null;

        byte[]? pngBytes = DecodeToPngBytes(raw, url);
        if (pngBytes == null || pngBytes.Length == 0) return null;

        try { await File.WriteAllBytesAsync(cachePath, pngBytes, ct).ConfigureAwait(false); } catch { }
        return BytesToWpfBitmap(pngBytes);
    }

    public static BitmapSource? CreateBrandedFallbackLogo(string name, string group, bool isRadio)
    {
        try
        {
            const int size = 128;
            using var bmp = new SKBitmap(size, size, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var canvas = new SKCanvas(bmp);
            canvas.Clear(SKColors.Transparent);

            var (c1, c2) = PickPalette(name, group, isRadio);

            using var bgPaint = new SKPaint
            {
                IsAntialias = true,
                Shader = SKShader.CreateLinearGradient(
                    new SKPoint(0, 0),
                    new SKPoint(size, size),
                    new[] { c1, c2 },
                    null,
                    SKShaderTileMode.Clamp)
            };

            var rect = new SKRect(4, 4, size - 4, size - 4);
            canvas.DrawRoundRect(rect, 24, 24, bgPaint);

            // Subtle glossy highlight arc at top
            using var glossPaint = new SKPaint
            {
                IsAntialias = true,
                Color = new SKColor(255, 255, 255, 34)
            };
            canvas.DrawCircle(size * 0.25f, size * 0.12f, size * 0.42f, glossPaint);

            // Crisp border ring
            using var borderPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2.5f,
                Color = new SKColor(255, 255, 255, 70)
            };
            canvas.DrawRoundRect(rect, 24, 24, borderPaint);

            if (isRadio)
            {
                DrawRadioEmblem(canvas, size, name);
            }
            else
            {
                DrawTvEmblem(canvas, size, name);
            }

            canvas.Flush();
            using var img = SKImage.FromBitmap(bmp);
            using var encoded = img.Encode(SKEncodedImageFormat.Png, 95);
            var bytes = encoded?.ToArray();
            return bytes != null ? BytesToWpfBitmap(bytes) : null;
        }
        catch
        {
            return null;
        }
    }

    private static void DrawRadioEmblem(SKCanvas canvas, int size, string name)
    {
        float cx = size * 0.5f;
        float cy = size * 0.44f;

        using var stroke = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 5.5f,
            StrokeCap = SKStrokeCap.Round,
            Color = SKColors.White
        };

        using var fill = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = SKColors.White
        };

        // Broadcast center dot
        canvas.DrawCircle(cx, cy, 8.5f, fill);

        // Broadcast waves left & right
        foreach (float r in new[] { 20f, 33f })
        {
            var arcRect = new SKRect(cx - r, cy - r, cx + r, cy + r);
            canvas.DrawArc(arcRect, -42, 84, false, stroke);
            canvas.DrawArc(arcRect, 138, 84, false, stroke);
        }

        // Small transmitter stand
        canvas.DrawLine(cx, cy + 9f, cx, cy + 29f, stroke);

        // Bottom pill with short Latin/Numeric tag (e.g. FM, 670, AI, 1..4)
        var badge = ExtractShortBadge(name, "FM");
        using var pillBg = new SKPaint
        {
            IsAntialias = true,
            Color = new SKColor(0, 0, 0, 95)
        };
        canvas.DrawRoundRect(new SKRect(24, 84, size - 24, 112), 12, 12, pillBg);

        using var tf = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold) ?? SKTypeface.Default;
        using var txtPaint = new SKPaint
        {
            IsAntialias = true,
            Color = SKColors.White,
            TextSize = 18f,
            Typeface = tf,
            TextAlign = SKTextAlign.Center
        };
        canvas.DrawText(badge, cx, 104.5f, txtPaint);
    }

    private static void DrawTvEmblem(SKCanvas canvas, int size, string name)
    {
        float cx = size * 0.5f;
        using var stroke = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 5f,
            StrokeCap = SKStrokeCap.Round,
            Color = SKColors.White
        };

        // Minimalist TV screen outline
        canvas.DrawRoundRect(new SKRect(24, 24, size - 24, 76), 10, 10, stroke);
        canvas.DrawLine(cx - 14, 84, cx + 14, 84, stroke);

        var badge = ExtractShortBadge(name, "TV");
        using var tf = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold) ?? SKTypeface.Default;
        using var txtPaint = new SKPaint
        {
            IsAntialias = true,
            Color = SKColors.White,
            TextSize = 18f,
            Typeface = tf,
            TextAlign = SKTextAlign.Center
        };
        canvas.DrawText(badge, cx, 108f, txtPaint);
    }

    private static string ExtractShortBadge(string name, string fallback)
    {
        // Prefer crisp ASCII short tokens like 670, AI, T2, AFN, FM, 1-4
        var mNum = Regex.Match(name ?? "", @"\b(670|T2|AFN|PMC|AI)\b", RegexOptions.IgnoreCase);
        if (mNum.Success) return mNum.Value.ToUpperInvariant();

        var mDigit = Regex.Match(name ?? "", @"[1-9]");
        if (mDigit.Success && (name ?? "").Contains("نوستالژی")) return $"FM {mDigit.Value}";

        var mEng = Regex.Matches(name ?? "", @"[A-Za-z]+");
        foreach (Match m in mEng)
        {
            var w = m.Value;
            if (w.Equals("Radio", StringComparison.OrdinalIgnoreCase) || w.Equals("Persian", StringComparison.OrdinalIgnoreCase))
                continue;
            return w.Length <= 4 ? w.ToUpperInvariant() : w[..3].ToUpperInvariant();
        }
        return fallback;
    }

    private static (SKColor, SKColor) PickPalette(string name, string group, bool isRadio)
    {
        if (isRadio)
        {
            if (group.Contains("خبری")) return (SKColor.Parse("#0284C7"), SKColor.Parse("#1E3A8A"));
            if (group.Contains("گفتگو")) return (SKColor.Parse("#E11D48"), SKColor.Parse("#881337"));
            if (group.Contains("موسیقی")) return (SKColor.Parse("#9333EA"), SKColor.Parse("#4C1D95"));
            if (group.Contains("نوستالژی")) return (SKColor.Parse("#D97706"), SKColor.Parse("#78350F"));
            if (group.Contains("فرهنگی")) return (SKColor.Parse("#059669"), SKColor.Parse("#064E3B"));
        }

        // Deterministic fallback palette by hash
        var hash = Math.Abs((name ?? "").GetHashCode());
        var palettes = new (string, string)[]
        {
            ("#0EA5E9", "#1D4ED8"),
            ("#8B5CF6", "#5B21B6"),
            ("#EC4899", "#9D174D"),
            ("#10B981", "#047857"),
            ("#F59E0B", "#B45309")
        };
        var p = palettes[hash % palettes.Length];
        return (SKColor.Parse(p.Item1), SKColor.Parse(p.Item2));
    }

    private static async Task<byte[]?> DownloadWithRetryAsync(string url, CancellationToken ct)
    {
        var isWikimedia = url.Contains("wikimedia.org", StringComparison.OrdinalIgnoreCase);
        var userAgents = isWikimedia
            ? new[]
            {
                "PARS-IPTV/3.0 (Windows; +https://github.com/YounesH-Dev/PARS-IPTV-Windows)",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
            }
            : new[]
            {
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
                "PARS-IPTV/3.0 (Windows)"
            };

        var http = ProxyManager.Current.IsValid ? HttpHelper.Client : LogoHttp;
        for (int attempt = 0; attempt < userAgents.Length; attempt++)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", userAgents[attempt]);
                req.Headers.TryAddWithoutValidation("Accept", "image/webp,image/apng,image/svg+xml,image/png,image/jpeg,image/*;q=0.8,*/*;q=0.5");
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    var data = await resp.Content.ReadAsByteArrayAsync(timeoutCts.Token).ConfigureAwait(false);
                    if (data.Length >= 16) return data;
                }
            }
            catch { }

            if (attempt + 1 < userAgents.Length)
            {
                try { await Task.Delay(200, ct).ConfigureAwait(false); } catch { break; }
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
