using System.Drawing.Imaging;

namespace M3u8dl.Gui;

internal static class GuiProgram
{
    [STAThread]
    private static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // 开发辅助：--render <png> 离屏渲染界面截图
        if (args.Length >= 2 && args[0].Equals("--render", StringComparison.OrdinalIgnoreCase))
        {
            bool advanced = args.Skip(2).Any(a => a.Equals("--advanced", StringComparison.OrdinalIgnoreCase));
            bool active = args.Skip(2).Any(a => a.Equals("--active", StringComparison.OrdinalIgnoreCase));
            RenderPreview(args[1], advanced, active);
            return;
        }

        Application.Run(new MainForm());
    }

    private static void RenderPreview(string path, bool advanced, bool active)
    {
        using var form = new MainForm();
        // 先真正显示一次（挪到屏幕外），子控件才会创建句柄并被绘制
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-4000, -4000);
        form.ShowInTaskbar = false;
        form.Show();
        Application.DoEvents();
        form.ApplyPreviewState(advanced, active);
        form.PerformLayout();
        form.Refresh();
        Application.DoEvents();

        Control surface = form.RenderSurface;
        using var bitmap = new Bitmap(surface.Width, surface.Height);
        surface.DrawToBitmap(bitmap, new Rectangle(0, 0, bitmap.Width, bitmap.Height));
        bitmap.Save(path, ImageFormat.Png);
        form.Close();
    }
}

/// <summary>把核心层的输出转成窗体控件上的文字。</summary>
internal sealed class FormSink : IUiSink
{
    private readonly MainForm _form;

    public FormSink(MainForm form) => _form = form;

    public bool IsInteractive => true;

    public void Line(string text = "") => _form.AppendLog(text);

    public void Report(ProgressInfo info) => _form.UpdateProgress(info);

    public void ProgressEnd() { }

    public void Error(string text) => _form.AppendLog("错误: " + text);
}
