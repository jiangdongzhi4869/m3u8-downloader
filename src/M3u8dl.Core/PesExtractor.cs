namespace M3u8dl;

public sealed record PesExtractResult(
    long VideoBytes, long AudioBytes, int VideoPackets, int AudioPackets, double FrameRate);

/// <summary>
/// 处理「图片头 + MPEG-PES」这种伪装分片：剥离图片头，把 H.264（0xE0）和 AAC（0xC0）
/// 的 PES 负载分别拼成裸流，供 ffmpeg 合成 MP4。
/// </summary>
public static class PesExtractor
{
    private static readonly byte[] StartCode = { 0x00, 0x00, 0x01 };
    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    public static bool LooksLikeWrappedPes(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            int length = (int)Math.Min(fs.Length, 64 * 1024);
            var buffer = new byte[length];
            int read = 0;
            while (read < length)
            {
                int n = fs.Read(buffer, read, length - read);
                if (n <= 0) break;
                read += n;
            }
            if (read < 9) return false;

            bool image = read >= PngSignature.Length &&
                         buffer.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature) ||
                         (buffer[0] == 0xFF && buffer[1] == 0xD8 && buffer[2] == 0xFF);
            if (!image) return false;

            return FindPes(buffer, 0, read) >= 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public static async Task<PesExtractResult> ExtractAsync(
        string inputPath, string videoPath, string audioPath, IUiSink ui, CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(videoPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        await using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        await using var video = new FileStream(videoPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        await using var audio = new FileStream(audioPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);

        var scanner = new Window(input);
        var videoPts = new List<long>(512);
        long videoBytes = 0, audioBytes = 0;
        int videoPackets = 0, audioPackets = 0;
        long total = Math.Max(1, input.Length);
        int lastPercent = -1;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!scanner.Ensure(11)) break;

            ReadOnlySpan<byte> span = scanner.Available;
            int index = FindPes(span, 0, span.Length);
            if (index < 0)
            {
                int skip = Math.Max(0, span.Length - 2);
                if (skip == 0)
                {
                    if (!scanner.Ensure(span.Length + 1)) break;
                    continue;
                }
                scanner.Advance(skip);
                continue;
            }

            if (index > 0) scanner.Advance(index);
            if (!scanner.Ensure(11)) break;
            span = scanner.Available;

            byte streamId = span[3];
            int packetLength = (span[4] << 8) | span[5];
            byte flags = span[6];

            // MPEG-2 风格带扩展头；MPEG-1 风格头后直接是 5/10 字节 PTS/DTS
            bool mpeg2 = (flags & 0xC0) == 0x80;
            int headerLength;
            int ptsOffset;
            bool hasPts;
            if (mpeg2)
            {
                int headerDataLength = span[8];
                headerLength = 9 + headerDataLength;
                ptsOffset = 9;
                hasPts = (span[7] & 0x80) != 0 && headerDataLength >= 5;
            }
            else
            {
                headerLength = 6 + ((flags & 0xF0) == 0x20 ? 5 : 10);
                ptsOffset = 6;
                hasPts = true;
            }

            if (!scanner.Ensure(headerLength)) break;
            span = scanner.Available;

            if (hasPts && IsVideoId(streamId) && videoPts.Count < 512)
                videoPts.Add(ReadPts(span.Slice(ptsOffset, 5)));

            bool isVideo = IsVideoId(streamId);
            Stream target = isVideo ? video : audio;

            if (packetLength > 0)
            {
                int payloadLength = packetLength - (headerLength - 6);
                scanner.Advance(headerLength);
                CopyExact(target, scanner, payloadLength, ct);

                if (isVideo) { videoBytes += payloadLength; videoPackets++; }
                else { audioBytes += payloadLength; audioPackets++; }
            }
            else
            {
                scanner.Advance(headerLength);
                long copied = CopyUntilNextPes(scanner, target, ct);

                if (isVideo) { videoBytes += copied; videoPackets++; }
                else { audioBytes += copied; audioPackets++; }
            }

            int percent = (int)(scanner.AbsPos * 100 / total);
            if (percent >= lastPercent + 10 && percent < 100)
            {
                lastPercent = percent;
                ui.Line($"  拆包 {percent}%…");
            }
        }

        video.Flush();
        audio.Flush();

        return new PesExtractResult(
            videoBytes, audioBytes, videoPackets, audioPackets, EstimateFrameRate(videoPts));
    }

