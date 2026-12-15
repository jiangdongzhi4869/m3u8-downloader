using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace M3u8dl;

public sealed record FetchResult(byte[] Data, string FinalUrl);

/// <summary>HTTP 抓取：连接池复用、自动解压、Cookie、重试、全局限速。</summary>
public sealed class Fetcher : IDisposable
{
    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

    private readonly HttpClient _http;
    private readonly CookieContainer _cookies = new();
    private readonly HashSet<string> _cookieHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _cookieLock = new();
    private string? _rawCookie;
    private readonly int _retries;
    private readonly TimeSpan _idleTimeout;
    private readonly RateLimiter? _limiter;
    private long _bytesRead;

    public Fetcher(JobOptions o)
    {
        _retries = Math.Max(0, o.Retries);
        _idleTimeout = TimeSpan.FromSeconds(Math.Max(1, o.Timeout));
        _limiter = o.LimitMbps > 0 ? new RateLimiter(o.LimitMbps * 1_000_000 / 8) : null;
        _rawCookie = string.IsNullOrWhiteSpace(o.Cookie) ? null : o.Cookie.Trim();

        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 6,
            UseCookies = true,
            CookieContainer = _cookies,
            ConnectTimeout = _idleTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = Math.Clamp(o.Concurrency * 2, 8, 256),
        };

        if (!string.IsNullOrWhiteSpace(o.Proxy))
        {
            string proxy = o.Proxy.Contains("://", StringComparison.Ordinal) ? o.Proxy : "http://" + o.Proxy;
            handler.Proxy = new WebProxy(proxy);
            handler.UseProxy = true;
        }

