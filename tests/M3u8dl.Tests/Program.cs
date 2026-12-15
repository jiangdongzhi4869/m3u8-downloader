using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace M3u8dl.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;
    private static int _skipped;
    private static string _root = "";

    public static async Task<int> Main()
    {
        _root = Path.Combine(Path.GetTempPath(), "m3u8dl-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);

        var tests = new (string Name, Func<Task> Run)[]
        {
            ("VOD 明文合并", VodPlain),
            ("AES-128 解密", AesEncrypted),
            ("AES 密钥轮换", KeyRotation),
            ("AES 序列 IV", SequenceIv),
            ("密钥内容轮换", KeyContentRotation),
            ("密钥拉取失败可续传", KeyFetchFailureAllowsResume),
            ("密钥每次运行只拉取一次", KeyFetchedOnce),
            ("密钥预取取消不吞掉", KeyPrefetchCancellation),
            ("PNG 包裹 PES 拆包", PngPesExtraction),
            ("PNG 包裹 PES 端到端", PngPesPlaylist),
            ("解码健康检查", ValidationDetectsGarbage),
            ("fMP4 初始化段", Fmp4WithInit),
            ("BYTERANGE 切片", ByteRangeSlices),
            ("206 Range 分片拼接", Range206Slices),
            ("206 Range 命中读取上限边界", Range206StartZero),
            ("主列表选流", MasterSelectsVariant),
            ("500 错误重试", RetryOnServerError),
            ("404 不重试", NotFoundNoRetry),
            ("空闲超时", IdleTimeout),
            ("慢速但持续传输", SlowButFlowing),
            ("续传跳过已有分片", ResumeSkipsExisting),
            ("本地列表 + base-url", LocalPlaylistWithBaseUrl),
            ("302 重定向", RedirectPlaylist),
            ("EXT-X-MAP BYTERANGE", MapByteRange),
            ("gzip 响应", GzipResponse),
            ("取消下载", Cancellation),
            ("GUI 窗体构造", GuiConstructs),
            ("GUI 默认保存到 downloader", GuiDefaultOutputDir),
            ("输出路径规划", OutputPlanning),
            ("TS→MP4 转封装", RemuxToMp4),
            ("并发上限 128", ConcurrencyLimits),
            ("属性解析与选流参数", AttributeAndQualityParsing),
        };

        foreach (var (name, run) in tests)
        {
            Console.Write($"[TEST] {name} ... ");
            try
            {
                await run();
                Console.WriteLine("PASS");
                _passed++;
            }
            catch (SkipException e)
            {
                Console.WriteLine("SKIP (" + e.Message + ")");
                _skipped++;
            }
            catch (Exception e)
            {
                Console.WriteLine("FAIL");
                Console.WriteLine("       " + e.Message.Replace("\n", "\n       "));
                _failed++;
            }
        }

        Console.WriteLine($"\n{_passed} passed, {_failed} failed, {_skipped} skipped");

        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }

        return _failed == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ 测试用例

    private static async Task VodPlain()
    {
        await using var server = new TestServer();
        server.MapText("/vod/index.m3u8", MediaPlaylist("seg0.ts", "seg1.ts", "seg2.ts"));
        server.MapBytes("/vod/seg0.ts", "AAA");
        server.MapBytes("/vod/seg1.ts", "BBB");
        server.MapBytes("/vod/seg2.ts", "CCC");

        string dir = NewDir("vod");
        string outPath = Path.Combine(dir, "video.ts");
        JobResult result = await DownloadAsync(server.BaseUrl + "/vod/index.m3u8", outPath);

        Check(File.Exists(result.FinalPath), "输出文件不存在");
        Equal("AAABBBCCC", await File.ReadAllTextAsync(result.FinalPath), "合并内容");
        Check(!Directory.Exists(Path.Combine(dir, "video.parts")), "临时目录应被清理");
    }

    private static async Task AesEncrypted()
    {
        await using var server = new TestServer();

        byte[] key = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        byte[] iv = Enumerable.Range(0, 16).Select(i => (byte)(i + 16)).ToArray();
        byte[] plain = Encoding.UTF8.GetBytes("hello-AES-128!!");
        byte[] cipher = Encrypt(plain, key, iv);

        string ivHex = Convert.ToHexString(iv);
        server.MapText("/enc/index.m3u8",
            "#EXTM3U\n#EXT-X-TARGETDURATION:4\n" +
            $"#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\",IV=0x{ivHex}\n" +
            "#EXTINF:4,\nseg0.ts\n#EXT-X-ENDLIST\n");
        server.MapBytes("/enc/key.bin", key);
        server.MapBytes("/enc/seg0.ts", cipher);

        string outPath = Path.Combine(NewDir("aes"), "video.ts");
        JobResult result = await DownloadAsync(server.BaseUrl + "/enc/index.m3u8", outPath);

        Equal("hello-AES-128!!", await File.ReadAllTextAsync(result.FinalPath), "解密内容");
    }

    private static async Task KeyContentRotation()
    {
        await using var server = new TestServer();
        byte[] key1 = Enumerable.Repeat((byte)0x44, 16).ToArray();
        byte[] key2 = Enumerable.Repeat((byte)0x55, 16).ToArray();
        byte[] iv = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();

        byte[] currentKey = key1;
        byte[] currentCipher = Encrypt(Encoding.UTF8.GetBytes("ONE"), key1, iv);

        server.MapText("/keycontent/index.m3u8",
            "#EXTM3U\n#EXT-X-TARGETDURATION:4\n" +
            $"#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\",IV=0x{Convert.ToHexString(iv)}\n" +
            "#EXTINF:4,\nseg0.ts\n#EXT-X-ENDLIST\n");
        server.Map("/keycontent/key.bin", ctx =>
            TestServer.WriteAsync(ctx, 200, currentKey, "application/octet-stream"));
        server.Map("/keycontent/seg0.ts", ctx =>
            TestServer.WriteAsync(ctx, 200, currentCipher, "video/mp2t"));

        string dir = NewDir("keycontent");
        string outPath = Path.Combine(dir, "video.ts");
        var opt = new JobOptions
        {
            Url = server.BaseUrl + "/keycontent/index.m3u8",
            Concurrency = 1,
            Retries = 0,
            Timeout = 5,
            KeepTemp = true,
        };

        using (var fetcher = new Fetcher(opt))
        {
            PlaylistSource source = await PlaylistLoader.LoadRootAsync(fetcher, opt.Url, null, CancellationToken.None);
            using var job = new DownloadJob(opt, new NullSink());
            JobResult r = await job.RunAsync(source.Playlist, source.BaseUrl, outPath, true, CancellationToken.None);
            Equal("ONE", await File.ReadAllTextAsync(r.FinalPath), "第一次解密");
        }

        // 同一个密钥 URI，内容轮换；只靠 URI/IV 的旧指纹发现不了
        currentKey = key2;
        currentCipher = Encrypt(Encoding.UTF8.GetBytes("TWO"), key2, iv);

        using (var fetcher = new Fetcher(opt))
        {
            PlaylistSource source = await PlaylistLoader.LoadRootAsync(fetcher, opt.Url, null, CancellationToken.None);
            using var job = new DownloadJob(opt, new NullSink());
            JobResult r = await job.RunAsync(source.Playlist, source.BaseUrl, outPath, true, CancellationToken.None);
            Equal("TWO", await File.ReadAllTextAsync(r.FinalPath), "密钥内容轮换后应重新下载");
        }
    }

    private static async Task KeyFetchFailureAllowsResume()
    {
        await using var server = new TestServer();
        byte[] key = Enumerable.Repeat((byte)0x66, 16).ToArray();
        byte[] iv = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        byte[] cipher = Encrypt(Encoding.UTF8.GetBytes("RESUMED"), key, iv);
        bool keyDown = false;

        server.MapText("/kdown/index.m3u8",
            "#EXTM3U\n#EXT-X-TARGETDURATION:4\n" +
            $"#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\",IV=0x{Convert.ToHexString(iv)}\n" +
            "#EXTINF:4,\nseg0.ts\n#EXT-X-ENDLIST\n");
        server.Map("/kdown/key.bin", ctx => keyDown
            ? TestServer.WriteAsync(ctx, 500, Array.Empty<byte>(), "text/plain")
            : TestServer.WriteAsync(ctx, 200, key, "application/octet-stream"));
        server.MapBytes("/kdown/seg0.ts", cipher);

        string dir = NewDir("keydown");
        string outPath = Path.Combine(dir, "video.ts");
        var opt = new JobOptions
        {
            Url = server.BaseUrl + "/kdown/index.m3u8",
            Concurrency = 1,
            Retries = 0,
            Timeout = 5,
            KeepTemp = true,
        };

        using (var fetcher = new Fetcher(opt))
        {
            PlaylistSource source = await PlaylistLoader.LoadRootAsync(fetcher, opt.Url, null, CancellationToken.None);
            using var job = new DownloadJob(opt, new NullSink());
            JobResult r = await job.RunAsync(source.Playlist, source.BaseUrl, outPath, true, CancellationToken.None);
            Equal("RESUMED", await File.ReadAllTextAsync(r.FinalPath), "首次解密");
        }

        int keyHits = server.Hits("/kdown/key.bin");
        int segHits = server.Hits("/kdown/seg0.ts");
        keyDown = true;

        using (var fetcher = new Fetcher(opt))
        {
            PlaylistSource source = await PlaylistLoader.LoadRootAsync(fetcher, opt.Url, null, CancellationToken.None);
            using var job = new DownloadJob(opt, new NullSink());
            JobResult r = await job.RunAsync(source.Playlist, source.BaseUrl, outPath, true, CancellationToken.None);
            Equal("RESUMED", await File.ReadAllTextAsync(r.FinalPath), "密钥拉取失败时已有分片应能直接合并");
        }

        Equal(segHits, server.Hits("/kdown/seg0.ts"), "已有分片不应重新下载");
        Check(server.Hits("/kdown/key.bin") > keyHits, "续传时仍应尝试预取密钥");
    }

    private static async Task KeyFetchedOnce()
    {
        await using var server = new TestServer();
        byte[] key = Enumerable.Range(100, 16).Select(i => (byte)i).ToArray();
        byte[] iv = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();

        server.MapText("/once/index.m3u8",
            "#EXTM3U\n#EXT-X-TARGETDURATION:4\n" +
            $"#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\",IV=0x{Convert.ToHexString(iv)}\n" +
            "#EXTINF:4,\nseg0.ts\n#EXTINF:4,\nseg1.ts\n#EXT-X-ENDLIST\n");
        server.MapBytes("/once/key.bin", key);
        server.MapBytes("/once/seg0.ts", Encrypt(Encoding.UTF8.GetBytes("AAA"), key, iv));
        server.MapBytes("/once/seg1.ts", Encrypt(Encoding.UTF8.GetBytes("BBB"), key, iv));

        string outPath = Path.Combine(NewDir("once"), "video.ts");
        JobResult result = await DownloadAsync(server.BaseUrl + "/once/index.m3u8", outPath);

        Equal("AAABBB", await File.ReadAllTextAsync(result.FinalPath), "解密内容");
        Equal(1, server.Hits("/once/key.bin"), "指纹预取与解密阶段合计只应拉取一次密钥");
    }

    private static async Task KeyPrefetchCancellation()
    {
        await using var server = new TestServer();
        byte[] key = Enumerable.Repeat((byte)0x77, 16).ToArray();
        byte[] iv = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        bool keySlow = false;

        server.MapText("/kslow/index.m3u8",
            "#EXTM3U\n#EXT-X-TARGETDURATION:4\n" +
            $"#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\",IV=0x{Convert.ToHexString(iv)}\n" +
            "#EXTINF:4,\nseg0.ts\n#EXT-X-ENDLIST\n");
        server.Map("/kslow/key.bin", async ctx =>
        {
            if (keySlow) await Task.Delay(4000);
            await TestServer.WriteAsync(ctx, 200, key, "application/octet-stream");
        });
        server.MapBytes("/kslow/seg0.ts", Encrypt(Encoding.UTF8.GetBytes("CANCEL"), key, iv));

        string outPath = Path.Combine(NewDir("kslow"), "video.ts");
        var opt = new JobOptions
        {
            Url = server.BaseUrl + "/kslow/index.m3u8",
            Concurrency = 1,
            Retries = 0,
            Timeout = 10,
            KeepTemp = true,
        };

        using (var fetcher = new Fetcher(opt))
        {
            PlaylistSource source = await PlaylistLoader.LoadRootAsync(fetcher, opt.Url, null, CancellationToken.None);
            using var job = new DownloadJob(opt, new NullSink());
            JobResult r = await job.RunAsync(source.Playlist, source.BaseUrl, outPath, true, CancellationToken.None);
            Equal("CANCEL", await File.ReadAllTextAsync(r.FinalPath), "首次解密");
        }

        keySlow = true;
        using (var fetcher = new Fetcher(opt))
        {
            PlaylistSource source = await PlaylistLoader.LoadRootAsync(fetcher, opt.Url, null, CancellationToken.None);
            using var job = new DownloadJob(opt, new NullSink());
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            bool cancelled = false;
            try
            {
                await job.RunAsync(source.Playlist, source.BaseUrl, outPath, true, cts.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            Check(cancelled, "密钥预取阶段取消应抛出 OperationCanceledException");
        }
    }

    private static async Task PngPesExtraction()
    {
        string dir = NewDir("pes");
        string input = Path.Combine(dir, "wrapped.bin");

        var data = new List<byte>();
        data.AddRange(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        data.AddRange(Enumerable.Repeat((byte)0xAA, 32));
        data.AddRange(MakePes(0xE0, 0, "VIDEO1", bounded: false));
        data.AddRange(MakePes(0xE0, 3600, "VIDEO2", bounded: false));
        data.AddRange(MakePes(0xC0, 0, "AUDIO1", bounded: true));
        await File.WriteAllBytesAsync(input, data.ToArray());

        Check(PesExtractor.LooksLikeWrappedPes(input), "应识别为图片包裹的 PES");

        string videoPath = Path.Combine(dir, "v.h264");
        string audioPath = Path.Combine(dir, "a.aac");
        PesExtractResult result = await PesExtractor.ExtractAsync(
            input, videoPath, audioPath, new NullSink(), CancellationToken.None);

        Equal("VIDEO1VIDEO2", await File.ReadAllTextAsync(videoPath), "视频负载");
        Equal("AUDIO1", await File.ReadAllTextAsync(audioPath), "音频负载");
        Equal(25.0, result.FrameRate, "帧率");
    }

    private static async Task PngPesPlaylist()
    {
        string? ffmpeg = Util.FindOnPath("ffmpeg.exe");
        if (ffmpeg is null) throw new SkipException("ffmpeg.exe not on PATH");

        string dir = NewDir("pngpes");
        string tsPath = Path.Combine(dir, "sample.ts");
        if (!await MakeSampleTs(ffmpeg, tsPath))
            throw new SkipException("ffmpeg failed to generate sample");

        string psPath = Path.Combine(dir, "sample.mpg");
        // MPEG-PS 容器不支持 AAC，测试素材只保留视频轨（真实流是 PES 封装，不受此限制）
        if (!await RunFfmpeg(ffmpeg, new[]
            {
                "-hide_banner", "-loglevel", "error", "-y",
                "-i", tsPath, "-an", "-c", "copy", "-f", "mpeg", psPath,
            }))
            throw new SkipException("ffmpeg failed to create mpeg-ps");

        byte[] ps = await File.ReadAllBytesAsync(psPath);
        var wrapped = new byte[64 + ps.Length];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(wrapped, 0);
        for (int i = 8; i < 64; i++) wrapped[i] = 0xAA;
        ps.CopyTo(wrapped, 64);

        string probe = Path.Combine(dir, "wrapped.bin");
        await File.WriteAllBytesAsync(probe, wrapped);
        Check(PesExtractor.LooksLikeWrappedPes(probe), "构造的包裹文件应被识别");
        PesExtractResult probeResult = await PesExtractor.ExtractAsync(
            probe, Path.Combine(dir, "probe.h264"), Path.Combine(dir, "probe.aac"),
            new NullSink(), CancellationToken.None);
        Check(probeResult.VideoBytes > 0, "构造的包裹文件应能拆出视频");

        await using var server = new TestServer();
        server.MapText("/pngpes/index.m3u8", MediaPlaylist("sample.image"));
        server.MapBytes("/pngpes/sample.image", wrapped);

        var opt = new JobOptions
        {
            Url = server.BaseUrl + "/pngpes/index.m3u8",
            Concurrency = 1,
            Retries = 0,
            Timeout = 10,
        };
        using var fetcher = new Fetcher(opt);
        PlaylistSource source = await PlaylistLoader.LoadRootAsync(fetcher, opt.Url, null, CancellationToken.None);
        using var job = new DownloadJob(opt, new NullSink());

        string outPath = Path.Combine(dir, "video.mp4");
        JobResult result = await job.RunAsync(
            source.Playlist, source.BaseUrl, outPath, true, CancellationToken.None);

        Equal(".mp4", Path.GetExtension(result.FinalPath), "输出扩展名");
        byte[] head = new byte[12];
        await using (var fs = File.OpenRead(result.FinalPath))
            await fs.ReadExactlyAsync(head);
        Equal("ftyp", Encoding.ASCII.GetString(head, 4, 4), "MP4 ftyp 文件头");
    }

    private static byte[] MakePes(byte streamId, long pts, string payload, bool bounded)
    {
        byte[] body = Encoding.ASCII.GetBytes(payload);
        var data = new List<byte> { 0x00, 0x00, 0x01, streamId };
        int plen = bounded ? 3 + 5 + body.Length : 0;
        data.Add((byte)(plen >> 8));
        data.Add((byte)plen);
        data.Add(0x80); // PTS 存在
        data.Add(0x00);
        data.Add(0x05); // 头数据长度：5 字节 PTS
        data.Add((byte)(0x21 | (((pts >> 30) & 0x07) << 1)));
        data.Add((byte)((pts >> 22) & 0xFF));
        data.Add((byte)((((pts >> 15) & 0x7F) << 1) | 1));
        data.Add((byte)((pts >> 7) & 0xFF));
        data.Add((byte)(((pts & 0x7F) << 1) | 1));
        data.AddRange(body);
        return data.ToArray();
    }

    private static async Task<bool> RunFfmpeg(string ffmpeg, string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        foreach (string arg in args) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi);
        if (proc is null) return false;
        await proc.WaitForExitAsync();
        return proc.ExitCode == 0;
    }

    private static async Task KeyRotation()
    {
        await using var server = new TestServer();

        byte[] key1 = Enumerable.Repeat((byte)0x11, 16).ToArray();
        byte[] key2 = Enumerable.Repeat((byte)0x22, 16).ToArray();
        byte[] iv1 = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        byte[] iv2 = Enumerable.Range(101, 16).Select(i => (byte)i).ToArray();

        server.MapText("/rotate/index.m3u8",
            "#EXTM3U\n#EXT-X-TARGETDURATION:4\n" +
            $"#EXT-X-KEY:METHOD=AES-128,URI=\"k1.bin\",IV=0x{Convert.ToHexString(iv1)}\n" +
            "#EXTINF:4,\ns0.ts\n" +
            $"#EXT-X-KEY:METHOD=AES-128,URI=\"k2.bin\",IV=0x{Convert.ToHexString(iv2)}\n" +
            "#EXTINF:4,\ns1.ts\n#EXT-X-ENDLIST\n");
        server.MapBytes("/rotate/k1.bin", key1);
        server.MapBytes("/rotate/k2.bin", key2);
        server.MapBytes("/rotate/s0.ts", Encrypt(Encoding.UTF8.GetBytes("AAA"), key1, iv1));
        server.MapBytes("/rotate/s1.ts", Encrypt(Encoding.UTF8.GetBytes("BBB"), key2, iv2));

        string outPath = Path.Combine(NewDir("rotate"), "video.ts");
        JobResult result = await DownloadAsync(server.BaseUrl + "/rotate/index.m3u8", outPath);
        Equal("AAABBB", await File.ReadAllTextAsync(result.FinalPath), "密钥轮换后的内容");
    }

    private static async Task SequenceIv()
    {
        await using var server = new TestServer();

        const long seq = 5;
        byte[] key = Enumerable.Repeat((byte)0x33, 16).ToArray();
        var iv = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(iv.AsSpan(8), seq);

        server.MapText("/seqiv/index.m3u8",
            "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:5\n" +
            "#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"\n" +
            "#EXTINF:4,\nseg0.ts\n#EXT-X-ENDLIST\n");
        server.MapBytes("/seqiv/key.bin", key);
        server.MapBytes("/seqiv/seg0.ts", Encrypt(Encoding.UTF8.GetBytes("SEQIV"), key, iv));

        string outPath = Path.Combine(NewDir("seqiv"), "video.ts");
        JobResult result = await DownloadAsync(server.BaseUrl + "/seqiv/index.m3u8", outPath);
        Equal("SEQIV", await File.ReadAllTextAsync(result.FinalPath), "序列 IV 解密");
    }

    private static async Task Fmp4WithInit()
    {
        await using var server = new TestServer();
        server.MapText("/fmp4/index.m3u8",
            "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXT-X-MAP:URI=\"init.mp4\"\n" +
            "#EXTINF:4,\nseg0.m4s\n#EXTINF:4,\nseg1.m4s\n#EXT-X-ENDLIST\n");
        server.MapBytes("/fmp4/init.mp4", "INIT");
        server.MapBytes("/fmp4/seg0.m4s", "SEG0");
        server.MapBytes("/fmp4/seg1.m4s", "SEG1");

        string outPath = Path.Combine(NewDir("fmp4"), "video.mp4");
        JobResult result = await DownloadAsync(server.BaseUrl + "/fmp4/index.m3u8", outPath);

        Equal("INITSEG0SEG1", await File.ReadAllTextAsync(result.FinalPath), "fMP4 内容");
        Equal("video.mp4", Path.GetFileName(result.FinalPath), "输出文件应为 mp4");
    }

    private static async Task ByteRangeSlices()
    {
        await using var server = new TestServer();
        server.MapText("/br/index.m3u8",
            "#EXTM3U\n#EXT-X-TARGETDURATION:4\n" +
            "#EXT-X-BYTERANGE:4@0\nall.ts\n" +
            "#EXT-X-BYTERANGE:4\nall.ts\n" +
            "#EXT-X-BYTERANGE:4\nall.ts\n" +
            "#EXT-X-ENDLIST\n");
        server.MapBytes("/br/all.ts", "AAAABBBBCCCC");

        string outPath = Path.Combine(NewDir("byterange"), "video.ts");
        JobResult result = await DownloadAsync(server.BaseUrl + "/br/index.m3u8", outPath);

        Equal("AAAABBBBCCCC", await File.ReadAllTextAsync(result.FinalPath), "BYTERANGE 内容");
    }

    private static async Task Range206Slices()
    {
        await using var server = new TestServer();
        byte[] file = Encoding.UTF8.GetBytes("AAAABBBBCCCC");
        int ok206 = 0;

        server.MapText("/r206/index.m3u8",
            "#EXTM3U\n#EXT-X-TARGETDURATION:4\n" +
            "#EXT-X-BYTERANGE:4@0\nall.ts\n" +
            "#EXT-X-BYTERANGE:4@4\nall.ts\n" +
            "#EXT-X-BYTERANGE:4@8\nall.ts\n" +
            "#EXT-X-ENDLIST\n");
        server.MapRange206("/r206/all.ts", file, () => Interlocked.Increment(ref ok206));

        string outPath = Path.Combine(NewDir("r206"), "video.ts");
        JobResult result = await DownloadAsync(server.BaseUrl + "/r206/index.m3u8", outPath);

        Equal("AAAABBBBCCCC", await File.ReadAllTextAsync(result.FinalPath), "206 分片拼接内容");
        Equal(3, server.Hits("/r206/all.ts"), "三个分片应各请求一次");
        Equal(3, ok206, "三个分片都应走 206 响应");
    }

    private static async Task Range206StartZero()
    {
        await using var server = new TestServer();
        byte[] file = Encoding.UTF8.GetBytes("0123456789");
        int ok206 = 0;

        server.MapText("/r206z/index.m3u8",
            "#EXTM3U\n#EXT-X-TARGETDURATION:4\n" +
            "#EXT-X-BYTERANGE:10@0\nall.ts\n#EXT-X-ENDLIST\n");
        server.MapRange206("/r206z/all.ts", file, () => Interlocked.Increment(ref ok206));

        string outPath = Path.Combine(NewDir("r206z"), "video.ts");
        JobResult result = await DownloadAsync(server.BaseUrl + "/r206z/index.m3u8", outPath);

        Equal("0123456789", await File.ReadAllTextAsync(result.FinalPath),
            "S=0 时返回长度==readLimit，提前 break 不应截断数据");
        Equal(1, ok206, "应走 206 响应");
    }

    private static async Task MasterSelectsVariant()
    {
        await using var server = new TestServer();
        server.MapText("/master.m3u8",
            "#EXTM3U\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=500000,RESOLUTION=640x360,CODECS=\"avc1.4d401e,mp4a.40.2\"\nlow.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720,CODECS=\"avc1.64001f,mp4a.40.2\"\nhigh.m3u8\n");
        server.MapText("/low.m3u8", MediaPlaylist("low.ts"));
        server.MapText("/high.m3u8", MediaPlaylist("high.ts"));
        server.MapBytes("/low.ts", "LOW");
        server.MapBytes("/high.ts", "HIGH");

        var opt = new JobOptions { Url = server.BaseUrl + "/master.m3u8", Concurrency = 2, Retries = 0, Timeout = 5 };
        using var fetcher = new Fetcher(opt);
        PlaylistSource source = await PlaylistLoader.LoadRootAsync(fetcher, opt.Url, null, CancellationToken.None);

        Check(source.Playlist.IsMaster, "应识别为主列表");
        Equal(2, source.Playlist.Variants.Count, "清晰度数量");

        Variant picked = PlaylistParser.PickVariant(source.Playlist.Variants, "720");
        Equal(1280, picked.Width, "应选中 720p");

        PlaylistSource media = await PlaylistLoader.LoadVariantAsync(fetcher, picked, CancellationToken.None);
        using var job = new DownloadJob(opt, new NullSink());
        string outPath = Path.Combine(NewDir("master"), "video.ts");
        JobResult result = await job.RunAsync(media.Playlist, media.BaseUrl, outPath, true, CancellationToken.None);

        Equal("HIGH", await File.ReadAllTextAsync(result.FinalPath), "应下载 720p 内容");
    }

    private static async Task RetryOnServerError()
    {
        await using var server = new TestServer();
        int hits = 0;

        server.MapText("/retry/index.m3u8", MediaPlaylist("seg0.ts"));
        server.Map("/retry/seg0.ts", async ctx =>
        {
            int n = Interlocked.Increment(ref hits);
            await TestServer.WriteAsync(ctx, n <= 2 ? 500 : 200, "OK", "video/mp2t");
        });

        var opt = new JobOptions { Url = server.BaseUrl + "/retry/index.m3u8", Retries = 3, Concurrency = 1, Timeout = 5 };
        using var fetcher = new Fetcher(opt);
        PlaylistSource source = await PlaylistLoader.LoadRootAsync(fetcher, opt.Url, null, CancellationToken.None);
        using var job = new DownloadJob(opt, new NullSink());

        string outPath = Path.Combine(NewDir("retry"), "video.ts");
        JobResult result = await job.RunAsync(source.Playlist, source.BaseUrl, outPath, true, CancellationToken.None);

        Equal(3, hits, "应请求 3 次（2 次失败 + 1 次成功）");
        Equal("OK", await File.ReadAllTextAsync(result.FinalPath), "重试后内容");
    }

    private static async Task NotFoundNoRetry()
    {
        await using var server = new TestServer();
        int hits = 0;

        server.MapText("/missing/index.m3u8", MediaPlaylist("seg0.ts"));
        server.Map("/missing/seg0.ts", async ctx =>
        {
            Interlocked.Increment(ref hits);
            await TestServer.WriteAsync(ctx, 404, Array.Empty<byte>(), "text/plain");
        });

        var opt = new JobOptions { Url = server.BaseUrl + "/missing/index.m3u8", Retries = 3, Concurrency = 1, Timeout = 5 };
        using var fetcher = new Fetcher(opt);
        PlaylistSource source = await PlaylistLoader.LoadRootAsync(fetcher, opt.Url, null, CancellationToken.None);
        using var job = new DownloadJob(opt, new NullSink());

        string outPath = Path.Combine(NewDir("missing"), "video.ts");
        try
        {
            await job.RunAsync(source.Playlist, source.BaseUrl, outPath, true, CancellationToken.None);
            throw new Exception("应下载失败");
        }
        catch (UserError)
        {
            // 下载器先重试一轮（每个分片内部不再重试 404），最终报 UserError
        }

        Equal(2, hits, "404 分片应只请求两次（首轮 + 重试轮），不按 retries 放大");
    }

    private static async Task IdleTimeout()
    {
        await using var server = new TestServer();
        server.Map("/stall/seg0.ts", async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength64 = 1000;
            await ctx.Response.OutputStream.WriteAsync(new byte[10]);
            await ctx.Response.OutputStream.FlushAsync();
            await Task.Delay(5000);
            ctx.Response.Abort();
        });

        var opt = new JobOptions { Timeout = 1, Retries = 0 };
        using var fetcher = new Fetcher(opt);
        var sw = Stopwatch.StartNew();

        try
        {
            await fetcher.GetAsync(server.BaseUrl + "/stall/seg0.ts", null, CancellationToken.None);
            throw new Exception("应抛出超时异常");
        }
        catch (FetchException e)
        {
            Check(e.Message.Contains("停滞"), "错误信息应说明传输停滞，实际: " + e.Message);
            Check(sw.Elapsed < TimeSpan.FromSeconds(4), $"应在 4 秒内超时，实际 {sw.Elapsed.TotalSeconds:0.0}s");
        }
    }

    private static async Task SlowButFlowing()
    {
        await using var server = new TestServer();
        server.Map("/flow/seg0.ts", async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "video/mp2t";
            ctx.Response.ContentLength64 = 16;
            try
            {
                for (int i = 0; i < 4; i++)
                {
                    await ctx.Response.OutputStream.WriteAsync(new byte[4]);
                    await ctx.Response.OutputStream.FlushAsync();
                    await Task.Delay(600);
                }
                ctx.Response.Close();
            }
            catch (Exception)
            {
                ctx.Response.Abort();
            }
        });

        var opt = new JobOptions { Timeout = 1, Retries = 0 };
        using var fetcher = new Fetcher(opt);
        var sw = Stopwatch.StartNew();
        FetchResult result = await fetcher.GetAsync(server.BaseUrl + "/flow/seg0.ts", null, CancellationToken.None);

        Equal(16, result.Data.Length, "数据长度");
        Check(sw.Elapsed > TimeSpan.FromSeconds(1.2), "应确实慢于超时时间");
        Check(sw.Elapsed < TimeSpan.FromSeconds(6), "慢速但持续传输不应被超时误杀");
    }

    private static async Task ResumeSkipsExisting()
    {
        await using var server = new TestServer();
        server.MapText("/resume/index.m3u8", MediaPlaylist("seg0.ts", "seg1.ts"));
        server.MapBytes("/resume/seg0.ts", "AAA");
        server.MapBytes("/resume/seg1.ts", "BBB");

        string dir = NewDir("resume");
        string outPath = Path.Combine(dir, "video.ts");

        var opt = new JobOptions { Url = server.BaseUrl + "/resume/index.m3u8", Retries = 0, Concurrency = 2, Timeout = 5, KeepTemp = true };
        using (var fetcher = new Fetcher(opt))
        {
            PlaylistSource source = await PlaylistLoader.LoadRootAsync(fetcher, opt.Url, null, CancellationToken.None);
            using var job = new DownloadJob(opt, new NullSink());
            await job.RunAsync(source.Playlist, source.BaseUrl, outPath, true, CancellationToken.None);
        }

        int afterFirst = server.Hits("/resume/seg0.ts") + server.Hits("/resume/seg1.ts");
        Equal(2, afterFirst, "首轮请求数");

        using (var fetcher = new Fetcher(opt))
        {
            PlaylistSource source = await PlaylistLoader.LoadRootAsync(fetcher, opt.Url, null, CancellationToken.None);
            using var job = new DownloadJob(opt, new NullSink());
            JobResult result = await job.RunAsync(source.Playlist, source.BaseUrl, outPath, true, CancellationToken.None);
            Equal("AAABBB", await File.ReadAllTextAsync(result.FinalPath), "续传后内容");
        }

        int afterSecond = server.Hits("/resume/seg0.ts") + server.Hits("/resume/seg1.ts");
        Equal(afterFirst, afterSecond, "第二轮不应再次请求分片");
    }

    private static async Task LocalPlaylistWithBaseUrl()
    {
        await using var server = new TestServer();
        server.MapBytes("/local/seg0.ts", "LOCAL");

        string dir = NewDir("local");
        string playlistPath = Path.Combine(dir, "index.m3u8");
        await File.WriteAllTextAsync(playlistPath,
            "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4,\nseg0.ts\n#EXT-X-ENDLIST\n");

        var opt = new JobOptions { Url = playlistPath, Concurrency = 1, Retries = 0, Timeout = 5 };
        using var fetcher = new Fetcher(opt);
        PlaylistSource source = await PlaylistLoader.LoadRootAsync(
            fetcher, playlistPath, server.BaseUrl + "/local/", CancellationToken.None);

        using var job = new DownloadJob(opt, new NullSink());
        string outPath = Path.Combine(dir, "video.ts");
        JobResult result = await job.RunAsync(source.Playlist, source.BaseUrl, outPath, true, CancellationToken.None);

        Equal("LOCAL", await File.ReadAllTextAsync(result.FinalPath), "本地列表内容");
    }

    private static async Task RedirectPlaylist()
    {
        await using var server = new TestServer();
        server.Map("/redir/start.m3u8", ctx =>
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers["Location"] = "/redir/final/index.m3u8";
            ctx.Response.Close();
            return Task.CompletedTask;
        });
        server.MapText("/redir/final/index.m3u8", MediaPlaylist("seg0.ts"));
        server.MapBytes("/redir/final/seg0.ts", "REDIRECTED");

        string outPath = Path.Combine(NewDir("redirect"), "video.ts");
        JobResult result = await DownloadAsync(server.BaseUrl + "/redir/start.m3u8", outPath);
        Equal("REDIRECTED", await File.ReadAllTextAsync(result.FinalPath), "重定向后的相对分片");
    }

    private static async Task MapByteRange()
    {
        await using var server = new TestServer();
        server.MapText("/mapbr/index.m3u8",
            "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:4\n" +
            "#EXT-X-MAP:URI=\"all.mp4\",BYTERANGE=\"4@0\"\n" +
            "#EXT-X-BYTERANGE:4@4\nall.mp4\n" +
            "#EXT-X-BYTERANGE:4@8\nall.mp4\n#EXT-X-ENDLIST\n");
        server.MapBytes("/mapbr/all.mp4", "INITSEG0SEG1");

        string outPath = Path.Combine(NewDir("mapbr"), "video.mp4");
        JobResult result = await DownloadAsync(server.BaseUrl + "/mapbr/index.m3u8", outPath);
        Equal("INITSEG0SEG1", await File.ReadAllTextAsync(result.FinalPath), "MAP BYTERANGE 内容");
    }

    private static async Task GzipResponse()
    {
        await using var server = new TestServer();
        server.MapText("/gzip/index.m3u8", MediaPlaylist("seg0.ts"), gzip: true);
        server.MapBytes("/gzip/seg0.ts", "GZIPPED", gzip: true);

        string outPath = Path.Combine(NewDir("gzip"), "video.ts");
        JobResult result = await DownloadAsync(server.BaseUrl + "/gzip/index.m3u8", outPath);

        Equal("GZIPPED", await File.ReadAllTextAsync(result.FinalPath), "gzip 解压内容");
    }

    private static async Task Cancellation()
    {
        await using var server = new TestServer();
        server.MapText("/cancel/index.m3u8", MediaPlaylist("seg0.ts", "seg1.ts"));
        server.Map("/cancel/seg0.ts", async ctx =>
        {
            await Task.Delay(4000);
            await TestServer.WriteAsync(ctx, 200, "AAA", "video/mp2t");
        });
        server.Map("/cancel/seg1.ts", async ctx =>
        {
            await Task.Delay(4000);
            await TestServer.WriteAsync(ctx, 200, "BBB", "video/mp2t");
        });

        var opt = new JobOptions { Url = server.BaseUrl + "/cancel/index.m3u8", Retries = 0, Concurrency = 2, Timeout = 10 };
        using var fetcher = new Fetcher(opt);
        PlaylistSource source = await PlaylistLoader.LoadRootAsync(fetcher, opt.Url, null, CancellationToken.None);
        using var job = new DownloadJob(opt, new NullSink());

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        string outPath = Path.Combine(NewDir("cancel"), "video.ts");

        try
        {
            await job.RunAsync(source.Playlist, source.BaseUrl, outPath, true, cts.Token);
            throw new Exception("应被取消");
        }
        catch (OperationCanceledException)
        {
            // 预期
        }

        Check(!File.Exists(outPath), "取消后不应留下最终文件");
    }

    private static Task GuiConstructs()
    {
        Exception? error = null;

        var thread = new Thread(() =>
        {
            try
            {
                using var form = new M3u8dl.Gui.MainForm();
                _ = form.Handle; // 强制创建窗口句柄，跑一遍布局代码
                Equal("m3u8 下载器", form.Text, "窗体标题");
            }
            catch (Exception e)
            {
                error = e;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (error is not null) throw error;
        return Task.CompletedTask;
    }

    private static Task GuiDefaultOutputDir()
    {
        Exception? error = null;

        var thread = new Thread(() =>
        {
            try
            {
                using var form = new M3u8dl.Gui.MainForm();
                _ = form.Handle;

                var media = new Playlist();
                media.Parts.Add(new Part
                {
                    Url = "https://example.com/videos/demo/seg0.ts",
                    Seq = 0,
                    FileKey = "0000000000.seg",
                });

                SetPrivate(form, "_media", media);
                SetPrivate(form, "_baseUrl", "https://example.com/videos/demo/master.m3u8");
                InvokePrivate(form, "SuggestOutput");

                var output = (TextBox)GetPrivate(form, "_output")!;
                string dir = Path.GetDirectoryName(output.Text.Trim()) ?? "";
                string expected = Path.Combine(AppContext.BaseDirectory, "downloader")
                    .TrimEnd(Path.DirectorySeparatorChar);
                Equal(expected, dir, "默认保存目录");
                Check(Path.GetFileName(output.Text).StartsWith("demo", StringComparison.Ordinal), "默认文件名应来自地址");
            }
            catch (Exception e)
            {
                error = e;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (error is not null) throw error;
        return Task.CompletedTask;
    }

    private static object? GetPrivate(object target, string field)
        => target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(target);

    private static void SetPrivate(object target, string field, object value)
        => target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(target, value);

    private static void InvokePrivate(object target, string method)
        => target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(target, null);

    private static async Task RemuxToMp4()
    {
        string? ffmpeg = Util.FindOnPath("ffmpeg.exe");
        if (ffmpeg is null) throw new SkipException("ffmpeg.exe not on PATH");

        string dir = NewDir("remux");
        string tsPath = Path.Combine(dir, "sample.ts");
        if (!await MakeSampleTs(ffmpeg, tsPath))
            throw new SkipException("ffmpeg failed to generate sample");

        await using var server = new TestServer();
        server.MapText("/remux/index.m3u8", MediaPlaylist("sample.ts"));
        server.MapBytes("/remux/sample.ts", await File.ReadAllBytesAsync(tsPath));

        var opt = new JobOptions
        {
            Url = server.BaseUrl + "/remux/index.m3u8",
            Concurrency = 2,
            Retries = 0,
            Timeout = 10,
        };
        using var fetcher = new Fetcher(opt);
        PlaylistSource source = await PlaylistLoader.LoadRootAsync(fetcher, opt.Url, null, CancellationToken.None);
        using var job = new DownloadJob(opt, new NullSink());

        string outPath = Path.Combine(dir, "video.mp4");
        JobResult result = await job.RunAsync(
            source.Playlist, source.BaseUrl, outPath, true, CancellationToken.None);

        Equal(".mp4", Path.GetExtension(result.FinalPath), "输出扩展名");
        Check(result.Size > 0, "输出文件为空");

        byte[] head = new byte[12];
        await using (var fs = File.OpenRead(result.FinalPath))
            await fs.ReadExactlyAsync(head);
        Equal("ftyp", Encoding.ASCII.GetString(head, 4, 4), "MP4 ftyp 文件头");

        var (decodable, decodeErrors) = await Ffmpeg.ValidateMediaAsync(
            result.FinalPath, CancellationToken.None);
        Check(decodable, $"转封装结果应可解码（错误 {decodeErrors} 处）");
    }

    private static async Task ValidationDetectsGarbage()
    {
        if (Util.FindOnPath("ffmpeg.exe") is null) throw new SkipException("ffmpeg.exe not on PATH");

        string dir = NewDir("validation");
        string fake = Path.Combine(dir, "fake.mp4");
        await File.WriteAllTextAsync(fake, "this is not a video");

        var (ok, _) = await Ffmpeg.ValidateMediaAsync(fake, CancellationToken.None);
        Check(!ok, "垃圾数据不应被判为可解码");
    }

    private static async Task<bool> MakeSampleTs(string ffmpeg, string path)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        string[] args =
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=15",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100",
            "-t", "2", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-f", "mpegts", path,
        };
        foreach (string arg in args) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi);
        if (proc is null) return false;
        await proc.WaitForExitAsync();
        return proc.ExitCode == 0 && File.Exists(path) && new FileInfo(path).Length > 0;
    }

    private static Task OutputPlanning()
    {
        var media = new Playlist();
        media.Parts.Add(new Part
        {
            Url = "https://example.com/videos/my%20movie/seg0.ts",
            Seq = 0,
            FileKey = "0000000000.seg",
        });

        string dir = NewDir("plan");
        var opt = new JobOptions { Dir = dir };

        OutputPlan autoMp4 = OutputPlanner.Create(
            opt, media, "https://example.com/videos/my movie/master.m3u8", null, false, hasFfmpeg: true);
        Check(autoMp4.Remux, "有 ffmpeg 时应自动转 MP4");
        Equal(".mp4", Path.GetExtension(autoMp4.FinalPath), "自动目标扩展名");
        Equal(".ts", Path.GetExtension(autoMp4.MergePath), "合并中间文件应为 TS");
        Equal("my movie", Path.GetFileNameWithoutExtension(autoMp4.FinalPath), "默认文件名");

        OutputPlan noDouble = OutputPlanner.Create(
            opt, media, "https://example.com/x.m3u8", Path.Combine(dir, "ikan.mp4"), false, hasFfmpeg: true);
        Equal("ikan.mp4", Path.GetFileName(noDouble.FinalPath), "已有扩展名不应重复追加");

        OutputPlan noFfmpeg = OutputPlanner.Create(
            opt, media, "https://example.com/videos/clip/master.m3u8", null, false, hasFfmpeg: false);
        Check(!noFfmpeg.Remux, "没有 ffmpeg 时不应转封装");
        Equal(".ts", Path.GetExtension(noFfmpeg.FinalPath), "无 ffmpeg 时回退 TS");

        string explicitTs = Path.Combine(dir, "out.ts");
        OutputPlan forced = OutputPlanner.Create(
            opt, media, "https://example.com/x.m3u8", explicitTs, true, hasFfmpeg: true);
        Check(!forced.Remux, "显式 .ts + auto 不应转封装");
        Equal(".ts", Path.GetExtension(forced.FinalPath), "显式 .ts 应保持");

        opt.Remux = "always";
        OutputPlan always = OutputPlanner.Create(
            opt, media, "https://example.com/x.m3u8", explicitTs, true, hasFfmpeg: true);
        Check(always.Remux, "--remux always 应强制转封装");
        Equal(".mp4", Path.GetExtension(always.FinalPath), "--remux always 应改为 .mp4");

        opt.Remux = "never";
        string explicitMp4 = Path.Combine(dir, "out.mp4");
        OutputPlan never = OutputPlanner.Create(
            opt, media, "https://example.com/x.m3u8", explicitMp4, true, hasFfmpeg: true);
        Check(!never.Remux, "--remux never 不应转封装");
        Equal(".ts", Path.GetExtension(never.FinalPath), "--remux never + .mp4 应回退 .ts");

        var fm = new Playlist();
        fm.Parts.Add(new Part
        {
            Url = "https://example.com/f/init.mp4",
            Kind = "init",
            Seq = -1,
            FileKey = "map00000.bin",
        });
        OutputPlan mp4Content = OutputPlanner.Create(
            opt, fm, "https://example.com/f/index.m3u8", explicitTs, true, hasFfmpeg: true);
        Check(!mp4Content.Remux, "fMP4 内容无需转封装");
        Equal(".mp4", Path.GetExtension(mp4Content.FinalPath), "fMP4 内容应改为 .mp4");

        return Task.CompletedTask;
    }

    private static Task ConcurrencyLimits()
    {
        var opt = new JobOptions { Concurrency = 128 };
        opt.Validate();
        Equal(128, opt.Concurrency, "应支持 128 并发");

        opt.Concurrency = 999;
        opt.Validate();
        Equal(128, opt.Concurrency, "超过上限应收敛到 128");

        opt.Concurrency = 0;
        opt.Validate();
        Equal(1, opt.Concurrency, "低于下限应收敛到 1");

        return Task.CompletedTask;
    }

    private static Task AttributeAndQualityParsing()
    {
        var attrs = PlaylistParser.ParseAttributes(
            "BANDWIDTH=2500000,RESOLUTION=1280x720,CODECS=\"avc1.64001f,mp4a.40.2\",AUDIO=\"aac\"");
        Equal("avc1.64001f,mp4a.40.2", attrs["CODECS"], "引号内逗号");
        Equal("aac", attrs["AUDIO"], "引号属性");
        Equal("1280x720", attrs["RESOLUTION"], "普通属性");

        Playlist master = PlaylistParser.Parse(
            "#EXTM3U\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=100,RESOLUTION=640x360\nlow.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=300,RESOLUTION=1280x720\nhigh.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=200,RESOLUTION=854x480\nmid.m3u8\n",
            "https://example.com/path/master.m3u8");

        Equal(3, master.Variants.Count, "清晰度数量");
        Equal("high.m3u8", Path.GetFileName(PlaylistParser.PickVariant(master.Variants, "1080").Url), "1080 选最高档");
        Equal("mid.m3u8", Path.GetFileName(PlaylistParser.PickVariant(master.Variants, "600").Url), "600 选 480 档");
        Equal("low.m3u8", Path.GetFileName(PlaylistParser.PickVariant(master.Variants, "worst").Url), "worst");
        Equal("high.m3u8", Path.GetFileName(PlaylistParser.PickVariant(master.Variants, null).Url), "默认最高");

        Equal("193039199_ld_7",
            Util.GuessName("https://example.com/videos/193039199_ld_7.ts.m3u8"),
            "默认名应剥掉地址里的 .ts");

        bool badIvThrew = false;
        try
        {
            PlaylistParser.Parse(
                "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"k.bin\",IV=0xZZ\n#EXTINF:4,\nseg.ts\n",
                "https://example.com/");
        }
        catch (UserError)
        {
            badIvThrew = true;
        }
        Check(badIvThrew, "非法 IV 应报错而不是静默回退到序列 IV");

        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ 工具

    private static async Task<JobResult> DownloadAsync(string url, string outPath)
    {
        var opt = new JobOptions { Url = url, Concurrency = 4, Retries = 0, Timeout = 5 };
        using var fetcher = new Fetcher(opt);
        PlaylistSource source = await PlaylistLoader.LoadRootAsync(fetcher, url, null, CancellationToken.None);
        using var job = new DownloadJob(opt, new NullSink());
        return await job.RunAsync(source.Playlist, source.BaseUrl, outPath, true, CancellationToken.None);
    }

    private static string MediaPlaylist(params string[] segments)
    {
        var sb = new StringBuilder();
        sb.Append("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:0\n");
        foreach (string segment in segments)
            sb.Append("#EXTINF:4.0,\n").Append(segment).Append('\n');
        sb.Append("#EXT-X-ENDLIST\n");
        return sb.ToString();
    }

    private static byte[] Encrypt(byte[] plain, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var enc = aes.CreateEncryptor();
        return enc.TransformFinalBlock(plain, 0, plain.Length);
    }

    private static string NewDir(string name)
    {
        string dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Equal<T>(T expected, T actual, string what) where T : IEquatable<T>
    {
        if (!expected.Equals(actual))
            throw new Exception($"{what}: 期望 \"{expected}\"，实际 \"{actual}\"");
    }

    private sealed class SkipException : Exception
    {
        public SkipException(string message) : base(message) { }
    }
}

// ---------------------------------------------------------------------- 测试服务器

internal sealed class TestServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Dictionary<string, Func<HttpListenerContext, Task>> _routes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _hits = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public string BaseUrl { get; }
    public int Port { get; }

    public TestServer()
    {
        Port = GetFreePort();
        BaseUrl = $"http://localhost:{Port}";
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _loop = Task.Run(LoopAsync);
    }

    public void Map(string path, Func<HttpListenerContext, Task> handler) => _routes[path] = handler;

    public void MapBytes(string path, string text, bool gzip = false)
        => MapBytes(path, Encoding.UTF8.GetBytes(text), gzip);

    public void MapBytes(string path, byte[] data, bool gzip = false)
        => Map(path, ctx => WriteAsync(ctx, 200, data, "application/octet-stream", gzip));

    public void MapText(string path, string text, bool gzip = false)
        => Map(path, ctx => WriteAsync(ctx, 200, Encoding.UTF8.GetBytes(text), "application/vnd.apple.mpegurl", gzip));

    /// <summary>模拟正确处理 Range 的服务器：返回 206 + Content-Range；on206 在每次返回 206 时调用。</summary>
    public void MapRange206(string path, byte[] full, Action? on206 = null)
    {
        Map(path, async ctx =>
        {
            string? range = ctx.Request.Headers["Range"];
            if (string.IsNullOrEmpty(range) || !range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                await WriteAsync(ctx, 200, full, "video/mp2t");
                return;
            }

            string spec = range["bytes=".Length..].Trim();
            string[] parts = spec.Split('-');
            int start = int.Parse(parts[0]);
            int end = parts.Length > 1 && parts[1].Length > 0
                ? int.Parse(parts[1])
                : full.Length - 1;
            end = Math.Min(end, full.Length - 1);
            byte[] slice = full[start..(end + 1)];

            on206?.Invoke();
            try
            {
                ctx.Response.StatusCode = 206;
                ctx.Response.ContentType = "video/mp2t";
                ctx.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{full.Length}";
                ctx.Response.ContentLength64 = slice.Length;
                await ctx.Response.OutputStream.WriteAsync(slice);
                ctx.Response.Close();
            }
            catch (Exception)
            {
                try { ctx.Response.Abort(); } catch (Exception) { }
            }
        });
    }

    public int Hits(string path) => _hits.GetValueOrDefault(path);

    public static async Task WriteAsync(
        HttpListenerContext ctx, int status, byte[] body, string contentType, bool gzip = false)
    {
        try
        {
            if (gzip && body.Length > 0)
            {
                using var ms = new MemoryStream();
                await using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                    await gz.WriteAsync(body);
                body = ms.ToArray();
                ctx.Response.Headers["Content-Encoding"] = "gzip";
            }

            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = contentType;
            ctx.Response.ContentLength64 = body.Length;
            if (body.Length > 0)
                await ctx.Response.OutputStream.WriteAsync(body);
            ctx.Response.Close();
        }
        catch (Exception)
        {
            try { ctx.Response.Abort(); } catch (Exception) { }
        }
    }

    public static Task WriteAsync(HttpListenerContext ctx, int status, string text, string contentType)
        => WriteAsync(ctx, status, Encoding.UTF8.GetBytes(text), contentType);

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            string path = ctx.Request.Url?.AbsolutePath ?? "/";
            _hits.AddOrUpdate(path, 1, (_, v) => v + 1);

            _ = Task.Run(async () =>
            {
                try
                {
                    if (_routes.TryGetValue(path, out var handler))
                        await handler(ctx);
                    else
                        await WriteAsync(ctx, 404, Array.Empty<byte>(), "text/plain");
                }
                catch (Exception)
                {
                    try { ctx.Response.Abort(); } catch (Exception) { }
                }
            });
        }
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch (ObjectDisposedException) { }
        _listener.Close();
        try { await _loop; } catch (Exception) { }
        _cts.Dispose();
    }
}
