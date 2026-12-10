namespace M3u8dl;

/// <summary>一次进度采样，由控制台或窗体各自渲染。</summary>
public readonly record struct ProgressInfo(
    int Done, int Total, double SpeedBps, double EtaSeconds, int Failed, long Bytes)
{
    public int Percent => Total > 0 ? (int)Math.Round(Done * 100.0 / Total) : 0;
}

/// <summary>界面输出接口。Core 只通过它说话，不碰 Console / WinForms。</summary>
public interface IUiSink
{
    bool IsInteractive { get; }
    void Line(string text = "");
    void Report(ProgressInfo info);
    void ProgressEnd();
    void Error(string text);
}

/// <summary>控制台输出：所有写入串行化，避免进度行和普通输出交错。</summary>
public sealed class ConsoleSink : IUiSink
{
    private readonly object _gate = new();

    public bool IsInteractive => !Console.IsOutputRedirected;

    public void Line(string text = "")
    {
        lock (_gate)
        {
            if (IsInteractive) Console.Write('\r');
            Console.WriteLine(text);
        }
    }

    public void Report(ProgressInfo p)
    {
        string text = $"  [{p.Percent,3}%] {p.Done}/{p.Total} 片  {Util.HumanSize(p.Bytes)}  " +
                      $"{Util.HumanSize(p.SpeedBps)}/s  剩余 {Util.HumanTime(p.EtaSeconds)}" +
                      (p.Failed > 0 ? $"  失败 {p.Failed}" : "");
        lock (_gate)
        {
            if (!IsInteractive)
            {
                Console.WriteLine(text.Trim());
                return;
            }
            int width = 96;
            try
            {
                int w = Console.WindowWidth;
                if (w > 10) width = Math.Min(w - 1, 96);
            }
            catch
            {
                // 没有控制台尺寸信息时用默认宽度
            }
            Console.Write('\r' + text.PadRight(width));
            Console.Out.Flush();
        }
    }

    public void ProgressEnd()
    {
        if (!IsInteractive) return;
        lock (_gate) Console.Write('\n');
    }

    public void Error(string text)
    {
        lock (_gate) Console.Error.WriteLine(text);
    }
}

/// <summary>测试 / 静默场景用的空实现。</summary>
public sealed class NullSink : IUiSink
{
    public bool IsInteractive => false;
    public void Line(string text = "") { }
    public void Report(ProgressInfo info) { }
    public void ProgressEnd() { }
    public void Error(string text) { }
}
