using System.Text.RegularExpressions;

namespace ParsIptvWin.Services;

public record HlsQualityOption(string Label, string ShortLabel, string Url, int Height, long Bandwidth, string? AudioUrl = null);

public static class HlsVariantService
{
    private static readonly Regex ResRegex = new(@"RESOLUTION=(\d+)x(\d+)", RegexOptions.Compiled);
    private static readonly Regex BwRegex = new(@"BANDWIDTH=(\d+)", RegexOptions.Compiled);
    private static readonly Regex AudioGroupRegex = new(@"AUDIO=""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex GroupIdRegex = new(@"GROUP-ID=""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex UriRegex = new(@"URI=""([^""]+)""", RegexOptions.Compiled);

    public static async Task<List<HlsQualityOption>> FetchVariantsAsync(string masterUrl)
    {
        var results = new List<HlsQualityOption>();
        if (!masterUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
            return results;

        try
        {
            var text = await HttpHelper.Client.GetStringAsync(masterUrl);
            if (!text.Contains("#EXT-X-STREAM-INF"))
                return results;

            var baseUri = new Uri(masterUrl);
            var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();

            var audioGroups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines)
            {
                if (!line.StartsWith("#EXT-X-MEDIA:", StringComparison.OrdinalIgnoreCase)) continue;
                if (!line.Contains("TYPE=AUDIO", StringComparison.OrdinalIgnoreCase)) continue;
                var gm = GroupIdRegex.Match(line);
                var um = UriRegex.Match(line);
                if (gm.Success && um.Success)
                {
                    var groupId = gm.Groups[1].Value;
                    var resolvedAudio = Uri.TryCreate(baseUri, um.Groups[1].Value, out var fullA) ? fullA.ToString() : um.Groups[1].Value;
                    if (!audioGroups.ContainsKey(groupId) || line.Contains("DEFAULT=YES", StringComparison.OrdinalIgnoreCase))
                        audioGroups[groupId] = resolvedAudio;
                }
            }

            int pendingHeight = 0;
            long pendingBw = 0;
            string? pendingAudioUrl = null;
            bool expectingUrl = false;

            foreach (var line in lines)
            {
                if (line.StartsWith("#EXT-X-STREAM-INF"))
                {
                    var rm = ResRegex.Match(line);
                    pendingHeight = rm.Success && int.TryParse(rm.Groups[2].Value, out var h) ? h : 0;
                    var bm = BwRegex.Match(line);
                    pendingBw = bm.Success && long.TryParse(bm.Groups[1].Value, out var b) ? b : 0;
                    var am = AudioGroupRegex.Match(line);
                    pendingAudioUrl = am.Success && audioGroups.TryGetValue(am.Groups[1].Value, out var aUrl) ? aUrl : null;
                    expectingUrl = true;
                }
                else if (!line.StartsWith("#") && expectingUrl)
                {
                    var resolved = Uri.TryCreate(baseUri, line, out var full) ? full.ToString() : line;
                    var resTag = pendingHeight > 0 ? $"{pendingHeight}p" : "استریم";
                    var hdTag = pendingHeight >= 1080 ? " (Full HD)" : (pendingHeight >= 720 ? " (HD)" : "");
                    var bwTag = pendingBw > 0
                        ? (pendingBw >= 1_000_000 ? $" — {pendingBw / 1_000_000.0:0.0} Mbps" : $" — {pendingBw / 1000} Kbps")
                        : "";
                    results.Add(new HlsQualityOption($"{resTag}{hdTag}{bwTag}", resTag, resolved, pendingHeight, pendingBw, pendingAudioUrl));
                    expectingUrl = false;
                }
            }
        }
        catch
        {
        }

        return results
            .OrderByDescending(x => x.Height)
            .ThenByDescending(x => x.Bandwidth)
            .ToList();
    }
}
