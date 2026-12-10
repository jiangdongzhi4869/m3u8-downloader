using System.Security.Cryptography;
using System.Text;

namespace M3u8dl;

public static class Util
{
    private static readonly string[] GenericStems =
    {
        "index", "playlist", "master", "main", "manifest", "chunklist",
        "prog_index", "media", "video", "out", "hls", "stream",
    };

    public static string HumanSize(double n)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        foreach (string u in units)
        {
            if (n < 1024 || u == "GB")
                return u == "B" ? $"{(long)n} {u}" : $"{n:0.0} {u}";
            n /= 1024.0;
        }
        return $"{n:0.0} GB";
    }

    public static string HumanTime(double seconds)
    {
        long s = (long)Math.Max(0, seconds);
        long h = s / 3600, m = (s % 3600) / 60, sec = s % 60;
        return h > 0 ? $"{h}:{m:00}:{sec:00}" : $"{m:00}:{sec:00}";
    }

    public static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    public static string SanitizeName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c);
        string s = sb.ToString().Trim(' ', '.');
        if (s.Length == 0) s = "video";
        return s.Length > 120 ? s[..120] : s;
    }

    public static string GuessName(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return "video";

        string fileName = Path.GetFileName(u.AbsolutePath);
        string stem = string.IsNullOrEmpty(fileName) ? "video" : Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrEmpty(stem)) stem = "video";

        if (GenericStems.Contains(stem.ToLowerInvariant()))
        {
            var segs = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length >= 2 && !GenericStems.Contains(segs[^2].ToLowerInvariant()))
                stem = segs[^2];
        }

        try { stem = Uri.UnescapeDataString(stem); } catch (UriFormatException) { }

        // 地址里的名字本身可能以媒体后缀结尾（如 xxx.ts），拼扩展名前先剥掉
        foreach (string ext in new[] { ".m3u8", ".m3u", ".mp4", ".m4s", ".ts" })
        {
            if (stem.EndsWith(ext, StringComparison.OrdinalIgnoreCase) && stem.Length > ext.Length)
            {
                stem = stem[..^ext.Length];
                break;
            }
        }

        return SanitizeName(stem);
    }

    public static string DetectExt(IReadOnlyList<Part> parts)
    {
        if (parts.Any(p => p.Kind == "init")) return "mp4";

        foreach (var p in parts)
        {
            if (PathOnly(p.Url).EndsWith(".ts", StringComparison.OrdinalIgnoreCase)) return "ts";
        }
        foreach (var p in parts)
        {
            string path = PathOnly(p.Url);
            if (path.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".cmfv", StringComparison.OrdinalIgnoreCase))
                return "mp4";
        }
        return "ts";
    }

    private static string PathOnly(string url)
    {
        int q = url.IndexOf('?');
        return (q >= 0 ? url[..q] : url).ToLowerInvariant();
    }

    public static string Sha1Hex(string text)
    {
        byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string DecodeText(byte[] data)
    {
        string s = Encoding.UTF8.GetString(data);
        return s.Length > 0 && s[0] == (char)0xFEFF ? s[1..] : s;
    }

    /// <summary>在 PATH 中查找真正的 ffmpeg.exe（跳过 .cmd/.bat 包装脚本）。</summary>
    public static string? FindOnPath(string fileName)
    {
        string? pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVar)) return null;
        foreach (string raw in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string dir = raw.Trim().Trim('"');
            if (dir.Length == 0) continue;
            try
            {
                string full = Path.Combine(dir, fileName);
                if (File.Exists(full)) return full;
            }
            catch (ArgumentException)
            {
                // 非法路径字符，忽略
            }
        }
        return null;
    }
}
