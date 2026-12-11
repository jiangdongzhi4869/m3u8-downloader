using System.Diagnostics;
using System.Reflection;

namespace M3u8dl.Gui;

public class MainForm : Form
{
    private readonly TextBox _url = new();
    private readonly InputField _urlField;
    private readonly RoundedButton _parse = new();

    private readonly ComboBox _quality = new();
    private readonly Label _info = new();

    private readonly TextBox _output = new();
    private readonly InputField _outputField;
    private readonly RoundedButton _browse = new();

    private readonly TextBox _referer = new();
    private readonly TextBox _cookie = new();
    private readonly InputField _refererField;
    private readonly InputField _cookieField;
    private readonly NumericUpDown _conc = new();
    private readonly Panel _advancedPanel = new();
    private readonly LinkLabel _advancedToggle = new();

    private readonly CardPanel _settingsCard = new();
    private readonly CardPanel _progressCard = new();
    private readonly CardPanel _logCard = new();
    private readonly Panel _footer = new();

    private readonly ProgressStrip _bar = new();
    private readonly Label _percent = new();
    private readonly Label _status = new();
    private readonly Label _detail = new();

    private readonly TextBox _log = new();
    private readonly InputField _logField;

    private readonly RoundedButton _start = new();
    private readonly RoundedButton _cancel = new();

    private readonly Panel _content = new();

    private Playlist? _media;
    private List<Variant>? _variants;
    private string _baseUrl = "";
    private CancellationTokenSource? _cts;
    private bool _busy;
    private bool _autoOutput = true;
    private bool _settingOutput;