        if (o.Insecure)
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;

        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent", string.IsNullOrWhiteSpace(o.UserAgent) ? DefaultUserAgent : o.UserAgent);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");

        if (!string.IsNullOrWhiteSpace(o.Referer))
            _http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", o.Referer);

        foreach (string header in o.Headers)
            ApplyHeader(header);
    }

    public long BytesRead => Interlocked.Read(ref _bytesRead);

    public void Dispose() => _http.Dispose();

    public async Task<FetchResult> GetAsync(string url, ByteRange? range, CancellationToken ct)
    {
        return await FetchWithRetryAsync(url, range, ct).ConfigureAwait(false);
    }

    private void ApplyHeader(string header)
    {
        int idx = header.IndexOf(':');
        if (idx <= 0) return;
        string name = header[..idx].Trim();
        string value = header[(idx + 1)..].Trim();
        if (name.Length == 0) return;

        if (name.Equals("Host", StringComparison.OrdinalIgnoreCase)) return;
        if (name.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
        {
            _rawCookie ??= value.Length > 0 ? value : null;
            return;
        }

        // 与 --referer / --ua 等显式选项重复时不追加第二个同名头
        if (_http.DefaultRequestHeaders.Contains(name)) return;
        _http.DefaultRequestHeaders.TryAddWithoutValidation(name, value);
    }

    private async Task<FetchResult> FetchWithRetryAsync(string url, ByteRange? range, CancellationToken ct)
    {
        double delay = 0.5;

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await FetchOnceAsync(url, range, ct).ConfigureAwait(false);
            }
            catch (FetchException e) when (!e.Retryable || attempt >= _retries)
            {
                throw;
            }
            catch (FetchException)
            {
                // 可重试的 HTTP 错误，继续退避重试
            }
            catch (HttpRequestException e) when (attempt >= _retries)
            {
                throw new FetchException("网络错误: " + e.Message);
            }
            catch (HttpRequestException)
            {
                // 网络抖动，重试
            }
            catch (IOException e) when (attempt >= _retries)
            {
                throw new FetchException("网络错误: " + e.Message);
            }
            catch (IOException)
            {
                // 连接中断，重试
            }

            double wait = Math.Min(delay, 8) * (0.8 + Random.Shared.NextDouble() * 0.4);
            await Task.Delay(TimeSpan.FromSeconds(wait), ct).ConfigureAwait(false);
            delay *= 2;
        }
    }

    private async Task<FetchResult> FetchOnceAsync(string url, ByteRange? range, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (range is { } r) req.Headers.Range = new RangeHeaderValue(r.Start, r.End);
        ApplyUserCookie(req);

        HttpResponseMessage resp;
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(_idleTimeout);
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                              .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new FetchException($"连接超时（{_idleTimeout.TotalSeconds:0} 秒未收到响应头）");
        }

        // 响应头已到，停掉计时器；正文阶段改用「每块数据」的空闲超时
        headerCts.CancelAfter(Timeout.InfiniteTimeSpan);

        using (resp)
        {
            int status = (int)resp.StatusCode;
            if (status == 416)
                throw new FetchException("服务器返回 416，Range 请求无效", false);
            if (status < 200 || status >= 300)
                throw new FetchException($"HTTP {status}", IsRetryableStatus(status));

            if (range is { } r0 && (r0.Start > int.MaxValue || r0.End > int.MaxValue))
                throw new FetchException("Range 偏移超出支持范围", false);

            // 指定了 Range 时最多只需读到 End+1：服务器若忽略 Range 返回完整文件，
            // 也不会把整个文件读进内存。
            long readLimit = range is { } limit ? limit.End + 1 : long.MaxValue;

            var ms = new MemoryStream(range is { } hint ? (int)Math.Min(hint.Length, 1 << 24) : 1 << 16);
            var buffer = new byte[64 * 1024];

            await using (var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            {
                while (true)
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readCts.CancelAfter(_idleTimeout);

                    int n;
                    try
                    {
                        n = await body.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        throw new FetchException($"传输停滞：{_idleTimeout.TotalSeconds:0} 秒未收到数据");
                    }

                    if (n == 0) break;

                    ms.Write(buffer, 0, n);
                    Interlocked.Add(ref _bytesRead, n);

                    if (_limiter is not null)
                        await _limiter.WaitAsync(n, ct).ConfigureAwait(false);

                    if (ms.Length >= readLimit) break;
                }
            }

            byte[] data = ms.ToArray();

            // 服务器忽略了 Range，返回了完整内容：在本地切片
            if (range is { } rr && status == 200)
            {
                if (data.LongLength < rr.End + 1)
                    throw new FetchException("服务器忽略了 Range 请求，无法获取指定分片", false);
                data = data[(int)rr.Start..(int)(rr.End + 1)];
            }

            return new FetchResult(data, resp.RequestMessage?.RequestUri?.ToString() ?? url);
        }
    }

    private static bool IsRetryableStatus(int status)
        => status is 408 or 429 || status >= 500;

    private void ApplyUserCookie(HttpRequestMessage req)
    {
        string? raw = _rawCookie;
        if (raw is null || req.RequestUri is null) return;

        var uri = req.RequestUri;
        lock (_cookieLock)
        {
            if (!_cookieHosts.Add(uri.Host)) return;

            var baseUri = new Uri($"{uri.Scheme}://{uri.Authority}/");
            foreach (string piece in raw.Split(';'))
            {
                var kv = piece.Split('=', 2);
                if (kv.Length != 2) continue;
                try
                {
                    _cookies.Add(baseUri, new Cookie(kv[0].Trim(), kv[1].Trim()));
                }
                catch (CookieException)
                {
                    // 非法 Cookie 名 / 值直接忽略
                }
            }
        }
    }

    /// <summary>全局限速：按累计配额计算等待时间，等待是异步的，不阻塞线程。</summary>
    private sealed class RateLimiter
    {
        private readonly double _bytesPerSecond;
        private readonly object _gate = new();
        private double _nextFree;

        public RateLimiter(double bytesPerSecond)
        {
            _bytesPerSecond = Math.Max(1, bytesPerSecond);
        }

        public async Task WaitAsync(int bytes, CancellationToken ct)
        {
            double wait;
            lock (_gate)
            {
                double now = (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
                if (_nextFree < now) _nextFree = now;
                _nextFree += bytes / _bytesPerSecond;
                wait = _nextFree - now;
            }

            if (wait > 0)
                await Task.Delay(TimeSpan.FromSeconds(wait), ct).ConfigureAwait(false);
        }
    }
}
