using System.Security.Cryptography;

namespace M3u8dl;

public static class AesCbc
{
    /// <summary>AES-128-CBC 解密，按 HLS 规范去掉 PKCS#7 填充。</summary>
    public static byte[] Decrypt(byte[] data, byte[] key, byte[] iv)
    {
        if (key.Length != 16)
            throw new UserError($"AES-128 密钥长度应为 16 字节，实际为 {key.Length} 字节");
        if (data.Length == 0)
            throw new FetchException("加密分片内容为空", false);
        if (data.Length % 16 != 0)
            throw new FetchException($"加密分片长度异常（{data.Length} 字节，不是 16 的倍数）", false);

        byte[] fixedIv = NormalizeIv(iv);

        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = fixedIv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        using var dec = aes.CreateDecryptor();
        byte[] plain = dec.TransformFinalBlock(data, 0, data.Length);
        return Unpad(plain);
    }

    private static byte[] NormalizeIv(byte[] iv)
    {
        if (iv.Length == 16) return iv;
        if (iv.Length > 16)
            throw new UserError($"AES IV 长度异常（{iv.Length} 字节）");

        var padded = new byte[16];
        Buffer.BlockCopy(iv, 0, padded, 16 - iv.Length, iv.Length);
        return padded;
    }

    private static byte[] Unpad(byte[] data)
    {
        int n = data[^1];
        if (n < 1 || n > 16 || n > data.Length)
            throw new UserError("解密失败：PKCS#7 填充无效（密钥或 IV 可能不正确）");
        for (int i = data.Length - n; i < data.Length; i++)
        {
            if (data[i] != n)
                throw new UserError("解密失败：PKCS#7 填充无效（密钥或 IV 可能不正确）");
        }
        return data[..^n];
    }
}