    public MainForm()
    {
        Text = "m3u8 下载器";
        ClientSize = new Size(900, 760);
        MinimumSize = new Size(820, 700);
        StartPosition = FormStartPosition.CenterScreen;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        AllowDrop = true;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        DoubleBuffered = true;

        _urlField = new InputField(_url);
        _outputField = new InputField(_output);
        _refererField = new InputField(_referer);
        _cookieField = new InputField(_cookie);
        _logField = new InputField(_log, multiline: true);
        _logField.FillColor = Theme.LogBack;

        _content.Dock = DockStyle.Fill;
        _content.BackColor = Theme.Canvas;
        Controls.Add(_content);

        try { Directory.CreateDirectory(DefaultDownloadDir()); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        BuildLayout();
        WireEvents();
        ApplyAppIcon();

        Shown += (_, _) => AppendLog("粘贴 m3u8 地址后点“解析”，或把链接直接拖进窗口。");
    }

    /// <summary>离屏截图的渲染目标（整个客户区）。</summary>
    internal Control RenderSurface => _content;

    /// <summary>仅用于离屏预览：填入一组示例值，检查各状态的排版。</summary>
    internal void ApplyPreviewState(bool advanced, bool active)
    {
        if (advanced) SetAdvancedVisible(true);
        if (!active) return;

        _url.Text = "https://example.com/videos/demo/master.m3u8";
        _quality.Items.Clear();
        _quality.Items.Add("1280x720  ·  2.50 Mbps");
        _quality.SelectedIndex = 0;
        _quality.Enabled = true;
        _info.Text = "320 个分片 · 约 45:00 · AES-128 加密";
        _output.Text = Path.Combine(AppContext.BaseDirectory, "demo.mp4");
        _percent.Text = "45%";
        _status.Text = "144/320 片 · 已下载 86.4 MB";
        _detail.Text = "3.2 MB/s · 剩余 02:10";
        _bar.Value = 45;
        _start.Enabled = true;
        _log.Clear();
        _log.Text = "分片 320 个，总时长 00:45:00，AES-128 加密。" + Environment.NewLine +
                    "已选择: 1280x720（2.50 Mbps）" + Environment.NewLine +
                    "开始下载 320 个分片（并发 8）";
    }

    // ------------------------------------------------------------------ 布局
    private void BuildLayout()
    {
        // 标题区
        var logo = new PictureBox
        {
            Location = new Point(24, 16),
            Size = new Size(44, 44),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Theme.Canvas,
            Image = LoadLogoBitmap(),
        };
        _content.Controls.Add(logo);

        var title = new Label
        {
            Text = "m3u8 下载器",
            Font = Theme.Title,
            ForeColor = Theme.Text,
            AutoSize = true,
            Location = new Point(82, 18),
        };
        var subtitle = new Label
        {
            Text = "粘贴播放列表链接，选择清晰度后开始下载",
            Font = Theme.BodySmall,
            ForeColor = Theme.Muted,
            AutoSize = true,
            Location = new Point(84, 58),
        };
        var version = new Label
        {
            Text = "2.0",
            Font = Theme.BodySmall,
            ForeColor = Theme.Muted,
            AutoSize = false,
            Size = new Size(60, 20),
            TextAlign = ContentAlignment.MiddleRight,
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
        };
        version.Location = new Point(ClientSize.Width - 24 - 60, 26);
        _content.Controls.Add(title);
        _content.Controls.Add(subtitle);
        _content.Controls.Add(version);

        // 链接卡片
        var urlCard = new CardPanel
        {
            Location = new Point(24, 96),
            Size = new Size(ClientSize.Width - 48, 96),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        };
        urlCard.Controls.Add(Caption("m3u8 链接", 16, 14));

        _urlField.Location = new Point(16, 36);
        _urlField.Size = new Size(urlCard.Width - 16 - 8 - 88 - 16, 40);
        _urlField.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _url.PlaceholderText = "https://example.com/master.m3u8";
        urlCard.Controls.Add(_urlField);

        _parse.Text = "解析";
        StylePrimary(_parse, 88, 40);
        _parse.Location = new Point(urlCard.Width - 16 - 88, 36);
        _parse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        urlCard.Controls.Add(_parse);
        _content.Controls.Add(urlCard);

        // 设置卡片
        _settingsCard.Location = new Point(24, 204);
        _settingsCard.Size = new Size(urlCard.Width, 188);
        _settingsCard.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

        _settingsCard.Controls.Add(Caption("清晰度", 16, 25));
        _quality.Location = new Point(88, 18);
        _quality.Size = new Size(220, 32);
        _quality.DropDownStyle = ComboBoxStyle.DropDownList;
        _quality.FlatStyle = FlatStyle.Flat;
        _quality.Font = Theme.Body;
        _quality.BackColor = Theme.Field;
        _quality.ForeColor = Theme.Text;
        _quality.Enabled = false;
        _settingsCard.Controls.Add(_quality);

        _info.Location = new Point(324, 18);
        _info.Size = new Size(_settingsCard.Width - 324 - 16, 32);
        _info.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _info.TextAlign = ContentAlignment.MiddleLeft;
        _info.AutoEllipsis = true;
        _info.Font = Theme.BodySmall;
        _info.ForeColor = Theme.Muted;
        _info.Text = "尚未解析";
        _settingsCard.Controls.Add(_info);

        _settingsCard.Controls.Add(Caption("保存到", 16, 75));
        _outputField.Location = new Point(88, 64);
        _outputField.Size = new Size(_settingsCard.Width - 88 - 16 - 8 - 88 - 16, 40);
        _outputField.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _output.PlaceholderText = "选择保存位置";
        _settingsCard.Controls.Add(_outputField);

        _browse.Text = "浏览…";
        StyleSecondary(_browse, 88, 40);
        _browse.Location = new Point(_settingsCard.Width - 16 - 88, 64);
        _browse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _settingsCard.Controls.Add(_browse);

        _settingsCard.Controls.Add(Caption("并发", 16, 121));
        _conc.Location = new Point(88, 112);
        _conc.Size = new Size(80, 30);
        _conc.Minimum = 1;
        _conc.Maximum = 128;
        _conc.Value = 8;
        _conc.Font = Theme.Body;
        _conc.BackColor = Theme.Field;
        _conc.ForeColor = Theme.Text;
        _settingsCard.Controls.Add(_conc);

        var concHint = new Label
        {
            Text = "默认 8，最高 128",
            Font = Theme.BodySmall,
            ForeColor = Theme.Muted,
            AutoSize = true,
            Location = new Point(180, 118),
        };
        _settingsCard.Controls.Add(concHint);

        _advancedToggle.Text = "▸ 高级选项（Referer / Cookie）";
        _advancedToggle.Location = new Point(16, 156);
        _advancedToggle.AutoSize = true;
        _advancedToggle.Font = Theme.BodySmall;
        _advancedToggle.LinkColor = Theme.Muted;
        _advancedToggle.ActiveLinkColor = Theme.Accent;
        _advancedToggle.VisitedLinkColor = Theme.Muted;
        _advancedToggle.LinkBehavior = LinkBehavior.HoverUnderline;
        _settingsCard.Controls.Add(_advancedToggle);

        _advancedPanel.Location = new Point(16, 186);
        _advancedPanel.Size = new Size(_settingsCard.Width - 32, 84);
        _advancedPanel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _advancedPanel.BackColor = Theme.Card;
        _advancedPanel.Visible = false;

        _advancedPanel.Controls.Add(Caption("Referer", 0, 8));
        _refererField.Location = new Point(72, 0);
        _refererField.Size = new Size(_advancedPanel.Width - 72, 34);
        _refererField.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _referer.PlaceholderText = "https://example.com/";
        _advancedPanel.Controls.Add(_refererField);

        _advancedPanel.Controls.Add(Caption("Cookie", 0, 52));
        _cookieField.Location = new Point(72, 44);
        _cookieField.Size = new Size(_advancedPanel.Width - 72, 34);
        _cookieField.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _cookie.PlaceholderText = "sid=xxxx; token=yyyy";
        _advancedPanel.Controls.Add(_cookieField);

        _settingsCard.Controls.Add(_advancedPanel);
        _content.Controls.Add(_settingsCard);

        // 进度卡片
        _progressCard.Location = new Point(24, 400);
        _progressCard.Size = new Size(urlCard.Width, 112);
        _progressCard.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

        var progressTop = new TableLayoutPanel
        {
            Location = new Point(16, 8),
            Size = new Size(_progressCard.Width - 32, 38),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Theme.Card,
            Margin = new Padding(0),
        };
        progressTop.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        progressTop.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        progressTop.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        _percent.Text = "0%";
        _percent.Font = Theme.Percent;
        _percent.ForeColor = Theme.Accent;
        _percent.AutoSize = true;
        _percent.Anchor = AnchorStyles.Left;
        _percent.Margin = new Padding(0, 0, 16, 0);
        progressTop.Controls.Add(_percent, 0, 0);

        _status.Text = "就绪";
        _status.Font = Theme.Body;
        _status.ForeColor = Theme.Text;
        _status.AutoEllipsis = true;
        _status.Dock = DockStyle.Fill;
        _status.TextAlign = ContentAlignment.MiddleLeft;
        _status.Margin = new Padding(0);
        progressTop.Controls.Add(_status, 1, 0);

        _progressCard.Controls.Add(progressTop);

        _bar.Location = new Point(16, 62);
        _bar.Size = new Size(_progressCard.Width - 32, 10);
        _bar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _progressCard.Controls.Add(_bar);

        _detail.Text = "等待解析播放列表";
        _detail.Font = Theme.BodySmall;
        _detail.ForeColor = Theme.Muted;
        _detail.AutoEllipsis = true;
        _detail.Location = new Point(16, 80);
        _detail.Size = new Size(_progressCard.Width - 32, 18);
        _detail.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _progressCard.Controls.Add(_detail);
        _content.Controls.Add(_progressCard);

        // 日志卡片
        _logCard.Location = new Point(24, 524);
        _logCard.Size = new Size(urlCard.Width, 274);
        _logCard.Anchor = AnchorStyles.Top | AnchorStyles.Bottom |
                          AnchorStyles.Left | AnchorStyles.Right;

        var logTitle = new Label
        {
            Text = "日志",
            Font = Theme.BodyBold,
            ForeColor = Theme.Muted,
            AutoSize = true,
            Location = new Point(16, 14),
        };
        _logCard.Controls.Add(logTitle);

        var clearLog = new LinkLabel
        {
            Text = "清空",
            Font = Theme.BodySmall,
            LinkColor = Theme.Muted,
            ActiveLinkColor = Theme.Accent,
            VisitedLinkColor = Theme.Muted,
            LinkBehavior = LinkBehavior.NeverUnderline,
            AutoSize = false,
            Size = new Size(64, 20),
            TextAlign = ContentAlignment.MiddleRight,
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
        };
        clearLog.Location = new Point(_logCard.Width - 16 - 64, 14);
        clearLog.Click += (_, _) => _log.Clear();
        _logCard.Controls.Add(clearLog);

        _logField.Location = new Point(16, 40);
        _logField.Size = new Size(_logCard.Width - 32, _logCard.Height - 56);
        _logField.Anchor = AnchorStyles.Top | AnchorStyles.Bottom |
                           AnchorStyles.Left | AnchorStyles.Right;
        _log.Multiline = true;
        _log.ReadOnly = true;
        _log.ScrollBars = ScrollBars.Vertical;
        _log.Font = Theme.Mono;
        _log.BackColor = Theme.LogBack;
        _log.ForeColor = Color.FromArgb(55, 65, 81);
        _logCard.Controls.Add(_logField);
        _content.Controls.Add(_logCard);

        // 底部操作区
        _footer.Location = new Point(24, ClientSize.Height - 20 - 44);
        _footer.Size = new Size(urlCard.Width, 44);
        _footer.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        _footer.BackColor = Theme.Canvas;

        _start.Text = "开始下载";
        StylePrimary(_start, 132, 44);
        _start.Location = new Point(0, 0);
        _start.Enabled = false;
        _footer.Controls.Add(_start);

        _cancel.Text = "取消";
        StyleSecondary(_cancel, 96, 44);
        _cancel.Location = new Point(144, 0);
        _cancel.Visible = false;
        _footer.Controls.Add(_cancel);

        var hint = new Label
        {
            Text = "支持 AES-128 · fMP4 · 断点续传",
            Font = Theme.BodySmall,
            ForeColor = Theme.Muted,
            AutoSize = false,
            Size = new Size(280, 20),
            TextAlign = ContentAlignment.MiddleRight,
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
        };
        hint.Location = new Point(_footer.Width - 280, 12);
        _footer.Controls.Add(hint);
        _content.Controls.Add(_footer);

        // Tab 顺序：输入 → 解析 → 设置 → 操作
        _url.TabIndex = 0;
        _parse.TabIndex = 1;
        _quality.TabIndex = 2;
        _output.TabIndex = 3;
        _browse.TabIndex = 4;
        _advancedToggle.TabIndex = 5;
        _referer.TabIndex = 6;
        _cookie.TabIndex = 7;
        _conc.TabIndex = 8;
        _start.TabIndex = 9;
        _cancel.TabIndex = 10;

        var tip = new ToolTip();
        tip.SetToolTip(_quality, "从主播放列表中选择清晰度");
        tip.SetToolTip(_conc, "同时下载的分片数");

        Relayout();
    }

    private void ApplyAppIcon()
    {
        using Stream? stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("M3u8dl.Gui.app.ico");
        if (stream is null) return;
        Icon = new Icon(stream);
    }

    private static Bitmap? LoadLogoBitmap()
    {
        using Stream? stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("M3u8dl.Gui.app.ico");
        if (stream is null) return null;
        using var icon = new Icon(stream, 64, 64);
        return icon.ToBitmap();
    }

    private static Label Caption(string text, int x, int y) => new()
    {
        Text = text,
        Font = Theme.BodySmall,
        ForeColor = Theme.Muted,
        AutoSize = true,
        Location = new Point(x, y),
    };

    private static void StylePrimary(RoundedButton button, int width, int height)
    {
        button.FillColor = Theme.Accent;
        button.HoverColor = Theme.AccentHover;
        button.PressedColor = Theme.AccentPressed;
        button.TextColor = Color.White;
        button.BorderColor = Color.Transparent;
        button.Font = Theme.Button;
        button.Size = new Size(width, height);
    }

    private static void StyleSecondary(RoundedButton button, int width, int height)
    {
        button.FillColor = Theme.Card;
        button.HoverColor = Color.FromArgb(246, 248, 252);
        button.PressedColor = Color.FromArgb(238, 242, 249);
        button.TextColor = Theme.Text;
        button.BorderColor = Theme.BorderStrong;
        button.Font = Theme.Body;
        button.Size = new Size(width, height);
    }

    // ------------------------------------------------------------------ 事件
    private void WireEvents()
    {
        _parse.Click += async (_, _) => await ParseAsync();
        _url.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            await ParseAsync();
        };
        _quality.SelectedIndexChanged += async (_, _) => await SwitchVariantAsync();
        _browse.Click += (_, _) => BrowseOutput();
        _output.TextChanged += (_, _) =>
        {
            if (_settingOutput || _busy) return;
            _autoOutput = false;
        };
        _start.Click += async (_, _) => await StartAsync();
        _cancel.Click += (_, _) => CancelDownload();
        FormClosing += (_, _) => _cts?.Cancel();

        _advancedToggle.Click += (_, _) => SetAdvancedVisible(!_advancedPanel.Visible);

        DragEnter += (_, e) =>
        {
            if (e.Data?.GetDataPresent(DataFormats.Text) == true) e.Effect = DragDropEffects.Copy;
        };
        DragDrop += (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.Text) is string s && s.Trim().Length > 0)
            {
                _url.Text = s.Trim();
                _ = ParseAsync();
            }
        };
    }

    private void SetAdvancedVisible(bool visible)
    {
        _advancedPanel.Visible = visible;
        _settingsCard.Height = visible ? 280 : 188;
        _advancedToggle.Text = (visible ? "▾" : "▸") + " 高级选项（Referer / Cookie）";
        Relayout();
    }

    private void Relayout()
    {
        _progressCard.Top = _settingsCard.Bottom + 12;
        _logCard.Top = _progressCard.Bottom + 12;
        _logCard.Height = Math.Max(100, _footer.Top - 12 - _logCard.Top);
    }

    // ------------------------------------------------------------------ 解析
    private async Task ParseAsync()
    {
        if (_busy) return;

        string url = _url.Text.Trim();
        if (url.Length == 0)
        {
            MessageBox.Show(this, "请先填写 m3u8 地址。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        SetBusy(true, "正在解析播放列表…");
        try
        {
            using var fetcher = new Fetcher(BuildOptions(url));
            PlaylistSource source = await PlaylistLoader.LoadRootAsync(fetcher, url, null, CancellationToken.None);
            _baseUrl = source.BaseUrl;

            if (source.Playlist.IsMaster)
            {
                _variants = source.Playlist.Variants.OrderBy(v => v.Bandwidth).ThenBy(v => v.Height).ToList();
                _quality.Items.Clear();
                foreach (Variant v in _variants)
                {
                    string resolution = v.Width > 0 ? $"{v.Width}x{v.Height}" : "未知分辨率";
                    string bandwidth = v.Bandwidth > 0 ? $"{v.Bandwidth / 1e6:0.00} Mbps" : "";
                    _quality.Items.Add(new QualityItem(v, $"{resolution}  ·  {bandwidth}"));
                }
                _quality.Enabled = true;
                _quality.SelectedIndex = _variants.Count - 1;

                await LoadVariantAsync(_variants[^1]);
                AppendLog($"已解析主播放列表，共 {_variants.Count} 档清晰度。");
            }
            else
            {
                _variants = null;
                _quality.Items.Clear();
                _quality.Items.Add("原始（单一清晰度）");
                _quality.SelectedIndex = 0;
                _quality.Enabled = false;
                _media = source.Playlist;
                DescribePlaylist(_media);
                SuggestOutput();
                _start.Enabled = true;
            }
        }
        catch (Exception ex)
        {
            _media = null;
            _start.Enabled = false;
            AppendLog("解析失败: " + ex.Message);
            _info.Text = "解析失败";
            _status.Text = "解析失败";
            _detail.Text = ex.Message;
            MessageBox.Show(this, ex.Message, "解析失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            SetBusy(false, _media is null ? "就绪" : "解析完成，可以开始下载");
        }
    }

    private async Task SwitchVariantAsync()
    {
        if (_busy || _variants is null || _quality.SelectedItem is not QualityItem item) return;

        SetBusy(true, "正在读取所选清晰度…");
        try
        {
            await LoadVariantAsync(item.Variant);
        }
        catch (Exception ex)
        {
            _media = null;
            _start.Enabled = false;
            AppendLog("切换清晰度失败: " + ex.Message);
            _detail.Text = ex.Message;
        }
        finally
        {
            SetBusy(false, _media is null ? "就绪" : "解析完成，可以开始下载");
        }
    }

    private async Task LoadVariantAsync(Variant variant)
    {
        using var fetcher = new Fetcher(BuildOptions(variant.Url));
        PlaylistSource source = await PlaylistLoader.LoadVariantAsync(fetcher, variant, CancellationToken.None);
        _media = source.Playlist;
        _baseUrl = source.BaseUrl;
        DescribePlaylist(_media);
        SuggestOutput();
        _start.Enabled = true;
    }

    private void DescribePlaylist(Playlist playlist)
    {
        int segments = playlist.Parts.Count(p => p.Kind == "seg");
        string encryption = playlist.Encrypted ? "AES-128 加密" : "未加密";
        string state = playlist.Ended ? "" : " · 未结束（疑似直播）";
        _info.Text = $"{segments} 个分片 · 约 {Util.HumanTime(playlist.TotalDuration)} · {encryption}{state}";
        _detail.Text = "已就绪 · 0 B/s";
        AppendLog($"分片 {segments} 个，总时长 {Util.HumanTime(playlist.TotalDuration)}，{encryption}。");
    }

    private void SuggestOutput()
    {
        if (!_autoOutput && _output.Text.Trim().Length > 0) return;
        if (_media is null) return;

        string contentExt = Util.DetectExt(_media.Parts);
        bool canRemux = contentExt == "ts" && Ffmpeg.Find() is not null;
        string ext = canRemux ? "mp4" : contentExt;

        // 默认下载到软件目录下的 downloader 文件夹；分片缓存（<文件名>.parts）跟着放在同一目录
        string dir = DefaultDownloadDir();
        Directory.CreateDirectory(dir);

        SetOutputText(Path.Combine(dir, Util.GuessName(_baseUrl) + "." + ext), auto: true);
    }

    private void SetOutputText(string text, bool auto)
    {
        _settingOutput = true;
        _output.Text = text;
        _settingOutput = false;
        _autoOutput = auto;
    }

    private void BrowseOutput()
    {
        using var dlg = new SaveFileDialog
        {
            Title = "选择保存位置",
            Filter = "视频文件|*.mp4;*.ts;*.m4v;*.mkv|所有文件|*.*",
            FileName = Path.GetFileName(_output.Text),
            InitialDirectory = SafeDir(_output.Text),
            OverwritePrompt = false,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        SetOutputText(dlg.FileName, auto: false);
    }

    private static string DefaultDownloadDir()
        => Path.Combine(AppContext.BaseDirectory, "downloader");

    private static string SafeDir(string path)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            return dir is not null && Directory.Exists(dir) ? dir : "";
        }
        catch (ArgumentException)
        {
            return "";
        }
    }

    // ------------------------------------------------------------------ 下载
    private async Task StartAsync()
    {
        if (_busy) return;

        if (_media is null)
        {
            await ParseAsync();
            if (_media is null) return;
        }

        string output = _output.Text.Trim();
        if (output.Length == 0)
        {
            MessageBox.Show(this, "请先选择保存位置。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _cts = new CancellationTokenSource();
        SetBusy(true, "准备下载…", showCancel: true);
        _log.Clear();
        _bar.Value = 0;
        _percent.Text = "0%";
        _status.Text = "准备下载…";
        _detail.Text = "正在创建临时目录…";

        try
        {
            var opt = BuildOptions(_url.Text.Trim());
            using var job = new DownloadJob(opt, new FormSink(this));
            JobResult result = await job.RunAsync(_media, _baseUrl, output, !_autoOutput, _cts.Token);

            _bar.Value = 100;
            _percent.Text = "100%";
            _status.Text = "下载完成";
            _detail.Text = result.FinalPath;
            AppendLog("全部完成 → " + result.FinalPath);

            AnnounceComplete(result.FinalPath);
        }
        catch (OperationCanceledException)
        {
            _status.Text = "已取消";
            _detail.Text = "已下载分片保留，重新开始可续传";
            AppendLog("已取消。已下载的分片保留在临时目录，重新开始可续传。");
        }
        catch (Exception ex)
        {
            _status.Text = "失败";
            _detail.Text = ex.Message;
            AppendLog("失败: " + ex.Message);
            MessageBox.Show(this, ex.Message, "下载失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            SetBusy(false, _status.Text, showCancel: false);
        }
    }

    /// <summary>下载完成后的提示；自动化测试会覆写此方法以跳过模态弹窗。</summary>
    protected virtual void AnnounceComplete(string finalPath)
    {
        if (MessageBox.Show(this, "下载完成，是否打开所在文件夹？", "完成",
                MessageBoxButtons.YesNo, MessageBoxIcon.Information) != DialogResult.Yes) return;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{finalPath}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception)
        {
            // 资源管理器启动失败不影响结果
        }
    }

    private void CancelDownload()
    {
        _cancel.Enabled = false;
        _status.Text = "正在取消…";
        _cts?.Cancel();
    }

    // ------------------------------------------------------------------ 辅助
    private JobOptions BuildOptions(string url) => new()
    {
        Url = url,
        Dir = SafeDir(_output.Text) is { Length: > 0 } dir ? dir : ".",
        Concurrency = (int)_conc.Value,
        Timeout = 20,
        Retries = 3,
        Referer = string.IsNullOrWhiteSpace(_referer.Text) ? null : _referer.Text.Trim(),
        Cookie = string.IsNullOrWhiteSpace(_cookie.Text) ? null : _cookie.Text.Trim(),
        Remux = "auto",
    };

    private void SetBusy(bool busy, string status, bool showCancel = false)
    {
        _busy = busy;
        _parse.Enabled = !busy;
        _start.Enabled = !busy && _media is not null;
        _browse.Enabled = !busy;
        _quality.Enabled = !busy && _variants is not null;
        _url.Enabled = !busy;
        _referer.Enabled = !busy;
        _cookie.Enabled = !busy;
        _conc.Enabled = !busy;
        _advancedToggle.Enabled = !busy;
        _cancel.Visible = showCancel;
        _cancel.Enabled = showCancel;
        if (status.Length > 0) _status.Text = status;
        Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
    }

    internal void UpdateProgress(ProgressInfo p)
    {
        if (IsDisposed || !IsHandleCreated) return;

        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                _bar.Value = p.Percent;
                _percent.Text = p.Percent + "%";
                _status.Text = $"{p.Done}/{p.Total} 片 · 已下载 {Util.HumanSize(p.Bytes)}" +
                               (p.Failed > 0 ? $" · 失败 {p.Failed}" : "");
                _detail.Text = $"{Util.HumanSize(p.SpeedBps)}/s · 剩余 {Util.HumanTime(p.EtaSeconds)}";
            });
        }
        catch (InvalidOperationException)
        {
            // 窗体正在关闭
        }
    }

    internal void AppendLog(string text)
    {
        if (IsDisposed || !IsHandleCreated) return;

        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                if (_log.TextLength > 200_000) _log.Clear();
                _log.AppendText(text + Environment.NewLine);
                _log.SelectionStart = _log.TextLength;
                _log.ScrollToCaret();
            });
        }
        catch (InvalidOperationException)
        {
            // 窗体正在关闭
        }
    }

    private sealed record QualityItem(Variant Variant, string Label)
    {
        public override string ToString() => Label;
    }
}
