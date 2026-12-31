using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using ParsIptvWin.Models;

namespace ParsIptvWin.Services;

public static class M3uParser
{
    private static readonly Regex AttrRegex = new(@"([a-zA-Z0-9_-]+)=""([^""]*)""", RegexOptions.Compiled);

    public static List<Channel> LoadChannels()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "IR_IPTV_final.m3u");
        if (!File.Exists(path))
            return new List<Channel>();

        var lines = File.ReadAllLines(path, Encoding.UTF8);
        var result = new List<Channel>();
        string? pendingExtInf = null;
        var tvIndex = 1;
        var radioIndex = 1;
        var iribIndex = 1;
        var iribRadioIndex = 1;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                pendingExtInf = line;
            }
            else if (!line.StartsWith("#") && pendingExtInf != null)
            {
                var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (Match m in AttrRegex.Matches(pendingExtInf))
                {
                    attrs[m.Groups[1].Value] = m.Groups[2].Value;
                }

                var commaIdx = pendingExtInf.LastIndexOf(',');
                var titleAfterComma = (commaIdx >= 0 && commaIdx + 1 < pendingExtInf.Length)
                    ? pendingExtInf[(commaIdx + 1)..].Trim()
                    : "";

                var group = attrs.TryGetValue("group-title", out var g) && !string.IsNullOrEmpty(g) ? g : "سایر";
                var mediaType = attrs.GetValueOrDefault("media-type", "");
                var isIribRadio = mediaType.Equals("irib_radio", StringComparison.OrdinalIgnoreCase);
                var isRadio = isIribRadio
                    || mediaType.Equals("radio", StringComparison.OrdinalIgnoreCase)
                    || group.Equals("رادیو", StringComparison.OrdinalIgnoreCase);
                var isIrib = isIribRadio || (!isRadio && mediaType.Equals("irib", StringComparison.OrdinalIgnoreCase));

                var currentNum = isIribRadio ? iribRadioIndex++ : (isRadio ? radioIndex++ : (isIrib ? iribIndex++ : tvIndex++));

                var name = !string.IsNullOrEmpty(titleAfterComma)
                    ? titleAfterComma
                    : (attrs.TryGetValue("tvg-name", out var tn) && !string.IsNullOrEmpty(tn)
                        ? tn
                        : (isRadio ? $"رادیو {currentNum}" : $"شبکه {currentNum}"));

                result.Add(new Channel
                {
                    Number = currentNum,
                    NumberPersian = ToPersianDigits(currentNum.ToString()),
                    TvgId = attrs.GetValueOrDefault("tvg-id", ""),
                    Name = name,
                    LogoUrl = attrs.GetValueOrDefault("tvg-logo", ""),
                    Group = group,
                    IsRadio = isRadio,
                    IsIrib = isIrib,
                    StreamUrl = line,
                    IransedaCh = attrs.GetValueOrDefault("iranseda-ch", "")
                });
                pendingExtInf = null;
            }
        }

        return result;
    }

    public static string ToPersianDigits(string input)
    {
        const string persian = "۰۱۲۳۴۵۶۷۸۹";
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            sb.Append(ch is >= '0' and <= '9' ? persian[ch - '0'] : ch);
        }
        return sb.ToString();
    }
}
