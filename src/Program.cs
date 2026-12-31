using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TytDownloader;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == "--add-firewall-rules")
            return Firewall.RunElevatedSetup();
        if (args.Length >= 1 && args[0] == "--selftest")
            return SelfTest.Run(args.Length >= 2 ? args[1] : "selftest-out");

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Write("UI exception: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("unhandled: " + e.ExceptionObject);

        // single instance: forward link/file args to the running window
        using var mutex = new Mutex(true, "tyt-downloader-single", out bool isNew);
        string? openArg = args.FirstOrDefault(a => !a.StartsWith("--"));
        if (!isNew)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", "tyt-downloader-pipe", PipeDirection.Out);
                pipe.Connect(2000);
                using var w = new StreamWriter(pipe);
                w.WriteLine(openArg ?? "");
            }
            catch { }
            return 0;
        }

        var settings = Settings.Load();
        var form = new MainForm(settings, openArg);
        Application.Run(form);
        return 0;
    }

    public static string CommitShort
    {
        get
        {
            var v = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
            var sha = v.Split('+').LastOrDefault() ?? "";
            return sha.Length >= 6 ? sha[..6] : (v.Length >= 6 ? v[..6] : "dev");
        }
    }
    public const string ReleaseUrl = "https://github.com/9602894/tyt-downloader/releases";
}

public static class Theme
{
    public static readonly Color Bg = Color.FromArgb(24, 27, 34);
    public static readonly Color Panel = Color.FromArgb(34, 39, 49);
    public static readonly Color Panel2 = Color.FromArgb(43, 50, 63);
    public static readonly Color Text = Color.FromArgb(240, 244, 250);
    public static readonly Color Muted = Color.FromArgb(158, 170, 188);
    public static readonly Color Accent = Color.FromArgb(88, 166, 255);
    public static readonly Color Accent2 = Color.FromArgb(64, 132, 235);
    public static readonly Color Border = Color.FromArgb(58, 66, 82);
    public static readonly Font FontMain = new("Microsoft YaHei UI", 10f);
    public static readonly Font FontSmall = new("Microsoft YaHei UI", 9f);
    public static readonly Font FontTitle = new("Microsoft YaHei UI", 15f, FontStyle.Bold);

    public static Button Btn(string text, bool primary = false)
    {
        var b = new Button
        {
            Text = text, AutoSize = true, Height = 34, Padding = new Padding(12, 0, 12, 0),
            FlatStyle = FlatStyle.Flat, Font = FontMain, Cursor = Cursors.Hand,
            BackColor = primary ? Accent2 : Panel2,
            ForeColor = primary ? Color.White : Text,
        };
        b.FlatAppearance.BorderColor = Border;
        b.FlatAppearance.MouseOverBackColor = primary ? Accent : Color.FromArgb(56, 65, 82);
        return b;
    }
    public static Label Lbl(string text, bool muted = false, bool title = false) => new()
    {
        Text = text, AutoSize = true, ForeColor = muted ? Muted : Text,
        Font = title ? FontTitle : FontMain, BackColor = Color.Transparent,
    };
    public static TextBox Txt(string text = "") => new()
    {
        Text = text, Font = FontMain, BackColor = Panel, ForeColor = Text,
        BorderStyle = BorderStyle.FixedSingle,
    };
    public static CheckBox Chk(string text, bool value) => new()
    {
        Text = text, Checked = value, AutoSize = true, ForeColor = Text,
        Font = FontMain, BackColor = Color.Transparent,
    };
    public static void StyleForm(Form f)
    {
        f.BackColor = Bg; f.ForeColor = Text; f.Font = FontMain;
        f.StartPosition = FormStartPosition.CenterParent;
    }
}

public sealed class MainForm : Form
{
    private readonly Settings _s;
    private DownloadManager? _mgr;
    private int _refreshCount;
    private readonly DataGridView _grid = new();
    private readonly Label _status = Theme.Lbl("", muted: true);
    private readonly Label _speedLbl = Theme.Lbl("", muted: true);
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _clipTimer = new() { Interval = 1500 };
    private string _filter = "all";
    private readonly Dictionary<string, Button> _navBtns = new();
    private List<TaskInfo> _tasks = new();
    private string _lastClipboard = "";
    private bool _closing;
    private readonly string? _openArg;

    public MainForm(Settings s, string? openArg)
    {
        _s = s; _openArg = openArg;
        Text = "tyt下载";
        Width = 1080; Height = 680; MinimumSize = new Size(860, 520);
        Theme.StyleForm(this);
        StartPosition = FormStartPosition.CenterScreen;
        AllowDrop = true;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        var top = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, Height = 58, Padding = new Padding(14, 12, 14, 8),
            BackColor = Theme.Panel, WrapContents = false,
        };
        var title = Theme.Lbl("tyt下载", title: true);
        title.Margin = new Padding(0, 2, 18, 0);
        top.Controls.Add(title);
        var btnNew = Theme.Btn("＋ 新建任务", primary: true);
        btnNew.Click += (_, _) => ShowNewTask();
        var btnPauseAll = Theme.Btn("全部暂停");
        btnPauseAll.Click += async (_, _) => { if (_mgr != null) await Safe(() => _mgr.PauseAllAsync()); };
        var btnResumeAll = Theme.Btn("全部继续");
        btnResumeAll.Click += async (_, _) => { if (_mgr != null) await Safe(() => _mgr.ResumeAllAsync()); };
        var btnSettings = Theme.Btn("设置");
        btnSettings.Click += (_, _) => ShowSettings();
        var btnAbout = Theme.Btn("关于");
        btnAbout.Click += (_, _) => ShowAbout();
        var btnLog = Theme.Btn("复制日志");
        btnLog.Click += (_, _) =>
        {
            try
            {
                var text = File.Exists(AppPaths.LogFile) ? File.ReadAllText(AppPaths.LogFile) : "(暂无日志)";
                if (text.Length > 60000) text = text[^60000..];
                Clipboard.SetText(text);
                _status.Text = "日志已复制（" + AppPaths.LogFile + "）";
            }
            catch (Exception ex) { _status.Text = "复制日志失败：" + ex.Message; }
        };
        top.Controls.AddRange(new Control[] { btnNew, btnPauseAll, btnResumeAll, btnSettings, btnAbout, btnLog });

