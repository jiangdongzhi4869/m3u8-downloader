using System.Diagnostics;
using System.Text;

namespace M3u8dl;

public sealed record JobResult(string FinalPath, long Size, TimeSpan Elapsed, long DownloadedBytes);

/// <summary>
/// 一条完整的下载流水线：规划输出 → 续传校验 → 下载 → 合并 → 转封装 → 清理。
/// CLI 和 GUI 共用这一份，不再各自实现。
/// </summary>
public sealed class DownloadJob : IDisposable
{
    private readonly JobOptions _opt;
    private readonly IUiSink _ui;
    private readonly Fetcher _fetcher;
    private readonly bool _ownsFetcher;

    public DownloadJob(JobOptions opt, IUiSink ui, Fetcher? fetcher = null)
    {
        opt.Validate();
        _opt = opt;
        _ui = ui;
        _fetcher = fetcher ?? new Fetcher(opt);
        _ownsFetcher = fetcher is null;
    }

    public OutputPlan Plan(Playlist media, string baseUrl, string? output, bool outputExplicit)
        => OutputPlanner.Create(_opt, media, baseUrl, output, outputExplicit, Ffmpeg.Find() is not null);

    public void AnnouncePlan(OutputPlan plan)
    {
        _ui.Line($"  输出    : {plan.FinalPath}");
        if (plan.Notice is not null) _ui.Line("  " + plan.Notice);
    }

