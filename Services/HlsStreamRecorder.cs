using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace ParsIptvWin.Services;

public class HlsStreamRecorder
{
    private CancellationTokenSource? _cts;
    private Task? _task;

    public bool IsRecording => _task is { IsCompleted: false };
    public string OutputPath { get; private set; } = "";
    public long BytesWritten { get; private set; }

    public void Start(
        string streamUrl,
        string channelName,
        bool isRadio,
        Action<TimeSpan, long> onProgress,
        Action<bool, string, long, string?> onFinished)
    {
        if (IsRecording) return;

        var targetBase = isRadio
            ? Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)
            : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        var saveDir = Path.Combine(targetBase, "PARS-IPTV");
        Directory.CreateDirectory(saveDir);

        var safeName = Regex.Replace(channelName, @"[^\p{L}\p{N}_-]+", "_").Trim('_');
        if (safeName.Length > 28) safeName = safeName[..28];
        if (string.IsNullOrEmpty(safeName)) safeName = isRadio ? "Radio" : "Channel";

        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        OutputPath = isRadio
            ? Path.Combine(saveDir, $"PARS_Radio_{safeName}_{stamp}.mp3")
            : Path.Combine(saveDir, $"PARS_IPTV_{safeName}_{stamp}.ts");
        BytesWritten = 0;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var startedAt = DateTime.UtcNow;

        _task = Task.Run(async () =>
        {
            string? err = null;
            try
            {
                await using var fs = new FileStream(OutputPath, FileMode.Create, FileAccess.Write, FileShare.Read);

                if (streamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                {
                    await RecordHlsAsync(streamUrl, fs, startedAt, onProgress, token);
                }
                else
                {
                    using var resp = await HttpHelper.Client.GetAsync(streamUrl, HttpCompletionOption.ResponseHeadersRead, token);
                    resp.EnsureSuccessStatusCode();
                    await using var input = await resp.Content.ReadAsStreamAsync(token);
                    var buffer = new byte[16384];
                    int read;
                    while ((read = await input.ReadAsync(buffer, token)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, read), token);
                        BytesWritten += read;
                        onProgress(DateTime.UtcNow - startedAt, BytesWritten);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }
            finally
            {
                if (BytesWritten == 0 && File.Exists(OutputPath))
                {
                    try { File.Delete(OutputPath); } catch { }
                }
                onFinished(BytesWritten > 0, OutputPath, BytesWritten, BytesWritten == 0 ? (err ?? "داده‌ای ضبط نشد") : null);
            }
        }, token);
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
    }

    private async Task RecordHlsAsync(
        string initialUrl,
        FileStream fs,
        DateTime startedAt,
        Action<TimeSpan, long> onProgress,
        CancellationToken token)
    {
        var mediaUrl = initialUrl;
        var variants = await HlsVariantService.FetchVariantsAsync(initialUrl);
        if (variants.Count > 0)
            mediaUrl = variants[0].Url;

        var seen = new HashSet<string>();

        while (!token.IsCancellationRequested)
        {
            string playlist;
            try
            {
                playlist = await HttpHelper.Client.GetStringAsync(mediaUrl, token);
            }
            catch
            {
                await Task.Delay(1500, token);
                continue;
            }

            if (playlist.Contains("#EXT-X-STREAM-INF"))
            {
                var sub = await HlsVariantService.FetchVariantsAsync(mediaUrl);
                if (sub.Count > 0) mediaUrl = sub[0].Url;
                continue;
            }

            var baseUri = new Uri(mediaUrl);
            var lines = playlist.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
            var targetDur = 4;
            var segs = new List<string>();

            foreach (var line in lines)
            {
                if (line.StartsWith("#EXT-X-TARGETDURATION:"))
                {
                    if (int.TryParse(line.Split(':').Last().Trim(), out var d))
                        targetDur = Math.Clamp(d, 2, 12);
                }
                else if (!line.StartsWith("#"))
                {
                    var segUrl = Uri.TryCreate(baseUri, line, out var u) ? u.ToString() : line;
                    segs.Add(segUrl);
                }
            }

            var toFetch = (seen.Count == 0 && segs.Count > 2) ? segs.TakeLast(2) : segs;
            foreach (var seg in toFetch)
            {
                token.ThrowIfCancellationRequested();
                if (!seen.Add(seg)) continue;

                try
                {
                    var data = await HttpHelper.Client.GetByteArrayAsync(seg, token);
                    await fs.WriteAsync(data, token);
                    await fs.FlushAsync(token);
                    BytesWritten += data.Length;
                    onProgress(DateTime.UtcNow - startedAt, BytesWritten);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                }
            }

            onProgress(DateTime.UtcNow - startedAt, BytesWritten);
            await Task.Delay(Math.Clamp(targetDur * 500, 1000, 4000), token);
        }
    }
}