        var nav = new FlowLayoutPanel
        {
            Dock = DockStyle.Left, Width = 150, Padding = new Padding(10, 14, 10, 10),
            BackColor = Theme.Panel, FlowDirection = FlowDirection.TopDown, WrapContents = false,
        };
        foreach (var (key, label) in new[] { ("all", "全部任务"), ("active", "下载中"), ("done", "已完成") })
        {
            var b = Theme.Btn(label);
            b.Width = 128; b.TextAlign = ContentAlignment.MiddleLeft;
            b.Click += (_, _) => { _filter = key; RefreshGrid(); UpdateNav(); };
            _navBtns[key] = b;
            nav.Controls.Add(b);
        }
        var hint = Theme.Lbl("磁力 / 种子 /\nhttp / ftp / metalink\nthunder 等链接\n拖进来也能添加", muted: true);
        hint.Margin = new Padding(4, 18, 0, 0);
        hint.Font = Theme.FontSmall;
        nav.Controls.Add(hint);

        SetupGrid();

        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 34, BackColor = Theme.Panel, Padding = new Padding(14, 7, 14, 0) };
        _status.Dock = DockStyle.Left;
        _speedLbl.Dock = DockStyle.Right;
        bottom.Controls.Add(_status);
        bottom.Controls.Add(_speedLbl);

        Controls.Add(_grid);
        Controls.Add(bottom);
        Controls.Add(nav);
        Controls.Add(top);

        DragEnter += (_, e) => e.Effect = DragDropEffects.Copy;
        DragDrop += async (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] files)
                foreach (var f in files) await AddFileAsync(f);
            else if (e.Data?.GetData(DataFormats.Text) is string text)
                await AddLinkWithPromptAsync(text.Trim());
        };

        _timer.Tick += async (_, _) => await RefreshTasksAsync();
        _clipTimer.Tick += (_, _) => CheckClipboard();
        Load += async (_, _) => await InitAsync();
        FormClosing += async (_, e) =>
        {
            if (_closing) return;
            e.Cancel = true;
            _closing = true;
            _timer.Stop(); _clipTimer.Stop();
            _status.Text = "正在保存任务并关闭引擎…";
            try { if (_mgr != null) await _mgr.ShutdownAsync(); } catch { }
            Log.Write("app closing, engine stopped");
            Close();
        };
        UpdateNav();
    }

    private void UpdateNav()
    {
        foreach (var kv in _navBtns)
        {
            kv.Value.BackColor = kv.Key == _filter ? Theme.Accent2 : Theme.Panel2;
            kv.Value.ForeColor = kv.Key == _filter ? Color.White : Theme.Text;
        }
    }

    private void SetupGrid()
    {
        _grid.Dock = DockStyle.Fill;
        _grid.BackgroundColor = Theme.Bg;
        _grid.BorderStyle = BorderStyle.None;
        _grid.RowHeadersVisible = false;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToResizeRows = false;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = false;
        _grid.ReadOnly = true;
        _grid.RowTemplate.Height = 46;
        _grid.ColumnHeadersHeight = 36;
        _grid.EnableHeadersVisualStyles = false;
        _grid.ColumnHeadersDefaultCellStyle.BackColor = Theme.Panel;
        _grid.ColumnHeadersDefaultCellStyle.ForeColor = Theme.Muted;
        _grid.ColumnHeadersDefaultCellStyle.Font = Theme.FontSmall;
        _grid.DefaultCellStyle.BackColor = Theme.Bg;
        _grid.DefaultCellStyle.ForeColor = Theme.Text;
        _grid.DefaultCellStyle.Font = Theme.FontMain;
        _grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(44, 62, 92);
        _grid.DefaultCellStyle.SelectionForeColor = Color.White;
        _grid.GridColor = Theme.Border;
        _grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;

        void Col(string name, string head, int w, float fill = 0)
        {
            var c = new DataGridViewTextBoxColumn { Name = name, HeaderText = head, Width = w, SortMode = DataGridViewColumnSortMode.NotSortable };
            if (fill > 0) { c.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill; c.FillWeight = fill; }
            _grid.Columns.Add(c);
        }
        Col("name", "文件名", 300, 100);
        Col("size", "大小", 100);
        Col("progress", "进度", 170);
        Col("speed", "速度", 110);
        Col("eta", "剩余时间", 100);
        Col("peers", "连接/做种", 100);
        Col("state", "状态", 90);

        _grid.CellPainting += (_, e) =>
        {
            if (e.RowIndex < 0 || _grid.Columns[e.ColumnIndex].Name != "progress") return;
            e.PaintBackground(e.ClipBounds, true);
            var task = _grid.Rows[e.RowIndex].Tag as TaskInfo;
            double p = task?.Progress ?? 0;
            var rect = new Rectangle(e.CellBounds.X + 6, e.CellBounds.Y + 12, e.CellBounds.Width - 12, 10);
            using var bgBrush = new SolidBrush(Theme.Panel2);
            e.Graphics!.FillRectangle(bgBrush, rect);
            using var fgBrush = new SolidBrush(Theme.Accent);
            e.Graphics.FillRectangle(fgBrush, new Rectangle(rect.X, rect.Y, (int)(rect.Width * Math.Clamp(p, 0, 1)), rect.Height));
            var text = $"{p * 100:0.0}%";
            using var tb = new SolidBrush(Theme.Text);
            e.Graphics.DrawString(text, Theme.FontSmall, tb, rect.X, rect.Bottom + 2);
            e.Handled = true;
        };
        _grid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && _grid.Rows[e.RowIndex].Tag is TaskInfo t) OpenFile(t);
        };
        _grid.CellMouseDown += (_, e) =>
        {
            if (e.RowIndex >= 0)
            {
                _grid.ClearSelection();
                _grid.Rows[e.RowIndex].Selected = true;
                if (e.Button == MouseButtons.Right && _grid.Rows[e.RowIndex].Tag is TaskInfo t)
                    ShowTaskMenu(t, _grid.PointToScreen(e.Location));
            }
        };
    }

    private async Task InitAsync()
    {
        try
        {
            _status.Text = "正在启动下载引擎…";
            _mgr = new DownloadManager(_s);
            await _mgr.StartAsync();
            _status.Text = $"引擎就绪（BT: rqbit / 直链: aria2，{(_s.Extreme ? "极速" : "均衡")}模式）· 保存到 {_s.SaveDir}";
            Log.Write($"ui ready aria2Ms={_mgr.Aria.StartupTime.TotalMilliseconds:0} rqbitMs={_mgr.Rq.StartupTime.TotalMilliseconds:0} rqbitRunning={_mgr.Rq.Running}");
            var (migrated, kept) = await _mgr.MigrateLegacyBtAsync();
            if (migrated > 0)
                _status.Text = $"已把 {migrated} 个旧 BT 任务迁移到新内核 rqbit 继续下载（半成品文件保留）";
            else if (kept > 0)
                _status.Text = $"{kept} 个旧 BT 任务迁移未成功，继续在旧引擎下载（看日志）";
            _timer.Start();
            _clipTimer.Start();
            _ = Task.Run(async () =>
            {
                await PortMapping.TryMapAsync(_s.BtPort);
                await PortMapping.TryMapAsync(_s.BtPort + 1);
            });
            StartPipeListener();
            await RefreshTasksAsync();
            if (!string.IsNullOrWhiteSpace(_openArg))
            {
                if (File.Exists(_openArg)) await AddFileAsync(_openArg);
                else await AddLinkWithPromptAsync(_openArg);
            }
        }
        catch (Exception ex)
        {
            Log.Write("init failed: " + ex);
            _status.Text = "引擎启动失败：" + ex.Message;
            MessageBox.Show(this, "下载引擎启动失败：\n" + ex.Message + "\n\n日志：" + AppPaths.LogFile,
                "tyt下载", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void StartPipeListener()
    {
        _ = Task.Run(async () =>
        {
            while (!_closing)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream("tyt-downloader-pipe", PipeDirection.In);
                    await pipe.WaitForConnectionAsync();
                    using var r = new StreamReader(pipe);
                    var line = await r.ReadLineAsync();
                    BeginInvoke(async () =>
                    {
                        Activate();
                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            if (File.Exists(line)) await AddFileAsync(line);
                            else await AddLinkWithPromptAsync(line.Trim());
                        }
                    });
                }
                catch { await Task.Delay(500); }
            }
        });
    }

    private async Task Safe(Func<Task> fn)
    {
        try { await fn(); await RefreshTasksAsync(); }
        catch (Exception ex) { _status.Text = ex.Message; Log.Write("op failed: " + ex.Message); }
    }

    private async Task RefreshTasksAsync()
    {
        if (_mgr == null || _closing) return;
        try
        {
            _tasks = await _mgr.ListAsync();
            RefreshGrid();
            if (++_refreshCount % 15 == 0)
                foreach (var t in _tasks.Where(t => t.IsBt && t.Status == "active"))
                    Log.Write($"bt-sample engine={t.Engine} name={t.Name} peers={t.Connections} seeders={t.Seeders} seen={t.SeenPeers} speed={t.Speed} progress={t.Completed}/{t.Total}");
            long down = _tasks.Sum(t => t.Speed), up = _tasks.Sum(t => t.UploadSpeed);
            _speedLbl.Text = $"↓ {Format.Speed(down)}   ↑ {Format.Speed(up)}";
        }
        catch (Exception ex) { Log.Write("refresh failed: " + ex.Message); }
    }

    private void RefreshGrid()
    {
        var selectedGid = (_grid.SelectedRows.Count > 0 ? _grid.SelectedRows[0].Tag as TaskInfo : null)?.Gid;
        var rows = _tasks.Where(t => _filter switch
        {
            "active" => t.Status is "active" or "waiting" or "paused",
            "done" => t.Status == "complete" || (t.IsBt && t.Total > 0 && t.Completed >= t.Total),
            _ => true,
        }).ToList();
        _grid.SuspendLayout();
        _grid.Rows.Clear();
        foreach (var t in rows)
        {
            int i = _grid.Rows.Add(
                t.Name,
                t.Total > 0 ? Format.Size(t.Total) : "获取中",
                "",
                t.Status == "active" ? Format.Speed(t.Speed) : "-",
                t.Eta,
                t.IsBt ? $"{t.Connections} / {t.Seeders}" : t.Connections.ToString(),
                t.StatusText);
            _grid.Rows[i].Tag = t;
            if (t.Gid == selectedGid) _grid.Rows[i].Selected = true;
        }
        _grid.ResumeLayout();
        if (rows.Count == 0)
            _status.Text = _filter == "done" ? "还没有已完成的任务" : "暂无任务，点「新建任务」粘贴磁力或链接开始下载";
    }

    private void ShowTaskMenu(TaskInfo t, Point at)
    {
        var menu = new ContextMenuStrip { BackColor = Theme.Panel2, ForeColor = Theme.Text, Font = Theme.FontMain };
        void Item(string text, Func<Task> act, bool enabled = true)
        {
            var it = new ToolStripMenuItem(text) { Enabled = enabled, ForeColor = Theme.Text };
            it.Click += async (_, _) => await Safe(act);
            menu.Items.Add(it);
        }
        Item(t.Engine == "rqbit" ? "⚡ 加速（刷新 tracker 重新找种＋继续）" : "⚡ 加速（极速参数＋刷新 tracker＋继续）", async () =>
        {
            await _mgr!.AccelerateAsync(t);
            _status.Text = "已对「" + t.Name + "」应用加速（重新找种）";
        });
        if (t.Status == "paused") Item("继续", () => _mgr!.ResumeAsync(t));
        else Item("暂停", () => _mgr!.PauseAsync(t), t.Status is "active" or "waiting");
        Item("发送到迅雷（外置，受迅雷审查）…", () => { SendTaskToXunlei(t); return Task.CompletedTask; },
            t.Link != "");
        menu.Items.Add(new ToolStripSeparator());
        Item("打开文件", () => { OpenFile(t); return Task.CompletedTask; });
        Item("打开所在目录", () => { OpenDir(t); return Task.CompletedTask; });
        Item("复制链接", () =>
        {
            if (t.Link != "") Clipboard.SetText(t.Link);
            return Task.CompletedTask;
        }, t.Link != "");
        if (t.IsBt && t.Engine != "pending") Item("查看 / 选择文件…", async () => await ShowFileSelectAsync(t));
        if (!t.IsBt && t.Engine == "aria2") Item("添加备用链接（多源并行）…", async () =>
        {
            var link = PromptText("添加备用链接", "同一文件的另一个 http/ftp 地址，会和现有源并行下载：");
            if (!string.IsNullOrWhiteSpace(link)) await _mgr!.AddBackupUrisAsync(t, new[] { link });
        });
        menu.Items.Add(new ToolStripSeparator());
        Item("删除任务…", async () =>
        {
            var r = MessageBox.Show(this, $"删除任务「{t.Name}」？\n\n选「是」同时删除已下载文件，选「否」只删任务保留文件，选「取消」不删。",
                "tyt下载", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (r == DialogResult.Cancel) return;
            await _mgr!.RemoveAsync(t, deleteFiles: r == DialogResult.Yes);
        });
        menu.Show(at);
    }

    private void OpenFile(TaskInfo t)
    {
        var path = t.Files.FirstOrDefault(f => f.selected && File.Exists(f.path)).path ?? t.Path;
        if (path != "" && File.Exists(path))
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        else _status.Text = "文件还不存在（可能还没下载完）";
    }
    private void OpenDir(TaskInfo t)
    {
        var path = t.Path;
        if (path != "" && File.Exists(path))
            Process.Start("explorer.exe", $"/select,\"{path}\"");
        else if (Directory.Exists(t.Dir))
            Process.Start(new ProcessStartInfo(t.Dir) { UseShellExecute = true });
    }

    private string? PromptText(string title, string label)
    {
        using var f = new Form { Text = title, Width = 560, Height = 190, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
        Theme.StyleForm(f);
        var lbl = Theme.Lbl(label, muted: true); lbl.Location = new Point(16, 14);
        var txt = Theme.Txt(); txt.Location = new Point(16, 44); txt.Width = 510;
        var ok = Theme.Btn("确定", primary: true); ok.Location = new Point(360, 92);
        var cancel = Theme.Btn("取消"); cancel.Location = new Point(448, 92);
        ok.Click += (_, _) => { f.DialogResult = DialogResult.OK; f.Close(); };
        cancel.Click += (_, _) => { f.DialogResult = DialogResult.Cancel; f.Close(); };
        f.Controls.AddRange(new Control[] { lbl, txt, ok, cancel });
        f.AcceptButton = ok;
        return f.ShowDialog(this) == DialogResult.OK ? txt.Text.Trim() : null;
    }

    private async Task ShowFileSelectAsync(TaskInfo t)
    {
        var fresh = await _mgr!.StatusAsync(t.Engine, t.Gid) ?? t;
        if (fresh.Files.Count == 0)
        {
            MessageBox.Show(this, "还没拿到种子文件列表（磁力需要先连上做种者获取信息），稍等再试。", "tyt下载");
            return;
        }
        using var f = new Form { Text = "选择要下载的文件", Width = 640, Height = 480, MinimizeBox = false };
        Theme.StyleForm(f);
        var list = new CheckedListBox
        {
            Dock = DockStyle.Fill, BackColor = Theme.Panel, ForeColor = Theme.Text,
            Font = Theme.FontMain, BorderStyle = BorderStyle.None, CheckOnClick = true,
        };
        foreach (var file in fresh.Files)
            list.Items.Add($"{Path.GetFileName(file.path)}   ({Format.Size(file.length)})", file.selected);
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 52, Padding = new Padding(12, 8, 12, 8), BackColor = Theme.Panel };
        var ok = Theme.Btn("应用选择", primary: true);
        var cancel = Theme.Btn("取消");
        ok.Click += async (_, _) =>
        {
            var idx = new List<int>();
            for (int i = 0; i < list.Items.Count; i++)
                if (list.GetItemChecked(i)) idx.Add(fresh.Files[i].index);
            if (idx.Count == 0) { MessageBox.Show(f, "至少选一个文件。", "tyt下载"); return; }
            await Safe(() => _mgr.SelectFilesAsync(t, idx));
            f.Close();
        };
        cancel.Click += (_, _) => f.Close();
        bottom.Controls.AddRange(new Control[] { ok, cancel });
        f.Controls.Add(list);
        f.Controls.Add(bottom);
        f.ShowDialog(this);
    }

    private void ShowNewTask(string prefill = "")
    {
        using var f = new Form { Text = "新建任务", Width = 680, Height = 560, MinimizeBox = false };
        Theme.StyleForm(f);
        var lbl = Theme.Lbl("粘贴链接（一行一个）：磁力、http/https/ftp、metalink、thunder/qqdl/flashget", muted: true);
        lbl.Location = new Point(16, 12);
        var txt = Theme.Txt(prefill);
        txt.Multiline = true; txt.Location = new Point(16, 40); txt.Size = new Size(630, 110);
        txt.ScrollBars = ScrollBars.Vertical;
        var btnFile = Theme.Btn("选择 .torrent / .meta4 文件…");
        btnFile.Location = new Point(16, 160);
        var fileLbl = Theme.Lbl("", muted: true); fileLbl.Location = new Point(240, 166);
        string? chosenFile = null;
        var fileList = new CheckedListBox
        {
            Location = new Point(16, 200), Size = new Size(630, 150),
            BackColor = Theme.Panel, ForeColor = Theme.Text, Font = Theme.FontSmall,
            BorderStyle = BorderStyle.None, CheckOnClick = true, Visible = false,
        };
        List<(string path, long length)> torrentFiles = new();
        btnFile.Click += (_, _) =>
        {
            using var dlg = new OpenFileDialog { Filter = "种子/Metalink|*.torrent;*.meta4;*.metalink|所有文件|*.*" };
            if (dlg.ShowDialog(f) != DialogResult.OK) return;
            chosenFile = dlg.FileName;
            fileLbl.Text = Path.GetFileName(chosenFile);
            fileList.Items.Clear(); torrentFiles = new();
            if (chosenFile.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var (name, files) = TorrentFile.Parse(File.ReadAllBytes(chosenFile));
                    torrentFiles = files;
                    foreach (var file in files)
                        fileList.Items.Add($"{file.path}   ({Format.Size(file.length)})", true);
                    fileList.Visible = files.Count > 1;
                    fileLbl.Text = $"{name}（{files.Count} 个文件，可勾选要下的）";
                }
                catch (Exception ex) { fileLbl.Text = "种子解析失败：" + ex.Message; }
            }
        };
        var dirLbl = Theme.Lbl("保存到：", muted: true); dirLbl.Location = new Point(16, 366);
        var dirTxt = Theme.Txt(_s.SaveDir); dirTxt.Location = new Point(84, 362); dirTxt.Width = 450;
        var btnDir = Theme.Btn("浏览…"); btnDir.Location = new Point(544, 360);
        btnDir.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { SelectedPath = dirTxt.Text };
            if (dlg.ShowDialog(f) == DialogResult.OK) dirTxt.Text = dlg.SelectedPath;
        };
        var chkSeq = Theme.Chk("顺序下载（边下边播；BT 内核默认顺序）", _s.Sequential);
        chkSeq.Location = new Point(16, 404);
        var chkFirstLast = Theme.Chk("首尾块优先（仅直链/旧任务）", _s.FirstLast);
        chkFirstLast.Location = new Point(340, 404);
        var backupLbl = Theme.Lbl("备用链接 / Web Seed（可选，同一文件的 http 地址，多源并行加速）：", muted: true);
        backupLbl.Location = new Point(16, 436);
        var backupTxt = Theme.Txt(); backupTxt.Location = new Point(16, 462); backupTxt.Width = 630;
        var ok = Theme.Btn("开始下载", primary: true); ok.Location = new Point(360, 500);
        var btnXunlei = Theme.Btn("发送到迅雷…"); btnXunlei.Location = new Point(458, 500);
        var cancel = Theme.Btn("取消"); cancel.Location = new Point(568, 500);
        btnXunlei.Click += (_, _) =>
        {
            var links = txt.Text.Split('\n').Select(x => x.Trim()).Where(x => x != "").ToList();
            if (chosenFile != null && chosenFile.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
                SendToXunleiWithWarning(null, chosenFile);
            else if (links.Count > 0) SendToXunleiWithWarning(links[0], null);
            else MessageBox.Show(f, "先粘贴链接或选择种子文件，再发送到迅雷。", "tyt下载");
        };
        ok.Click += async (_, _) =>
        {
            var backups = backupTxt.Text.Trim() == "" ? null : new[] { backupTxt.Text.Trim() };
            var links = txt.Text.Split('\n').Select(x => x.Trim()).Where(x => x != "").ToList();
            if (links.Count == 0 && chosenFile == null)
            {
                MessageBox.Show(f, "先粘贴链接或选择种子文件。", "tyt下载", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            // validate up front so bad links fail here, not silently in background
            try { foreach (var link in links) Links.EnsureSupported(link); }
            catch (Exception ex)
            {
                MessageBox.Show(f, ex.Message, "tyt下载", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            bool isBt = chosenFile != null && chosenFile.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)
                        || links.Any(l => Links.Classify(Links.Decode(l)) is "magnet" or "torrent-url");
            string saveDir = dirTxt.Text.Trim();
            bool seq = chkSeq.Checked, fl = chkFirstLast.Checked;
            var file = chosenFile;
            var select0 = new List<int>();
            if (torrentFiles.Count > 1)
            {
                for (int i = 0; i < fileList.Items.Count; i++)
                    if (fileList.GetItemChecked(i)) select0.Add(i);
                if (select0.Count == 0)
                {
                    MessageBox.Show(f, "至少勾选一个文件。", "tyt下载");
                    return;
                }
            }
            f.Close();
            if (isBt) await EnsureFirewallPromptAsync();
            _status.Text = "正在添加任务（磁力需要先获取种子信息）…";
            _ = Task.Run(async () =>
            {
                try
                {
                    foreach (var link in links)
                        await _mgr!.AddLinkAsync(link, saveDir, seq, fl, backups);
                    if (file != null)
                    {
                        var bytes = File.ReadAllBytes(file);
                        if (file.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
                            await _mgr!.AddTorrentAsync(bytes, saveDir,
                                select0.Count > 0 && select0.Count < torrentFiles.Count ? select0 : null);
                        else await _mgr!.AddMetalinkAsync(bytes, saveDir);
                    }
                    BeginInvoke(async () =>
                    {
                        _status.Text = "任务已添加";
                        await RefreshTasksAsync();
                    });
                }
                catch (Exception ex)
                {
                    Log.Write("add task failed: " + ex.Message);
                    BeginInvoke(() => MessageBox.Show(this, "添加任务失败：" + ex.Message,
                        "tyt下载", MessageBoxButtons.OK, MessageBoxIcon.Warning));
                }
            });
            await RefreshTasksAsync();
        };
        cancel.Click += (_, _) => f.Close();
        f.Controls.AddRange(new Control[] { lbl, txt, btnFile, fileLbl, fileList, dirLbl, dirTxt, btnDir, chkSeq, chkFirstLast, backupLbl, backupTxt, ok, btnXunlei, cancel });
        f.ShowDialog(this);
    }

    private async Task AddLinkWithPromptAsync(string link)
    {
        if (_mgr == null) return;
        try
        {
            Links.EnsureSupported(link);
            ShowNewTask(link);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "tyt下载", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        await Task.CompletedTask;
    }

    private async Task AddFileAsync(string path)
    {
        if (_mgr == null) return;
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (path.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
            {
                await EnsureFirewallPromptAsync();
                await _mgr.AddTorrentAsync(bytes, _s.SaveDir);
            }
            else if (path.EndsWith(".meta4", StringComparison.OrdinalIgnoreCase) ||
                     path.EndsWith(".metalink", StringComparison.OrdinalIgnoreCase))
                await _mgr.AddMetalinkAsync(bytes, _s.SaveDir);
            else { _status.Text = "不支持的文件类型：" + Path.GetFileName(path); return; }
            await RefreshTasksAsync();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "tyt下载"); }
    }

    private void SendTaskToXunlei(TaskInfo t) => SendToXunleiWithWarning(t.Link, null);

    private void SendToXunleiWithWarning(string? link, string? torrentPath)
    {
        var exe = Xunlei.Detect();
        if (exe == null)
        {
            MessageBox.Show(this, "未检测到迅雷。请先安装迅雷，或继续用本程序下载（不受审查）。",
                "tyt下载", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var r = MessageBox.Show(this,
            "把这个任务发送到迅雷下载？\n\n该任务将走迅雷，受其审查与账号规则（本程序自己的下载不受审查）。",
            "tyt下载", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (r != DialogResult.Yes) return;
        var (ok, msg) = Xunlei.Send(link, torrentPath, exe);
        _status.Text = msg;
        if (!ok) MessageBox.Show(this, msg, "tyt下载", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    /// <summary>First BT task: offer one-time firewall elevation. Refusal is explicit.</summary>
    private async Task EnsureFirewallPromptAsync()
    {
        if (_s.FirewallGranted) return;
        var (all, _) = Firewall.Status();
        if (all) { _s.FirewallGranted = true; _s.Save(); return; }
        if (_s.FirewallAsked) return;
        _s.FirewallAsked = true; _s.Save();
        var r = MessageBox.Show(this,
            "磁力下载需要别人能连进来。Windows 防火墙现在会挡住入站连接，这是没速度的主要原因。\n\n" +
            "点「是」会弹出一次管理员确认，给本程序和下载引擎放行入站连接（只加防火墙规则）。\n" +
            "点「否」也能下载，但能连上的做种者会少很多，速度受影响。之后可在设置页再放行。",
            "tyt下载 · 防火墙放行", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (r != DialogResult.Yes)
        {
            _status.Text = "未放行防火墙：入站连接受限，磁力速度会受影响（设置页可再放行）";
            Log.Write("firewall prompt declined by user");
            return;
        }
        var (ok, msg) = await Firewall.RequestElevationAsync();
        _s.FirewallGranted = ok; _s.Save();
        _status.Text = msg;
        if (!ok) MessageBox.Show(this, msg, "tyt下载", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void CheckClipboard()
    {
        if (!_s.ClipboardWatch || _closing || !ContainsFocus) return;
        try
        {
            if (!Clipboard.ContainsText()) return;
            var text = Clipboard.GetText().Trim();
            if (text == _lastClipboard || !Links.LooksLikeLink(text)) return;
            _lastClipboard = text;
            var kind = Links.Classify(text);
            if (kind is "ed2k" or "m3u8") return;
            var r = MessageBox.Show(this, "检测到剪贴板里有下载链接：\n" +
                (text.Length > 120 ? text[..120] + "…" : text) + "\n\n要添加这个任务吗？",
                "tyt下载", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r == DialogResult.Yes) ShowNewTask(text);
        }
        catch { }
    }

    private void ShowSettings()
    {
        using var f = new Form { Text = "设置", Width = 640, Height = 720, MinimizeBox = false, AutoScroll = true };
        Theme.StyleForm(f);
        int y = 14;
        Label AddLbl(string text)
        {
            var l = Theme.Lbl(text, muted: true); l.Location = new Point(16, y); f.Controls.Add(l); return l;
        }
        NumericUpDown AddNum(decimal val, decimal min, decimal max, int x = 300, int w = 110)
        {
            var n = new NumericUpDown
            {
                Value = Math.Clamp(val, min, max), Minimum = min, Maximum = max,
                Location = new Point(x, y - 3), Width = w,
                BackColor = Theme.Panel, ForeColor = Theme.Text, Font = Theme.FontMain,
                BorderStyle = BorderStyle.FixedSingle,
            };
            f.Controls.Add(n); return n;
        }

        AddLbl("加速模式"); y += 26;
        var rbExtreme = new RadioButton { Text = "极速（默认）：16 连接分段＋多源并行＋BT 300 peers＋大 tracker 列表", Checked = _s.Extreme, AutoSize = true, ForeColor = Theme.Text, Font = Theme.FontMain, Location = new Point(16, y) };
        y += 28;
        var rbBalanced = new RadioButton { Text = "均衡：按下面连接数，占用更少", Checked = !_s.Extreme, AutoSize = true, ForeColor = Theme.Text, Font = Theme.FontMain, Location = new Point(16, y) };
        f.Controls.AddRange(new Control[] { rbExtreme, rbBalanced });
        y += 40;
        AddLbl("保存目录");
        var dirTxt = Theme.Txt(_s.SaveDir); dirTxt.Location = new Point(16, y + 24); dirTxt.Width = 480;
        var btnDir = Theme.Btn("浏览…"); btnDir.Location = new Point(506, y + 22);
        btnDir.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { SelectedPath = dirTxt.Text };
            if (dlg.ShowDialog(f) == DialogResult.OK) dirTxt.Text = dlg.SelectedPath;
        };
        f.Controls.AddRange(new Control[] { dirTxt, btnDir });
        y += 68;
        AddLbl("同时下载任务数"); var numConcurrent = AddNum(_s.MaxConcurrent, 1, 20); y += 36;
        AddLbl("单任务连接数（均衡模式，最高 16）"); var numConn = AddNum(_s.Connections, 1, 16); y += 36;
        AddLbl("分段数（均衡模式，最高 16）"); var numSplit = AddNum(_s.Split, 1, 16); y += 36;
        AddLbl("全局限速 KB/s（0 = 不限速）"); var numLimit = AddNum(_s.GlobalLimitKBps, 0, 1024 * 1024); y += 36;
        AddLbl("做种比例上限（如 1.0）");
        var numRatio = AddNum((decimal)_s.SeedRatio, 0, 100); numRatio.DecimalPlaces = 2; numRatio.Increment = 0.1m; y += 36;
        AddLbl("做种时间上限 分钟（0 = 不限）"); var numSeedMin = AddNum(_s.SeedMinutes, 0, 100000); y += 36;
        AddLbl("BT 监听端口（新内核用此端口+1）"); var numPort = AddNum(_s.BtPort, 1024, 65535); y += 40;

        var chkSeq = Theme.Chk("顺序下载（边下边播）默认开", _s.Sequential); chkSeq.Location = new Point(16, y); y += 30;
        var chkMirror = Theme.Chk("GitHub 链接镜像加速（镜像与原链接并行下载）", _s.GithubMirror); chkMirror.Location = new Point(16, y); y += 30;
        var chkClip = Theme.Chk("剪贴板有磁力/链接时提示添加", _s.ClipboardWatch); chkClip.Location = new Point(16, y); y += 30;
        var chkAssoc = Theme.Chk("关联磁力链接和 .torrent 文件（双击直接用 tyt下载打开）", _s.FileAssoc); chkAssoc.Location = new Point(16, y); y += 38;
        f.Controls.AddRange(new Control[] { chkSeq, chkMirror, chkClip, chkAssoc });

        AddLbl("代理（留空 = 直连；填了才走，如 http://127.0.0.1:7890。绝不改系统代理）"); y += 26;
        var proxyTxt = Theme.Txt(_s.Proxy); proxyTxt.Location = new Point(16, y); proxyTxt.Width = 590;
        f.Controls.Add(proxyTxt); y += 44;

        var trackerLbl = Theme.Lbl($"公共 tracker：{Trackers.Effective(_s).Count} 个（自动附加到磁力/种子任务）", muted: true);
        trackerLbl.Location = new Point(16, y);
        var btnTracker = Theme.Btn("更新 tracker 列表");
        btnTracker.Location = new Point(430, y - 6);
        btnTracker.Click += async (_, _) =>
        {
            btnTracker.Enabled = false;
            var (ok, msg) = await Trackers.UpdateAsync(_s);
            trackerLbl.Text = msg;
            btnTracker.Enabled = true;
        };
        f.Controls.AddRange(new Control[] { trackerLbl, btnTracker });
        y += 40;
        var portLbl = Theme.Lbl("端口映射（UPnP/NAT-PMP）：" + PortMapping.Status, muted: true);
        portLbl.Location = new Point(16, y); portLbl.MaximumSize = new Size(590, 0); portLbl.AutoSize = true;
        f.Controls.Add(portLbl);
        y += 40;
        var (fwAll, fwDetail) = Firewall.Status();
        var fwLbl = Theme.Lbl("防火墙入站放行：" + fwDetail, muted: true);
        fwLbl.Location = new Point(16, y); fwLbl.MaximumSize = new Size(420, 0); fwLbl.AutoSize = true;
        var btnFw = Theme.Btn(fwAll ? "重新放行" : "防火墙放行（管理员确认）");
        btnFw.Location = new Point(440, y - 6);
        btnFw.Click += async (_, _) =>
        {
            btnFw.Enabled = false;
            var (ok, msg) = await Firewall.RequestElevationAsync();
            _s.FirewallGranted = ok; _s.FirewallAsked = true; _s.Save();
            fwLbl.Text = "防火墙入站放行：" + Firewall.Status().detail;
            MessageBox.Show(f, msg, "tyt下载");
            btnFw.Enabled = true;
        };
        f.Controls.AddRange(new Control[] { fwLbl, btnFw });
        y += 44;
        var xlExe = Xunlei.Detect();
        var xlLbl = Theme.Lbl("迅雷（外置发送）：" + (xlExe ?? "未检测到迅雷"), muted: true);
        xlLbl.Location = new Point(16, y); xlLbl.MaximumSize = new Size(590, 0); xlLbl.AutoSize = true;
        f.Controls.Add(xlLbl);
        y += 36;
        var note = Theme.Lbl("说明：磁力/种子走 rqbit 内核（uTP/DHT/IPv6），直链走 aria2。纯本地下载，没有账号、没有云端审查，\n也没有迅雷那种服务器加速/离线下载。速度取决于源站和做种者，没人做种的磁力依然没速度。\n「发送到迅雷」是把任务交给本机已装的迅雷，那个任务受迅雷审查。", muted: true);
        note.Location = new Point(16, y); note.Font = Theme.FontSmall;
        f.Controls.Add(note);
        y += 68;
        var ok = Theme.Btn("保存", primary: true); ok.Location = new Point(430, y);
        var cancel = Theme.Btn("取消"); cancel.Location = new Point(518, y);
        ok.Click += async (_, _) =>
        {
            _s.Mode = rbExtreme.Checked ? "extreme" : "balanced";
            _s.SaveDir = dirTxt.Text.Trim();
            _s.MaxConcurrent = (int)numConcurrent.Value;
            _s.Connections = (int)numConn.Value;
            _s.Split = (int)numSplit.Value;
            _s.GlobalLimitKBps = (long)numLimit.Value;
            _s.SeedRatio = (double)numRatio.Value;
            _s.SeedMinutes = (int)numSeedMin.Value;
            _s.BtPort = (int)numPort.Value;
            _s.Sequential = chkSeq.Checked;
            _s.GithubMirror = chkMirror.Checked;
            _s.ClipboardWatch = chkClip.Checked;
            _s.Proxy = proxyTxt.Text.Trim();
            if (chkAssoc.Checked != _s.FileAssoc)
            {
                _s.FileAssoc = chkAssoc.Checked;
                ApplyFileAssoc(_s.FileAssoc);
            }
            _s.Save();
            Directory.CreateDirectory(_s.SaveDir);
            if (_mgr != null) await Safe(() => _mgr.ApplyGlobalAsync());
            _status.Text = $"设置已保存（{(_s.Extreme ? "极速" : "均衡")}模式）。端口/代理对新任务和重启后完全生效。";
            f.Close();
        };
        cancel.Click += (_, _) => f.Close();
        f.Controls.AddRange(new Control[] { ok, cancel });
        f.Height = Math.Min(y + 110, 860);
        f.ShowDialog(this);
    }

    private void ApplyFileAssoc(bool on)
    {
        try
        {
            var exe = Application.ExecutablePath;
            if (on)
            {
                using var magnet = Registry.CurrentUser.CreateSubKey(@"Software\Classes\magnet");
                magnet.SetValue("", "URL:Magnet Protocol");
                magnet.SetValue("URL Protocol", "");
                using var mCmd = magnet.CreateSubKey(@"shell\open\command");
                mCmd.SetValue("", $"\"{exe}\" \"%1\"");
                using var torrent = Registry.CurrentUser.CreateSubKey(@"Software\Classes\.torrent");
                torrent.SetValue("", "tyt-downloader.torrent");
                using var prog = Registry.CurrentUser.CreateSubKey(@"Software\Classes\tyt-downloader.torrent");
                prog.SetValue("", "BitTorrent 种子");
                using var tCmd = prog.CreateSubKey(@"shell\open\command");
                tCmd.SetValue("", $"\"{exe}\" \"%1\"");
                using var tIcon = prog.CreateSubKey("DefaultIcon");
                tIcon.SetValue("", exe + ",0");
            }
            else
            {
                Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\magnet", throwOnMissingSubKey: false);
                Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\.torrent", throwOnMissingSubKey: false);
                Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\tyt-downloader.torrent", throwOnMissingSubKey: false);
            }
            Log.Write("file assoc " + (on ? "on" : "off"));
        }
        catch (Exception ex) { Log.Write("file assoc failed: " + ex.Message); }
    }

    private void ShowAbout()
    {
        using var f = new Form { Text = "关于 tyt下载", Width = 580, Height = 470, MinimizeBox = false, MaximizeBox = false };
        Theme.StyleForm(f);
        var title = Theme.Lbl("tyt下载", title: true); title.Location = new Point(20, 16);
        var body = Theme.Lbl(
            $"版本提交：{Program.CommitShort}\n" +
            $"发布页：{Program.ReleaseUrl}\n\n" +
            "纯本地下载工具：无账号、无云端哈希审查。\n" +
            "支持磁力、.torrent、http/https/ftp、metalink、\n" +
            "thunder/qqdl/flashget 链接解码。\n" +
            "ed2k 与 m3u8 分片合并暂不支持（界面会明确提示）。\n\n" +
            "没有迅雷的服务器加速/离线下载，速度取决于源和做种者。\n" +
            "极速模式 = 16 连接分段＋多源并行＋GitHub 镜像并行\n" +
            "＋大批公共 tracker＋DHT/PEX/本地发现＋端口映射＋防火墙放行。\n\n" +
            "BT/磁力引擎：官方 rqbit 9.1.0（Apache-2.0）随包内置，\n" +
            "许可证与源码链接在安装目录 rqbit 文件夹。\n" +
            "直链引擎：官方 aria2 1.37.0（GPL-2.0-or-later）随包内置，\n" +
            "许可证与源码链接在安装目录 aria2 文件夹。\n" +
            "「发送到迅雷」只拉起本机已装的迅雷，不打包迅雷任何组件；\n" +
            "发送过去的任务受迅雷审查。界面架构参考 Motrix（MIT）。\n\n" +
            $"日志：{AppPaths.LogFile}\n" +
            $"数据：{AppPaths.DataDir}（卸载不删下载文件和任务数据）");
        body.Location = new Point(20, 56);
        body.Font = Theme.FontMain;
        var btnOpen = Theme.Btn("打开发布页", primary: true);
        btnOpen.Location = new Point(20, 406);
        btnOpen.Click += (_, _) => Process.Start(new ProcessStartInfo(Program.ReleaseUrl) { UseShellExecute = true });
        var btnClose = Theme.Btn("关闭");
        btnClose.Location = new Point(150, 406);
        btnClose.Click += (_, _) => f.Close();
        f.Controls.AddRange(new Control[] { title, body, btnOpen, btnClose });
        f.ShowDialog(this);
    }
}
