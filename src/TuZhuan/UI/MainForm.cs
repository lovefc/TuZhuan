using System.Diagnostics;
using TuZhuan.Cli;
using TuZhuan.Core;

namespace TuZhuan.UI;

/// <summary>
/// “图转”主窗体。纯代码构建 UI（不依赖 Designer）：
/// - 拖拽 / 添加文件 / 添加文件夹 / 清空列表
/// - 输出格式（分组 + 置灰 + 其他动态选择）、质量、输出目录、EXIF、全部帧、缩放、并发
/// - 批量转换、停止、打开输出目录、成功/失败统计与失败原因
/// - 右键菜单单实例聚合（500ms 窗口）的 UI 侧接收端
/// </summary>
internal sealed class MainForm : Form
{
    /// <summary>列表中的一行对应的文件。</summary>
    private sealed class FileItem
    {
        public string Path = "";
        public string Ext = "";
        public long Size;
        public string Status = "待转换";
        public string? Message;
        public ListViewItem? Row;

        /// <summary>勾选状态镜像：避免每次都去问 ListView（CheckedItems 是全表扫描 + 逐行发消息）。</summary>
        public bool Checked;

        /// <summary>是否已经请求过缩略图（详情视图不请求，切到缩略图视图时补）。</summary>
        public bool ThumbRequested;
    }

    /// <summary>右键快捷转换格式下拉项。</summary>
    private sealed class QuickFormatItem
    {
        public string Display = "";
        public string Ext = "";
        public override string ToString() => Display;
    }

    /// <summary>右键多选聚合窗口时长（毫秒），见 SingleInstanceService。</summary>
    private const int AggregationWindowMs = 500;

    // ---------------- 状态 ----------------
    private readonly List<FileItem> _items = new();
    private readonly Dictionary<string, FileItem> _itemIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _pendingFiles = new();   // 待聚合文件（管道线程 + UI 线程都会访问）
    private readonly object _pendingLock = new();
    private volatile bool _uiReady;                        // 窗体 Shown 后才允许封送到 UI 线程

    private readonly AppConfig _config;
    private readonly FormatCatalog _catalog = new();
    private readonly ConversionService _conversion = new();
    private readonly Dictionary<ConversionJob, FileItem> _runMap = new();

    private CancellationTokenSource? _cts;
    private bool _running;
    private bool _hadFailures;
    private bool _firstShown = true;
    private string? _gmPath;
    private System.Windows.Forms.Timer _aggTimer = null!;
    private bool _thumbView;                        // true=缩略图视图，false=详情列表
    private bool _suppressCheckedEvent;             // 批量设置勾选时避免重复刷新统计

    // ---------------- 批量刷新（避免 O(n²) 的逐项 UI 刷新） ----------------
    private System.Windows.Forms.Timer _flushTimer = null!;
    private readonly List<ConversionJob> _pendingJobs = new();
    private readonly object _pendingJobLock = new();
    private int _flushScheduled;

    // ---------------- 增量统计（不再每次全表 Count） ----------------
    private int _checkedCount;
    private int _okCount;
    private int _failCount;
    private int _skipCount;
    private int _notReachedCount;
    private int _runTotal;
    private int _runDone;
    private bool _suppressCompressSave;   // 启动恢复配置时不要边设边存

    // ---------------- 系统托盘 ----------------
    private NotifyIcon _tray = null!;
    private ContextMenuStrip _trayMenu = null!;
    private ToolStripMenuItem _miStartup = null!;
    private ToolStripMenuItem _miRegister = null!;
    private Icon? _formIcon;                // 窗口/任务栏图标（32×32 帧）
    private Icon? _trayIcon;                // 托盘图标（16/20/24 帧，随 DPI）
    private readonly bool _startMinimized;   // --minimized：开机启动静默驻留托盘
    private bool _reallyClosing;            // true = 托盘菜单“退出”，真正关闭（X 按钮只隐藏）

    // ---------------- 控件 ----------------
    private ListView _list = null!;
    private Label _lblEmpty = null!;
    private ThumbnailService _thumbs = null!;
    private Button _btnViewToggle = null!;
    private FormatCombo _formatCombo = null!;
    private NumericUpDown _nudQuality = null!;
    private ComboBox _cmbCompressMode = null!;
    private NumericUpDown _nudTargetSize = null!;
    private ComboBox _cmbTargetUnit = null!;
    private NumericUpDown _nudMinQuality = null!;
    private CheckBox _chkAllowResize = null!;
    private CheckBox _chkKeepSmaller = null!;
    private CheckBox _chkWebpSlow = null!;
    private CheckBox _chkJpeg444 = null!;
    private Label _lblCompressHint = null!;
    private GroupBox _grpCompress = null!;
    private Label _lblQuality = null!;
    private Label _lblTarget = null!;
    private Label _lblMinQuality = null!;
    private CheckBox _chkCustomDir = null!;
    private TextBox _txtCustomDir = null!;
    private Button _btnBrowseDir = null!;
    private CheckBox _chkKeepName = null!;
    private CheckBox _chkAutoNumber = null!;
    private CheckBox _chkKeepExif = null!;
    private CheckBox _chkAllFrames = null!;
    private ComboBox _cmbResize = null!;
    private NumericUpDown _nudResize = null!;
    private Label _lblResizePx = null!;
    private NumericUpDown _nudConcurrent = null!;
    private Button _btnStart = null!;
    private Button _btnStop = null!;
    private Button _btnOpenOut = null!;
    private CheckBox _chkQuick = null!;
    private ComboBox _cmbQuickFormat = null!;
    private bool _suppressQuickEvent;       // 应用配置时避免触发保存/重注册
    private ToolStripStatusLabel _statusLabel = null!;
    private ToolStripStatusLabel _statsLabel = null!;
    private string? _statusLinkText;   // 当前状态栏文本若是“可点击的日志链接”，记下它的原文

    public MainForm(IReadOnlyList<string> initialFiles, bool startMinimized = false)
    {
        Text = "图转 - 图片格式批量转换";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(980, 760);
        MinimumSize = new Size(900, 680);
        AllowDrop = true;
        _startMinimized = startMinimized;

        // 先加载配置 + 探测 gm.exe：BuildUi 创建缩略图服务时需要知道 gm 路径
        _config = AppConfig.Load();
        _gmPath = GmRunner.FindGm();
        _catalog.Probe(_gmPath);

        // 图标：窗口/任务栏用 32×32 帧，托盘用系统托盘尺寸（16/20/24，随 DPI）
        _formIcon = AppIcon.Load(SystemInformation.IconSize);
        if (_formIcon != null) Icon = _formIcon;
        _trayIcon = AppIcon.Load(SystemInformation.SmallIconSize) ?? _formIcon;

        BuildUi();
        BuildTray();
        _formatCombo.SetCatalog(_catalog);
        ApplyConfigToUi();
        SetThumbView(_config.ThumbView); // 恢复上次的视图偏好
        FitStatusColumn();               // 列表列宽按当前窗口分配
        SyncContextMenuUi();             // 右键菜单勾选态与注册表同步

        // 开机启动（--minimized）：最小化且不占任务栏，静默驻留托盘等待右键菜单调用
        if (startMinimized)
        {
            WindowState = FormWindowState.Minimized;
            ShowInTaskbar = false;
        }

        // 启动即把初始文件放进待聚合区（Shown 后开 500ms 窗口统一入队）
        lock (_pendingLock)
        {
            foreach (var f in initialFiles)
                if (!string.IsNullOrWhiteSpace(f)) _pendingFiles.Add(f);
        }

        // 聚合定时器：500ms 内到达的所有批次合并后一次入队
        _aggTimer = new System.Windows.Forms.Timer { Interval = AggregationWindowMs };
        _aggTimer.Tick += OnAggregationTick;

        // 状态刷新定时器：把 N 次逐项刷新合并成每 200ms 一次批量写
        _flushTimer = new System.Windows.Forms.Timer { Interval = 200 };
        _flushTimer.Tick += OnFlushTick;

        // 转换状态回写（可能来自线程池线程，内部做封送）
        _conversion.JobUpdated += OnJobUpdated;

        Logger.Info($"图转启动：格式探测={(_catalog.ProbeSucceeded ? _catalog.WritableCount + " 种可写" : _catalog.ProbeError)}");
    }

    /// <summary>
    /// 主实例收到其他实例（右键菜单进程）发来的文件。线程安全：
    /// 先落入待聚合区，再请求 UI 线程启动/复位 500ms 聚合窗口。
    /// </summary>
    public void PostFilesFromOtherInstance(IReadOnlyList<string> files)
    {
        lock (_pendingLock)
        {
            foreach (var f in files)
                if (!string.IsNullOrWhiteSpace(f)) _pendingFiles.Add(f);
        }

        if (!_uiReady || !IsHandleCreated) return; // OnShown 时会统一启动
        try
        {
            BeginInvoke(new Action(StartAggregationTimer));
        }
        catch
        {
            // 窗体正在关闭，忽略
        }
    }

    /// <summary>会话退出码：0 正常 / 1 本会话存在失败项 / 2 缺少 gm.exe。</summary>
    public int SessionExitCode => _gmPath == null ? 2 : _hadFailures ? 1 : 0;

    // ================= 系统托盘 =================

