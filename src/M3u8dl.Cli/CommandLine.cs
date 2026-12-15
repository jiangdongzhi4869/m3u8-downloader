using System.Globalization;

namespace M3u8dl.Cli;

public sealed class ArgError : Exception
{
    public ArgError(string message) : base(message) { }
}

/// <summary>命令行解析。Core 不感知任何命令行概念。</summary>
public static class CommandLine
{
    public static JobOptions Parse(string[] argv, out bool showHelp, out bool showVersion)
    {
        var o = new JobOptions();
        showHelp = false;
        showVersion = false;
        var positional = new List<string>();

        for (int i = 0; i < argv.Length; i++)
        {
            string arg = argv[i];
            string? inline = null;

            if (arg.StartsWith("--", StringComparison.Ordinal) && arg.Contains('='))
            {
                int eq = arg.IndexOf('=');
                inline = arg[(eq + 1)..];
                arg = arg[..eq];
            }

            string Next()
            {
                if (inline is not null) return inline;
                if (i + 1 >= argv.Length) throw new ArgError($"选项 {arg} 缺少参数值");
                return argv[++i];
            }

            switch (arg)
            {
                case "-h": case "--help": showHelp = true; break;
                case "-V": case "--version": showVersion = true; break;
                case "-o": case "--output": o.Output = Next(); break;
                case "-d": case "--dir": o.Dir = Next(); break;
                case "-c": case "--concurrency": o.Concurrency = ParseInt(arg, Next()); break;
                case "-t": case "--timeout": o.Timeout = ParseDouble(arg, Next()); break;
                case "-r": case "--retries": o.Retries = ParseInt(arg, Next()); break;
                case "-q": case "--quality": o.Quality = Next(); break;
                case "-H": case "--header": o.Headers.Add(Next()); break;
                case "--cookie": o.Cookie = Next(); break;
                case "--referer": o.Referer = Next(); break;
                case "--ua": o.UserAgent = Next(); break;
                case "--proxy": o.Proxy = Next(); break;
                case "--base-url": o.BaseUrl = Next(); break;
                case "-k": case "--insecure": o.Insecure = true; break;
                case "--limit-mbps": o.LimitMbps = ParseDouble(arg, Next()); break;
                case "--info": o.Info = true; break;
                case "--live": o.Live = true; break;
                case "--live-max": o.LiveMax = ParseDouble(arg, Next()); break;
                case "--keep-temp": o.KeepTemp = true; break;
                case "--ignore-failed": o.IgnoreFailed = true; break;
                case "--debug": o.Debug = true; break;
                case "--remux":
                    o.Remux = Next();
                    if (o.Remux is not ("auto" or "always" or "never"))
                        throw new ArgError("--remux 只能是 auto / always / never");
                    break;
                default:
                    if (arg.StartsWith('-') && arg.Length > 1)
                        throw new ArgError($"未知选项: {arg}");
                    positional.Add(arg);
                    break;
            }
        }

        if (showHelp || showVersion) return o;

        if (positional.Count == 0)
            throw new ArgError("缺少 m3u8 地址（用法见 --help）");

        o.Url = positional[0];
        o.Validate();
        return o;
    }

    private static int ParseInt(string flag, string value)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
            throw new ArgError($"选项 {flag} 需要整数，收到: {value}");
        return result;
    }

    private static double ParseDouble(string flag, string value)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result))
            throw new ArgError($"选项 {flag} 需要数字，收到: {value}");
        return result;
    }

    public static void PrintHelp()
    {
        Console.WriteLine("""
m3u8dl 2.0.0 - HLS(m3u8) 下载器 (.NET 版)

用法:
  m3u8dl <m3u8 地址或本地文件> [选项]

基本选项:
  -o, --output <路径>      输出文件路径（可省略扩展名）
  -d, --dir <目录>         输出目录，默认 downloads
  -c, --concurrency <n>    并发分片数，默认 8
  -t, --timeout <秒>       连接 / 空闲超时，默认 20
  -r, --retries <n>        失败重试次数，默认 3
  -q, --quality <值>       best(默认)/worst/1080/720/码率/序号

请求相关:
  -H, --header "K: V"      附加请求头，可多次指定
      --cookie <字符串>    Cookie
      --referer <URL>      Referer
      --ua <字符串>        自定义 User-Agent
      --proxy <URL>        HTTP 代理，如 http://127.0.0.1:7890
  -k, --insecure           跳过 HTTPS 证书校验
      --limit-mbps <n>     全局限速 (Mbps)，0 为不限

行为:
      --info               只显示播放列表信息，不下载
      --live               直播流持续追更
      --live-max <秒>      直播最长录制时长，默认 1800
      --remux <策略>       auto / always / never，默认 auto
      --keep-temp          保留临时分片目录
      --ignore-failed      允许有失败分片时强制合并
      --debug              出错时输出完整堆栈（排障用）
      --base-url <URL>     本地 m3u8 使用相对地址时的基准地址
  -V, --version            显示版本

示例:
  m3u8dl "https://example.com/master.m3u8"
  m3u8dl "https://example.com/v.m3u8" -o 我的视频
  m3u8dl "https://example.com/v.m3u8" -H "Referer: https://example.com/" --cookie "sid=abc"
  m3u8dl "https://example.com/master.m3u8" --quality 1080 -c 16
  m3u8dl "https://example.com/master.m3u8" --info
  m3u8dl "https://example.com/live.m3u8" --live --live-max 3600
""");
    }
}