    /// <summary>建临时目录、校验续传指纹（含密钥内容）。列表或密钥变了就清空旧分片，避免拼出错误文件。</summary>
    public async Task PrepareResumeAsync(IReadOnlyList<Part> parts, OutputPlan plan, CancellationToken ct)
    {
        Directory.CreateDirectory(plan.TempDir);

        string metaPath = Path.Combine(plan.TempDir, "fingerprint.txt");
        string fingerprint = Fingerprint(parts) + await KeyFingerprintAsync(parts, ct).ConfigureAwait(false);

        if (File.Exists(metaPath))
        {
            string old = File.ReadAllText(metaPath, Encoding.UTF8).Trim();
            if (old.Length > 0 && old != fingerprint)
            {
                _ui.Line("  临时目录与当前列表不一致，清空后重新下载");
                foreach (string file in Directory.GetFiles(plan.TempDir))
                {
                    try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }

        File.WriteAllText(metaPath, fingerprint, new UTF8Encoding(false));
    }

    /// <summary>拉取所有密钥并计算内容指纹：即使密钥 URI/IV 不变、内容轮换也能发现。</summary>
    private async Task<string> KeyFingerprintAsync(IReadOnlyList<Part> parts, CancellationToken ct)
    {
        var uris = parts
            .Where(p => p.Key is not null)
            .Select(p => p.Key!.Uri)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(u => u, StringComparer.Ordinal)
            .ToList();

        if (uris.Count == 0) return "";

        var sb = new StringBuilder();
        foreach (string uri in uris)
        {
            byte[] raw = (await _fetcher.GetAsync(uri, null, ct).ConfigureAwait(false)).Data;
            byte[] key = raw.Length >= 16 ? raw[..16] : raw;
            sb.Append('\n').Append(uri).Append('|').Append(Util.Sha1Hex(Convert.ToHexString(key)));
        }
        return sb.ToString();
    }

    public Task DownloadPartsAsync(IReadOnlyList<Part> parts, string tmpDir, CancellationToken ct)
        => new Downloader(_opt, _fetcher, _ui).DownloadAsync(parts, tmpDir, ct);

    public async Task<JobResult> RunAsync(
        Playlist media, string baseUrl, string? output, bool outputExplicit, CancellationToken ct)
    {
        OutputPlan plan = Plan(media, baseUrl, output, outputExplicit);
        AnnouncePlan(plan);
        await PrepareResumeAsync(media.Parts, plan, ct).ConfigureAwait(false);

        var stopwatch = Stopwatch.StartNew();
        await DownloadPartsAsync(media.Parts, plan.TempDir, ct).ConfigureAwait(false);
        return await FinishAsync(plan, media.Parts, stopwatch, ct).ConfigureAwait(false);
    }

    public async Task<JobResult> FinishAsync(
        OutputPlan plan, IReadOnlyList<Part> parts, Stopwatch stopwatch, CancellationToken ct)
    {
        _ui.Line($"  正在合并 {parts.Count} 个分片…");
        long size = await Merger.MergeAsync(parts, plan.TempDir, plan.MergePath, ct).ConfigureAwait(false);
        if (size <= 0) throw new UserError("合并失败：输出文件为空");
        _ui.Line($"  合并完成: {plan.MergePath} ({Util.HumanSize(size)})");

        string finalPath = plan.MergePath;

        if (PesExtractor.LooksLikeWrappedPes(plan.MergePath))
        {
            _ui.Line("  检测到图片包裹的 PES 分片，改用拆包合成…");
            finalPath = await ConvertWrappedPesAsync(plan, ct).ConfigureAwait(false);
        }
        else if (plan.Remux)
        {
            _ui.Line("  正在调用 ffmpeg 无损转封装…");
            if (await Ffmpeg.RemuxAsync(plan.MergePath, plan.FinalPath, _ui, ct).ConfigureAwait(false))
            {
                if (!string.Equals(plan.MergePath, plan.FinalPath, StringComparison.OrdinalIgnoreCase))
                    TryDelete(plan.MergePath);
                finalPath = plan.FinalPath;
                _ui.Line($"  转封装完成: {finalPath}");
                await WarnIfUndecodableAsync(finalPath, ct).ConfigureAwait(false);
            }
            else
            {
                finalPath = plan.MergePath;
                _ui.Line($"  转封装失败，已保留 TS 文件: {finalPath}");
            }
        }

        if (_opt.KeepTemp)
            _ui.Line($"  临时分片保留在: {plan.TempDir}");
        else
            TryDeleteDirectory(plan.TempDir);

        double seconds = Math.Max(stopwatch.Elapsed.TotalSeconds, 1e-6);
        _ui.Line($"  用时 {Util.HumanTime(seconds)}，平均速度 {Util.HumanSize(_fetcher.BytesRead / seconds)}/s");
        _ui.Line("完成: " + finalPath);

        long finalSize = File.Exists(finalPath) ? new FileInfo(finalPath).Length : 0;
        return new JobResult(finalPath, finalSize, stopwatch.Elapsed, _fetcher.BytesRead);
    }

    /// <summary>图片头 + PES 的伪装分片：先拆出裸流，再交给 ffmpeg 合成 MP4。</summary>
    private async Task<string> ConvertWrappedPesAsync(OutputPlan plan, CancellationToken ct)
    {
        if (Ffmpeg.Find() is null)
            throw new UserError("该流是「图片 + PES」封装，需要 ffmpeg.exe 才能合成；" +
                                "请把 ffmpeg.exe 放到软件目录后重试。");

        string dir = Path.GetDirectoryName(plan.FinalPath) ?? ".";
        string name = Path.GetFileNameWithoutExtension(plan.FinalPath);
        while (name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        string target = Path.Combine(dir, name + ".mp4");

        string work = plan.MergePath + ".pes";
        Directory.CreateDirectory(work);
        string videoPath = Path.Combine(work, "video.h264");
        string audioPath = Path.Combine(work, "audio.aac");
        string tempOutput = target + ".tmp.mp4";

        try
        {
            PesExtractResult result = await PesExtractor.ExtractAsync(
                plan.MergePath, videoPath, audioPath, _ui, ct).ConfigureAwait(false);

            if (result.VideoBytes == 0)
                throw new UserError("没有从分片中拆出视频流，无法合成");

            _ui.Line($"  拆包完成: 视频 {Util.HumanSize(result.VideoBytes)}，" +
                     $"音频 {Util.HumanSize(result.AudioBytes)}，{result.FrameRate:0.###} fps");
            _ui.Line("  正在调用 ffmpeg 合成 MP4…");

            if (!await Ffmpeg.MuxPesAsync(videoPath, audioPath, tempOutput, result.FrameRate, _ui, ct)
                    .ConfigureAwait(false))
            {
                throw new UserError("拆包成功但合成 MP4 失败，已保留合并文件: " + plan.MergePath);
            }

            await WarnIfUndecodableAsync(tempOutput, ct).ConfigureAwait(false);

            File.Move(tempOutput, target, true);
            TryDelete(plan.MergePath);
            _ui.Line($"  合成完成: {target}");
            return target;
        }
        catch
        {
            TryDelete(tempOutput);
            throw;
        }
        finally
        {
            TryDeleteDirectory(work);
        }
    }

    private async Task WarnIfUndecodableAsync(string path, CancellationToken ct)
    {
        var (ok, errors) = await Ffmpeg.ValidateMediaAsync(path, ct).ConfigureAwait(false);
        if (ok) return;

        _ui.Line($"  警告: 音视频轨解码异常（前 20 秒 {errors} 处错误）。");
        _ui.Line("        数据可能被加密或混淆，文件能生成但很可能无法正常播放。");
    }

    public void Dispose()
    {
        if (_ownsFetcher) _fetcher.Dispose();
    }

    private static string Fingerprint(IReadOnlyList<Part> parts)
        => Util.Sha1Hex(string.Join("\n", parts.Select(p =>
        {
            string key = p.Key is { } k
                ? $"{k.Method}:{k.Uri}:{(k.Iv is { } iv ? Convert.ToHexString(iv) : "")}"
                : "";
            return $"{p.FileKey}|{p.Url}|{(p.Range is { } r ? r.ToString() : "")}|{key}";
        })));

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try { Directory.Delete(dir, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