    /// <summary>
    /// 创建托盘图标与右键菜单：打开主窗口 / 开机启动 / 注册右键菜单 / 退出。
    /// 两个开关都只写 HKCU（见 ContextMenuService），与 PS1 脚本键结构一致、可互换。
    /// </summary>
    private void BuildTray()
    {
        _miStartup = new ToolStripMenuItem("开机启动");
        _miStartup.Click += OnToggleStartup;
        _miRegister = new ToolStripMenuItem("注册右键菜单");
        _miRegister.Click += OnToggleRegister;

        _trayMenu = new ContextMenuStrip();
        _trayMenu.Items.Add("打开主窗口", null, (_, _) => ShowMainWindow());
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add(_miStartup);
        _trayMenu.Items.Add(_miRegister);
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add("退出", null, (_, _) => ExitFromTray());
        // 每次打开菜单时刷新勾选状态（用户可能用脚本改过注册表）
        _trayMenu.Opening += (_, _) => RefreshTrayChecks();

        _tray = new NotifyIcon
        {
            // 必须给托盘一个“托盘尺寸”的图标：给 32×32 会被 Windows 缩小到 16×16，糊成一团
            Icon = _trayIcon ?? SystemIcons.Application,
            Text = "图转 - 图片格式批量转换",
            ContextMenuStrip = _trayMenu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowMainWindow();
    }

    /// <summary>从注册表读回两个开关的真实状态。</summary>
    private void RefreshTrayChecks()
    {
        try { _miStartup.Checked = ContextMenuService.IsStartupEnabled(); } catch { /* 读失败保持原样 */ }
        SyncContextMenuUi();
    }

    /// <summary>
    /// 右键菜单总开关：勾选 = 注册（快速转换 + 打开面板两个动词），取消 = 全部注销。
    /// 面板“右键快捷转换 → 启用”、托盘“注册右键菜单”、命令行 --register/--unregister
    /// 都是这一份状态，不再有第二个勾选框。
    /// </summary>
    private void ApplyContextMenuState(bool enable)
    {
        try
        {
            var count = enable
                ? ContextMenuService.Register(_config)
                : ContextMenuService.Unregister();

            _config.QuickConvertEnabled = enable;
            _config.Save();
            _statusLabel.Text = enable
                ? $"右键菜单已启用（{count} 个扩展名），右键图片即可看到"
                : $"右键菜单已关闭（{count} 个扩展名）";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                (enable ? "启用" : "关闭") + "右键菜单失败：\n" + ex.Message,
                "图转", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Logger.Error("切换右键菜单失败", ex);
        }

        SyncContextMenuUi(); // 失败时也按注册表真实状态回退，别让用户以为已生效
    }

    /// <summary>把“是否已注册”同步到面板勾选、快捷格式下拉与托盘勾选（以注册表为准）。</summary>
    private void SyncContextMenuUi()
    {
        bool registered;
        try { registered = ContextMenuService.IsRegisteredAny(); }
        catch { return; }

        _suppressQuickEvent = true;
        try
        {
            _chkQuick.Checked = registered;
            _cmbQuickFormat.Enabled = registered;
            _miRegister.Checked = registered;
        }
        finally
        {
            _suppressQuickEvent = false;
        }

        // 配置里记的和实际不一致（用命令行/托盘改过、或程序目录搬走了）：以实际为准
        if (_config.QuickConvertEnabled != registered)
        {
            _config.QuickConvertEnabled = registered;
            _config.Save();
        }
    }

    /// <summary>窗口每次被激活时校准一次（用户可能用命令行或托盘改过注册状态）。</summary>
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (_firstShown) return; // 首次显示时 BuildUi 之后已校准
        SyncContextMenuUi();
    }

    /// <summary>开机启动开关：写/删 HKCU\...\Run 中的 TuZhuan 项（值为 "exe" --minimized）。</summary>
    private void OnToggleStartup(object? sender, EventArgs e)
    {
        var enable = !_miStartup.Checked; // 点击前的状态取反 = 期望状态
        try
        {
            ContextMenuService.SetStartupEnabled(enable);
            _miStartup.Checked = enable;
            _statusLabel.Text = enable ? "已启用开机启动" : "已关闭开机启动";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "设置开机启动失败：\n" + ex.Message, "图转",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            RefreshTrayChecks();
        }
    }

    /// <summary>托盘“注册右键菜单”：与面板“启用”是同一个开关。</summary>
    private void OnToggleRegister(object? sender, EventArgs e)
    {
        ApplyContextMenuState(!_miRegister.Checked);
    }

    /// <summary>从托盘唤出主窗口（恢复任务栏与正常大小）。</summary>
    private void ShowMainWindow()
    {
        try
        {
            if (IsDisposed) return;
            ShowInTaskbar = true;
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Show();
            Activate();
            BringToFront();
        }
        catch
        {
            // 窗口正在关闭，忽略
        }
    }

    /// <summary>隐藏到托盘（点 X 的行为）：安静隐藏，不弹气泡、不提示。</summary>
    private void HideToTray()
    {
        Hide();
    }

    /// <summary>托盘菜单“退出”：真正退出（转换中先唤出窗口让用户确认）。</summary>
    private void ExitFromTray()
    {
        if (_running) ShowMainWindow(); // 确认框需要可见的宿主窗口
        _reallyClosing = true;
        Close();
    }

    // ================= UI 构建 =================

    private void BuildUi()
    {
        // ---- 顶部工具条 ----
        var topBar = new Panel { Dock = DockStyle.Top, Height = 44, Padding = new Padding(8, 8, 8, 0) };
        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
        };

        var btnAddFiles = NewButton("添加文件");
        var btnAddFolder = NewButton("添加文件夹");
        var btnCheckAll = NewButton("全选");
        var btnCheckNone = NewButton("全不选");
        var btnClear = NewButton("清空列表");
        _btnViewToggle = NewButton("缩略图视图");
        var btnAbout = NewButton("关于");
        var tip = new ToolTip { AutoPopDelay = 6000, InitialDelay = 400, ReshowDelay = 100 };
        tip.SetToolTip(btnCheckAll, "勾选全部文件（Ctrl+A）\n勾选框 = 本次转换范围");
        tip.SetToolTip(btnCheckNone, "取消全部勾选（Ctrl+Shift+A）");
        tip.SetToolTip(btnClear, "清空整个列表");
        tip.SetToolTip(_btnViewToggle, "在详情列表与缩略图之间切换");
        flow.Controls.AddRange(new Control[]
        {
            btnAddFiles, btnAddFolder, btnCheckAll, btnCheckNone, btnClear, _btnViewToggle, btnAbout,
        });
        topBar.Controls.Add(flow);