    private static long CopyUntilNextPes(Window window, Stream destination, CancellationToken ct)
    {
        long copied = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (!window.Ensure(9))
            {
                ReadOnlySpan<byte> rest = window.Available;
                destination.Write(rest);
                copied += rest.Length;
                window.Advance(rest.Length);
                return copied;
            }

            ReadOnlySpan<byte> span = window.Available;
            int next = FindPes(span, 0, span.Length);
            int png = FindPngBoundary(span);

            // 分段之间夹着下一段的 PNG 头：在这里截断负载，跳过图片头再继续
            if (png >= 0 && (next < 0 || png < next))
            {
                if (png > 0)
                {
                    destination.Write(span[..png]);
                    copied += png;
                    window.Advance(png);
                }
                SkipUntilNextPes(window, ct);
                return copied;
            }

            if (next >= 0)
            {
                if (next > 0)
                {
                    destination.Write(span[..next]);
                    copied += next;
                    window.Advance(next);
                }
                return copied;
            }

            int copy = span.Length - 2;
            if (copy <= 0)
            {
                if (!window.Ensure(span.Length + 1))
                {
                    destination.Write(span);
                    copied += span.Length;
                    window.Advance(span.Length);
                    return copied;
                }
                continue;
            }

            destination.Write(span[..copy]);
            copied += copy;
            window.Advance(copy);
        }
    }

    private static void SkipUntilNextPes(Window window, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (!window.Ensure(9))
            {
                window.Advance(window.Available.Length);
                return;
            }

            ReadOnlySpan<byte> span = window.Available;
            int next = FindPes(span, 0, span.Length);
            if (next >= 0)
            {
                window.Advance(next);
                return;
            }

            int skip = Math.Max(0, span.Length - 2);
            if (skip == 0)
            {
                if (!window.Ensure(span.Length + 1))
                {
                    window.Advance(span.Length);
                    return;
                }
                continue;
            }

            window.Advance(skip);
        }
    }

    private static int FindPngBoundary(ReadOnlySpan<byte> span)
    {
        int i = 0;
        while (i + 8 <= span.Length)
        {
            int offset = span[i..].IndexOf(PngSignature);
            if (offset < 0) return -1;

            int m = i + offset;
            if (m + 16 <= span.Length)
            {
                if (span[m + 12] == (byte)'I' && span[m + 13] == (byte)'H' &&
                    span[m + 14] == (byte)'D' && span[m + 15] == (byte)'R')
                    return m;
            }
            else
            {
                return m;
            }

            i = m + 8;
        }
        return -1;
    }

    private static void CopyExact(Stream destination, Window window, int count, CancellationToken ct)
    {
        while (count > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (!window.Ensure(1)) throw new UserError("PES 数据意外结束");

            ReadOnlySpan<byte> span = window.Available;
            int take = Math.Min(count, span.Length);
            destination.Write(span[..take]);
            window.Advance(take);
            count -= take;
        }
    }

    private static int FindPes(ReadOnlySpan<byte> data, int start, int end)
    {
        int i = start;
        while (i + 9 <= end)
        {
            int offset = data[i..end].IndexOf(StartCode);
            if (offset < 0) return -1;

            int j = i + offset;
            if (j + 9 > end) return -1;

            byte streamId = data[j + 3];
            int packetLength = (data[j + 4] << 8) | data[j + 5];
            byte flags = data[j + 6];

            if (IsVideoId(streamId) || IsAudioId(streamId))
            {
                bool mpeg2 = (flags & 0xC0) == 0x80;
                bool mpeg1 = (flags & 0xF0) == 0x20 || (flags & 0xF0) == 0x30;
                if (mpeg2 || mpeg1)
                {
                    int headerLength = mpeg2
                        ? 9 + data[j + 8]
                        : 6 + ((flags & 0xF0) == 0x20 ? 5 : 10);

                    if (packetLength == 0 || packetLength >= headerLength - 6)
                    {
                        return j;
                    }
                }
            }

            i = j + 3;
        }

        return -1;
    }

    private static bool IsVideoId(byte streamId) => streamId is >= 0xE0 and <= 0xEF;

    private static bool IsAudioId(byte streamId) => streamId is >= 0xC0 and <= 0xDF;

    private static long ReadPts(ReadOnlySpan<byte> b)
        => (((long)(b[0] >> 1) & 0x07) << 30) |
           ((long)b[1] << 22) |
           (((long)(b[2] >> 1) & 0x7F) << 15) |
           ((long)b[3] << 7) |
           ((long)b[4] >> 1);

    private static double EstimateFrameRate(List<long> pts)
    {
        if (pts.Count < 2) return 25;

        var unique = pts.Distinct().OrderBy(v => v).ToList();
        var counts = new Dictionary<long, int>();
        for (int i = 1; i < unique.Count; i++)
        {
            long delta = unique[i] - unique[i - 1];
            if (delta <= 0 || delta > 90000) continue;
            counts[delta] = counts.GetValueOrDefault(delta) + 1;
        }

        if (counts.Count == 0) return 25;

        long best = counts.OrderByDescending(kv => kv.Value).First().Key;
        double fps = 90000.0 / best;

        double[] common = { 23.976, 24, 25, 29.97, 30, 48, 50, 59.94, 60 };
        foreach (double c in common)
        {
            if (Math.Abs(fps - c) < 0.05) return c;
        }
        return Math.Round(fps, 3);
    }

    /// <summary>滑动窗口读取器：避免把 2.5 GB 合并文件整个读进内存。</summary>
    private sealed class Window
    {
        private readonly FileStream _stream;
        private byte[] _buffer = new byte[4 << 20];
        private int _pos;
        private int _len;

        public Window(FileStream stream) => _stream = stream;

        public long AbsPos { get; private set; }

        public ReadOnlySpan<byte> Available => _buffer.AsSpan(_pos, _len - _pos);

        public bool Ensure(int count)
        {
            if (_len - _pos >= count) return true;

            int remaining = _len - _pos;
            if (_pos > 0)
            {
                Buffer.BlockCopy(_buffer, _pos, _buffer, 0, remaining);
                _pos = 0;
                _len = remaining;
            }

            if (count > _buffer.Length)
                Array.Resize(ref _buffer, Math.Max(count, _buffer.Length * 2));

            while (_len < count)
            {
                int read = _stream.Read(_buffer, _len, _buffer.Length - _len);
                if (read <= 0) return false;
                _len += read;
            }

            return true;
        }

        public void Advance(int count)
        {
            _pos += count;
            AbsPos += count;
            if (_pos == _len)
            {
                _pos = 0;
                _len = 0;
            }
        }
    }
}
