namespace M3u8dl;

public static class Merger
{
    /// <summary>按顺序拼接分片；先写临时文件再改名，中断不会留下半成品。</summary>
    public static async Task<long> MergeAsync(
        IReadOnlyList<Part> parts, string tmpDir, string outPath, CancellationToken ct)
    {
        string tempPath = outPath + ".merging";
        long total = 0;

        try
        {
            await using (var dst = new FileStream(
                             tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            {
                foreach (var part in parts)
                {
                    string path = Path.Combine(tmpDir, part.FileKey);
                    if (!File.Exists(path))
                        throw new UserError($"缺少分片文件: {part.FileKey}");

                    await using var src = new FileStream(
                        path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
                    total += src.Length;
                    await src.CopyToAsync(dst, 1 << 20, ct).ConfigureAwait(false);
                }

                await dst.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(tempPath, outPath, true);
            return total;
        }
        catch
        {
            try { File.Delete(tempPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
