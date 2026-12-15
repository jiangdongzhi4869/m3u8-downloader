using System.Buffers.Binary;
using System.Diagnostics;

namespace M3u8dl;

/// <summary>分片下载：并发、续传、解密、失败重试。真正的异步 IO，不占用线程空等。</summary>
public sealed class Downloader
{
    private readonly JobOptions _opt;
    private readonly Fetcher _fetcher;
    private readonly IUiSink _ui;
    private readonly Dictionary<string, byte[]> _keys = new();
    private readonly SemaphoreSlim _keyGate = new(1, 1);

    public Downloader(JobOptions opt, Fetcher fetcher, IUiSink ui)
    {
        _opt = opt;
        _fetcher = fetcher;
        _ui = ui;
    }

    public async Task DownloadAsync(IReadOnlyList<Part> parts, string tmpDir, CancellationToken ct)
    {
        var stats = new Stats { Total = parts.Count };
        var pending = new List<Part>(parts.Count);

        foreach (var part in parts)
        {
            string path = Path.Combine(tmpDir, part.FileKey);
            if (File.Exists(path) && new FileInfo(path).Length > 0)
                stats.Done++;
            else
                pending.Add(part);
        }

        if (pending.Count == 0)
        {
            _ui.Line($"  全部 {stats.Total} 个分片已存在，直接合并");
            return;
        }

        _ui.Line($"  开始下载 {pending.Count} 个分片（并发 {_opt.Concurrency}）");
        var phase = Stopwatch.StartNew();

        var failures = await DownloadBatchAsync(pending, tmpDir, _opt.Concurrency, stats, phase, ct)
            .ConfigureAwait(false);

        if (failures.Count > 0)
        {
            _ui.Line($"  {failures.Count} 个分片失败，正在重试一次…");
            Volatile.Write(ref stats.Failed, 0);

            var retryParts = failures.Select(f => f.Part).ToList();
            failures = await DownloadBatchAsync(
                    retryParts, tmpDir, Math.Max(2, _opt.Concurrency / 2), stats, phase, ct)
                .ConfigureAwait(false);
        }

        if (failures.Count == 0) return;

        string detail = string.Join("\n", failures.Take(5)
            .Select(f => $"    {Util.Truncate(f.Part.Url, 110)} -> {f.Error}"));

        if (!_opt.IgnoreFailed)
            throw new UserError($"{failures.Count} 个分片下载失败，已中止以免输出损坏文件：\n{detail}\n" +
                                "  可重新运行以续传，或加 --ignore-failed 强制合并。");

        _ui.Line($"  警告：{failures.Count} 个分片仍失败，按 --ignore-failed 继续合并");
        foreach (var failure in failures)
        {
            string path = Path.Combine(tmpDir, failure.Part.FileKey);
            if (!File.Exists(path)) File.WriteAllBytes(path, Array.Empty<byte>());
        }
    }

    private async Task<List<(Part Part, string Error)>> DownloadBatchAsync(
        List<Part> parts, string tmpDir, int parallel, Stats stats, Stopwatch phase, CancellationToken ct)
    {
        var failures = new List<(Part, string)>();

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_ui.IsInteractive ? 250 : 2000));
        using var reportCts = new CancellationTokenSource();
        Task reporter = ReportAsync(timer, stats, phase, reportCts.Token);

        try
        {
            await Parallel.ForEachAsync(
                parts,
                new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct },
                async (part, token) =>
                {
                    try
                    {
                        await FetchPartAsync(part, tmpDir, token).ConfigureAwait(false);
                        Interlocked.Increment(ref stats.Done);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (UserError)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        Interlocked.Increment(ref stats.Failed);
                        lock (failures) failures.Add((part, e.Message));
                    }
                }).ConfigureAwait(false);
        }
        finally
        {
            reportCts.Cancel();   // 先让上报循环退出，再释放 timer
            timer.Dispose();
            try { await reporter.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            _ui.ProgressEnd();
        }

        return failures;
    }

    private async Task ReportAsync(PeriodicTimer timer, Stats stats, Stopwatch phase, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                int done = Volatile.Read(ref stats.Done);
                int failed = Volatile.Read(ref stats.Failed);
                double elapsed = Math.Max(phase.Elapsed.TotalSeconds, 1e-6);
                long bytes = _fetcher.BytesRead;
                double speed = bytes / elapsed;
                double eta = done > 0 ? (stats.Total - done) * elapsed / done : 0;

                _ui.Report(new ProgressInfo(done, stats.Total, speed, eta, failed, bytes));
            }
        }
        catch (OperationCanceledException)
        {
            // 正常收尾
        }
    }

    private async Task FetchPartAsync(Part part, string tmpDir, CancellationToken ct)
    {
        string path = Path.Combine(tmpDir, part.FileKey);
        byte[] data = (await _fetcher.GetAsync(part.Url, part.Range, ct).ConfigureAwait(false)).Data;

        if (part.Key is { } key)
        {
            if (key.Method != "AES-128")
                throw new UserError($"不支持的加密方式 {key.Method}");

            byte[] keyBytes = await GetKeyAsync(key.Uri, ct).ConfigureAwait(false);
            byte[] iv = key.Iv ?? SequenceIv(part.Seq);
            data = AesCbc.Decrypt(data, keyBytes, iv);
        }

        if (data.Length == 0)
            throw new FetchException("分片内容为空", false);

        string tmp = path + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(tmp, data, ct).ConfigureAwait(false);
            File.Move(tmp, path, true);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    private async Task<byte[]> GetKeyAsync(string uri, CancellationToken ct)
    {
        await _keyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_keys.TryGetValue(uri, out byte[]? cached)) return cached;

            byte[] raw = (await _fetcher.GetAsync(uri, null, ct).ConfigureAwait(false)).Data;
            if (raw.Length < 16)
                throw new UserError($"密钥长度异常（{raw.Length} 字节），无法解密");

            byte[] key = raw[..16];
            _keys[uri] = key;
            return key;
        }
        finally
        {
            _keyGate.Release();
        }
    }

    private static byte[] SequenceIv(long sequence)
    {
        var iv = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(iv.AsSpan(8), sequence);
        return iv;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Stats
    {
        public int Done;
        public int Failed;
        public int Total;
    }
}
