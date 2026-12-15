namespace M3u8dl;

/// <summary>
/// 一次下载任务的参数。Core 只认这个结构，不关心它来自命令行还是窗体控件。
/// </summary>
public sealed class JobOptions
{
    public string Url = "";
    public string? Output;
    public string Dir = "downloads";
    public int Concurrency = 8;
    public double Timeout = 20;
    public int Retries = 3;
    public string? Quality;
    public List<string> Headers { get; } = new();
    public string? Cookie;
    public string? Referer;
    public string? UserAgent;
    public string? Proxy;
    public string? BaseUrl;
    public bool Insecure;
    public double LimitMbps;
    public bool Info;
    public bool Live;
    public double LiveMax = 1800;
    public string Remux = "auto";
    public bool KeepTemp;
    public bool IgnoreFailed;
    public bool Debug;

    /// <summary>把明显不合理的参数收敛到可用范围；无法收敛的抛 UserError。</summary>
    public void Validate()
    {
        Concurrency = Math.Clamp(Concurrency, 1, 128);
        Retries = Math.Max(0, Retries);
        if (double.IsNaN(Timeout) || Timeout <= 0) Timeout = 20;
        if (double.IsNaN(LiveMax) || LiveMax <= 0) LiveMax = 1800;
        if (double.IsNaN(LimitMbps) || LimitMbps < 0) LimitMbps = 0;
        if (Remux is not ("auto" or "always" or "never"))
            throw new UserError("--remux 只能是 auto / always / never");
    }
}
