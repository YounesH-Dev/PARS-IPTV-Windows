using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.RegularExpressions;
using ParsIptvWin.Models;

namespace ParsIptvWin.Services;

public static class IransedaResolverService
{
    private static readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, List<string> Urls)> Cache = new();
    private static readonly Regex OgVideoRegex = new(@"property=[""']og:video(?::url)?[""']\s+content=[""'](https?://[^""']+\.m3u8[^""']*)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AnyM3u8Regex = new(@"https?://[^""'\s<>]+\.m3u8(?:\?[^""'\s<>]*)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Dictionary<string, string> TelewebionRadioSlugs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["IRIBRadioIran.ir"] = "radioiran",
        ["IRIBRadioJavan.ir"] = "radiojavan",
        ["IRIBRadioPayam.ir"] = "radiopayam",
        ["IRIBRadioVarzesh.ir"] = "radiovarzesh",
        ["IRIBRadioAva.ir"] = "radioava",
        ["IRIBRadioNamayesh.ir"] = "radionamayesh",
        ["IRIBRadioFarhang.ir"] = "radiofarhang",
        ["IRIBRadioEghtesad.ir"] = "radioeghtesad",
        ["IRIBRadioGoftego.ir"] = "radiogoftego",
        ["IRIBRadioSaba.ir"] = "radiosaba",
        ["IRIBRadioTehran.ir"] = "radiotehran",
        ["IRIBRadioMaaref.ir"] = "radiomaaref",
        ["IRIBRadioQuran.ir"] = "radioquran",
        ["IRIBRadioSalamat.ir"] = "radiosalamat",
        ["IRIBRadioZiarat.ir"] = "radioziarat",
        ["IRIBRadioTelavat.ir"] = "radiotelavat",
        ["IRIBRadioTartil.ir"] = "radiotartil"
    };

    public static async Task<List<string>> ResolveStreamCandidatesAsync(Channel channel, CancellationToken ct = default)
    {
        var cacheKey = !string.IsNullOrWhiteSpace(channel.IransedaCh) ? channel.IransedaCh : channel.TvgId;
        if (!string.IsNullOrWhiteSpace(cacheKey) &&
            Cache.TryGetValue(cacheKey, out var cached) &&
            cached.ExpiresUtc > DateTime.UtcNow &&
            cached.Urls.Count > 0)
        {
            return new List<string>(cached.Urls);
        }

        var result = new List<string>();
        void AddUnique(string? u)
        {
            if (string.IsNullOrWhiteSpace(u)) return;
            var clean = u.Trim().Replace("&amp;", "&");
            if (!result.Any(x => x.Equals(clean, StringComparison.OrdinalIgnoreCase)))
                result.Add(clean);
        }

        // 1) Official Iranseda live-player page (returns live HTTPS s1cdn3/s2cdn3 URL for both national & provincial stations)
        if (!string.IsNullOrWhiteSpace(channel.IransedaCh))
        {
            var playerUrl = $"https://player.iranseda.ir/live-player/?VALID=TRUE&CH={Uri.EscapeDataString(channel.IransedaCh)}";
            var liveFromPlayer = await FetchM3u8FromPageAsync(playerUrl, ct).ConfigureAwait(false);
            foreach (var u in liveFromPlayer.Where(x => x.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                AddUnique(u);
            foreach (var u in liveFromPlayer)
                AddUnique(u);

            // 2) Secondary Iranseda live page fallback
            if (result.Count == 0)
            {
                var radioPageUrl = $"https://radio.iranseda.ir/live/?VALID=TRUE&ch={Uri.EscapeDataString(channel.IransedaCh)}";
                var liveFromRadio = await FetchM3u8FromPageAsync(radioPageUrl, ct).ConfigureAwait(false);
                foreach (var u in liveFromRadio.Where(x => x.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                    AddUnique(u);
                foreach (var u in liveFromRadio)
                    AddUnique(u);
            }
        }

        // 3) Static HTTPS s1cdn3 fallback
        AddUnique(channel.StreamUrl);

        // 4) Legacy HTTP port 1935 fallback
        if (channel.StreamUrl.Contains("s1cdn3.iranseda.ir/", StringComparison.OrdinalIgnoreCase))
        {
            AddUnique(channel.StreamUrl.Replace("https://s1cdn3.iranseda.ir/", "http://s1.cdn1.iranseda.ir:1935/", StringComparison.OrdinalIgnoreCase));
        }

        // 5) Telewebion CDN fallback for national IRIB radios
        if (!string.IsNullOrWhiteSpace(channel.TvgId) && TelewebionRadioSlugs.TryGetValue(channel.TvgId, out var twSlug))
        {
            AddUnique($"https://ncdn.telewebion.ir/{twSlug}/live/playlist.m3u8");
        }

        if (!string.IsNullOrWhiteSpace(cacheKey) && result.Count > 0)
            Cache[cacheKey] = (DateTime.UtcNow.AddMinutes(15), new List<string>(result));

        return result;
    }

    private static async Task<List<string>> FetchM3u8FromPageAsync(string url, CancellationToken ct)
    {
        var found = new List<string>();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Referer", "https://radio.iranseda.ir/");
            using var resp = await HttpHelper.Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return found;
            var html = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);

            foreach (Match m in OgVideoRegex.Matches(html))
            {
                var u = m.Groups[1].Value.Trim();
                if (!found.Any(x => x.Equals(u, StringComparison.OrdinalIgnoreCase)))
                    found.Add(u);
            }
            foreach (Match m in AnyM3u8Regex.Matches(html))
            {
                var u = m.Value.Trim();
                if (!found.Any(x => x.Equals(u, StringComparison.OrdinalIgnoreCase)))
                    found.Add(u);
            }
        }
        catch { }
        return found;
    }
}
