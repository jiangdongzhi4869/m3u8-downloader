using System.Diagnostics;
using System.Text;

namespace M3u8dl.Cli;

public static class App
{
    public const string Version = "2.0.0";

    private static readonly CancellationTokenSource Interrupt = new();

    public static async Task<int> Main(string[] argv)
    {
        // 重定向输出时统一 UTF-8，便于管道 / 日志消费；挂在控制台时沿用系统代码页
        if (Console.IsOutputRedirected)
        {
            try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
        }

        Console.CancelKeyPress += (_, e) =>
        {
            if (Interrupt.IsCancellationRequested) return;
            e.Cancel = true;
            Interrupt.Cancel();
        };

        JobOptions opt;
        bool showHelp, showVersion;
        try
        {
            opt = CommandLine.Parse(argv, out showHelp, out showVersion);
        }
        catch (ArgError e)
        {
            Console.Error.WriteLine("错误: " + e.Message);
            return 2;
        }

        if (showHelp)
        {
            CommandLine.PrintHelp();
            return 0;
        }

        if (showVersion)
        {
            Console.WriteLine("m3u8dl " + Version);
            return 0;
        }

        var ui = new ConsoleSink();
        string Detail(Exception e) => opt.Debug ? e.ToString() : e.Message;

        try
        {
            return await RunAsync(opt, ui);
        }
        catch (UserError e)
        {
            ui.Error("\n错误: " + Detail(e));
            return 2;
        }
        catch (FetchException e)
        {
            ui.Error("\n下载失败: " + Detail(e));
            return 3;
        }
        catch (OperationCanceledException)
        {
            ui.Error("\n已取消");
            return 130;
        }
        catch (HttpRequestException e)
        {
            ui.Error("\n网络错误: " + Detail(e));
            return 3;
        }
        catch (Exception e)
        {
            ui.Error("\n错误: " + Detail(e));
            return 2;
        }
    }

    private static async Task<int> RunAsync(JobOptions opt, IUiSink ui)
    {
        using var fetcher = new Fetcher(opt);
        ui.Line("m3u8dl " + Version + " (.NET " + Environment.Version.Major + ")");
        if (opt.Insecure)
            ui.Line("  警告: --insecure 已关闭 HTTPS 证书校验，存在中间人风险。");

        PlaylistSource source = await PlaylistLoader.LoadRootAsync(
            fetcher, opt.Url, opt.BaseUrl, Interrupt.Token);
        PlaylistLoader.EnsureFetchable(source.Playlist);
        Playlist playlist = source.Playlist;
        string? variantUrl = null;

        if (playlist.IsMaster)
        {
            DescribeMaster(playlist, ui);
            if (opt.Info) return 0;

            Variant variant = PlaylistParser.PickVariant(playlist.Variants, opt.Quality);
            variantUrl = variant.Url;
            ui.Line("  已选择: " + DescribeVariant(variant));

            if (!string.IsNullOrEmpty(variant.AudioGroup) &&
                playlist.Media.Any(m => m.Type.Equals("AUDIO", StringComparison.OrdinalIgnoreCase) &&
                                        m.GroupId == variant.AudioGroup))
            {
                ui.Line($"  提示: 该清晰度使用独立音轨（组 {variant.AudioGroup}），" +
                        "播放器里可能需要单独挂载音轨。");
            }

            source = await PlaylistLoader.LoadVariantAsync(fetcher, variant, Interrupt.Token);
            PlaylistLoader.EnsureFetchable(source.Playlist);
            playlist = source.Playlist;
        }

        DescribeMedia(playlist, ui);
        if (opt.Info) return 0;

        if (!playlist.Ended)
        {
            ui.Line("  提示: 播放列表未结束" +
                    (opt.Live ? "，按直播追更" : "；如果是直播，请加 --live 持续追更"));
        }

        bool outputExplicit = !string.IsNullOrWhiteSpace(opt.Output) &&
                              Path.GetExtension(opt.Output).Length > 0;

        using var job = new DownloadJob(opt, ui, fetcher);

        if (opt.Live && !playlist.Ended)
            return await RunLiveAsync(opt, ui, job, playlist, source.BaseUrl, outputExplicit, fetcher, variantUrl);

        await job.RunAsync(playlist, source.BaseUrl, opt.Output, outputExplicit, Interrupt.Token);
        return 0;
    }

