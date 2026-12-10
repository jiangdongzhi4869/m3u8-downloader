using System.Text;

namespace M3u8dl;

public sealed record PlaylistSource(Playlist Playlist, string BaseUrl);

public static class PlaylistLoader
{
    /// <summary>加载入口地址：可以是本地 .m3u8 文件，也可以是 http(s) 地址（缺协议时补 https）。</summary>
    public static async Task<PlaylistSource> LoadRootAsync(
        Fetcher fetcher, string arg, string? baseUrl, CancellationToken ct)
    {
        if (File.Exists(arg))
        {
            string text = await File.ReadAllTextAsync(arg, Encoding.UTF8, ct).ConfigureAwait(false);
            string baseUri = baseUrl ?? new Uri(Path.GetFullPath(arg)).AbsoluteUri;
            return new PlaylistSource(PlaylistParser.Parse(text, baseUri), baseUri);
        }

        string url = NormalizeUrl(arg);
        FetchResult result = await fetcher.GetAsync(url, null, ct).ConfigureAwait(false);
        string finalUrl = result.FinalUrl;
        return new PlaylistSource(PlaylistParser.Parse(Util.DecodeText(result.Data), finalUrl), finalUrl);
    }

    /// <summary>加载主列表里选中的清晰度对应的媒体列表。</summary>
    public static async Task<PlaylistSource> LoadVariantAsync(
        Fetcher fetcher, Variant variant, CancellationToken ct)
    {
        FetchResult result = await fetcher.GetAsync(variant.Url, null, ct).ConfigureAwait(false);
        string finalUrl = result.FinalUrl;
        return new PlaylistSource(PlaylistParser.Parse(Util.DecodeText(result.Data), finalUrl), finalUrl);
    }

    public static string NormalizeUrl(string url)
    {
        url = url.Trim();
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return url;
        return "https://" + url;
    }

    /// <summary>本地播放列表里的相对分片会解析成 file://，HTTP 抓取器处理不了，提前给出明确提示。</summary>
    public static void EnsureFetchable(Playlist playlist)
    {
        foreach (var part in playlist.Parts)
        {
            if (part.Url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                throw new UserError(
                    "该 m3u8 内部是相对分片地址，本地打开时无法推断服务器地址；" +
                    "请用 --base-url 传入原始播放列表所在目录（如 --base-url https://host/path/）");
        }
    }
}
