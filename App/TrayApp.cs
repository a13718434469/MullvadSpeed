using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using MullvadSpeed.Core;

namespace MullvadSpeed.App;

public sealed partial class TrayApp : ApplicationContext
{
    private const string BenchmarkAction = "一键测速并优选";
    private const string VerifyRecoveryAction = "只读核验恢复记录";
    private const string RestoreAction = "授权恢复原节点";
    private static readonly Color Paper = Theme.Base;
    private static readonly Color Ink = Theme.White;
    private static readonly Color Muted = Theme.Muted;
    private static readonly Color Accent = Theme.Mint;
    private static readonly Color Purple = Theme.Sky;
    private static readonly Color Line = Theme.Border;
    private NavigationBar nav = null!;
    private OverviewPanel overview = null!;
    private CityPanel cityPanel = null!;

    private readonly Engine engine;
    private readonly Form window;
    private readonly Icon icon;
    private readonly Icon trayIcon;
    private readonly NotifyIcon tray;
    private readonly ContextMenuStrip trayMenu = new();
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 1500 };
    private readonly Button run = Command(BenchmarkAction, primary: true);
    private readonly Button verifyRecovery = Command(VerifyRecoveryAction, primary: true);
    private readonly Button restore = Command(RestoreAction);
    private readonly Button cancel = Command("停止测速");
    private readonly ToolStripMenuItem trayRun = new(BenchmarkAction);
    private readonly ToolStripMenuItem trayVerifyRecovery = new(VerifyRecoveryAction);
    private readonly ToolStripMenuItem trayRestore = new(RestoreAction);
    private readonly ToolStripMenuItem trayStop = new("停止测速");
    private readonly ToolStripMenuItem trayMonitor = new("切回安全监控模式");
    private readonly ToolStripMenuItem trayExit = new("退出辅助程序");
    private readonly DataGridView ranking = Grid();
    private readonly DataGridView logs = Grid();
    private readonly SpeedPlot plot = new();
    private readonly ComboBox historyNode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 190, AccessibleName = "历史节点" };
    private readonly ComboBox mode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 212 };
    private readonly NumericUpDown interval = Number(1, 48);
    private readonly NumericUpDown improvement = Number(5, 200);
    private readonly NumericUpDown cooldown = Number(15, 720);
    private readonly NumericUpDown budget = Number(128, 8192);
    private readonly NumericUpDown candidates = Number(2, 10);
    private readonly NumericUpDown downloadWeight = Number(0, 100);
    private readonly NumericUpDown pingWeight = Number(0, 100);
    private readonly ComboBox strategy = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 166 };
    private readonly Button clearPin = Command("解除固定");
    private readonly Label pinnedHost = TextLabel();
    private bool assigningWeights;
    private readonly NumericUpDown stabilityWeight = Number(0, 100);
    private readonly NumericUpDown uploadWeight = Number(0, 100);
    private readonly Button save = Command("保存设置", primary: true);
    private readonly Label settingsMessage = TextLabel();
    private readonly Label savedMode = TextLabel();
    private IReadOnlyList<RankRow> previousRanks = Array.Empty<RankRow>();
    private IReadOnlyList<LogEntry> previousLogs = Array.Empty<LogEntry>();
    private IReadOnlyList<HistoryPoint> previousHistory = Array.Empty<HistoryPoint>();
    private IReadOnlyList<HistoryPoint> choiceHistory = Array.Empty<HistoryPoint>();
    private string plotNode = "";
    private bool updatingRanks;
    private bool updatingChoices;
    private bool runningRequest;
    private bool verifyingRecovery;
    private bool exiting;
    private bool closing;

    public TrayApp(Engine engine, bool startHidden = false)
    {
        this.engine = engine;
        icon = Theme.LoadIcon(SystemInformation.IconSize.Width);
        trayIcon = Theme.LoadIcon(SystemInformation.SmallIconSize.Width);
        window = new Form
        {
            Text = "Mullvad 节点优选助手",
            Icon = icon,
            StartPosition = FormStartPosition.CenterScreen,
            Size = new Size(1120, 788),
            MinimumSize = new Size(840, 610),
            Font = new Font("Microsoft YaHei UI", 10F),
            ForeColor = Ink,
            BackColor = Paper,
            AutoScaleMode = AutoScaleMode.Dpi
        };
        // ApplicationContext.MainForm is shown automatically when the message loop starts.
        // The notification icon owns the window visibility for tray-only launches.
        window.FormClosing += (_, args) =>
        {
            if (args.CloseReason == CloseReason.UserClosing && !closing)
            {
                args.Cancel = true;
                window.Hide();
            }
        };
        window.FormClosed += (_, _) => CompleteExit();
        window.Resize += (_, _) =>
        {
            if (window.WindowState != FormWindowState.Minimized) return;
            window.Hide();
            window.WindowState = FormWindowState.Normal;
        };
        window.HandleCreated += (_, _) =>
        {
            int dark = 1;
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                _ = DwmSetWindowAttribute(window.Handle, 20, ref dark, sizeof(int));
        };
        window.Controls.Add(BuildWindow());

        trayMenu.Items.Add("打开仪表盘", null, (_, _) => ShowWindow());
        trayMenu.Items.AddRange(new ToolStripItem[] { trayRun, trayVerifyRecovery, trayRestore, trayStop, trayMonitor, new ToolStripSeparator(), trayExit });
        tray = new NotifyIcon { Icon = trayIcon, Text = "Mullvad 节点优选助手", ContextMenuStrip = trayMenu, Visible = true };
        tray.MouseClick += (_, args) =>
        {
            if (args.Button == MouseButtons.Left) ShowWindow();
        };
        trayRun.Click += async (_, _) => await RunAsync(recovery: false);
        trayVerifyRecovery.Click += async (_, _) => await VerifyRecoveryAsync();
        trayRestore.Click += async (_, _) => await RunAsync(recovery: true);
        trayStop.Click += (_, _) => engine.Cancel();
        trayMonitor.Click += (_, _) => EnterMonitorMode();
        trayExit.Click += (_, _) => RequestExit();
        run.Click += async (_, _) => await RunAsync(recovery: false);
        verifyRecovery.Click += async (_, _) => await VerifyRecoveryAsync();
        restore.Click += async (_, _) => await RunAsync(recovery: true);
        cancel.Click += (_, _) => engine.Cancel();
        save.Click += (_, _) => SavePreferences();
        clearPin.Click += (_, _) =>
        {
            var error = engine.SetPinnedRelay(null);
            settingsMessage.Text = error.Length == 0 ? "已解除固定，恢复原优选策略。" : error;
            Render();
        };
        strategy.SelectionChangeCommitted += (_, _) =>
        {
            switch (strategy.SelectedIndex)
            {
                case 0: SetWeights(75, 20, 5, 0); break;
                case 1: SetWeights(100, 0, 0, 0); break;
                case 2: SetWeights(0, 0, 0, 100); break;
                case 3: SetWeights(55, 20, 5, 20); break;
            }
        };
        foreach (var input in new[] { downloadWeight, stabilityWeight, uploadWeight, pingWeight })
            input.ValueChanged += (_, _) => { if (!assigningWeights) strategy.SelectedIndex = 4; };
        mode.SelectionChangeCommitted += (_, _) => CommitMode((RunMode)mode.SelectedIndex);
        ranking.CurrentCellChanged += (_, _) =>
        {
            if (!updatingRanks && ranking.CurrentRow?.Tag is string selected && historyNode.Items.Contains(selected))
                historyNode.SelectedItem = selected;
        };
        historyNode.SelectedIndexChanged += (_, _) =>
        {
            if (!updatingChoices)
                UpdatePlot(engine.View);
        };

        PopulatePreferences(engine.View.Settings);
        nav.SelectPage(0);
        timer.Tick += (_, _) => Render();
        timer.Start();
        if (!startHidden)
            ShowWindow();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    private Control BuildWindow()
    {
        var root = new Panel { Dock = DockStyle.Fill, BackColor = Paper };
        var content = new Panel { Dock = DockStyle.Fill };
        overview = new OverviewPanel(run, verifyRecovery, restore, cancel, () => nav.SelectPage(2));
        cityPanel = new CityPanel(engine, () => nav.SelectPage(0), AuthorizeCityMode,
            (request, acceptRisk) => ExecuteRequestAsync(() => engine.SwitchConfirmedAsync(request, acceptRisk), "手动切换"),
            (request, acceptRisk) => ExecuteRequestAsync(() => engine.RunCityProbeAsync(request, acceptRisk), "城市测速"));
        content.Controls.Add(cityPanel);
        overview.CityClicked += city =>
        {
            if (exiting || runningRequest || !overview.Visible) return;
            cityPanel.Open(city);
            overview.Visible = false;
            Render();
        };
        var pages = new Control[] { overview, Rankings(), Settings(), Logs() };
        foreach (var page in pages)
        {
            page.Dock = DockStyle.Fill;
            page.Visible = false;
            content.Controls.Add(page);
        }
        nav = new NavigationBar(index =>
        {
            cityPanel.Visible = false;
            for (var i = 0; i < pages.Length; i++) pages[i].Visible = i == index;
            pages[index].BringToFront();
            Render();
        }) { Dock = DockStyle.Top, Height = 70 };
        root.Controls.Add(content);
        root.Controls.Add(nav);
        overview.Visible = true;
        overview.BringToFront();
        return root;
    }

    private Control Rankings()
    {
        AddColumn(ranking, "节点", 120, 128);
        AddColumn(ranking, "供应商", 90, 88);
        AddColumn(ranking, "综合分", 60, 58);
        AddColumn(ranking, "下载", 67, 54);
        AddColumn(ranking, "P10", 62, 49);
        AddColumn(ranking, "上传", 62, 54);
        AddColumn(ranking, "Ping ms", 68, 60);
        AddColumn(ranking, "测速时间", 106, 110);
        var page = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(30, 24, 30, 24), ColumnCount = 1, RowCount = 3 };
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 54));
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 46));
        page.Controls.Add(ranking, 0, 0);
        var chartOptions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, Margin = new Padding(0, 17, 0, 10) };
        var caption = TextLabel("下载历史（Mb/s）", 12F, true);
        caption.Margin = new Padding(0, 0, 10, 0);
        chartOptions.Controls.AddRange(new Control[] { caption, historyNode });
        page.Controls.Add(chartOptions, 0, 1);
        foreach (int index in new[] { 3, 4, 5 })
            ranking.Columns[index].ToolTipText = "单位为 Mb/s";
        page.Controls.Add(plot, 0, 2);
        return page;
    }

    private Control Settings()
    {
        mode.Items.AddRange(Enum.GetValues<RunMode>().Select(value => value.DisplayName()).ToArray());
        strategy.Items.AddRange(new object[] { "下载优先", "只看下载", "最低 Ping", "综合均衡", "自定义权重" });
        foreach(var combo in new[]{ mode, historyNode, strategy })
        {
            combo.FlatStyle = FlatStyle.Flat;
            combo.BackColor = Theme.Hover;
            combo.ForeColor = Theme.White;
            combo.DrawMode = DrawMode.OwnerDrawFixed;
            combo.ItemHeight = Math.Max(combo.Font.Height + 5, 24);
            combo.DrawItem += (_, e) =>
            {
                if (e.Index < 0 || e.Index >= combo.Items.Count) return;
                var selected = e.State.HasFlag(DrawItemState.Selected) && !e.State.HasFlag(DrawItemState.ComboBoxEdit);
                using var brush = new SolidBrush(selected ? Color.FromArgb(22,76,83) : Theme.Hover);
                e.Graphics.FillRectangle(brush, e.Bounds);
                TextRenderer.DrawText(e.Graphics, combo.Items[e.Index].ToString(), combo.Font, Rectangle.Inflate(e.Bounds,-3,0),
                    selected ? Theme.Mint : Theme.White, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                e.DrawFocusRectangle();
            };
        }
        var page = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(30, 20, 30, 26) };
        var controls = Stack(new Padding(0));
        var columns = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, ColumnCount = 2, RowCount = 1 };
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        TableLayoutPanel Section(string title, int col)
        {
            var table = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, BackColor = Theme.Panel,
                Padding = new Padding(20,16,15,20), Margin = col == 0 ? new Padding(0,0,8,0) : new Padding(8,0,0,0) };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 51));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 49));
            var heading = TextLabel(title,13,true);
            heading.Margin = new Padding(0,0,0,17);
            table.RowCount = 1;
            table.Controls.Add(heading,0,0);
            table.SetColumnSpan(heading,2);
            columns.Controls.Add(table,col,0);
            return table;
        }
        var fields = Section("工作模式与计划",0);
        mode.Width = 166;
        AddField(fields,"工作模式",mode);
        savedMode.ForeColor = Accent;
        AddField(fields,"下次启动",savedMode);
        AddField(fields,"评估间隔（小时）",interval);
        AddField(fields,"自动优选冷却（分钟）",cooldown);
        AddField(fields,"最低切换提升（%）",improvement);
        pinnedHost.ForeColor = Theme.Sky;
        AddField(fields,"固定节点",pinnedHost);
        clearPin.Size = new Size(132, 32);
        AddField(fields,"固定管理",clearPin);
        var limits = Section("测速预算与评分",1);
        AddField(limits,"优选策略",strategy);
        AddField(limits,"流量预算（MiB）",budget);
        AddField(limits,"全球优选候选上限",candidates);
        AddField(limits,"下载速度权重（%）",downloadWeight);
        AddField(limits,"持续稳定性权重（%）",stabilityWeight);
        AddField(limits,"上传速度权重（%）",uploadWeight);
        AddField(limits,"Ping 权重（%）",pingWeight);
        Add(controls,columns);
        var pingHint = TextLabel("Ping 权重大于 0 时，通过已核验隧道测量至 1.1.1.1 的往返时间。缺测节点不参与加权优选。", 9);
        pingHint.ForeColor = Muted;
        pingHint.Margin = new Padding(0,12,0,0);
        Add(controls,pingHint);
        save.Size = new Size(150,44);
        save.Margin = new Padding(0,12,0,4);
        Add(controls,save);
        settingsMessage.Margin = new Padding(0,8,0,0);
        settingsMessage.ForeColor = Muted;
        settingsMessage.Text = "工作模式选定后自动保存。修改其他参数后，请点击「保存设置」。";
        controls.SizeChanged += (_, _) => settingsMessage.MaximumSize = new Size(Math.Max(320,controls.Width-12),0);
        Add(controls,settingsMessage);
        page.Controls.Add(controls);
        return page;
    }

    private Control Logs()
    {
        AddColumn(logs, "时间", 132, 157);
        AddColumn(logs, "事件", 65, 98);
        AddColumn(logs, "详情", 390, 250);
        logs.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        logs.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.DisplayedCellsExceptHeaders;
        var page = new Panel { Dock = DockStyle.Fill, Padding = new Padding(30,24,30,24) };
        page.Controls.Add(logs);
        return page;
    }

    private void Render()
    {
        var view = engine.View;
        string connection = ConnectionText(view.State);
        string activeMode = view.Settings.Mode.DisplayName();
        if (view.Settings.Mode != RunMode.Monitor && !view.Settings.Approval)
            activeMode += "（待授权）";
        savedMode.Text = activeMode;
        nav.SetMode(activeMode);
        string latestTask = verifyingRecovery ? "正在只读核验恢复记录…" : exiting ? "正在停止测速并等待连接恢复…" : view.Message;
        bool idle = !view.Busy && !runningRequest && !exiting;
        bool canMutate = view.Compatible && view.Settings.Mode != RunMode.Monitor && view.Settings.Approval;
        bool showRecovery = view.RecoveryPending || verifyingRecovery;
        trayRun.Available = !showRecovery && !cityPanel.Visible && !view.Busy;
        trayStop.Available = view.Busy && !verifyingRecovery;
        trayMonitor.Available = view.Settings.Mode != RunMode.Monitor;
        trayVerifyRecovery.Available = showRecovery;
        trayRestore.Available = view.RecoveryPending && canMutate;
        overview.Display(view, latestTask, verifyingRecovery, exiting);
        cityPanel.RefreshView(view);
        bool pinned = view.Settings.PinnedHostname.Length != 0;
        pinnedHost.Text = pinned ? view.Settings.PinnedHostname : "未固定";
        clearPin.Enabled = pinned && idle && !showRecovery;
        run.Enabled = trayRun.Enabled = !pinned && canMutate && idle && !cityPanel.Visible;
        verifyRecovery.Enabled = trayVerifyRecovery.Enabled = view.RecoveryPending && idle;
        restore.Enabled = trayRestore.Enabled = canMutate && idle && !cityPanel.Visible;
        cancel.Enabled = trayStop.Enabled = view.Busy && !verifyingRecovery && !exiting;
        save.Enabled = !view.Busy && !runningRequest && !exiting;
        trayMonitor.Enabled = view.Settings.Mode != RunMode.Monitor && !exiting;
        trayExit.Enabled = !exiting;
        var tip = $"Mullvad 优选 · {connection} · {activeMode}";
        if (tray.Text != tip)
            tray.Text = tip.Length > 63 ? tip[..63] : tip;

        if (window.Visible)
        {
            UpdateRanks(view.Rankings);
            UpdateLogs(view.Logs);
            UpdateHistoryChoices(view.History);
            UpdatePlot(view);
        }
        if (exiting && !view.Busy && !runningRequest)
            CompleteExit();
    }

    private async Task VerifyRecoveryAsync()
    {
        var view = engine.View;
        if (runningRequest || exiting || view.Busy || !view.RecoveryPending)
            return;
        ShowWindow();
        await ExecuteRequestAsync(engine.VerifyPendingReadOnlyAsync, "只读核验", readOnly: true);
    }

    private async Task RunAsync(bool recovery)
    {
        if (runningRequest || exiting)
            return;
        var view = engine.View;
        if (!view.Compatible || view.Busy || !view.Settings.Approval || view.Settings.Mode == RunMode.Monitor || view.RecoveryPending != recovery)
            return;
        ShowWindow();
        if (recovery)
        {
            if (MessageBox.Show(window, "将尝试恢复上次记录的原节点位置设置。网络可能短暂中断。允许现在恢复？",
                RestoreAction, MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) == DialogResult.Yes && engine.View.RecoveryPending)
                await ExecuteRequestAsync(engine.RestorePendingAsync, "恢复原节点");
            return;
        }

        var request = engine.PrepareGlobalProbe(out var reason);
        if (request == null)
        {
            MessageBox.Show(window, reason, BenchmarkAction, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        runningRequest = true;
        try
        {
            using var dialog = BuildGlobalConfirmation(request);
            if (dialog.ShowDialog(window) != DialogResult.OK || exiting || closing) return;
            await ExecuteRequestAsync(() => engine.RunGlobalProbeAsync(request, request.ActivityWarning.Length != 0), "测速");
        }
        finally
        {
            engine.CancelGlobalProbe(request);
            runningRequest = false;
            if (!closing) Render();
        }
    }

    private Form BuildGlobalConfirmation(GlobalProbeRequest request)
    {
        bool risk = request.ActivityWarning.Length != 0;
        var dialog = new Form
        {
            Text = BenchmarkAction, BackColor = Theme.Panel, ForeColor = Ink, ShowIcon = false, ShowInTaskbar = false,
            StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false, AutoScaleDimensions = new SizeF(96, 96),
            AutoScaleMode = AutoScaleMode.Dpi, ClientSize = new Size(550, 350)
        };
        dialog.SuspendLayout();
        void LabelAt(string text, int y, int height, float size, Color color, bool bold = false)
        {
            var label = TextLabel(text, size, bold);
            label.AutoSize = false;
            label.TextAlign = ContentAlignment.MiddleLeft;
            label.ForeColor = color;
            label.SetBounds(26, y, 498, height);
            dialog.Controls.Add(label);
        }
        LabelAt(risk ? "本轮优选可能多次中断连接" : "确认测速并优选", 16, 44, 15, Ink, true);
        LabelAt("当前出口    " + request.SourceNode, 66, 30, 10, Ink);
        LabelAt($"最多 {request.CandidateLimit} 个候选节点    ·    剩余预算 {request.AvailableMiB} MiB", 98, 36, 12, Accent, true);
        LabelAt(request.ActivityWarning + "本轮会依次切换节点，可能多次中断 SSH 和下载。其他传输也会影响测速结果。",
            140, 72, 10, Theme.Amber);
        LabelAt($"综合表现提升至少 {request.ImprovementPercent}% 时保留优选节点，否则尝试恢复原位置。本次确认仅对本轮及必要的恢复有效。",
            210, 58, 10, Ink);
        var decline = Command("取消");
        var start = Command(risk ? "仍要优选" : "开始优选", true);
        decline.DialogResult = DialogResult.Cancel;
        start.DialogResult = DialogResult.OK;
        decline.SetBounds(26, 282, 132, 42);
        start.SetBounds(362, 282, 162, 42);
        dialog.Controls.AddRange(new Control[] { decline, start });
        dialog.CancelButton = decline;
        dialog.ActiveControl = decline;
        dialog.ResumeLayout(false);
        return dialog;
    }

    private async Task<string> ExecuteRequestAsync(Func<Task<string>> request, string operation, bool readOnly = false)
    {
        runningRequest = true;
        verifyingRecovery = readOnly;
        Render();
        string? result = null;
        try
        {
            result = await request();
        }
        catch (Exception ex)
        {
            result = $"无法完成{operation}（{ex.GetType().Name}）。";
        }
        finally
        {
            runningRequest = false;
            verifyingRecovery = false;
            Render();
        }
        if (!string.IsNullOrWhiteSpace(result) && !closing && !exiting && result != engine.View.Message)
            MessageBox.Show(window, result, $"{operation}结果", MessageBoxButtons.OK, MessageBoxIcon.Information);
        return result ?? "";
    }

    private bool AuthorizeCityMode()
    {
        var previous = engine.View.Settings;
        if (exiting || runningRequest || engine.View.Busy) return false;
        if (previous.Mode == RunMode.Automatic &&
            MessageBox.Show(window, "城市测速完成后由您选节点。是否切换并保存为手动优选，停止自动调度？\n\n下一步会单独确认本次测速。",
                "保留手动选择", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return false;
        if (previous.Mode != RunMode.Manual) CommitMode(RunMode.Manual);
        return engine.View.Settings is { Mode: RunMode.Manual, Approval: true };
    }

    private bool ConfirmMode(RunMode selected, Preferences previous)
    {
        if (selected == RunMode.Monitor || (previous.Approval && previous.Mode == selected) ||
            (previous.Mode == RunMode.Automatic && selected == RunMode.Manual)) return true;
        string frequency = selected == RunMode.Automatic
            ? "全自动模式会按已保存的参数在后台评估、测速和切换节点。"
            : "手动模式只在您另行确认后执行测速或切换。";
        return MessageBox.Show(window,
            $"{frequency}\n\n测速会通过官方客户端依次切换节点，网络可能短暂中断。切换失败时会尝试恢复原节点。\n\n确认立即启用{selected.DisplayName()}，并在下次启动时沿用？",
            "授权节点切换", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    private void CommitMode(RunMode selected)
    {
        var previous = engine.View.Settings;
        if (selected == previous.Mode) return;
        if (!ConfirmMode(selected, previous))
        {
            mode.SelectedIndex = (int)engine.View.Settings.Mode;
            return;
        }
        // A mode change must be durable even when numeric edits are still incomplete.
        ApplyPreferences(previous with { Mode = selected, Approval = selected != RunMode.Monitor }, modeOnly: true);
    }

    private void SavePreferences()
    {
        // Some keyboard or accessibility paths can change the selection without a commit event.
        var selected = (RunMode)mode.SelectedIndex;
        if (selected != engine.View.Settings.Mode)
        {
            CommitMode(selected);
            if (selected != engine.View.Settings.Mode) return;
        }
        var previous = engine.View.Settings;
        if (downloadWeight.Value + stabilityWeight.Value + uploadWeight.Value + pingWeight.Value != 100 ||
            downloadWeight.Value + pingWeight.Value == 0)
        {
            settingsMessage.Text = "四项合计须为 100%，下载或 Ping 至少一项须大于 0。";
            return;
        }
        if (!ConfirmMode(previous.Mode, previous)) return;
        var settings = previous with
        {
            Approval = previous.Mode != RunMode.Monitor,
            IntervalHours = (int)interval.Value,
            ImprovementPercent = (int)improvement.Value,
            CooldownMinutes = (int)cooldown.Value,
            BudgetMiB = (int)budget.Value,
            MaxCandidates = (int)candidates.Value,
            DownloadWeight = (double)downloadWeight.Value,
            StabilityWeight = (double)stabilityWeight.Value,
            UploadWeight = (double)uploadWeight.Value,
            PingWeight = (double)pingWeight.Value
        };
        ApplyPreferences(settings);
    }

    private void EnterMonitorMode() => CommitMode(RunMode.Monitor);

    private void ApplyPreferences(Preferences settings, bool modeOnly = false)
    {
        string outcome;
        try
        {
            outcome = engine.Configure(settings);
        }
        catch (Exception ex)
        {
            outcome = $"无法保存设置（{ex.GetType().Name}）。";
        }
        var active = engine.View.Settings;
        mode.SelectedIndex = (int)active.Mode;
        if (outcome.Length > 0)
        {
            settingsMessage.Text = outcome;
            if (modeOnly)
                MessageBox.Show(window, $"{outcome}\n当前模式为{active.Mode.DisplayName()}。", "工作模式未保存",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        else if (modeOnly) settingsMessage.Text = "工作模式已保存。修改其他参数后，请点击「保存设置」。";
        else
        {
            PopulatePreferences(active);
            settingsMessage.Text = "已保存设置。";
        }
        Render();
    }

    private void PopulatePreferences(Preferences settings)
    {
        mode.SelectedIndex = (int)settings.Mode;
        SetNumber(interval, settings.IntervalHours);
        SetNumber(improvement, settings.ImprovementPercent);
        SetNumber(cooldown, settings.CooldownMinutes);
        SetNumber(budget, settings.BudgetMiB);
        SetNumber(candidates, settings.MaxCandidates);
        SetWeights((decimal)settings.DownloadWeight, (decimal)settings.StabilityWeight,
            (decimal)settings.UploadWeight, (decimal)settings.PingWeight);
    }

    private void SetWeights(decimal down, decimal stability, decimal up, decimal ping)
    {
        assigningWeights = true;
        try
        {
            SetNumber(downloadWeight, down);
            SetNumber(stabilityWeight, stability);
            SetNumber(uploadWeight, up);
            SetNumber(pingWeight, ping);
            strategy.SelectedIndex = (down, stability, up, ping) switch
            {
                (75, 20, 5, 0) => 0, (100, 0, 0, 0) => 1, (0, 0, 0, 100) => 2,
                (55, 20, 5, 20) => 3, _ => 4
            };
        }
        finally { assigningWeights = false; }
    }

    private static string PingText(PingSample? sample) =>
        sample?.MedianMs is double ms && double.IsFinite(ms) && ms >= 0 ? Value(ms) : "—";

    private static string PingHelp(PingSample? sample) => sample is { Sent: > 0 }
        ? $"ICMP · 1.1.1.1 · 收到 {sample.Received}/{sample.Sent} 个回应" : "未测或路径不可用";

    private void UpdateRanks(IReadOnlyList<RankRow> rows)
    {
        if (ReferenceEquals(previousRanks, rows) || previousRanks.SequenceEqual(rows))
            return;
        previousRanks = rows;
        string? selected = ranking.CurrentRow?.Tag as string;
        updatingRanks = true;
        try
        {
            ranking.Rows.Clear();
            foreach (var row in rows)
            {
                int index = ranking.Rows.Add(row.Node, row.Provider, row.Score > 0 ? Value(row.Score) : "—", Value(row.DownMbps),
                    Value(row.P10Mbps), Value(row.UpMbps), PingText(row.Ping), ShortDate(row.At));
                ranking.Rows[index].Cells[6].ToolTipText = PingHelp(row.Ping);
                ranking.Rows[index].Tag = row.Node;
                if (row.Node == selected)
                    ranking.CurrentCell = ranking.Rows[index].Cells[0];
            }
        }
        finally
        {
            updatingRanks = false;
        }
    }

    private void UpdateLogs(IReadOnlyList<LogEntry> entries)
    {
        if (ReferenceEquals(previousLogs, entries) || previousLogs.SequenceEqual(entries))
            return;
        previousLogs = entries;
        logs.Rows.Clear();
        foreach (var entry in entries.OrderByDescending(item => item.At).Take(250))
        {
            int i = logs.Rows.Add(LocalDate(entry.At), entry.Kind, entry.Message);
            logs.Rows[i].Cells[1].Style.ForeColor = entry.Kind switch
            {
                "异常" => Theme.Amber, "切换" or "恢复" => Theme.Mint, "监控" or "计划" => Theme.Sky, _ => Theme.Muted
            };
        }
    }

    private void UpdateHistoryChoices(IReadOnlyList<HistoryPoint> history)
    {
        if (ReferenceEquals(choiceHistory, history) || choiceHistory.SequenceEqual(history))
            return;
        choiceHistory = history;
        string? chosen = historyNode.SelectedItem as string ?? ranking.CurrentRow?.Tag as string;
        var nodes = history.Select(point => point.Node).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        updatingChoices = true;
        try
        {
            historyNode.Items.Clear();
            historyNode.Items.AddRange(nodes);
            int index = Array.FindIndex(nodes, name => name.Equals(chosen, StringComparison.OrdinalIgnoreCase));
            if (nodes.Length > 0)
                historyNode.SelectedIndex = Math.Max(0, index);
        }
        finally
        {
            updatingChoices = false;
        }
    }

    private void UpdatePlot(Dashboard view)
    {
        var selected = historyNode.SelectedItem as string ?? ranking.CurrentRow?.Tag as string ?? view.Node;
        if (selected == plotNode && (ReferenceEquals(previousHistory, view.History) || previousHistory.SequenceEqual(view.History)))
            return;
        plotNode = selected;
        previousHistory = view.History;
        plot.SetData(selected, view.History.Where(point => string.Equals(point.Node, selected, StringComparison.OrdinalIgnoreCase))
            .Where(point => double.IsFinite(point.DownMbps) && double.IsFinite(point.P10Mbps) && point.DownMbps >= 0 && point.P10Mbps >= 0)
            .OrderBy(point => point.At).TakeLast(90).ToArray());
    }

    public void ShowWindow()
    {
        if (window.WindowState == FormWindowState.Minimized)
            window.WindowState = FormWindowState.Normal;
        window.Show();
        // The first Show can inherit SW_HIDE from the process launcher.
        if (!IsWindowVisible(window.Handle)) ShowNativeWindow(window.Handle, 5); // SW_SHOW
        window.Activate();
        Render();
    }

    private void RequestExit()
    {
        if (exiting)
            return;
        exiting = true;
        if (engine.View.Busy || runningRequest)
        {
            if (!verifyingRecovery)
                engine.Cancel();
            ShowWindow();
            return;
        }
        CompleteExit();
    }

    private void CompleteExit()
    {
        if (closing)
            return;
        closing = true;
        timer.Stop();
        tray.Visible = false;
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            closing = true;
            timer.Dispose();
            tray.Visible = false;
            tray.Dispose();
            trayIcon.Dispose();
            trayMenu.Dispose();
            window.Dispose();
            icon.Dispose();
        }
        base.Dispose(disposing);
    }

    private static string ConnectionText(string value) => value?.Trim().ToLowerInvariant() switch
    {
        "connected" => "已连接",
        "disconnected" => "未连接",
        "connecting" => "正在连接",
        "disconnecting" => "正在断开",
        "error" => "连接异常",
        "unknown" or "" or null => "等待检测",
        _ => value
    };

    private static string LocalDate(DateTimeOffset? value) => value?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "—";
    private static string ShortDate(DateTimeOffset value) => value.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    private static string Value(double value) => double.IsFinite(value) && value >= 0 ? value.ToString("0.##", CultureInfo.InvariantCulture) : "—";
    private static Label TextLabel(string text = "", float size = 10F, bool bold = false) => new()
    {
        Text = text,
        AutoSize = true,
        ForeColor = Ink,
        Font = new Font("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular)
    };

    private static Button Command(string title, bool primary = false) => new SurfaceButton
    {
        Text = title, Primary = primary, AccessibleName = title, Size = new Size(166,42),
        Symbol = title switch { BenchmarkAction => "\uE9D9", VerifyRecoveryAction => "\uEA18", "保存设置" => "\uE74E", "返回地球" => "\uE72B", _ => "" }
    };

    private static NumericUpDown Number(int min, int max) => new()
    {
        Minimum = min, Maximum = max, Width = 128, ThousandsSeparator = true, BackColor = Theme.Hover,
        ForeColor = Theme.White, BorderStyle = BorderStyle.FixedSingle, TextAlign = HorizontalAlignment.Center
    };
    private static void SetNumber(NumericUpDown input, decimal value) => input.Value = Math.Clamp(Math.Round(value), input.Minimum, input.Maximum);

    private static TableLayoutPanel Stack(Padding padding)
    {
        var stack = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = padding, Margin = new Padding(0) };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return stack;
    }

    private static void Add(TableLayoutPanel table, Control control)
    {
        int row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.Controls.Add(control, 0, row);
    }

    private static void AddField(TableLayoutPanel table, string title, Control input)
    {
        int row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var label = TextLabel(title);
        label.Anchor = AnchorStyles.Left;
        label.Margin = new Padding(0, 11, 5, 11);
        input.Margin = new Padding(0, 8, 0, 8);
        input.Anchor = AnchorStyles.Left;
        input.AccessibleName = title;
        table.Controls.Add(label, 0, row);
        table.Controls.Add(input, 1, row);
    }

    private static DataGridView Grid() => new()
    {
        Dock = DockStyle.Fill,
        BackgroundColor = Theme.Panel,
        RowTemplate = { Height = 36 },
        CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
        ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
        ColumnHeadersHeight = 40,
        BorderStyle = BorderStyle.None,
        GridColor = Line,
        ReadOnly = true,
        RowHeadersVisible = false,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        MultiSelect = false,
        Font = new Font("Microsoft YaHei UI", 9F),
        EnableHeadersVisualStyles = false,
        ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = Theme.Hover, ForeColor = Ink, SelectionBackColor = Theme.Hover, Padding = new Padding(6,3,4,3) },
        DefaultCellStyle = new DataGridViewCellStyle
        {
            ForeColor = Ink,
            BackColor = Theme.Panel,
            SelectionBackColor = Color.FromArgb(21, 64, 74),
            SelectionForeColor = Ink,
            Padding = new Padding(6, 6, 4, 6)
        },
        AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.FromArgb(16,30,48) }
    };

    private static void AddColumn(DataGridView target, string title, int weight, int minimum) => target.Columns.Add(new DataGridViewTextBoxColumn
    {
        HeaderText = title,
        FillWeight = weight,
        MinimumWidth = minimum,
        SortMode = DataGridViewColumnSortMode.NotSortable
    });

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(IntPtr handle);

    [DllImport("user32.dll", EntryPoint = "ShowWindow", ExactSpelling = true)]
    private static extern bool ShowNativeWindow(IntPtr handle, int show);

    private sealed class SpeedPlot : Control
    {
        private HistoryPoint[] data = Array.Empty<HistoryPoint>();
        private string server = "";

        public SpeedPlot()
        {
            Dock = DockStyle.Fill;
            BackColor = Theme.Panel;
            DoubleBuffered = true;
            ResizeRedraw = true;
            AccessibleName = "所选节点的平均下载和 P10 下载速度历史";
        }

        public void SetData(string name, HistoryPoint[] points)
        {
            server = name;
            data = points;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs args)
        {
            base.OnPaint(args);
            var graphics = args.Graphics;
            if (data.Length == 0)
            {
                TextRenderer.DrawText(graphics, server == "深测 · 当前网络" ? "当前网络暂无有效深测记录" : "暂无已完成的测速记录", Font, ClientRectangle, Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                return;
            }
            int scale = DeviceDpi;
            int S(int value) => value * scale / 96;
            var bounds = RectangleF.FromLTRB(S(62), S(39), Width - S(27), Height - S(32));
            if (bounds.Width < S(80) || bounds.Height < S(20))
                return;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var linePen = new Pen(Line);
            using var downPen = new Pen(Accent, 2F);
            using var p10Pen = new Pen(Purple, 2F) { DashStyle = DashStyle.Dash };
            using var downBrush = new SolidBrush(Accent);
            using var p10Brush = new SolidBrush(Purple);

            int labelRight = Width - S(18);
            TextRenderer.DrawText(graphics, server, Font, new Rectangle(S(12), S(8), S(245), S(22)), Ink, TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(graphics, "平均下载", Font, new Point(labelRight - S(165), S(8)), Accent);
            TextRenderer.DrawText(graphics, "P10 下载", Font, new Point(labelRight - S(77), S(8)), Purple);

            double highest = Math.Max(1, data.Max(point => Math.Max(point.DownMbps, point.P10Mbps)));
            double order = Math.Pow(10, Math.Floor(Math.Log10(highest)));
            double max = Math.Ceiling(highest / order * 2) / 2 * order;
            for (int index = 0; index <= 3; index++)
            {
                float y = bounds.Bottom - bounds.Height * index / 3;
                graphics.DrawLine(linePen, bounds.Left, y, bounds.Right, y);
                TextRenderer.DrawText(graphics, Value(max * index / 3), Font, new Rectangle(0, (int)y - S(8), S(56), S(19)),
                    Muted, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
            }

            var start = data[0].At;
            var end = data[^1].At;
            double duration = (end - start).TotalSeconds;
            PointF Location(HistoryPoint point, double rate) => new(
                duration <= 0 ? bounds.Left + bounds.Width / 2 : bounds.Left + (float)((point.At - start).TotalSeconds / duration * bounds.Width),
                bounds.Bottom - (float)(rate / max * bounds.Height));
            var average = data.Select(point => Location(point, point.DownMbps)).ToArray();
            var p10 = data.Select(point => Location(point, point.P10Mbps)).ToArray();
            DrawSeries(graphics, downPen, downBrush, average);
            DrawSeries(graphics, p10Pen, p10Brush, p10);

            int labelTop = (int)bounds.Bottom + S(4);
            if (duration <= 0)
            {
                TextRenderer.DrawText(graphics, ShortDate(start), Font, new Rectangle((int)bounds.Left, labelTop, (int)bounds.Width, S(19)),
                    Muted, TextFormatFlags.HorizontalCenter);
            }
            else
            {
                TextRenderer.DrawText(graphics, ShortDate(start), Font, new Point((int)bounds.Left, labelTop), Muted);
                TextRenderer.DrawText(graphics, ShortDate(end), Font, new Rectangle((int)bounds.Left, labelTop, (int)bounds.Width, S(19)),
                    Muted, TextFormatFlags.Right);
            }
        }

        private static void DrawSeries(Graphics graphics, Pen pen, Brush brush, PointF[] points)
        {
            if (points.Length > 1)
                graphics.DrawLines(pen, points);
            foreach (var point in points)
                graphics.FillEllipse(brush, point.X - 2, point.Y - 2, 4, 4);
        }
    }
}
