namespace M3u8dl.Gui;

/// <summary>界面配色与字体，集中一处，避免各控件各写一套颜色。</summary>
internal static class Theme
{
    public static readonly Color Canvas = Color.FromArgb(243, 245, 249);
    public static readonly Color Card = Color.White;
    public static readonly Color Field = Color.White;
    public static readonly Color LogBack = Color.FromArgb(250, 251, 253);

    public static readonly Color Border = Color.FromArgb(228, 232, 239);
    public static readonly Color BorderStrong = Color.FromArgb(210, 217, 227);

    public static readonly Color Text = Color.FromArgb(30, 35, 46);
    public static readonly Color Muted = Color.FromArgb(106, 113, 128);

    public static readonly Color Accent = Color.FromArgb(37, 99, 235);
    public static readonly Color AccentHover = Color.FromArgb(29, 78, 216);
    public static readonly Color AccentPressed = Color.FromArgb(30, 64, 175);

    public static readonly Color Track = Color.FromArgb(233, 238, 246);
    public static readonly Color DisabledFill = Color.FromArgb(229, 233, 240);
    public static readonly Color DisabledText = Color.FromArgb(156, 163, 175);

    public static readonly Font Body = new("Microsoft YaHei UI", 10F);
    public static readonly Font BodySmall = new("Microsoft YaHei UI", 9F);
    public static readonly Font BodyBold = new("Microsoft YaHei UI", 9.5F, FontStyle.Bold);
    public static readonly Font Title = new("Microsoft YaHei UI", 18F, FontStyle.Bold);
    public static readonly Font Percent = new("Microsoft YaHei UI", 20F, FontStyle.Bold);
    public static readonly Font Button = new("Microsoft YaHei UI", 10F, FontStyle.Bold);
    public static readonly Font Mono = new("Consolas", 9F);
}
