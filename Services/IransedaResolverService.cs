using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.RegularExpressions;
using ParsIptvWin.Models;

namespace ParsIptvWin.Services;

public static class IransedaResolverService
{
    private static readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, List<string> Urls)> Cache = new();
    private static readonly Regex OgVideoRegex1 = new(@"property=[""']og:video(?::url)?[""']\s+content=[""'](https?://[^""']+\.m3u8[^""']*)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OgVideoRegex2 = new(@"content=[""'](https?://[^""']+\.m3u8[^""']*)[""']\s+property=[""']og:video(?::url)?[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AnyM3u8Regex = new(@"https?://[^""'\s<>\]+\.m3u8(?:\?[^""'\s<>\]*)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Verified primary direct URLs for all 18 national IRIB radios (Telewebion CDN + PressTV English)
    private static readonly Dictionary<string, string[]> NationalDirectUrls = new(StringComparer.OrdinalIgnoreCase)
    {
        ["IRIBRadioIran.ir"] = new[] { "https://ncdn.telewebion.ir/radioiran/live/playlist.m3u8" },
        ["IRIBRadioJavan.ir"] = new[] { "https://ncdn.telewebion.ir/radiojavan/live/playlist.m3u8" },
        ["IRIBRadioPayam.ir"] = new[] { "https://ncdn.telewebion.ir/radiopayam/live/playlist.m3u8" },
        ["IRIBRadioVarzesh.ir"] = new[] { "https://ncdn.telewebion.ir/radiovarzesh/live/playlist.m3u8" },
        ["IRIBRadioAva.ir"] = new[] { "https://ncdn.telewebion.ir/radioava/live/playlist.m3u8" },
        ["IRIBRadioNamayesh.ir"] = new[] { "https://ncdn.telewebion.ir/radionamayesh/live/playlist.m3u8" },
        ["IRIBRadioFarhang.ir"] = new[] { "https://ncdn.telewebion.ir/radiofarhang/live/playlist.m3u8" },
        ["IRIBRadioEghtesad.ir"] = new[] { "https://ncdn.telewebion.ir/radioeghtesad/live/playlist.m3u8" },
        ["IRIBRadioGoftego.ir"] = new[] { "https://ncdn.telewebion.ir/radiogoftogo/live/playlist.m3u8", "https://ncdn.telewebion.ir/radiogoftego/live/playlist.m3u8" },
        ["IRIBRadioSaba.ir"] = new[] { "https://ncdn.telewebion.ir/radiosaba/live/playlist.m3u8" },
        ["IRIBRadioTehran.ir"] = new[] { "https://ncdn.telewebion.ir/radiotehran/live/playlist.m3u8" },
        ["IRIBRadioMaaref.ir"] = new[] { "https://ncdn.telewebion.ir/radiomaaref/live/playlist.m3u8" },
        ["IRIBRadioQuran.ir"] = new[] { "https://ncdn.telewebion.ir/radioquran/live/playlist.m3u8" },
        ["IRIBRadioSalamat.ir"] = new[] { "https://ncdn.telewebion.ir/radiosalamat/live/playlist.m3u8" },
        ["IRIBRadioZiarat.ir"] = new[] { "https://ncdn.telewebion.ir/radioziarat/live/playlist.m3u8" },
        ["IRIBRadioTelavat.ir"] = new[] { "https://ncdn.telewebion.ir/radiotelavat/live/playlist.m3u8" },
        ["IRIBRadioTartil.ir"] = new[] { "https://ncdn.telewebion.ir/radiotartil/live/playlist.m3u8" },
        ["IRIBRadioEnglish.ir"] = new[] { "https://live4.presstv.ir/irib/irib8/playlist.m3u8", "http://stream.parstoday.com:1935/ws/irib8/playlist.m3u8" }
    };

    // Exact IRIB provincial radio slugs: (Iranseda liveedge slug, Wowza smil r-* slug, Telewebion/Sepehr radio slug)
    private static readonly Dictionary<string, (string EdgeSlug, string SmilSlug, string TwSlug)> ProvincialSlugs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["IRIBRadioEsfahan.ir"] = ("radio-esfahan", "r-esfahan", "radioesfahan"),
        ["IRIBRadioFars.ir"] = ("radio-fars", "r-fars", "radiofars"),
        ["IRIBRadioKhorasanRazavi.ir"] = ("radio-khorasanrazavi", "r-khorasanrazavi", "radiokhorasanrazavi"),
        ["IRIBRadioAzarbayjanSharghi.ir"] = ("radio-azarbayjansharghi", "r-tabriz", "radiotabriz"),
        ["IRIBRadioAzarbayjanGharbi.ir"] = ("radio-azarbayjangharbi", "r-azgharbi", "radioazarbayjangharbi"),
        ["IRIBRadioGilan.ir"] = ("radio-gilan", "r-rasht", "radiogilan"),
        ["IRIBRadioMazandaran.ir"] = ("radio-mazandaran", "r-sari", "radiomazandaran"),
        ["IRIBRadioKhoozestan.ir"] = ("radio-khoozestan", "r-khoozestan", "radiokhoozestan"),
        ["IRIBRadioKermanshah.ir"] = ("radio-kermanshah", "r-kermanshah", "radiokermanshah"),
        ["IRIBRadioKerman.ir"] = ("radio-kerman", "r-kerman", "radiokerman"),
        ["IRIBRadioYazd.ir"] = ("radio-yazd", "r-yazd", "radioyazd"),
        ["IRIBRadioHamedan.ir"] = ("radio-hamedan", "r-hamedan", "radiohamedan"),
        ["IRIBRadioKordestan.ir"] = ("radio-kordestan", "r-kordestan", "radiokordestan"),
        ["IRIBRadioLorestan.ir"] = ("radio-lorestan", "r-lorestan", "radiolorestan"),
        ["IRIBRadioBushehr.ir"] = ("radio-bushehr", "r-bushehr", "radiobushehr"),
        ["IRIBRadioHormozgan.ir"] = ("radio-hormozgan", "r-bandarabas", "radiokhalijefars"),
        ["IRIBRadioQazvin.ir"] = ("radio-qazvin", "r-qazvin", "radioqazvin"),
        ["IRIBRadioSemnan.ir"] = ("radio-semnan", "r-semnan", "radiosemnan"),
        ["IRIBRadioZanjan.ir"] = ("radio-zanjan", "r-zanjan", "radiozanjan"),
        ["IRIBRadioArdebil.ir"] = ("radio-ardebil", "r-ardebil", "radioardebil"),
        ["IRIBRadioAlborz.ir"] = ("radio-alborz", "r-alborz", "radioalborz"),
        ["IRIBRadioQom.ir"] = ("radio-qom", "r-qom", "radioqom"),
        ["IRIBRadioMarkazi.ir"] = ("radio-markazi", "r-markazi", "radiomarkazi"),
        ["IRIBRadioIlam.ir"] = ("radio-ilam", "r-ilam", "radioilam"),
        ["IRIBRadioGolestan.ir"] = ("radio-golestan", "r-gorgan", "radiogolestan"),
        ["IRIBRadioSistan.ir"] = ("radio-sistan", "r-zahedan", "radiosistan"),
        ["IRIBRadioChaharmahal.ir"] = ("radio-chaharmahal", "r-shahrekord", "radiochaharmahal"),
        ["IRIBRadioKohgiluyeh.ir"] = ("radio-kohgiluyeh", "r-yasuj", "radiokohgiluyeh"),
        ["IRIBRadioKhorasanShomali.ir"] = ("radio-khorasanshomali", "r-khorsanshomali", "radiokhorasanshomali"),
        ["IRIBRadioKhorasanJonoobi.ir"] = ("radio-khorasanjonoobi", "r-khorasanjonoobi", "radiokhorasanjonoobi"),
        ["IRIBRadioKish.ir"] = ("radio-kish", "r-kish", "radiokish")
    };

    public static async Task<List<string>> ResolveStreamCandidatesAsync(Channel channel, CancellationToken ct = default)
    {
        var cacheKey = !string.IsNullOrWhiteSpace(channel.TvgId) ? channel.TvgId : channel.IransedaCh;
        if (!string.IsNullOrWhiteSpace(cacheKey) &&
            Cache.TryGetValue(cacheKey, out var cached) &&
            cached.ExpiresUtc > DateTime.UtcNow &&
            cached.Urls.Count > 0)
        {
            return new List<string>(cached.Urls);
        }

        // Fast path for the 18 verified national IRIB radios (Telewebion CDN & PressTV English): play immediately!
        if (!string.IsNullOrWhiteSpace(channel.TvgId) && NationalDirectUrls.TryGetValue(channel.TvgId, out var directUrls))
        {
            var fast = new List<string>(directUrls);
            if (!string.IsNullOrWhiteSpace(channel.StreamUrl) &&
                !fast.Any(x => x.Equals(channel.StreamUrl, StringComparison.OrdinalIgnoreCase)))
                fast.Add(channel.StreamUrl);
            Cache[cacheKey] = (DateTime.UtcNow.AddMinutes(15), new List<string>(fast));
            return fast;
        }

        var rawCandidates = new List<string>();
        void AddUnique(string? u)
        {
            if (string.IsNullOrWhiteSpace(u)) return;
            var clean = u.Trim().Replace("&amp;", "&");
            if (!rawCandidates.Any(x => x.Equals(clean, StringComparison.OrdinalIgnoreCase)))
                rawCandidates.Add(clean);
        }

        // 1) Scrape live official URLs from player.iranseda.ir & radio.iranseda.ir in parallel
        if (!string.IsNullOrWhiteSpace(channel.IransedaCh))
        {
            var chEnc = Uri.EscapeDataString(channel.IransedaCh);
            var t1 = FetchM3u8FromPageAsync($"https://player.iranseda.ir/live-player/?VALID=TRUE&CH={chEnc}", ct);
            var t2 = FetchM3u8FromPageAsync($"https://radio.iranseda.ir/live/?VALID=TRUE&ch={chEnc}", ct);
            var scraped = await Task.WhenAll(t1, t2).ConfigureAwait(false);
            foreach (var list in scraped)
            {
                foreach (var u in list.Where(x => x.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                    AddUnique(u);
                foreach (var u in list)
                    AddUnique(u);
            }
        }

        // 2) Add all known provincial CDN hosts & exact IRIB r-* slugs
        if (!string.IsNullOrWhiteSpace(channel.TvgId) && ProvincialSlugs.TryGetValue(channel.TvgId, out var p))
        {
            AddUnique($"https://s1cdn3.iranseda.ir/liveedge/{p.EdgeSlug}/playlist.m3u8");
            AddUnique($"https://s2cdn3.iranseda.ir/liveedge/{p.EdgeSlug}/playlist.m3u8");
            AddUnique($"http://altcdn.iranseda.ir:1935/channel-live/smil:{p.SmilSlug}/playlist.m3u8");
            AddUnique($"http://cdn1.live.irib.ir:1935/channel-live/smil:{p.SmilSlug}/playlist.m3u8");
            AddUnique($"http://s1.cdn1.iranseda.ir:1935/liveedge/{p.EdgeSlug}/playlist.m3u8");
            AddUnique($"https://ncdn.telewebion.ir/{p.TwSlug}/live/playlist.m3u8");
            AddUnique($"https://ncdn.telewebion.ir/rn-{p.SmilSlug.Replace("r-", "")}/live/playlist.m3u8");
        }
        AddUnique(channel.StreamUrl);

        // 3) Parallel live probe (3.5s max) so the FIRST genuinely alive HLS (#EXTM3U) stream plays immediately!
        var probeTasks = rawCandidates.Select(async u => (Url: u, Alive: await IsAliveHlsAsync(u, ct).ConfigureAwait(false))).ToList();
        var probeResults = await Task.WhenAll(probeTasks).ConfigureAwait(false);

        var ordered = new List<string>();
        foreach (var pr in probeResults.Where(x => x.Alive))
            ordered.Add(pr.Url);
        foreach (var pr in probeResults.Where(x => !x.Alive))
            ordered.Add(pr.Url);

        if (!string.IsNullOrWhiteSpace(cacheKey) && ordered.Count > 0)
            Cache[cacheKey] = (DateTime.UtcNow.AddMinutes(15), new List<string>(ordered));

        return ordered;
    }

    private static async Task<bool> IsAliveHlsAsync(string url, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(3500));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
            if (url.Contains("iranseda.ir", StringComparison.OrdinalIgnoreCase))
                req.Headers.TryAddWithoutValidation("Referer", "https://radio.iranseda.ir/");
            using var resp = await HttpHelper.Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;
            var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return body.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<List<string>> FetchM3u8FromPageAsync(string url, CancellationToken ct)
    {
        var found = new List<string>();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            req.Headers.TryAddWithoutValidation("Accept-Language", "fa-IR,fa;q=0.9,en;q=0.8");
            req.Headers.TryAddWithoutValidation("Referer", "https://radio.iranseda.ir/");
            using var resp = await HttpHelper.Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return found;
            var html = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);

            void AddFound(string u)
            {
                u = u.Trim().Replace("&amp;", "&");
                if (!found.Any(x => x.Equals(u, StringComparison.OrdinalIgnoreCase)))
                    found.Add(u);
            }

            foreach (Match m in OgVideoRegex1.Matches(html)) AddFound(m.Groups[1].Value);
            foreach (Match m in OgVideoRegex2.Matches(html)) AddFound(m.Groups[1].Value);
            foreach (Match m in AnyM3u8Regex.Matches(html)) AddFound(m.Value);
        }
        catch { }
        return found;
    }
}
