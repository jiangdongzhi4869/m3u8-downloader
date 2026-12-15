using System.Globalization;
using System.Text.RegularExpressions;

namespace M3u8dl;

public readonly record struct ByteRange(long Start, long End)
{
    public long Length => End - Start + 1;
    public override string ToString() => $"{Start}-{End}";
}

public sealed class KeyInfo
{
    public required string Method { get; init; }
    public required string Uri { get; init; }
    public byte[]? Iv { get; init; }
}

public sealed class Part
{
    public required string Url { get; init; }
    public long Seq { get; init; }
    public string Kind { get; init; } = "seg";     // seg | init
    public double Duration { get; init; }
    public ByteRange? Range { get; init; }
    public KeyInfo? Key { get; init; }
    public required string FileKey { get; init; }
}

public sealed class Variant
{
    public required string Url { get; init; }
    public long Bandwidth { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string Codecs { get; init; } = "";
    public string AudioGroup { get; init; } = "";
}

public sealed class MediaRendition
{
    public string Type { get; init; } = "";
    public string GroupId { get; init; } = "";
    public string Url { get; init; } = "";
    public string Language { get; init; } = "";
    public string Name { get; init; } = "";
}

public sealed class Playlist
{
    public bool IsMaster { get; init; }
    public List<Part> Parts { get; } = new();
    public List<Variant> Variants { get; } = new();
    public List<MediaRendition> Media { get; } = new();
    public bool Ended { get; set; } = true;
    public double TargetDuration { get; set; }

    public double TotalDuration => Parts.Sum(p => p.Duration);
    public bool Encrypted => Parts.Any(p => p.Key is not null);
    public bool HasInitSegment => Parts.Any(p => p.Kind == "init");
}

public static class PlaylistParser
{
    private static readonly Regex HeightRe = new(@"^(\d{3,4})[pP]?$", RegexOptions.CultureInvariant);

    public static Playlist Parse(string text, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new UserError("播放列表为空");

        text = text.TrimStart((char)0xFEFF);
        string[] lines = text
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.Trim())
            .ToArray();

        if (!lines.Any(l => l.StartsWith("#EXTM3U", StringComparison.Ordinal)))
            throw new UserError("不是有效的 m3u8 文件（缺少 #EXTM3U 标记）");

