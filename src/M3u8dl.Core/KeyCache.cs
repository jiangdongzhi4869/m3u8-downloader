namespace M3u8dl;

/// <summary>
/// 下载任务内共享的 AES-128 密钥缓存：指纹预取与分片解密共用同一份密钥，
/// 同一 URI 一次运行只拉取一次；只缓存长度合法的密钥。
/// </summary>
public sealed class KeyCache
{
    private readonly Fetcher _fetcher;
    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public KeyCache(Fetcher fetcher) => _fetcher = fetcher;

    public async Task<byte[]> GetAsync(string uri, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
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
            _gate.Release();
        }
    }
}
