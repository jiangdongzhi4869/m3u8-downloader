using System.Diagnostics;
using System.Globalization;

namespace M3u8dl;

public static class Ffmpeg
{
    /// <summary>
    /// 查找 ffmpeg.exe：优先软件目录（便携、更新时直接替换），其次 PATH。
    /// </summary>
    public static string? Find()
    {
        string local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(local)) return local;
        return Util.FindOnPath("ffmpeg.exe");
    }

    /// <summary>无损转封装 TS → MP4。失败返回 false，不抛异常（调用方保留 TS 即可）。</summary>
    public static async Task<bool> RemuxAsync(
        string tsPath, string mp4Path, IUiSink ui, CancellationToken ct)
    {
        string? ffmpeg = Find();
        if (ffmpeg is null) return false;

        string[][] attempts =
        {
            new[]
            {
                "-hide_banner", "-loglevel", "error", "-y", "-i", tsPath,
                "-c", "copy", "-bsf:a", "aac_adtstoasc", "-movflags", "+faststart", mp4Path,
            },
            new[]
            {
                "-hide_banner", "-loglevel", "error", "-y", "-i", tsPath, "-c", "copy", mp4Path,
            },
        };

        foreach (string[] args in attempts)
        {
            var (exitCode, error) = await RunAsync(ffmpeg, args, ct).ConfigureAwait(false);

            if (exitCode == 0 && File.Exists(mp4Path) && new FileInfo(mp4Path).Length > 0)
                return true;

            string lastLine = error.Trim().Split('\n').LastOrDefault()?.Trim() ?? "";
            if (lastLine.Length > 0)
                ui.Line("  ffmpeg: " + Util.Truncate(lastLine, 160));
        }

        DeleteIfEmpty(mp4Path);
        return false;
    }

    /// <summary>把拆出来的裸 H.264 / AAC 流合成为 MP4。</summary>
    public static async Task<bool> MuxPesAsync(
        string videoPath, string audioPath, string outputPath,
        double frameRate, IUiSink ui, CancellationToken ct)
    {
        string? ffmpeg = Find();
        if (ffmpeg is null) return false;

        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-framerate", frameRate.ToString("0.###", CultureInfo.InvariantCulture),
            "-f", "h264", "-i", videoPath,
        };

        bool hasAudio = File.Exists(audioPath) && new FileInfo(audioPath).Length > 0;
        if (hasAudio)
        {
            args.AddRange(new[]
            {
                "-f", "aac", "-i", audioPath,
                "-c", "copy", "-bsf:a", "aac_adtstoasc",
            });
        }
        else
        {
            args.AddRange(new[] { "-c", "copy" });
        }

        args.AddRange(new[] { "-movflags", "+faststart", outputPath });

        var (exitCode, error) = await RunAsync(ffmpeg, args, ct).ConfigureAwait(false);

        if (exitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
            return true;

        string lastLine = error.Trim().Split('\n').LastOrDefault()?.Trim() ?? "";
        if (lastLine.Length > 0)
            ui.Line("  ffmpeg: " + Util.Truncate(lastLine, 160));

        DeleteIfEmpty(outputPath);
        return false;
    }

    /// <summary>解码前 20 秒做健康检查，发现「mux 成功但音视频数据不可用」（加密 / 混淆）的情况。</summary>
    public static async Task<(bool Ok, int Errors)> ValidateMediaAsync(string path, CancellationToken ct)
    {
        string? ffmpeg = Find();
        if (ffmpeg is null) return (true, 0);

        var args = new[]
        {
            "-hide_banner", "-v", "error", "-i", path,
            "-t", "20", "-f", "null", "-",
        };

        var (exitCode, error) = await RunAsync(ffmpeg, args, ct).ConfigureAwait(false);
        int errors = error.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        return (exitCode == 0 && errors <= 10, errors);
    }

    private static async Task<(int ExitCode, string Error)> RunAsync(
        string ffmpeg, IEnumerable<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string arg in args) psi.ArgumentList.Add(arg);

        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (-1, e.Message);
        }

        if (proc is null) return (-1, "ffmpeg 启动失败");

        using (proc)
        {
            Task<string> stdout = proc.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderr = proc.StandardError.ReadToEndAsync(ct);

            try
            {
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw;
            }

            string error = await stderr.ConfigureAwait(false);
            await stdout.ConfigureAwait(false);
            return (proc.ExitCode, error);
        }
    }

    private static void DeleteIfEmpty(string path)
    {
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length == 0)
                File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
