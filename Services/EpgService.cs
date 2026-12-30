using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace ParsIptvWin.Services;

public record EpgProgram(string Title, DateTimeOffset Start, DateTimeOffset End)
{
    public bool IsNow(DateTimeOffset now) => now >= Start && now < End;

    public string TimeRange =>
        $"{M3uParser.ToPersianDigits(Start.ToLocalTime().ToString("HH:mm"))} تا {M3uParser.ToPersianDigits(End.ToLocalTime().ToString("HH:mm"))}";
}

public record ChannelEpg(string TvgId, List<EpgProgram> Programs, string SourceLabel, DateTimeOffset FetchedAt)
{
    public EpgProgram? CurrentProgram()
    {
        var now = DateTimeOffset.Now;
        return Programs.FirstOrDefault(p => p.IsNow(now));
    }

    public EpgProgram? NextProgram()
    {
        var now = DateTimeOffset.Now;
        return Programs.FirstOrDefault(p => p.Start >= now);
    }
}

public static class EpgService
{
    public const string IdIranIntl = "IranInternational.uk";
    public const string IdBbcPersian = "BBCPersian.uk";
    public const string IdVoaPersian = "VOAPersian.us";
    public const string IdSimayeAzadi = "SimayeAzadi.uk";

    public static readonly HashSet<string> SupportedIds = new(StringComparer.OrdinalIgnoreCase)
    {
        IdIranIntl, IdBbcPersian, IdVoaPersian, IdSimayeAzadi
    };