        bool master = lines.Any(l => l.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal));
        return master ? ParseMaster(lines, baseUrl) : ParseMedia(lines, baseUrl);
    }

    private static Playlist ParseMaster(string[] lines, string baseUrl)
    {
        var pl = new Playlist { IsMaster = true };
        Dictionary<string, string>? pending = null;

        foreach (string line in lines)
        {
            if (line.Length == 0) continue;

            if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                pending = ParseAttributes(line[(line.IndexOf(':') + 1)..]);
                continue;
            }

            if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
            {
                var a = ParseAttributes(line[(line.IndexOf(':') + 1)..]);
                pl.Media.Add(new MediaRendition
                {
                    Type = a.GetValueOrDefault("TYPE", ""),
                    GroupId = a.GetValueOrDefault("GROUP-ID", ""),
                    Url = a.TryGetValue("URI", out var uri) && uri.Length > 0 ? Resolve(baseUrl, uri) : "",
                    Language = a.GetValueOrDefault("LANGUAGE", ""),
                    Name = a.GetValueOrDefault("NAME", ""),
                });
                continue;
            }

            if (line.StartsWith('#')) continue;

            if (pending is null) continue;

            int width = 0, height = 0;
            if (pending.TryGetValue("RESOLUTION", out string? res))
            {
                var seg = res.Split('x');
                if (seg.Length == 2)
                {
                    int.TryParse(seg[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out width);
                    int.TryParse(seg[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out height);
                }
            }
            long.TryParse(pending.GetValueOrDefault("BANDWIDTH", "0"),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out long bandwidth);

            pl.Variants.Add(new Variant
            {
                Url = Resolve(baseUrl, line),
                Bandwidth = bandwidth,
                Width = width,
                Height = height,
                Codecs = pending.GetValueOrDefault("CODECS", ""),
                AudioGroup = pending.GetValueOrDefault("AUDIO", ""),
            });
            pending = null;
        }

        if (pl.Variants.Count == 0)
            throw new UserError("主播放列表中没有可用的清晰度（EXT-X-STREAM-INF）");

        return pl;
    }

    private static Playlist ParseMedia(string[] lines, string baseUrl)
    {
        var pl = new Playlist { IsMaster = false, Ended = false };
        long mediaSeq = 0;
        int segIdx = 0, mapIdx = 0;
        double duration = 0;
        KeyInfo? key = null;
        (long Length, long? Offset)? pendingRange = null;
        var rangeCursor = new Dictionary<string, long>(StringComparer.Ordinal);

        foreach (string line in lines)
        {
            if (line.Length == 0) continue;

            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                long.TryParse(line[(line.IndexOf(':') + 1)..].Trim(),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out mediaSeq);
            }
            else if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal))
            {
                double.TryParse(line[(line.IndexOf(':') + 1)..].Trim(),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out double target);
                pl.TargetDuration = target;
            }
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                string raw = line[(line.IndexOf(':') + 1)..].Split(',')[0].Trim();
                duration = double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0;
            }
            else if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
            {
                string spec = line[(line.IndexOf(':') + 1)..].Trim();
                var at = spec.Split('@');
                if (long.TryParse(at[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long len))
                    pendingRange = at.Length > 1 && long.TryParse(at[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long off)
                        ? (len, off)
                        : (len, null);
                else
                    pendingRange = null;
            }
            else if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
            {
                var a = ParseAttributes(line[(line.IndexOf(':') + 1)..]);
                string method = a.GetValueOrDefault("METHOD", "NONE").ToUpperInvariant();

                if (method == "NONE")
                {
                    key = null;
                }
                else
                {
                    if (method != "AES-128")
                        throw new UserError($"不支持的加密方式 {method}（仅支持 AES-128；SAMPLE-AES / DRM 无法下载）");
                    if (!a.TryGetValue("URI", out string? uri) || uri.Length == 0)
                        throw new UserError("EXT-X-KEY 缺少 URI 属性");
                    string keyFormat = a.GetValueOrDefault("KEYFORMAT", "identity");
                    if (!keyFormat.Equals("identity", StringComparison.OrdinalIgnoreCase))
                        throw new UserError($"不支持的 KEYFORMAT={keyFormat}（DRM 加密流无法下载）");

                    key = new KeyInfo
                    {
                        Method = method,
                        Uri = Resolve(baseUrl, uri),
                        Iv = a.TryGetValue("IV", out string? iv) ? ParseIv(iv) : null,
                    };
                }
            }
            else if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                var a = ParseAttributes(line[(line.IndexOf(':') + 1)..]);
                if (a.TryGetValue("URI", out string? uri) && uri.Length > 0)
                {
                    ByteRange? range = null;
                    if (a.TryGetValue("BYTERANGE", out string? spec))
                    {
                        var at = spec.Split('@');
                        if (long.TryParse(at[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long len))
                        {
                            long off = at.Length > 1 &&
                                       long.TryParse(at[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long o)
                                ? o : 0;
                            range = new ByteRange(off, off + len - 1);
                        }
                    }

                    pl.Parts.Add(new Part
                    {
                        Url = Resolve(baseUrl, uri),
                        Seq = -(mapIdx + 1),
                        Kind = "init",
                        Range = range,
                        Key = key,
                        FileKey = $"map{mapIdx:D5}.bin",
                    });
                    mapIdx++;
                }
            }
            else if (line.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal))
            {
                pl.Ended = true;
            }
            else if (line.StartsWith('#'))
            {
                // 其余标签（DISCONTINUITY、PROGRAM-DATE-TIME 等）不影响下载
            }
            else
            {
                string url = Resolve(baseUrl, line);
                ByteRange? range = null;

                if (pendingRange is { } pr)
                {
                    long off = pr.Offset ?? rangeCursor.GetValueOrDefault(url, 0);
                    range = new ByteRange(off, off + pr.Length - 1);
                    rangeCursor[url] = off + pr.Length;
                    pendingRange = null;
                }

                pl.Parts.Add(new Part
                {
                    Url = url,
                    Seq = mediaSeq + segIdx,
                    Duration = duration,
                    Range = range,
                    Key = key,
                    FileKey = $"{mediaSeq + segIdx:D10}.seg",
                });
                segIdx++;
                duration = 0;
            }
        }

        if (pl.Parts.Count == 0)
            throw new UserError("播放列表为空，没有任何分片");

        return pl;
    }

    /// <summary>解析 HLS 属性列表；正确处理引号内的逗号（如 CODECS="a,b"）。</summary>
    public static Dictionary<string, string> ParseAttributes(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int i = 0;

        while (i < text.Length)
        {
            while (i < text.Length && (text[i] == ',' || char.IsWhiteSpace(text[i]))) i++;
            if (i >= text.Length) break;

            int keyStart = i;
            while (i < text.Length && text[i] != '=') i++;
            if (i >= text.Length) break;

            string key = text[keyStart..i].Trim();
            i++; // '='

            string value;
            if (i < text.Length && text[i] == '"')
            {
                int end = text.IndexOf('"', i + 1);
                if (end < 0)
                {
                    value = text[(i + 1)..];
                    i = text.Length;
                }
                else
                {
                    value = text[(i + 1)..end];
                    i = end + 1;
                }
            }
            else
            {
                int end = text.IndexOf(',', i);
                if (end < 0)
                {
                    value = text[i..];
                    i = text.Length;
                }
                else
                {
                    value = text[i..end];
                    i = end;
                }
            }

            if (key.Length > 0) result[key] = value.Trim();
        }

        return result;
    }

    private static byte[] ParseIv(string value)
    {
        string v = value.Trim();
        if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) v = v[2..];
        if (v.Length == 0 || v.Length % 2 != 0)
            throw new UserError($"无效的加密 IV: {value}");

        try
        {
            byte[] raw = Convert.FromHexString(v);
            if (raw.Length > 16)
                throw new UserError($"加密 IV 超过 16 字节: {value}");
            if (raw.Length == 16) return raw;

            var iv = new byte[16];
            Buffer.BlockCopy(raw, 0, iv, 16 - raw.Length, raw.Length);
            return iv;
        }
        catch (FormatException)
        {
            throw new UserError($"无效的加密 IV: {value}");
        }
    }

    public static string Resolve(string baseUrl, string relative)
    {
        if (Uri.TryCreate(relative, UriKind.Absolute, out var abs)) return abs.ToString();
        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var b)) return new Uri(b, relative).ToString();
        throw new UserError($"无法解析相对地址: {relative}（基准地址: {baseUrl}）");
    }

    public static Variant PickVariant(IReadOnlyList<Variant> variants, string? quality)
    {
        if (variants.Count == 0) throw new UserError("没有可选的清晰度");

        var ordered = variants.OrderBy(v => v.Bandwidth).ThenBy(v => v.Height).ToList();

        if (string.IsNullOrWhiteSpace(quality) ||
            quality.Equals("best", StringComparison.OrdinalIgnoreCase) ||
            quality.Equals("max", StringComparison.OrdinalIgnoreCase))
            return ordered[^1];

        if (quality.Equals("worst", StringComparison.OrdinalIgnoreCase) ||
            quality.Equals("min", StringComparison.OrdinalIgnoreCase))
            return ordered[0];

        string q = quality.Trim();

        if (q.Length == 1 && char.IsDigit(q[0]))
        {
            int idx = q[0] - '0';
            if (idx >= ordered.Count)
                throw new UserError($"清晰度序号 {q} 越界（共 {ordered.Count} 个清晰度）");
            return ordered[idx];
        }

        var m = HeightRe.Match(q);
        if (m.Success)
        {
            int want = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var withHeight = ordered.Where(v => v.Height > 0).ToList();
            if (withHeight.Count == 0)
                throw new UserError("该播放列表未提供分辨率信息，请用 best / worst 或码率指定");

            var notAbove = withHeight
                .Where(v => v.Height <= want)
                .OrderBy(v => v.Height)
                .ThenBy(v => v.Bandwidth)
                .ToList();
            return notAbove.Count > 0 ? notAbove[^1] : withHeight.OrderBy(v => v.Height).First();
        }

        if (long.TryParse(q, NumberStyles.Integer, CultureInfo.InvariantCulture, out long bandwidth))
            return ordered.OrderBy(v => Math.Abs(v.Bandwidth - bandwidth)).First();

        throw new UserError($"无法理解的清晰度参数: {quality}（可用 best / worst / 720 / 1080 / 码率 / 序号）");
    }
}