    private static async Task<int> RunLiveAsync(
        JobOptions opt, IUiSink ui, DownloadJob job, Playlist playlist,
        string baseUrl, bool outputExplicit, Fetcher fetcher, string? variantUrl)
    {
        OutputPlan plan = job.Plan(playlist, baseUrl, opt.Output, outputExplicit);
        job.AnnouncePlan(plan);
        await job.PrepareResumeAsync(playlist.Parts, plan, Interrupt.Token);

        var allParts = new List<Part>(playlist.Parts);
        var seen = new HashSet<string>(playlist.Parts.Select(p => p.FileKey));
        var stopwatch = Stopwatch.StartNew();

        try
        {
            await job.DownloadPartsAsync(allParts, plan.TempDir, Interrupt.Token);
        }
        catch (OperationCanceledException)
        {
            // Ctrl-C：直接进入合并
        }

        double interval = playlist.TargetDuration > 0 ? Math.Max(playlist.TargetDuration, 2) : 4;
        double deadline = Environment.TickCount64 / 1000.0 + opt.LiveMax;
        ui.Line($"  直播模式：每 {interval:0} 秒刷新，最长录制 {Util.HumanTime(opt.LiveMax)}" +
                "（Ctrl-C 结束并合并）");

        while (!Interrupt.IsCancellationRequested && Environment.TickCount64 / 1000.0 < deadline)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), Interrupt.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            Playlist current;
            try
            {
                PlaylistSource refreshed = await PlaylistLoader.LoadRootAsync(
                    fetcher, baseUrl, baseUrl, Interrupt.Token);
                current = refreshed.Playlist;

                if (current.IsMaster)
                {
                    Variant variant = PlaylistParser.PickVariant(current.Variants, opt.Quality);
                    if (variantUrl is not null &&
                        !string.Equals(variant.Url, variantUrl, StringComparison.Ordinal))
                    {
                        ui.Line("  直播源清晰度发生变化，已停止录制以免合并错误内容");
                        break;
                    }
                    variantUrl ??= variant.Url;
                    current = (await PlaylistLoader.LoadVariantAsync(fetcher, variant, Interrupt.Token)).Playlist;
                }

                if (current.TargetDuration > 0)
                    interval = Math.Max(current.TargetDuration, 2);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                ui.Line("  刷新列表失败: " + e.Message);
                continue;
            }

            var fresh = current.Parts.Where(p => seen.Add(p.FileKey)).ToList();
            if (fresh.Count > 0)
            {
                allParts.AddRange(fresh);
                try
                {
                    await job.DownloadPartsAsync(fresh, plan.TempDir, Interrupt.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            if (current.Ended)
            {
                ui.Line("  直播已结束");
                break;
            }
        }

        ui.Line("\n  已停止录制，开始合并已获取内容…");
        await job.FinishAsync(plan, allParts, stopwatch, CancellationToken.None);
        return 0;
    }

    private static void DescribeMaster(Playlist playlist, IUiSink ui)
    {
        ui.Line("  主播放列表，可选清晰度：");
        ui.Line("    序号   分辨率        带宽          编码");

        int index = 0;
        foreach (Variant v in playlist.Variants.OrderBy(v => v.Bandwidth).ThenBy(v => v.Height))
        {
            string resolution = v.Width > 0 ? $"{v.Width}x{v.Height}" : "-";
            string bandwidth = v.Bandwidth > 0 ? $"{v.Bandwidth / 1e6:0.00} Mbps" : "-";
            string codecs = v.Codecs.Length > 0 ? v.Codecs : "-";
            ui.Line($"    {index,-6} {resolution,-14} {bandwidth,-13} {codecs}");
            index++;
        }
    }

    private static string DescribeVariant(Variant v)
    {
        if (v.Width > 0) return $"{v.Width}x{v.Height}（{v.Bandwidth / 1e6:0.00} Mbps）";
        return v.Bandwidth > 0 ? $"{v.Bandwidth / 1000} kbps" : "未知清晰度";
    }

    private static void DescribeMedia(Playlist playlist, IUiSink ui)
    {
        int segments = playlist.Parts.Count(p => p.Kind == "seg");
        int maps = playlist.Parts.Count(p => p.Kind == "init");

        ui.Line($"  分片数量: {segments}");
        ui.Line($"  总时长  : {Util.HumanTime(playlist.TotalDuration)}");
        ui.Line("  加密    : " + (playlist.Encrypted ? "AES-128" : "无"));
        if (maps > 0) ui.Line($"  初始化段: {maps} 个 (fMP4)");
        ui.Line("  列表状态: " + (playlist.Ended ? "完整 (VOD)" : "未结束 (可能是直播)"));

        var first = playlist.Parts.FirstOrDefault(p => p.Kind == "seg");
        if (first?.Range is not null)
            ui.Line("  分片方式: EXT-X-BYTERANGE（同一文件切片）");
    }
}