    private static readonly ConcurrentDictionary<string, ChannelEpg> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string ConfigFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "PARS-IPTV",
        "custom_epg_url.txt"
    );

    public static bool IsSupported(string tvgId) => SupportedIds.Contains(tvgId);

    public static string GetCustomXmltvUrl()
    {
        try { return File.Exists(ConfigFile) ? File.ReadAllText(ConfigFile, Encoding.UTF8).Trim() : ""; }
        catch { return ""; }
    }

    public static void SetCustomXmltvUrl(string url)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigFile)!);
            File.WriteAllText(ConfigFile, url.Trim(), Encoding.UTF8);
            Cache.Clear();
        }
        catch { }
    }

    public static async Task<ChannelEpg?> GetEpgAsync(string tvgId, bool forceRefresh = false)
    {
        if (!IsSupported(tvgId)) return null;

        if (!forceRefresh && Cache.TryGetValue(tvgId, out var cached) &&
            (DateTimeOffset.Now - cached.FetchedAt) < TimeSpan.FromMinutes(30))
        {
            return cached;
        }

        var custom = GetCustomXmltvUrl();
        if (!string.IsNullOrEmpty(custom))
        {
            var customMap = await FetchXmltvAsync(custom, new HashSet<string> { tvgId }, "منبع XMLTV دلخواه");
            if (customMap.TryGetValue(tvgId, out var c) && c.Programs.Count > 0)
            {
                Cache[tvgId] = c;
                return c;
            }
        }

        ChannelEpg? result = tvgId switch
        {
            var id when id.Equals(IdIranIntl, StringComparison.OrdinalIgnoreCase) => await FetchIranIntlAsync(),
            var id when id.Equals(IdVoaPersian, StringComparison.OrdinalIgnoreCase) => await FetchVoaAsync(),
            var id when id.Equals(IdBbcPersian, StringComparison.OrdinalIgnoreCase) =>
                (await FetchXmltvAsync("https://www.open-epg.com/files/unitedkingdom.xml.gz", new HashSet<string> { IdBbcPersian }, "Open-EPG UK"))
                .GetValueOrDefault(IdBbcPersian),
            _ => new ChannelEpg(tvgId, new List<EpgProgram>(), "منبع EPG زنده عمومی ندارد", DateTimeOffset.Now)
        };

        result ??= new ChannelEpg(tvgId, new List<EpgProgram>(), "در دسترس نیست", DateTimeOffset.Now);
        Cache[tvgId] = result;
        return result;
    }

    private static async Task<ChannelEpg?> FetchIranIntlAsync()
    {
        try
        {
            var html = await HttpHelper.Client.GetStringAsync("https://www.iranintl.com/live");
            var lines = StripHtmlToLines(html);
            var startIdx = lines.FindIndex(l => l.Contains("جدول پخش"));
            var slice = startIdx >= 0 ? lines.Skip(startIdx + 1).ToList() : lines;

            var timeRegex = new Regex(@"^([0-9۰-۹]{1,2}:[0-9۰-۹]{2})\s*(.*)$");
            var raw = new List<(string Time, string Title)>();

            for (var i = 0; i < slice.Count && raw.Count < 60; i++)
            {
                var line = slice[i];
                if (line.Contains("پخش زنده و سایر برنامه‌های") || line.Contains("کلیه حقوق")) break;

                var m = timeRegex.Match(line);
                if (!m.Success) continue;

                var t = NormalizeDigits(m.Groups[1].Value);
                var title = m.Groups[2].Value.Trim();
                if (string.IsNullOrEmpty(title) && i + 1 < slice.Count)
                {
                    var next = slice[i + 1].Trim();
                    if (!timeRegex.IsMatch(next) && next.Length is >= 2 and <= 90)
                    {
                        title = next;
                        i++;
                    }
                }
                if (!string.IsNullOrEmpty(title)) raw.Add((t, title));
            }

            if (raw.Count == 0) return null;
            return new ChannelEpg(IdIranIntl, BuildFromTehranTimes(raw), "وب‌سایت رسمی ایران‌اینترنشنال", DateTimeOffset.Now);
        }
        catch { return null; }
    }

    private static async Task<ChannelEpg?> FetchVoaAsync()
    {
        try
        {
            var html = await HttpHelper.Client.GetStringAsync("https://ir.voanews.com/schedule/tv/478");
            var lines = StripHtmlToLines(html);
            var timeRegex = new Regex(@"^([0-9۰-۹]{1,2}:[0-9۰-۹]{2})(?:\s*[-–تا]+\s*([0-9۰-۹]{1,2}:[0-9۰-۹]{2}))?\s*(.*)$");
            var raw = new List<(string Time, string Title)>();

            for (var i = 0; i < lines.Count && raw.Count < 40; i++)
            {
                var m = timeRegex.Match(lines[i]);
                if (!m.Success) continue;
                var t = NormalizeDigits(m.Groups[1].Value);
                var title = m.Groups[3].Value.Trim();
                if (string.IsNullOrEmpty(title) && i + 1 < lines.Count)
                {
                    var next = lines[i + 1].Trim();
                    if (!timeRegex.IsMatch(next) && next.Length is >= 2 and <= 100)
                    {
                        title = next;
                        i++;
                    }
                }
                if (!string.IsNullOrEmpty(title) && !title.Contains("تقویم")) raw.Add((t, title));
            }

            if (raw.Count == 0) return null;
            return new ChannelEpg(IdVoaPersian, BuildFromTehranTimes(raw), "وب‌سایت رسمی صدای آمریکا", DateTimeOffset.Now);
        }
        catch { return null; }
    }

    private static List<EpgProgram> BuildFromTehranTimes(List<(string Time, string Title)> raw)
    {
        var tehranOffset = TimeSpan.FromMinutes(210); // UTC+03:30
        var tehranNow = DateTimeOffset.UtcNow.ToOffset(tehranOffset);
        var baseDate = new DateTime(tehranNow.Year, tehranNow.Month, tehranNow.Day, 0, 0, 0);

        var starts = new List<(DateTimeOffset Start, string Title)>();
        var dayOffset = 0;
        var prevMin = -1;

        foreach (var (timeStr, title) in raw)
        {
            var parts = timeStr.Split(':');
            if (parts.Length < 2 || !int.TryParse(parts[0], out var h) || !int.TryParse(parts[1], out var m)) continue;
            if (h is < 0 or > 23 || m is < 0 or > 59) continue;

            var totalMin = h * 60 + m;
            if (prevMin != -1 && totalMin < prevMin) dayOffset++;
            prevMin = totalMin;

            var dt = baseDate.AddDays(dayOffset).AddHours(h).AddMinutes(m);
            starts.Add((new DateTimeOffset(dt, tehranOffset), title));
        }

        var list = new List<EpgProgram>();
        for (var i = 0; i < starts.Count; i++)
        {
            var end = (i + 1 < starts.Count) ? starts[i + 1].Start : starts[i].Start.AddHours(1);
            if (end > starts[i].Start)
                list.Add(new EpgProgram(starts[i].Title, starts[i].Start, end));
        }
        return list;
    }

    private static async Task<Dictionary<string, ChannelEpg>> FetchXmltvAsync(
        string url,
        HashSet<string> targetIds,
        string sourceLabel)
    {
        var output = new Dictionary<string, ChannelEpg>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var resp = await HttpHelper.Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode) return output;

            await using var rawStream = await resp.Content.ReadAsStreamAsync();
            Stream xmlStream = url.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                ? new GZipStream(rawStream, CompressionMode.Decompress)
                : rawStream;

            var aliases = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                [IdIranIntl] = new[] { "iraninternational", "iran international", "ایران اینترنشنال" },
                [IdBbcPersian] = new[] { "bbcpersian", "bbc persian", "بی‌بی‌سی فارسی", "بی بی سی فارسی" },
                [IdVoaPersian] = new[] { "voapersian", "voa persian", "voa farsi", "صدای آمریکا" },
                [IdSimayeAzadi] = new[] { "simayeazadi", "simaye azadi", "iranntv", "سیمای آزادی" }
            };

            var idMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var buckets = new Dictionary<string, List<EpgProgram>>(StringComparer.OrdinalIgnoreCase);
            var now = DateTimeOffset.Now;

            using var reader = XmlReader.Create(xmlStream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
            string? curCh = null;
            string? curProgTarget = null;
            DateTimeOffset curStart = default, curEnd = default;
            string curTitle = "";

            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (reader.Name == "channel")
                    {
                        curCh = reader.GetAttribute("id") ?? "";
                        var lower = curCh.ToLowerInvariant();
                        foreach (var t in targetIds)
                        {
                            if (curCh.Equals(t, StringComparison.OrdinalIgnoreCase) ||
                                (aliases.TryGetValue(t, out var kw) && kw.Any(k => lower.Contains(k))))
                                idMap[curCh] = t;
                        }
                    }
                    else if (reader.Name == "display-name" && curCh != null && !idMap.ContainsKey(curCh))
                    {
                        var txt = reader.ReadElementContentAsString().ToLowerInvariant();
                        foreach (var t in targetIds)
                        {
                            if (aliases.TryGetValue(t, out var kw) && kw.Any(k => txt.Contains(k)))
                                idMap[curCh] = t;
                        }
                    }
                    else if (reader.Name == "programme")
                    {
                        var chAttr = reader.GetAttribute("channel") ?? "";
                        var matched = idMap.GetValueOrDefault(chAttr)
                            ?? targetIds.FirstOrDefault(t => t.Equals(chAttr, StringComparison.OrdinalIgnoreCase));
                        if (matched != null &&
                            TryParseXmltvTime(reader.GetAttribute("start"), out var st) &&
                            TryParseXmltvTime(reader.GetAttribute("stop"), out var en) &&
                            en >= now.AddHours(-6) && st <= now.AddHours(30))
                        {
                            curProgTarget = matched;
                            curStart = st;
                            curEnd = en;
                            curTitle = "";
                        }
                        else curProgTarget = null;
                    }
                    else if (reader.Name == "title" && curProgTarget != null && string.IsNullOrEmpty(curTitle))
                    {
                        curTitle = reader.ReadElementContentAsString().Trim();
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement)
                {
                    if (reader.Name == "channel") curCh = null;
                    else if (reader.Name == "programme")
                    {
                        if (curProgTarget != null && !string.IsNullOrEmpty(curTitle))
                        {
                            if (!buckets.TryGetValue(curProgTarget, out var list))
                            {
                                list = new List<EpgProgram>();
                                buckets[curProgTarget] = list;
                            }
                            list.Add(new EpgProgram(curTitle, curStart, curEnd));
                        }
                        curProgTarget = null;
                    }
                }
            }

            foreach (var kv in buckets)
            {
                output[kv.Key] = new ChannelEpg(
                    kv.Key,
                    kv.Value.OrderBy(p => p.Start).ToList(),
                    sourceLabel,
                    DateTimeOffset.Now
                );
            }
        }
        catch { }

        return output;
    }

    private static bool TryParseXmltvTime(string? raw, out DateTimeOffset dto)
    {
        dto = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        string[] formats = { "yyyyMMddHHmmss zzz", "yyyyMMddHHmmss zz", "yyyyMMddHHmmss", "yyyyMMddHHmmsszzz" };
        if (DateTimeOffset.TryParseExact(s, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dto))
            return true;
        // Handle "+0330" without colon
        var m = Regex.Match(s, @"^(\d{14})\s*([+-]\d{2})(\d{2})$");
        if (m.Success)
        {
            var normalized = $"{m.Groups[1].Value} {m.Groups[2].Value}:{m.Groups[3].Value}";
            return DateTimeOffset.TryParseExact(normalized, "yyyyMMddHHmmss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out dto);
        }
        return false;
    }

    private static List<string> StripHtmlToLines(string html)
    {
        var cleaned = Regex.Replace(html, @"<script[\s\S]*?</script>", "\n", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"<style[\s\S]*?</style>", "\n", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"<(br|p|div|li|tr|td|th|h[1-6]|span)[^>]*>", "\n", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"<[^>]+>", "");
        cleaned = WebUtility.HtmlDecode(cleaned);
        return cleaned.Split('\n')
            .Select(l => l.Replace('\u00A0', ' ').Trim())
            .Where(l => l.Length > 0)
            .ToList();
    }

    private static string NormalizeDigits(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (ch is >= '۰' and <= '۹') sb.Append((char)('0' + (ch - '۰')));
            else if (ch is >= '٠' and <= '٩') sb.Append((char)('0' + (ch - '٠')));
            else sb.Append(ch);
        }
        return sb.ToString();
    }
}