        // ---- 列表（详情 / 缩略图共用同一批项，勾选框 = 本次转换范围） ----
        _thumbs = new ThumbnailService(this, _gmPath, 128);
        _list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            HideSelection = false,
            MultiSelect = true,
            CheckBoxes = true,
            LargeImageList = _thumbs.Images,
        };
        _list.Columns.Add("文件名", 200);
        _list.Columns.Add("路径", 170);
        _list.Columns.Add("格式", 55);
        _list.Columns.Add("大小", 80);
        _list.Columns.Add("状态", 260);
        // 状态列吃掉剩余宽度：默认窗口下也不出现横向滚动条
        _list.Resize += (_, _) => FitStatusColumn();

        // 空列表时的引导文字（盖在列表上，有文件就隐藏；拖放转发给窗口，不影响拖拽）
        _lblEmpty = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.FromArgb(130, 130, 130),
            Text = "把图片或文件夹拖到这里\r\n\r\n也可以点左上角「添加文件 / 添加文件夹」",
            AllowDrop = true,
        };
        _lblEmpty.DragEnter += (_, e) => OnDragEnter(e);
        _lblEmpty.DragDrop += (_, e) => OnDragDrop(e);

        // ---- 右侧设置面板 ----
        var side = new Panel { Dock = DockStyle.Right, Width = 316, Padding = new Padding(10), AutoScroll = true };

        var lblFormat = NewLabel("输出格式：", 10, 10);
        _formatCombo = new FormatCombo { Location = new Point(10, 30), Width = 296 };
        _formatCombo.OtherFormatRequested += (_, _) => PickOtherFormat();

        // ---- 压缩设置（与格式转换在同一次 gm 调用里完成） ----
        _grpCompress = new GroupBox
        {
            Text = "压缩（与转换同时完成）",
            Location = new Point(8, 62),
            Size = new Size(300, 184),
        };

        _cmbCompressMode = new ComboBox
        {
            Location = new Point(76, 15),
            Width = 132,
            DropDownStyle = ComboBoxStyle.DropDownList,
        };
        _cmbCompressMode.Items.AddRange(new object[] { "不压缩", "按质量", "按目标大小" });
        _cmbCompressMode.SelectedIndex = 0;

        _lblQuality = new Label { Text = "质量：", Location = new Point(10, 44), AutoSize = true };
        _nudQuality = new NumericUpDown
        {
            Location = new Point(76, 42),
            Width = 60,
            Minimum = 1,
            Maximum = 100,
            Value = 85,
        };

        _lblTarget = new Label { Text = "目标：", Location = new Point(10, 70), AutoSize = true };
        _nudTargetSize = new NumericUpDown
        {
            Location = new Point(76, 68),
            Width = 58,
            Minimum = 1,
            Maximum = 102400,
            Value = 500,
            Enabled = false,
        };
        _cmbTargetUnit = new ComboBox
        {
            Location = new Point(142, 68),
            Width = 60,
            DropDownStyle = ComboBoxStyle.DropDownList,
        };
        _cmbTargetUnit.Items.AddRange(new object[] { "KB", "MB" });
        _cmbTargetUnit.SelectedIndex = 0;
        _cmbTargetUnit.Enabled = false;

        _lblMinQuality = new Label { Text = "最低质量：", Location = new Point(10, 96), AutoSize = true };
        _nudMinQuality = new NumericUpDown
        {
            Location = new Point(76, 94),
            Width = 60,
            Minimum = 1,
            Maximum = 95,
            Value = 40,
            Enabled = false,
        };

        _chkAllowResize = new CheckBox
        {
            Text = "允许降低分辨率达标",
            Location = new Point(10, 118),
            AutoSize = true,
            Enabled = false,
        };
        _chkKeepSmaller = new CheckBox
        {
            Text = "只保留更小的结果（同格式重压时）",
            Location = new Point(10, 138),
            AutoSize = true,
        };
        // WebP 与 JPG 的两个“进阶”选项互斥，放同一位置按格式切换显示
        _chkWebpSlow = new CheckBox
        {
            Text = "更小体积（WebP 慢速编码）",
            Location = new Point(10, 158),
            AutoSize = true,
        };
        _chkJpeg444 = new CheckBox
        {
            Text = "高保真采样 4:4:4（体积更大）",
            Location = new Point(10, 158),
            AutoSize = true,
            Visible = false,
        };

        _grpCompress.Controls.AddRange(new Control[]
        {
            new Label { Text = "模式：", Location = new Point(10, 18), AutoSize = true },
            _cmbCompressMode, _lblQuality, _nudQuality,
            _lblTarget, _nudTargetSize, _cmbTargetUnit, _lblMinQuality, _nudMinQuality,
            _chkAllowResize, _chkKeepSmaller, _chkWebpSlow, _chkJpeg444,
        });

        _lblCompressHint = new Label
        {
            Location = new Point(10, 250),
            MaximumSize = new Size(292, 46),
            AutoSize = true,
            ForeColor = Color.Gray,
            Text = "",
        };

        _chkCustomDir = new CheckBox
        {
            Text = "自定义输出目录（默认：原目录\\Converted）",
            Location = new Point(8, 298),
            Width = 300,
            AutoSize = true,
        };
        _txtCustomDir = new TextBox { Location = new Point(10, 320), Width = 224, Enabled = false };
        _btnBrowseDir = new Button
        {
            Text = "浏览…",
            Location = new Point(240, 318),
            Width = 66,
            Enabled = false,
        };
        _chkCustomDir.CheckedChanged += (_, _) =>
        {
            _txtCustomDir.Enabled = _chkCustomDir.Checked;
            _btnBrowseDir.Enabled = _chkCustomDir.Checked;
        };
        _btnBrowseDir.Click += (_, _) => BrowseOutputDir();

        _chkKeepName = new CheckBox
        {
            Text = "保持原文件名（仅换扩展名）",
            Location = new Point(8, 348),
            AutoSize = true,
        };
        _chkAutoNumber = new CheckBox
        {
            Text = "重名时自动加序号",
            Location = new Point(8, 368),
            AutoSize = true,
        };
        _chkKeepExif = new CheckBox
        {
            Text = "保留 EXIF（取消则移除全部元数据）",
            Location = new Point(8, 388),
            AutoSize = true,
        };
        _chkAllFrames = new CheckBox
        {
            Text = "转换全部帧/页（默认仅第一帧/第一页）",
            Location = new Point(8, 408),
            AutoSize = true,
        };

        var lblResize = NewLabel("缩放：", 10, 436);
        _cmbResize = new ComboBox
        {
            Location = new Point(10, 454),
            Width = 110,
            DropDownStyle = ComboBoxStyle.DropDownList,
        };
        _cmbResize.Items.AddRange(new object[] { "不缩放", "按宽", "按高", "最长边" });
        _nudResize = new NumericUpDown
        {
            Location = new Point(124, 454),
            Width = 62,
            Minimum = 1,
            Maximum = 20000,
            Enabled = false,
        };
        _lblResizePx = NewLabel("px", 190, 456);
        _cmbResize.SelectedIndexChanged += (_, _) =>
        {
            // 不缩放时把数值框和单位一起隐藏：留一个灰掉的“1”只会让人误会
            var on = _cmbResize.SelectedIndex > 0;
            _nudResize.Visible = on;
            _lblResizePx.Visible = on;
            _nudResize.Enabled = on && !_running;
        };
        _cmbResize.SelectedIndex = 0; // 触发一次，初始化数值框可见性

        var lblConcurrent = NewLabel("并发", 216, 456);
        _nudConcurrent = new NumericUpDown
        {
            Location = new Point(250, 454),
            Width = 46,
            Minimum = 1,
            Maximum = 16,
            Value = 2,
        };

        _btnStart = new Button
        {
            Text = "开始转换",
            Location = new Point(10, 494),
            Size = new Size(142, 34),
            // 主操作按钮：加粗 + 略大的字号，一眼能找到
            Font = new Font("Microsoft YaHei", 10f, FontStyle.Bold),
        };
        _btnStop = new Button
        {
            Text = "停止",
            Location = new Point(164, 494),
            Size = new Size(142, 34),
            Enabled = false,
        };
        _btnOpenOut = new Button
        {
            Text = "打开输出目录",
            Location = new Point(10, 534),
            Size = new Size(296, 30),
        };

        // ---- 右键快捷转换设置 ----
        var grpQuick = new GroupBox
        {
            Text = "右键快捷转换",
            Location = new Point(8, 570),
            Size = new Size(300, 104),
        };
        _chkQuick = new CheckBox
        {
            Text = "启用（注册到右键菜单，取消即卸载）",
            Location = new Point(10, 20),
            AutoSize = true,
        };
        var lblQuickFmt = new Label
        {
            Text = "目标格式：",
            Location = new Point(10, 47),
            AutoSize = true,
        };
        _cmbQuickFormat = new ComboBox
        {
            Location = new Point(86, 43),
            Width = 110,
            DropDownStyle = ComboBoxStyle.DropDownList,
        };
        foreach (var opt in FormatCatalog.PresetOutputs)
        {
            _cmbQuickFormat.Items.Add(new QuickFormatItem
            {
                Display = FormatCatalog.ShortDisplayName(opt.Ext),
                Ext = opt.Ext,
            });
        }
        var lblQuickHint = new Label
        {
            Text = "输出到原文件目录：同名不同后缀，重名自动加序号",
            Location = new Point(10, 74),
            AutoSize = true,
            ForeColor = Color.Gray,
        };
        tip.SetToolTip(_chkQuick,
            "勾选即在资源管理器里注册“图转”右键菜单（仅当前用户，不要求管理员）\n" +
            "取消勾选即卸载，不删除图片和配置\n" +
            "移动程序目录后请取消再勾选一次，以更新路径");
        tip.SetToolTip(_cmbQuickFormat, "右键“快速转换为”的目标格式；修改后菜单文字立即刷新");
        grpQuick.Controls.AddRange(new Control[]
        {
            _chkQuick, lblQuickFmt, _cmbQuickFormat, lblQuickHint,
        });
        _chkQuick.CheckedChanged += (_, _) => OnQuickSettingChanged();
        _cmbQuickFormat.SelectedIndexChanged += (_, _) => OnQuickSettingChanged();

        side.Controls.AddRange(new Control[]
        {
            lblFormat, _formatCombo, _grpCompress, _lblCompressHint,
            _chkCustomDir, _txtCustomDir, _btnBrowseDir,
            _chkKeepName, _chkAutoNumber, _chkKeepExif, _chkAllFrames,
            lblResize, _cmbResize, _nudResize, _lblResizePx,
            lblConcurrent, _nudConcurrent,
            _btnStart, _btnStop, _btnOpenOut, grpQuick,
        });

        // ---- 状态栏 ----
        var statusStrip = new StatusStrip();
        _statusLabel = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft, Text = "就绪" };
        _statsLabel = new ToolStripStatusLabel { Text = "共 0 项", Margin = new Padding(0, 3, 16, 2) };
        var hint = new ToolStripStatusLabel
        {
            Text = "勾选 = 本次转换范围（Ctrl+A 全选 / Ctrl+Shift+A 全不选 / 右键更多操作）",
            ForeColor = Color.Gray,
            Margin = new Padding(0, 3, 4, 2),
        };
        statusStrip.Items.AddRange(new ToolStripItem[] { _statusLabel, _statsLabel, hint });

        // 状态栏偶尔会变成“点此查看日志”的链接（转换有失败项时）；
        // 一旦文案被别的消息覆盖，就自动取消链接样式，避免下划线残留。
        _statusLabel.Click += (_, _) =>
        {
            if (_statusLabel.IsLink) OpenLogsDir();
        };
        _statusLabel.TextChanged += (_, _) =>
        {
            if (_statusLinkText == null || _statusLabel.Text == _statusLinkText) return;
            _statusLinkText = null;
            _statusLabel.IsLink = false;
            _statusLabel.ToolTipText = "";
        };

        // Dock 顺序：Fill 最先加入（最后参与布局），四周控件先占边
        Controls.Add(_list);
        Controls.Add(_lblEmpty); // 空列表引导：盖在列表上，BringToFront 保证可见
        Controls.Add(side);
        Controls.Add(topBar);
        Controls.Add(statusStrip);
        _lblEmpty.BringToFront();

        // ---- 事件 ----
        btnAddFiles.Click += (_, _) => AddFilesDialog();
        btnAddFolder.Click += (_, _) => AddFolderDialog();
        btnCheckAll.Click += (_, _) => SetAllChecked(true);
        btnCheckNone.Click += (_, _) => SetAllChecked(false);
        btnClear.Click += (_, _) => ClearList();
        btnAbout.Click += (_, _) => new AboutDialog().ShowDialog(this);
        _btnViewToggle.Click += (_, _) => SetThumbView(!_thumbView);
        _btnStart.Click += (_, _) => StartConversion();
        _btnStop.Click += (_, _) => StopConversion();
        _btnOpenOut.Click += (_, _) => OpenOutputDir();

        // 输出格式变化：压缩选项的可用性与说明文字随格式变化
        _formatCombo.SelectionChanged += (_, _) => UpdateCompressUi();

        // 压缩设置变化：实时联动可用性 + 保存到 config
        _cmbCompressMode.SelectedIndexChanged += (_, _) => OnCompressSettingChanged();
        _nudQuality.ValueChanged += (_, _) => SaveCompressConfig();
        _nudTargetSize.ValueChanged += (_, _) => SaveCompressConfig();
        _cmbTargetUnit.SelectedIndexChanged += (_, _) =>
        {
            _nudTargetSize.Maximum = _cmbTargetUnit.SelectedIndex == 1 ? 1024 : 102400;
            OnCompressSettingChanged();
        };
        _nudMinQuality.ValueChanged += (_, _) => SaveCompressConfig();
        _chkAllowResize.CheckedChanged += (_, _) => SaveCompressConfig();
        _chkKeepSmaller.CheckedChanged += (_, _) => SaveCompressConfig();
        _chkWebpSlow.CheckedChanged += (_, _) => OnCompressSettingChanged();
        _chkJpeg444.CheckedChanged += (_, _) => OnCompressSettingChanged();

        _list.ItemChecked += (_, e) =>
        {
            if (_suppressCheckedEvent) return;
            // 增量维护勾选计数：CheckedItems 属性会逐行发窗口消息，不能每次都问
            if (e.Item?.Tag is FileItem it && it.Checked != e.Item.Checked)
            {
                it.Checked = e.Item.Checked;
                _checkedCount += e.Item.Checked ? 1 : -1;
            }
            UpdateStats();
        };
        _list.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Delete && !_running)
            {
                RemoveSelected();
                e.Handled = true;
            }
            else if (e.Control && e.KeyCode == Keys.A)
            {
                // Ctrl+A：全选勾选框（不是选中行——勾选才是转换范围）
                SetAllChecked(true);
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
            else if (e.Control && e.Shift && e.KeyCode == Keys.A)
            {
                SetAllChecked(false);
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Space && _list.SelectedItems.Count > 0)
            {
                // 空格：切换当前选中行的勾选状态
                ToggleChecked(_list.SelectedItems.Cast<ListViewItem>().ToArray());
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        };

        BuildListContextMenu();
    }

    /// <summary>
    /// 列表右键菜单：把“勾选/全选/删除”等操作放到鼠标能直接点到的地方，
    /// 避免只能靠工具条按钮操作（缩略图视图下尤其需要）。
    /// </summary>
    private void BuildListContextMenu()
    {
        var menu = new ContextMenuStrip();

        var miCheck = new ToolStripMenuItem("勾选选中项", null, (_, _) =>
            SetChecked(_list.SelectedItems.Cast<ListViewItem>().ToArray(), true));
        var miUncheck = new ToolStripMenuItem("取消勾选选中项", null, (_, _) =>
            SetChecked(_list.SelectedItems.Cast<ListViewItem>().ToArray(), false));
        var miCheckAll = new ToolStripMenuItem("全选", null, (_, _) => SetAllChecked(true));
        var miCheckNone = new ToolStripMenuItem("全不选", null, (_, _) => SetAllChecked(false));
        var miInvert = new ToolStripMenuItem("反选", null, (_, _) => InvertChecked());
        var miRemove = new ToolStripMenuItem("删除勾选项", null, (_, _) => RemoveSelected());
        var miClear = new ToolStripMenuItem("清空列表", null, (_, _) => ClearList());

        menu.Items.AddRange(new ToolStripItem[]
        {
            miCheck, miUncheck, new ToolStripSeparator(),
            miCheckAll, miCheckNone, miInvert, new ToolStripSeparator(),
            miRemove, miClear,
        });

        // 打开菜单时按当前状态启用/禁用，避免点了没反应
        menu.Opening += (_, _) =>
        {
            var hasSelection = _list.SelectedItems.Count > 0;
            var hasChecked = _list.CheckedItems.Count > 0;
            var hasItems = _list.Items.Count > 0;

            miCheck.Enabled = hasSelection && !_running;
            miUncheck.Enabled = hasSelection && !_running;
            miCheckAll.Enabled = hasItems && !_running;
            miCheckNone.Enabled = hasChecked && !_running;
            miInvert.Enabled = hasItems && !_running;
            miRemove.Enabled = hasChecked && !_running;
            miClear.Enabled = hasItems && !_running;
        };

        _list.ContextMenuStrip = menu;
    }

    /// <summary>切换详情 / 缩略图视图。两视图共用同一批 ListViewItem，勾选状态天然保留。</summary>
    private void SetThumbView(bool thumb)
    {
        _thumbView = thumb;
        _list.BeginUpdate();
        try
        {
            _list.View = thumb ? View.LargeIcon : View.Details;
            _list.GridLines = !thumb;
            _btnViewToggle.Text = thumb ? "列表视图" : "缩略图视图";
            foreach (var item in _items)
            {
                // 切到缩略图视图才补图：详情视图根本不显示这些图
                if (thumb) EnsureThumb(item);
                ApplyItemPresentation(item);
            }
        }
        finally
        {
            _list.EndUpdate();
        }
        UpdateStats();
    }

    private void SetAllChecked(bool check)
    {
        if (_running) return;
        _suppressCheckedEvent = true;
        _list.BeginUpdate();
        try
        {
            foreach (ListViewItem row in _list.Items) row.Checked = check;
        }
        finally
        {
            _list.EndUpdate();
            _suppressCheckedEvent = false;
        }
        RecountChecked();
        UpdateStats();
        _statusLabel.Text = check
            ? (_list.Items.Count == 0 ? "列表为空" : $"已全选 {_list.Items.Count} 项")
            : "已取消全选";
    }

    /// <summary>批量设置指定行的勾选状态（右键菜单“勾选/取消勾选选中项”用）。</summary>
    private void SetChecked(IReadOnlyList<ListViewItem> rows, bool check)
    {
        if (_running || rows.Count == 0) return;
        _suppressCheckedEvent = true;
        _list.BeginUpdate();
        try
        {
            foreach (var row in rows) row.Checked = check;
        }
        finally
        {
            _list.EndUpdate();
            _suppressCheckedEvent = false;
        }
        RecountChecked();
        UpdateStats();
        _statusLabel.Text = (check ? "已勾选 " : "已取消勾选 ") + rows.Count + " 项";
    }

    /// <summary>切换指定行的勾选状态（空格键用，混合状态时统一勾上）。</summary>
    private void ToggleChecked(IReadOnlyList<ListViewItem> rows)
    {
        if (_running || rows.Count == 0) return;
        // 只要有未勾选的，就全部勾上；全都勾着才全部取消
        var target = rows.Any(r => !r.Checked);
        SetChecked(rows, target);
    }

    /// <summary>反选：已勾选的取消、未勾选的勾上。</summary>
    private void InvertChecked()
    {
        if (_running) return;
        _suppressCheckedEvent = true;
        _list.BeginUpdate();
        try
        {
            foreach (ListViewItem row in _list.Items) row.Checked = !row.Checked;
        }
        finally
        {
            _list.EndUpdate();
            _suppressCheckedEvent = false;
        }
        RecountChecked();
        UpdateStats();
        _statusLabel.Text = $"已反选（当前勾选 {_checkedCount} 项）";
    }

    /// <summary>
    /// 缩略图视图下用文字标记 + 颜色表示状态（图标视图不显示 SubItems）；
    /// 详情视图恢复纯文件名，状态仍在“状态”列。两视图统一用 ToolTip 显示完整信息。
    /// </summary>
    private void ApplyItemPresentation(FileItem item)
    {
        var row = item.Row;
        if (row == null) return;
        var name = Path.GetFileName(item.Path);

        if (_thumbView)
        {
            var mark = item.Status switch
            {
                "转换中" => "… ",
                "成功" => "✓ ",
                "失败" => "✗ ",
                "已停止" => "■ ",
                "已跳过" => "≈ ",
                "未达标" => "! ",
                _ => "",
            };
            row.Text = mark + name;
            row.ForeColor = item.Status switch
            {
                "成功" => Color.FromArgb(27, 127, 43),
                "失败" => Color.FromArgb(192, 57, 43),
                "未达标" => Color.FromArgb(186, 104, 0),
                "已跳过" => Color.FromArgb(120, 120, 120),
                _ => SystemColors.ControlText,
            };
        }
        else
        {
            row.Text = name;
            row.ForeColor = SystemColors.ControlText;
        }

        row.ToolTipText = name + "\n状态：" + item.Status
            + (string.IsNullOrEmpty(item.Message) ? "" : "：" + item.Message)
            + "\n路径：" + item.Path
            + "\n大小：" + FormatSize(item.Size);
    }

    private static Button NewButton(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Margin = new Padding(0, 0, 8, 0),
        Padding = new Padding(4, 2, 4, 2),
    };

    private static Label NewLabel(string text, int x, int y) => new()
    {
        Text = text,
        Location = new Point(x, y),
        AutoSize = true,
    };

    // ================= 拖拽 / 添加 =================

    protected override void OnDragEnter(DragEventArgs e)
    {
        base.OnDragEnter(e);
        e.Effect = e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    protected override void OnDragDrop(DragEventArgs e)
    {
        base.OnDragDrop(e);
        if (e.Data != null && e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            AddPaths(paths);
    }

    private void AddFilesDialog()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "添加文件（可多选）",
            Multiselect = true,
            Filter = BuildOpenFilter() + "|所有文件|*.*",
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
            AddPaths(dlg.FileNames);
    }

    private void AddFolderDialog()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "选择文件夹（将递归收集其中支持的图片文件）",
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
            AddPaths(new[] { dlg.SelectedPath });
    }

    /// <summary>把预设输入清单拼成文件对话框过滤器。</summary>
    private static string BuildOpenFilter()
    {
        return "图片与支持的格式|" + string.Join(";", FormatCatalog.AllPresetInputs.Select(e => "*." + e));
    }

    /// <summary>
    /// 加入文件/文件夹（文件夹递归收集，逐个容错）：
    /// - 扩展名在预设清单中 → 直接加入；
    /// - 不在 → 静默跳过（不弹窗），结束后在状态栏汇总 + 日志记明细；
    ///   拖整个目录时未知扩展名可能十几种，逐个询问会连弹十几次。
    /// - 按规范化完整路径去重。
    /// - 整个加入过程包在 BeginUpdate/EndUpdate 里，且循环内不做统计/重绘：
    ///   原来每个文件一次 Items.Add + 一次全表统计，拖入几千张时窗口会长时间假死。
    /// </summary>
    private void AddPaths(IEnumerable<string> paths)
    {
        var added = 0;
        var skipped = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        _list.BeginUpdate();
        _suppressCheckedEvent = true; // 逐行 Checked=true 会触发 ItemChecked，不能每行统计一次
        try
        {
            foreach (var p in paths)
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                try
                {
                    if (Directory.Exists(p))
                    {
                        foreach (var file in EnumerateSafe(p))
                            if (TryAddOne(file, skipped)) added++;
                    }
                    else if (File.Exists(p))
                    {
                        if (TryAddOne(p, skipped)) added++;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn("读取路径失败：" + p + " | " + ex.Message);
                }
            }
        }
        finally
        {
            _list.EndUpdate();
            _suppressCheckedEvent = false;
        }

        if (added > 0)
        {
            RecountChecked();
            UpdateStats();
            _statusLabel.Text = $"已加入 {added} 个文件" + SkippedHint(skipped);
            Logger.Info($"加入 {added} 个文件（列表共 {_items.Count} 项）" + SkippedLog(skipped));
        }
        else if (skipped.Count > 0)
        {
            // 一个都没加进来：说明只有不支持的类型，明确告诉用户跳过原因
            _statusLabel.Text = "未加入任何文件（扩展名不在支持范围内）" + SkippedHint(skipped);
            Logger.Info("未加入任何文件" + SkippedLog(skipped));
        }
    }

    /// <summary>尝试把一个文件加入列表；返回是否真的加入。</summary>
    private bool TryAddOne(string file, Dictionary<string, int> skipped)
    {
        var ext = Path.GetExtension(file).TrimStart('.').ToLowerInvariant();
        if (ext.Length == 0) return false;

        // 内置目录之外的扩展名默认不收：不弹窗、不打扰。
        if (!FormatCatalog.IsPresetInput(ext))
        {
            skipped[ext] = skipped.TryGetValue(ext, out var n) ? n + 1 : 1;
            return false;
        }

        string full;
        try { full = Path.GetFullPath(file); }
        catch { return false; }

        if (_itemIndex.ContainsKey(full)) return false; // 去重

        long size = 0;
        try { size = new FileInfo(full).Length; } catch { }

        var item = new FileItem { Path = full, Ext = ext, Size = size, Status = "待转换", Checked = true };
        var row = new ListViewItem(Path.GetFileName(full)) { Tag = item, Checked = true };
        row.SubItems.Add(Path.GetDirectoryName(full) ?? "");
        row.SubItems.Add("." + ext);
        row.SubItems.Add(FormatSize(size));
        row.SubItems.Add("待转换");
        item.Row = row;

        // 详情视图不显示 LargeImageList，没必要为它解码缩略图（切到缩略图视图时再补）
        row.ImageIndex = ThumbnailService.PlaceholderIndex;
        if (_thumbView) EnsureThumb(item);

        ApplyItemPresentation(item);

        _items.Add(item);
        _itemIndex[full] = item;
        _list.Items.Add(row);
        return true;
    }

    /// <summary>按需生成缩略图（同一文件只请求一次；失败项由服务缓存为占位图，不会反复重试）。</summary>
    private void EnsureThumb(FileItem item)
    {
        if (item.ThumbRequested || item.Row == null) return;
        item.ThumbRequested = true;
        var row = item.Row;
        row.ImageIndex = _thumbs.GetIndex(item.Path, idx =>
        {
            if (row.ListView != null) row.ImageIndex = idx;
        });
    }

    /// <summary>被跳过的未知扩展名汇总（状态栏一行，最多列 4 种）。</summary>
    private static string SkippedHint(Dictionary<string, int> skipped)
    {
        if (skipped.Count == 0) return "";
        var total = skipped.Values.Sum();
        var names = skipped.Keys
            .OrderByDescending(k => skipped[k])
            .Take(4)
            .Select(k => "." + k)
            .ToList();
        var more = skipped.Count > names.Count ? " 等 " + skipped.Count + " 种" : "";
        return $"；已跳过 {total} 个不支持的格式（{string.Join("、", names)}{more}）";
    }

    /// <summary>日志里的跳过明细（全部扩展名 + 各自数量）。</summary>
    private static string SkippedLog(Dictionary<string, int> skipped)
    {
        if (skipped.Count == 0) return "";
        var detail = string.Join(", ", skipped.OrderByDescending(kv => kv.Value)
            .Select(kv => "." + kv.Key + " x" + kv.Value));
        return $" | 跳过不支持的格式：{detail}";
    }

    /// <summary>递归枚举文件（流式产出，不先把整棵目录树收进 List），单个子目录无权限时跳过。</summary>
    private static IEnumerable<string> EnumerateSafe(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            var files = Array.Empty<string>();
            var dirs = Array.Empty<string>();
            try
            {
                files = Directory.GetFiles(dir);
                dirs = Directory.GetDirectories(dir);
            }
            catch
            {
                // 无权限/路径过长等：跳过该目录
            }

            foreach (var f in files) yield return f;
            foreach (var d in dirs) stack.Push(d);
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024.0).ToString("0.##") + " MB";
        return (bytes / 1024.0 / 1024.0 / 1024.0).ToString("0.##") + " GB";
    }

    /// <summary>删除勾选项（与视图无关；勾选框 = 本次操作范围）。</summary>
    private void RemoveSelected()
    {
        _suppressCheckedEvent = true;
        try
        {
            // 先快照：CheckedItems 是实时集合，边遍历边移除会漏项
            foreach (var row in _list.CheckedItems.Cast<ListViewItem>().ToArray())
            {
                if (row.Tag is not FileItem item) continue;
                _items.Remove(item);
                _itemIndex.Remove(item.Path);
                AdjustStatusCounters(item, null); // 从统计里扣掉
                row.Remove();
            }
        }
        finally
        {
            _suppressCheckedEvent = false;
        }
        RecountChecked();
        UpdateStats();
    }

    private void ClearList()
    {
        if (_running) return;
        _suppressCheckedEvent = true;
        _items.Clear();
        _itemIndex.Clear();
        _list.Items.Clear();
        _thumbs.Clear();
        _checkedCount = 0;
        _okCount = 0;
        _failCount = 0;
        _skipCount = 0;
        _notReachedCount = 0;
        _suppressCheckedEvent = false;
        UpdateStats();
        _statusLabel.Text = "列表已清空";
    }

    // ================= 转换 =================

    /// <summary>
    /// 非阻断提示：只写状态栏 + 日志，不弹窗。
    /// 本工具定位是“小而方便的绿色软件”，能不打断就不打断——校验失败、结果统计
    /// 这类信息一律走状态栏，弹窗只留给真正需要用户立刻处理的致命错误。
    /// </summary>
    private void Notify(string message, bool warn = false)
    {
        if (!IsDisposed && IsHandleCreated) _statusLabel.Text = message;
        if (warn) Logger.Warn(message);
        else Logger.Info(message);
    }

    private void StartConversion()
    {
        if (_running) return;

        if (_gmPath == null)
        {
            Notify("转换组件未就绪，无法转换（请检查程序目录是否完整）", warn: true);
            return;
        }

        var ext = _formatCombo.SelectedExt!; // 空值在下面统一拦截
        if (string.IsNullOrEmpty(ext))
        {
            Notify("请先选择输出格式");
            return;
        }

        // 防御性拦截：UI 已置灰，这里再拦一次，避免“选了必然失败”
        if (_catalog.CanWrite(ext!) == false)
        {
            Notify($"当前版本不支持输出 .{ext} 格式，请更换输出格式", warn: true);
            return;
        }

        if (_items.Count == 0)
        {
            Notify("列表为空：请把图片拖进窗口，或使用“添加文件 / 添加文件夹”");
            return;
        }

        var resizeMode = ResizeModeFromUi();
        if (resizeMode != "none" && _nudResize.Value <= 0)
        {
            Notify("请先设置缩放像素值");
            return;
        }

        // 勾选框 = 本次转换范围；已成功的项自动跳过（重转请清空列表重新添加）
        var targets = _list.CheckedItems.Cast<ListViewItem>()
            .Select(r => r.Tag as FileItem)
            .Where(i => i != null && i.Status != "成功")
            .Select(i => i!)
            .ToList();
        if (targets.Count == 0)
        {
            Notify("请先勾选要转换的文件（勾选框 = 本次转换范围，Ctrl+A 全选）");
            return;
        }

        // ---- 组装任务 ----
        _runMap.Clear();
        var jobs = new List<ConversionJob>();
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // 本批已占用的输出名（C2）
        var outputDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var autoNumber = _chkAutoNumber.Checked;

        foreach (var it in targets)
        {
            var outDir = OutputPathResolver.GetOutputDir(it.Path, _chkCustomDir.Checked, _txtCustomDir.Text);
            var final = OutputPathResolver.ResolveFile(
                outDir, it.Path, ext, _chkKeepName.Checked, autoNumber, reserved);
            reserved.Add(final);
            outputDirs.Add(Path.GetDirectoryName(final) ?? outDir);

            var sequence = OutputPathResolver.UsesSequence(ext, _chkAllFrames.Checked)
                ? OutputPathResolver.SequencePattern(final)
                : null;

            var job = new ConversionJob
            {
                InputPath = it.Path,
                OutputPath = final,
                SequencePattern = sequence,
                InputBytes = it.Size,
            };
            jobs.Add(job);
            _runMap[job] = it;
            SetItemStatus(it, "待转换", null);
            if (it.Row != null) it.Row.SubItems[4].Text = "待转换";
            ApplyItemPresentation(it);
        }

        // 输出目录可写性预检：一次问清楚，别让每个文件都失败一遍（只写状态栏，不弹窗）
        foreach (var dir in outputDirs)
        {
            if (TryPrepareDirectory(dir, out var dirError)) continue;
            Notify($"输出目录不可写：{dir}（{dirError}）", warn: true);
            return;
        }

        var options = new ConversionOptions(
            GmPath: _gmPath,
            Quality: (int)_nudQuality.Value,
            KeepExif: _chkKeepExif.Checked,
            AllFrames: _chkAllFrames.Checked,
            ResizeMode: resizeMode,
            ResizeValue: (int)_nudResize.Value,
            Concurrency: (int)_nudConcurrent.Value,
            TimeoutSeconds: _config.TimeoutSeconds,
            Compression: BuildCompressionOptions());

        _runTotal = jobs.Count;
        _runDone = 0;
        _ = RunAsync(jobs, options);
    }

    /// <summary>输出目录预检：能建目录、能写文件才算通过（只创建一次临时文件，开销可忽略）。</summary>
    private static bool TryPrepareDirectory(string dir, out string error)
    {
        error = "";
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".tuzhuan-write-test-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private async Task RunAsync(List<ConversionJob> jobs, ConversionOptions options)
    {
        _running = true;
        SetRunningUi(true);
        _cts = new CancellationTokenSource();

        try
        {
            _statusLabel.Text = $"正在转换 {jobs.Count} 项…";
            Logger.Info($"开始批量转换：{jobs.Count} 项，并发 {options.Concurrency}，单文件超时 {options.TimeoutSeconds}s，" +
                        $"压缩模式 {options.Compression.Mode}");
            var summary = await _conversion.RunAsync(jobs, options, _cts.Token);

            // 收尾：把最后一批状态立刻刷到界面，别等定时器
            OnFlushTick(null, EventArgs.Empty);

            if (summary.Failed > 0) _hadFailures = true;
            if (!IsDisposed) ShowSummary(summary);
        }
        catch (Exception ex)
        {
            // 意料之外的异常才弹窗（正常失败都在列表里逐项显示）
            Logger.Error("批量转换异常", ex);
            if (!IsDisposed)
                MessageBox.Show(this, "转换过程出现异常：" + ex.Message + "\n\n详细日志：" + AppPaths.LogsDir,
                    "图转", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            _running = false;
            // 窗口可能已在转换期间关闭：先做状态清理，再决定是否触碰控件。
            // 注意：这里不再改状态栏文案——结果摘要由 ShowSummary 写好了，别覆盖掉。
            if (!IsDisposed && IsHandleCreated)
            {
                SetRunningUi(false);
                UpdateStats();
            }
        }
    }

    private void StopConversion()
    {
        try
        {
            _cts?.Cancel();
            _statusLabel.Text = "正在停止…";
            Logger.Info("用户请求停止转换");
        }
        catch (Exception ex)
        {
            Logger.Warn("停止转换失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 单项状态回写（可能来自线程池线程）。
    /// 只入队 + 触发 200ms 合并刷新：原来每项一次 BeginInvoke + 一次全表统计，
    /// 1000 项就是上千次重绘与全表扫描（O(n²)），UI 线程会被彻底占住。
    /// </summary>
    private void OnJobUpdated(ConversionJob job)
    {
        if (IsDisposed) return;
        lock (_pendingJobLock) _pendingJobs.Add(job);

        if (Interlocked.Exchange(ref _flushScheduled, 1) == 1) return; // 已排队
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(StartFlushTimer)); }
            catch { Interlocked.Exchange(ref _flushScheduled, 0); }
            return;
        }
        StartFlushTimer();
    }

    private void StartFlushTimer()
    {
        if (IsDisposed) return;
        if (!_flushTimer.Enabled) _flushTimer.Start();
    }

    /// <summary>定时器到点：一次性把这段时间内所有状态变化写进 ListView。</summary>
    private void OnFlushTick(object? sender, EventArgs e)
    {
        _flushTimer.Stop();
        Interlocked.Exchange(ref _flushScheduled, 0);

        // 关闭过程中定时器仍可能触发一次：控件已释放就什么都不做
        if (IsDisposed || _list.IsDisposed) return;

        List<ConversionJob> batch;
        lock (_pendingJobLock)
        {
            if (_pendingJobs.Count == 0) return;
            batch = new List<ConversionJob>(_pendingJobs);
            _pendingJobs.Clear();
        }

        _list.BeginUpdate();
        _suppressCheckedEvent = true;
        try
        {
            foreach (var job in batch) ApplyJobToRow(job);
        }
        finally
        {
            _suppressCheckedEvent = false;
            _list.EndUpdate();
        }

        UpdateStats();
        if (_running) UpdateProgressText();
    }

    private void ApplyJobToRow(ConversionJob job)
    {
        if (!_runMap.TryGetValue(job, out var item) || item.Row == null) return;

        var terminal = job.Status is "成功" or "失败" or "已停止" or "已跳过" or "未达标";
        SetItemStatus(item, job.Status, job.Message);
        if (terminal) _runDone++;

        item.Row.SubItems[4].Text = string.IsNullOrEmpty(item.Message)
            ? item.Status
            : item.Status + "：" + item.Message;

        // 完成项取消勾选 = 剩余待办一目了然（直接维护计数，避免每 200ms 全表重算）
        if (job.Status is "成功" or "已跳过" or "未达标" && item.Checked)
        {
            item.Checked = false;
            item.Row.Checked = false;
            _checkedCount--;
        }
        ApplyItemPresentation(item);
    }

    private void UpdateProgressText()
    {
        var text = $"正在转换 {_runDone}/{_runTotal}（成功 {_okCount}，失败 {_failCount}";
        if (_skipCount > 0) text += $"，跳过 {_skipCount}";
        if (_notReachedCount > 0) text += $"，未达标 {_notReachedCount}";
        _statusLabel.Text = text + "）…";
    }

    /// <summary>
    /// 转换结果：写状态栏，**不弹窗**（结果在列表里逐项可见，失败原因也在“状态”列）。
    /// 有失败项时状态栏变成可点击链接，点一下打开日志目录看明细。
    /// </summary>
    private void ShowSummary(ConversionSummary summary)
    {
        if (IsDisposed) return;

        var text = $"转换完成：成功 {summary.Success}，失败 {summary.Failed}";
        if (summary.Stopped > 0) text += $"，停止 {summary.Stopped}";
        if (summary.Skipped > 0) text += $"，跳过 {summary.Skipped}";
        if (summary.NotReached > 0) text += $"，未达标 {summary.NotReached}";

        if (summary.InputBytes > 0 && summary.OutputBytes > 0)
        {
            var pct = (1 - (double)summary.OutputBytes / summary.InputBytes) * 100;
            text += $"｜{ConversionSummary.Fmt(summary.InputBytes)} → {ConversionSummary.Fmt(summary.OutputBytes)}" +
                    $"（{(pct >= 0 ? "-" : "+")}{Math.Abs(pct):0.#}%）";
        }

        if (summary.Failed > 0) text += "｜点此查看日志";

        _statusLabel.Text = text;
        _statusLabel.IsLink = summary.Failed > 0;
        _statusLabel.ToolTipText = summary.Failed > 0 ? "点击打开日志目录" : "";
        _statusLinkText = summary.Failed > 0 ? text : null;
        Logger.Info(text.Replace("｜点此查看日志", ""));
    }

    /// <summary>打开日志目录（状态栏“点此查看日志”用）。</summary>
    private void OpenLogsDir()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogsDir);
            Process.Start(new ProcessStartInfo { FileName = AppPaths.LogsDir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Warn("打开日志目录失败：" + ex.Message);
        }
    }

    private void SetRunningUi(bool running)
    {
        _btnStart.Enabled = !running;
        _btnStop.Enabled = running;
        _formatCombo.Enabled = !running;
        _chkCustomDir.Enabled = !running;
        _txtCustomDir.Enabled = !running && _chkCustomDir.Checked;
        _btnBrowseDir.Enabled = !running && _chkCustomDir.Checked;
        _chkKeepName.Enabled = !running;
        _chkAutoNumber.Enabled = !running;
        _chkKeepExif.Enabled = !running;
        _chkAllFrames.Enabled = !running;
        _cmbResize.Enabled = !running;
        _nudResize.Enabled = !running && _cmbResize.SelectedIndex > 0;
        _nudConcurrent.Enabled = !running;
        UpdateCompressUi(); // 压缩控件按“运行中 + 当前格式”重新联动
    }

    private void UpdateStats()
    {
        var text = $"共 {_items.Count} 项 | 已勾选 {_checkedCount}";
        if (_okCount > 0) text += $" | 成功 {_okCount}";
        if (_failCount > 0) text += $" | 失败 {_failCount}";
        if (_skipCount > 0) text += $" | 跳过 {_skipCount}";
        if (_notReachedCount > 0) text += $" | 未达标 {_notReachedCount}";
        _statsLabel.Text = text;

        // 空列表时显示拖放引导
        if (_lblEmpty != null && !_lblEmpty.IsDisposed) _lblEmpty.Visible = _items.Count == 0;
    }

    /// <summary>状态列吃掉剩余宽度：默认窗口下不出现横向滚动条，窄窗口也不会把状态挤没。</summary>
    private void FitStatusColumn()
    {
        if (_list == null || _list.IsDisposed || _list.Columns.Count < 5) return;

        var fixedWidth = 0;
        for (var i = 0; i < 4; i++) fixedWidth += _list.Columns[i].Width;

        var available = _list.ClientSize.Width - fixedWidth - 2;
        var width = Math.Max(170, available);
        if (_list.Columns[4].Width != width) _list.Columns[4].Width = width;
    }

    /// <summary>重算勾选数并同步每项的镜像状态（批量勾选/删除后调用一次）。</summary>
    private void RecountChecked()
    {
        var n = 0;
        foreach (var it in _items)
        {
            var c = it.Row?.Checked ?? false;
            it.Checked = c;
            if (c) n++;
        }
        _checkedCount = n;
    }

    /// <summary>
    /// 状态变更 + 增量计数：状态计数是 O(1) 的，不必每次遍历 _items 重新数
    /// （原实现每次状态更新都做两次全表 Count，批量转换时是 O(n²)）。
    /// </summary>
    private void SetItemStatus(FileItem item, string status, string? message)
    {
        AdjustStatusCounters(item, status);
        item.Status = status;
        item.Message = message;
    }

    /// <summary>newStatus 为 null 表示该项被移出列表，只扣旧状态。</summary>
    private void AdjustStatusCounters(FileItem item, string? newStatus)
    {
        switch (item.Status)
        {
            case "成功": _okCount--; break;
            case "失败": _failCount--; break;
            case "已跳过": _skipCount--; break;
            case "未达标": _notReachedCount--; break;
        }

        switch (newStatus)
        {
            case "成功": _okCount++; break;
            case "失败": _failCount++; break;
            case "已跳过": _skipCount++; break;
            case "未达标": _notReachedCount++; break;
        }
    }

    private string ResizeModeFromUi() => _cmbResize.SelectedIndex switch
    {
        1 => "width",
        2 => "height",
        3 => "maxedge",
        _ => "none",
    };

    // ================= 压缩设置 =================

    private string CompressModeFromUi() => _cmbCompressMode.SelectedIndex switch
    {
        1 => "quality",
        2 => "targetsize",
        _ => "none",
    };

    /// <summary>UI 上的目标大小 → 字节数（单位 KB/MB）。</summary>
    private long TargetBytesFromUi()
    {
        var value = (long)_nudTargetSize.Value;
        return _cmbTargetUnit.SelectedIndex == 1 ? value * 1024 * 1024 : value * 1024;
    }

    private CompressionOptions BuildCompressionOptions() => new(
        Mode: CompressModeFromUi(),
        TargetBytes: TargetBytesFromUi(),
        MinQuality: (int)_nudMinQuality.Value,
        AllowResize: _chkAllowResize.Checked,
        KeepSmallerOnly: _chkKeepSmaller.Checked,
        ChromaSubsampling: _chkJpeg444.Checked ? "444" : "420",
        WebpSlowMethod: _chkWebpSlow.Checked,
        PngMaxCompression: _config.PngMaxCompression);

    /// <summary>压缩设置变化：联动控件 + 立即落盘（下次启动保持一致）。</summary>
    private void OnCompressSettingChanged()
    {
        UpdateCompressUi();
        SaveCompressConfig();
    }

    private void SaveCompressConfig()
    {
        if (_suppressCompressSave) return;
        _config.Quality = (int)_nudQuality.Value;
        _config.CompressMode = CompressModeFromUi();
        _config.TargetSizeBytes = (int)Math.Min(TargetBytesFromUi(), int.MaxValue);
        _config.TargetSizeMinQuality = (int)_nudMinQuality.Value;
        _config.TargetSizeAllowResize = _chkAllowResize.Checked;
        _config.KeepSmallerOnly = _chkKeepSmaller.Checked;
        _config.JpegChromaSubsampling = _chkJpeg444.Checked ? "444" : "420";
        _config.WebpSlowMethod = _chkWebpSlow.Checked;
        _config.Save();
    }

    /// <summary>
    /// 按目标格式的实测能力联动压缩控件：
    /// - 只有 JPG/WebP 能按质量/按大小压（quality 单调影响体积）；
    /// - PNG 只能“最高压缩档 + 去元数据”（无损，quality 即 zlib 档位）；
    /// - 其余格式没有有效参数，整组禁用，避免用户白点。
    /// </summary>
    private void UpdateCompressUi()
    {
        var ext = (_formatCombo.SelectedExt ?? "").TrimStart('.').ToLowerInvariant();
        var lossy = OutputPathResolver.IsLossyTarget(ext);
        var isPng = ext == "png";
        var canTarget = OutputPathResolver.SupportsTargetSize(ext);
        var canCompress = OutputPathResolver.HasCompressionKnobs(ext);

        var mode = CompressModeFromUi();
        if (!canCompress && _cmbCompressMode.SelectedIndex != 0)
        {
            _cmbCompressMode.SelectedIndex = 0;
            mode = "none";
        }
        // 该格式做不了“按目标大小”（如 PNG）：自动退回“按质量”，别让用户对着灰控件发呆
        if (mode == "targetsize" && !canTarget)
        {
            _cmbCompressMode.SelectedIndex = 1;
            mode = "quality";
        }

        _cmbCompressMode.Enabled = !_running && canCompress;
        _lblQuality.Enabled = _nudQuality.Enabled = !_running && lossy && mode == "quality";
        _lblTarget.Enabled = _nudTargetSize.Enabled = _cmbTargetUnit.Enabled =
            !_running && canTarget && mode == "targetsize";
        _lblMinQuality.Enabled = _nudMinQuality.Enabled = !_running && canTarget && mode == "targetsize";
        _chkAllowResize.Enabled = !_running && canTarget && mode == "targetsize";
        _chkKeepSmaller.Enabled = !_running && canCompress;
        _chkWebpSlow.Enabled = !_running && ext == "webp";
        _chkJpeg444.Enabled = !_running && lossy && ext != "webp";

        // 两个进阶选项互斥（一个 WebP 专用、一个 JPG 专用），只显示适用的那个
        _chkWebpSlow.Visible = ext == "webp";
        _chkJpeg444.Visible = lossy && ext != "webp";

        _lblCompressHint.Text = ext switch
        {
            "jpg" or "jpeg" or "jpe" or "jfif" =>
                "JPG 有损：质量越低体积越小（85 档约比 95 档小 40%）。"
                + "同格式重编码会再次损失画质；4:4:4 采样更清晰但体积大。",
            "webp" =>
                "WebP 有损：质量越低体积越小；勾选“更小体积”用慢速编码，同质量约再小 11%~18%。",
            "png" =>
                "PNG 无损：只做最高压缩档与去元数据，画质完全不变（体积约小 3%）；"
                + "要按大小压缩请改 JPG/WebP。",
            _ =>
                "该格式没有有效压缩参数，压缩选项已禁用（可改用 JPG/WebP，或用“缩放”减体积）。",
        };
    }

    // ================= 输出目录 / 其他格式 =================

    private void BrowseOutputDir()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "选择输出目录",
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
            _txtCustomDir.Text = dlg.SelectedPath;
    }

    private void OpenOutputDir()
    {
        string dir;
        if (_chkCustomDir.Checked && !string.IsNullOrWhiteSpace(_txtCustomDir.Text))
        {
            dir = _txtCustomDir.Text.Trim();
        }
        else
        {
            var first = _items.FirstOrDefault();
            if (first == null)
            {
                dir = AppPaths.BaseDir;
            }
            else
            {
                var srcDir = Path.GetDirectoryName(Path.GetFullPath(first.Path)) ?? AppPaths.BaseDir;
                dir = Path.Combine(srcDir, "Converted");
            }
        }

        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Warn("打开输出目录失败：" + ex.Message);
            Notify("无法打开目录：" + dir, warn: true);
        }
    }

    /// <summary>“其他（从 gm 列表选择）”：列出当前 gm 全部可写格式。</summary>
    private void PickOtherFormat()
    {
        using var dlg = new OtherFormatDialog(_catalog);
        if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dlg.SelectedExt))
        {
            _formatCombo.SetCustomFormat(dlg.SelectedExt!, dlg.SelectedExt!.ToUpperInvariant());
        }
    }

    // ================= 聚合窗口（单实例） =================

    private void StartAggregationTimer()
    {
        if (!IsDisposed && !_aggTimer.Enabled) _aggTimer.Start();
    }

    /// <summary>500ms 到点：合并窗口期内收到的全部文件 → 入队 → 窗口置顶。</summary>
    private void OnAggregationTick(object? sender, EventArgs e)
    {
        _aggTimer.Stop();
        List<string> batch;
        lock (_pendingLock)
        {
            batch = new List<string>(_pendingFiles);
            _pendingFiles.Clear();
        }

        if (batch.Count > 0) AddPaths(batch);
        BringToForeground();
    }

    private void BringToForeground()
    {
        try
        {
            // 已隐藏到托盘（或 --minimized 静默启动）：先把窗口唤出来
            if (!Visible)
            {
                ShowMainWindow();
                return;
            }
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            TopMost = true;
            TopMost = false;
            BringToFront();
        }
        catch
        {
            // 忽略窗口激活失败
        }
    }

    // ================= 配置 / 生命周期 =================

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (!_firstShown) return;
        _firstShown = false;

        // 允许管道线程封送到 UI，并启动首个聚合窗口（含启动时自带的 --convert 文件）
        _uiReady = true;
        bool hasPending;
        lock (_pendingLock) hasPending = _pendingFiles.Count > 0;
        if (hasPending) StartAggregationTimer();

        // gm 缺失/能力不足的明确提示（不崩溃、不联网）；
        // --minimized 静默启动时不弹模态框，只记状态栏与日志。
        // 这是唯一会在启动时打扰用户的弹窗——组件缺失等于整个软件不可用，必须让人看见。
        if (_gmPath == null)
        {
            _statusLabel.Text = "转换组件未就绪 —— 无法转换";
            if (!_startMinimized)
            {
                MessageBox.Show(this,
                    "转换组件未就绪，无法转换。\n\n" +
                    "请重新解压完整的「图转」程序包，确保 TuZhuan.exe 所在目录内容完整。\n\n" +
                    "本程序不会自动联网下载。放置后请重启程序。",
                    "图转", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            return;
        }

        if (!_catalog.ProbeSucceeded)
        {
            _statusLabel.Text = "格式支持检测失败：" + (_catalog.ProbeError ?? "未知");
            Logger.Warn("格式支持检测失败：" + _catalog.ProbeError);
            return;
        }

        // 预设格式都是当前引擎确实可写的常见格式，不再检查已移除的 HEIC/AVIF/JXL。
        _statusLabel.Text = $"就绪（可用输出格式 {_catalog.WritableCount} 种）";
    }

    /// <summary>UI → 配置（关闭时保存到程序同目录 config.json）。</summary>
    private void SaveConfigFromUi()
    {
        if (_formatCombo.SelectedExt != null) _config.OutputFormat = _formatCombo.SelectedExt;
        _config.Quality = (int)_nudQuality.Value;
        _config.CompressMode = CompressModeFromUi();
        _config.TargetSizeBytes = (int)Math.Min(TargetBytesFromUi(), int.MaxValue);
        _config.TargetSizeMinQuality = (int)_nudMinQuality.Value;
        _config.TargetSizeAllowResize = _chkAllowResize.Checked;
        _config.KeepSmallerOnly = _chkKeepSmaller.Checked;
        _config.JpegChromaSubsampling = _chkJpeg444.Checked ? "444" : "420";
        _config.WebpSlowMethod = _chkWebpSlow.Checked;
        _config.UseCustomOutputDir = _chkCustomDir.Checked;
        _config.CustomOutputDir = _txtCustomDir.Text;
        _config.KeepOriginalFileName = _chkKeepName.Checked;
        _config.AutoNumberOnConflict = _chkAutoNumber.Checked;
        _config.KeepExif = _chkKeepExif.Checked;
        _config.ConvertAllFrames = _chkAllFrames.Checked;
        _config.ResizeMode = ResizeModeFromUi();
        _config.ResizeValue = (int)_nudResize.Value;
        _config.Concurrency = (int)_nudConcurrent.Value;
        _config.ThumbView = _thumbView;
        _config.QuickConvertEnabled = _chkQuick.Checked;
        if (_cmbQuickFormat.SelectedItem is QuickFormatItem qi) _config.QuickConvertFormat = qi.Ext;
        _config.Save();
    }

    /// <summary>
    /// 右键快捷转换设置变化：
    /// 勾选“启用”= 注册右键菜单，取消勾选 = 全部注销（与托盘“注册右键菜单”同一个开关）；
    /// 只改目标格式时（已启用）会重写一遍菜单文字。
    /// </summary>
    private void OnQuickSettingChanged()
    {
        if (_suppressQuickEvent) return;

        if (_cmbQuickFormat.SelectedItem is QuickFormatItem item)
            _config.QuickConvertFormat = item.Ext;

        ApplyContextMenuState(_chkQuick.Checked);
    }

    /// <summary>在快捷格式下拉中选中配置里的格式（预设外则临时补一项）。</summary>
    private void SelectQuickFormat(string ext)
    {
        ext = (ext ?? "").TrimStart('.').ToLowerInvariant();
        if (ext.Length == 0) ext = "png";

        foreach (var obj in _cmbQuickFormat.Items)
        {
            if (obj is QuickFormatItem it &&
                string.Equals(it.Ext, ext, StringComparison.OrdinalIgnoreCase))
            {
                _cmbQuickFormat.SelectedItem = it;
                return;
            }
        }

        var custom = new QuickFormatItem { Display = FormatCatalog.ShortDisplayName(ext), Ext = ext };
        _cmbQuickFormat.Items.Add(custom);
        _cmbQuickFormat.SelectedItem = custom;
    }

    /// <summary>配置 → UI（启动时恢复上次设置）。</summary>
    private void ApplyConfigToUi()
    {
        _suppressCompressSave = true; // 恢复过程中不要边设边写盘
        try
        {
            ApplyConfigToUiCore();
        }
        finally
        {
            _suppressCompressSave = false;
        }
    }

    private void ApplyConfigToUiCore()
    {
        _formatCombo.SelectExt(_config.OutputFormat);
        _nudQuality.Value = _config.Quality;

        // 压缩：先定单位与数值，再选模式（模式变化会触发联动刷新）
        var targetBytes = _config.TargetSizeBytes;
        if (targetBytes >= 1024 * 1024)
        {
            _cmbTargetUnit.SelectedIndex = 1;
            _nudTargetSize.Maximum = 1024;
            _nudTargetSize.Value = Math.Min(1024, Math.Max(1, targetBytes / (1024 * 1024)));
        }
        else
        {
            _cmbTargetUnit.SelectedIndex = 0;
            _nudTargetSize.Maximum = 102400;
            _nudTargetSize.Value = targetBytes > 0
                ? Math.Min(102400, Math.Max(1, targetBytes / 1024))
                : 500;
        }
        _nudMinQuality.Value = _config.TargetSizeMinQuality;
        _chkAllowResize.Checked = _config.TargetSizeAllowResize;
        _chkKeepSmaller.Checked = _config.KeepSmallerOnly;
        _chkWebpSlow.Checked = _config.WebpSlowMethod;
        _chkJpeg444.Checked = string.Equals(_config.JpegChromaSubsampling, "444", StringComparison.OrdinalIgnoreCase);
        _cmbCompressMode.SelectedIndex = _config.CompressMode switch
        {
            "quality" => 1,
            "targetsize" => 2,
            _ => 0,
        };

        _chkCustomDir.Checked = _config.UseCustomOutputDir;
        _txtCustomDir.Text = _config.CustomOutputDir;
        _chkKeepName.Checked = _config.KeepOriginalFileName;
        _chkAutoNumber.Checked = _config.AutoNumberOnConflict;
        _chkKeepExif.Checked = _config.KeepExif;
        _chkAllFrames.Checked = _config.ConvertAllFrames;
        _cmbResize.SelectedIndex = _config.ResizeMode switch
        {
            "width" => 1,
            "height" => 2,
            "maxedge" => 3,
            _ => 0,
        };
        if (_config.ResizeValue >= 1) _nudResize.Value = _config.ResizeValue;
        _nudConcurrent.Value = _config.Concurrency;

        // 右键快捷转换：恢复开关与目标格式（抑制事件，避免启动时重复保存/重注册）
        _suppressQuickEvent = true;
        try
        {
            _chkQuick.Checked = _config.QuickConvertEnabled;
            SelectQuickFormat(_config.QuickConvertFormat);
        }
        finally
        {
            _suppressQuickEvent = false;
        }

        UpdateCompressUi();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // 点 X（用户关闭）且非托盘“退出”：不退出，隐藏到系统托盘继续驻留。
        // 说明：鼠标点 X 会走 WM_SYSCOMMAND/SC_CLOSE → CloseReason.UserClosing；
        // 直接投递 WM_CLOSE（脚本/自动化/某些外壳）时 CloseReason 为 None，也按“点 X”处理。
        // 系统关机/注销（WindowsShutDown）、任务管理器结束（TaskManagerClosing）照常真正退出。
        if (!_reallyClosing &&
            (e.CloseReason == CloseReason.UserClosing || e.CloseReason == CloseReason.None))
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        if (_running)
        {
            var r = MessageBox.Show(this,
                "正在转换，确定要退出吗？（未完成的任务将被停止）",
                "图转", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes)
            {
                e.Cancel = true;
                _reallyClosing = false; // 取消退出：恢复“X 只隐藏”的默认行为
                base.OnFormClosing(e);
                return;
            }
            try { _cts?.Cancel(); } catch { /* 忽略 */ }
        }

        SaveConfigFromUi();
        Logger.Info("图转退出（退出码 " + SessionExitCode + "）");
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _thumbs?.Dispose(); } catch { /* 忽略 */ }
            try { _aggTimer?.Dispose(); } catch { /* 忽略 */ }
            try { _flushTimer?.Dispose(); } catch { /* 忽略 */ }
            try { _tray?.Dispose(); } catch { /* 忽略 */ }
            try { _trayMenu?.Dispose(); } catch { /* 忽略 */ }
        }
        base.Dispose(disposing);

        // 图标必须在托盘与窗口都释放之后再销毁，否则会留下失效的 HICON
        if (disposing)
        {
            try { _trayIcon?.Dispose(); } catch { /* 忽略 */ }
            try { _formIcon?.Dispose(); } catch { /* 忽略 */ }
        }
    }
}
