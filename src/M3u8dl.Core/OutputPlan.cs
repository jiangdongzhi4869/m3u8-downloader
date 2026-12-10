namespace M3u8dl;

/// <summary>下载产物的路径规划：最终文件、合并中间文件、续传目录、是否转封装。</summary>
public sealed class OutputPlan
{
    public required string FinalPath { get; init; }
    public required string MergePath { get; init; }
    public required string TempDir { get; init; }
    public required bool Remux { get; init; }
    public required string ContentExt { get; init; }
    public string? Notice { get; init; }
}

public static class OutputPlanner
{
    public static OutputPlan Create(
        JobOptions opt, Playlist media, string baseUrl,
        string? output, bool outputExplicit, bool hasFfmpeg)
    {
        string contentExt = Util.DetectExt(media.Parts);
        string? requested = string.IsNullOrWhiteSpace(output) ? opt.Output : output;

        // 只要用户给的路径已经带扩展名就尊重它，避免出现 xxx.mp4.mp4
        bool explicitExt = !string.IsNullOrWhiteSpace(requested) &&
                           Path.GetExtension(requested).Length > 0;

        string targetExt;
        string fullPath;

        if (!string.IsNullOrWhiteSpace(requested))
        {
            fullPath = Path.GetFullPath(requested);
            if (explicitExt)
            {
                targetExt = Path.GetExtension(fullPath).TrimStart('.').ToLowerInvariant();
            }
            else
            {
                targetExt = PickDefaultExt(contentExt, hasFfmpeg, opt.Remux);
                fullPath += "." + targetExt;
            }
        }
        else
        {
            targetExt = PickDefaultExt(contentExt, hasFfmpeg, opt.Remux);
            fullPath = Path.GetFullPath(Path.Combine(opt.Dir, Util.GuessName(baseUrl) + "." + targetExt));
        }

        if (targetExt.Length == 0)
        {
            targetExt = PickDefaultExt(contentExt, hasFfmpeg, opt.Remux);
            fullPath += "." + targetExt;
        }

        string dir = Path.GetDirectoryName(fullPath) ?? ".";
        string stem = Path.Combine(dir, Path.GetFileNameWithoutExtension(fullPath));

        bool targetIsMp4 = targetExt is "mp4" or "m4v" or "mkv";
        bool remux = contentExt == "ts" && hasFfmpeg && opt.Remux switch
        {
            "never" => false,
            "always" => true,
            _ => targetIsMp4,
        };

        string finalPath = fullPath;
        string? notice = null;

        if (contentExt == "mp4" && targetExt == "ts")
        {
            finalPath = stem + ".mp4";
            notice = "内容为 fMP4 分片，扩展名已改为 .mp4（TS 容器装不下）";
        }
        else if (remux && !targetIsMp4)
        {
            finalPath = stem + ".mp4";
            notice = $"--remux always：强制转封装为 .mp4（原目标 .{targetExt} 被替换）";
        }
        else if (!remux && targetIsMp4 && contentExt == "ts")
        {
            finalPath = stem + ".ts";
            notice = hasFfmpeg
                ? "已指定 --remux never，保留 TS 容器"
                : "未找到 ffmpeg.exe，保留 TS 容器（VLC / PotPlayer / MPV 可直接播放）";
        }

        string mergePath = remux ? stem + ".ts" : finalPath;
        string tempDir = stem + ".parts";

        return new OutputPlan
        {
            FinalPath = finalPath,
            MergePath = mergePath,
            TempDir = tempDir,
            Remux = remux,
            ContentExt = contentExt,
            Notice = notice,
        };
    }

    private static string PickDefaultExt(string contentExt, bool hasFfmpeg, string remux)
        => contentExt == "ts" && hasFfmpeg && remux != "never" ? "mp4" : contentExt;
}
