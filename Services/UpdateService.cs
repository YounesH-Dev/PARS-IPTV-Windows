using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace ParsIptvWin.Services;

public record UpdateCheckResult(
    bool Success,
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string? SetupDownloadUrl,
    string ReleasePageUrl,
    string Message
);

public static class UpdateService
{
    private const string RepoOwner = "YounesH-Dev";
    private const string RepoName = "PARS-IPTV-Windows";
    private const string LatestApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    public const string ReleasesPageUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases";

    private static Version NormalizeVersion(Version v) =>
        new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    private static string FormatVersion(Version v) =>
        v.Revision > 0 ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}.{v.Revision}" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

    public static Version GetCurrentVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        return v != null ? NormalizeVersion(v) : new Version(6, 0, 9, 2);
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        var current = GetCurrentVersion();
        var currentStr = FormatVersion(current);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestApiUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", $"PARS-IPTV/{currentStr}");
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using var resp = await HttpHelper.Client.SendAsync(req, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(
                    true, false, currentStr, currentStr, null, ReleasesPageUrl,
                    "هنوز نسخه جدیدی منتشر نشده است."
                );
            }

            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tagName = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
            var htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? (urlEl.GetString() ?? ReleasesPageUrl) : ReleasesPageUrl;

            var cleanTag = tagName.TrimStart('v', 'V').Split('-')[0];
            Version.TryParse(cleanTag, out var parsedRemote);
            var remoteVer = parsedRemote != null ? NormalizeVersion(parsedRemote) : current;
            var latestStr = FormatVersion(remoteVer);

            string? setupUrl = null;
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    var dl = asset.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? "") : "";
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(dl))
                    {
                        setupUrl = dl;
                        break;
                    }
                }
            }

            bool hasUpdate = remoteVer > current;
            var msg = hasUpdate
                ? $"نسخه جدید {latestStr} آماده دانلود و نصب است!"
                : $"شما از آخرین نسخه ({currentStr}) استفاده می‌کنید.";

            return new UpdateCheckResult(true, hasUpdate, currentStr, latestStr, setupUrl, htmlUrl, msg);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                false, false, currentStr, currentStr, null, ReleasesPageUrl,
                "خطا در بررسی به‌روزرسانی. لطفاً اتصال اینترنت را بررسی کنید."
            );
        }
    }

    public static async Task<string> DownloadInstallerAsync(string url, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"PARS-IPTV-Update-{DateTime.Now:yyyyMMddHHmmss}.exe");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "PARS-IPTV-Updater/2.2");

        using var resp = await HttpHelper.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        var total = resp.Content.Headers.ContentLength ?? -1L;
        await using var input = await resp.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None);

        var buffer = new byte[32768];
        long readTotal = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            readTotal += read;
            if (total > 0)
                progress?.Report((int)Math.Clamp(readTotal * 100 / total, 0, 100));
        }

        progress?.Report(100);
        return tempPath;
    }

    public static void LaunchUrl(string url)
    {
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
}
