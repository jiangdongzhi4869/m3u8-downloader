using System.Drawing.Drawing2D;

namespace M3u8dl.Gui;

/// <summary>圆角卡片：白底、细边框，替代老式 GroupBox。</summary>
internal sealed class CardPanel : Panel
{
    public int Radius { get; set; } = 12;
    public Color BorderColor { get; set; } = Theme.Border;

    public CardPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Card;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using (var background = new SolidBrush(Parent?.BackColor ?? Theme.Canvas))
            g.FillRectangle(background, ClientRectangle);

        Rectangle rect = new(0, 0, Width - 1, Height - 1);
        using GraphicsPath path = RoundedRect(rect, Radius);
        using (var fill = new SolidBrush(BackColor))
            g.FillPath(fill, path);
        using var border = new Pen(BorderColor);
        g.DrawPath(border, path);
    }

    internal static GraphicsPath RoundedRect(Rectangle rect, int radius)
    {
        int diameter = Math.Max(2, radius * 2);
        var path = new GraphicsPath();

        if (rect.Width < diameter || rect.Height < diameter)
        {
            path.AddRectangle(rect);
            return path;
        }

        path.AddArc(rect.X, rect.Y, diameter, diameter, 180, 90);
        path.AddArc(rect.Right - diameter, rect.Y, diameter, diameter, 270, 90);
        path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(rect.X, rect.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}

/// <summary>圆角按钮：自绘背景与悬停 / 按下状态。</summary>
internal sealed class RoundedButton : Button
{
    public Color FillColor { get; set; } = Theme.Accent;
    public Color HoverColor { get; set; } = Theme.AccentHover;
    public Color PressedColor { get; set; } = Theme.AccentPressed;
    public Color TextColor { get; set; } = Color.White;
    public Color BorderColor { get; set; } = Color.Transparent;
    public int Radius { get; set; } = 8;

    private bool _hover;
    private bool _pressed;

    public RoundedButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        Cursor = Cursors.Hand;
        Font = Theme.Button;
        TextAlign = ContentAlignment.MiddleCenter;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // 全部在 OnPaint 里画
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using (var background = new SolidBrush(Parent?.BackColor ?? Theme.Canvas))
            g.FillRectangle(background, ClientRectangle);

        Color fill = !Enabled ? Theme.DisabledFill
            : _pressed && _hover ? PressedColor
            : _hover ? HoverColor
            : FillColor;
        Color textColor = Enabled ? TextColor : Theme.DisabledText;

        Rectangle rect = new(0, 0, Width - 1, Height - 1);
        using GraphicsPath path = CardPanel.RoundedRect(rect, Radius);
        using (var brush = new SolidBrush(fill))
            g.FillPath(brush, path);

        if (BorderColor != Color.Transparent)
        {
            using var border = new Pen(BorderColor);
            g.DrawPath(border, path);
        }

        TextRenderer.DrawText(g, Text, Font, ClientRectangle, textColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        _pressed = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs mevent)
    {
        if (mevent.Button == MouseButtons.Left) _pressed = true;
        Invalidate();
        base.OnMouseDown(mevent);
    }

    protected override void OnMouseUp(MouseEventArgs mevent)
    {
        _pressed = false;
        Invalidate();
        base.OnMouseUp(mevent);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        Invalidate();
        base.OnEnabledChanged(e);
    }
}

/// <summary>圆角输入框：把一个无边框 TextBox 放进自绘容器，统一边框与焦点态。</summary>
internal sealed class InputField : Panel
{
    public TextBox Inner { get; }
    public Color FillColor { get; set; } = Theme.Field;
    public int Radius { get; set; } = 8;

    private bool _focused;

    public InputField(TextBox inner, bool multiline = false)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Card;
        Cursor = Cursors.IBeam;

        Inner = inner;
        inner.BorderStyle = BorderStyle.None;
        inner.Font = Theme.Body;
        inner.ForeColor = Theme.Text;
        inner.BackColor = multiline ? Theme.LogBack : Theme.Field;
        inner.Multiline = multiline;
        if (multiline)
        {
            inner.ScrollBars = ScrollBars.Vertical;
            inner.AcceptsReturn = true;
        }

        Controls.Add(inner);

        inner.GotFocus += (_, _) => { _focused = true; Invalidate(); };
        inner.LostFocus += (_, _) => { _focused = false; Invalidate(); };
        Click += (_, _) => inner.Focus();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using (var background = new SolidBrush(Parent?.BackColor ?? Theme.Card))
            g.FillRectangle(background, ClientRectangle);

        Rectangle rect = new(0, 0, Width - 1, Height - 1);
        using GraphicsPath path = CardPanel.RoundedRect(rect, Radius);
        using (var fill = new SolidBrush(FillColor))
            g.FillPath(fill, path);

        using var border = new Pen(_focused ? Theme.Accent : Theme.BorderStrong);
        g.DrawPath(border, path);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);

        const int padX = 12;
        if (Inner.Multiline)
        {
            Inner.SetBounds(padX, 10, Math.Max(0, Width - padX * 2), Math.Max(0, Height - 20));
        }
        else
        {
            int height = Inner.PreferredHeight;
            Inner.SetBounds(padX, Math.Max(0, (Height - height) / 2), Math.Max(0, Width - padX * 2), height);
        }
    }

    protected override void OnGotFocus(EventArgs e)
    {
        Inner.Focus();
        base.OnGotFocus(e);
    }
}

/// <summary>自绘进度条：空态也有边界，不依赖系统视觉样式。</summary>
internal sealed class ProgressStrip : Control
{
    private int _value;

    [System.ComponentModel.DefaultValue(0)]
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(
        System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Value
    {
        get => _value;
        set
        {
            int v = Math.Clamp(value, 0, 100);
            if (v == _value) return;
            _value = v;
            Invalidate();
        }
    }

    public ProgressStrip()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Height = 10;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using (var background = new SolidBrush(Parent?.BackColor ?? Theme.Card))
            g.FillRectangle(background, ClientRectangle);

        int radius = Math.Max(3, Height / 2);
        using (GraphicsPath track = CardPanel.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), radius))
        using (var trackBrush = new SolidBrush(Theme.Track))
            g.FillPath(trackBrush, track);

        if (_value <= 0) return;

        int width = Math.Max(Height, (int)((Width - 1) * (_value / 100.0)));
        using GraphicsPath fill = CardPanel.RoundedRect(new Rectangle(0, 0, width, Height - 1), radius);
        using var accent = new SolidBrush(Theme.Accent);
        g.FillPath(accent, fill);
    }
}
