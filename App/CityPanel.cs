using MullvadSpeed.Core;

namespace MullvadSpeed.App;

public sealed partial class TrayApp
{
    private sealed class CityPanel : Panel
    {
        private readonly Engine engine;
        private readonly Func<bool> enableManual;
        private readonly Func<ManualSwitchRequest, bool, Task<string>> switchNode;
        private readonly Func<CityProbeRequest, bool, Task<string>> testCity;
        private readonly Button probe = Command("只测这个城市", true);
        private CityProbeRequest? testing;
        private CityProbeProgress? displayed;
        private bool probing, stopping;
        private bool Confirming => pending != null || testing != null;
        private readonly Motion motion;
        private double barProgress = 1;
        private readonly Button back = Command("返回地球");
        private readonly Label heading = TextLabel("", 16, true);
        private readonly Label count = TextLabel();
        private readonly DataGridView nodes = Grid();
        private readonly DataGridView history = Grid();
        private readonly Label selected = TextLabel("", 12, true);
        private readonly Label detail = TextLabel("", 9);
        private readonly Label empty = TextLabel("此节点暂无测速记录");
        private readonly Label note = TextLabel("", 9);
        private readonly Button action = Command("切换到此节点");
        private readonly Button pin = Command("固定节点");
        private readonly SpeedPlot chart = new();
        private readonly Panel confirmPane = new() { Dock = DockStyle.Fill, BackColor = Paper, Visible = false };
        private readonly Panel card = new() { BackColor = Theme.Panel };
        private readonly Button decline = Command("取消");
        private readonly Button accept = Command("确认切换", true);
        private readonly Label question = TextLabel("确认手动切换节点", 15, true);
        private readonly Label source = TextLabel();
        private readonly Label target = TextLabel("", 12, true);
        private readonly Label warning = TextLabel("切换可能短暂中断网络、SSH 和下载。若连接失败，助手会尝试恢复原位置并核验保护和出口。", 10);
        private readonly Panel body = new() { Dock = DockStyle.Fill, BackColor = Paper };
        private ManualSwitchRequest? pending;
        private RelayCity? city;
        private bool filling;
        private string lastNode = "";
        private DateTimeOffset? lastRun;
        private string? result;
        private Relay? Choice => nodes.CurrentRow?.Tag as Relay;

        internal CityPanel(Engine engine, Action goBack, Func<bool> enableManual,
            Func<ManualSwitchRequest, bool, Task<string>> switchNode, Func<CityProbeRequest, bool, Task<string>> testCity)
        {
            this.engine = engine;
            this.enableManual = enableManual;
            this.switchNode = switchNode;
            this.testCity = testCity;
            Dock = DockStyle.Fill;
            DoubleBuffered = ResizeRedraw = true;
            Visible = false;
            count.ForeColor = detail.ForeColor = note.ForeColor = empty.ForeColor = Muted;
            target.ForeColor = Accent;
            warning.ForeColor = Theme.Amber;
            foreach (var l in new[] { heading, count, selected, note, empty, detail, source, target, warning, question })
            {
                l.AutoSize = false;
                l.AutoEllipsis = true;
                l.TextAlign = ContentAlignment.MiddleLeft;
            }
            count.TextAlign = ContentAlignment.MiddleRight;
            empty.TextAlign = ContentAlignment.MiddleCenter;
            empty.BackColor = Theme.Panel;
            nodes.AccessibleName = "本城市的中继节点和最近有效下载速度";
            history.AccessibleName = "所选节点的测速历史，单位为兆比特每秒";
            nodes.Dock = history.Dock = chart.Dock = DockStyle.None;
            AddColumn(nodes, "#", 32, 29);
            AddColumn(nodes, "节点", 137, 112);
            AddColumn(nodes, "供应商", 83, 63);
            AddColumn(nodes, "下载 Mb/s", 89, 78);
            AddColumn(nodes, "Ping", 64, 51);
            nodes.Columns[4].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            nodes.Columns[4].ToolTipText = "隧道内 ICMP 往返时间中位数（ms）";
            nodes.Columns[0].DefaultCellStyle.Padding = new Padding(3, 2, 0, 2);
            nodes.Columns[0].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            nodes.Columns[0].HeaderCell.Style.Padding = Padding.Empty;
            nodes.Columns[0].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
            nodes.Columns[2].DefaultCellStyle.Padding = new Padding(2, 4, 1, 4);
            nodes.CellPainting += DrawSpeed;
            motion = new Motion(nodes);
            Disposed += (_, _) => motion.Dispose();
            AddColumn(history, "时间", 98, 91);
            AddColumn(history, "类型", 46, 41);
            AddColumn(history, "网络", 44, 41);
            AddColumn(history, "下载", 64, 56);
            AddColumn(history, "P10", 61, 56);
            AddColumn(history, "上传", 59, 53);
            AddColumn(history, "Ping", 51, 46);
            history.Columns[6].ToolTipText = "隧道内 ICMP 往返时间中位数（ms）";
            nodes.Columns[3].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            for (int i = 3; i < 7; i++) history.Columns[i].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            history.DefaultCellStyle.Padding = new Padding(1, 4, 1, 4);
            history.ColumnHeadersDefaultCellStyle.Padding = new Padding(3);
            body.Controls.AddRange(new Control[] {back, heading, count, nodes, selected, detail, chart, history, empty, note, action, probe});
            body.Controls.Add(pin);
            pin.Click += (_, _) =>
            {
                if (Choice is not { } relay || Confirming) return;
                var clear = engine.View.Settings.PinnedHostname == relay.Hostname;
                var error = engine.SetPinnedRelay(clear ? null : relay);
                if (error.Length == 0 && city != null) FillCity(city, engine.View);
                NotifyBlocked(error.Length == 0 ? engine.View.Message : error);
            };
            card.Controls.AddRange(new Control[] {question, source, target, warning, decline, accept});
            confirmPane.Controls.Add(card);
            Controls.Add(body);
            Controls.Add(confirmPane);
            back.Click += (_, _) => goBack();
            action.Click += (_, _) => RequestSwitch();
            probe.Click += (_, _) => RequestProbe();
            decline.Click += (_, _) => Dismiss();
            accept.Click += async (_, _) => await AcceptAsync();
            nodes.CurrentCellChanged += (_, _) => { if (!filling) ShowHistory(); };
            VisibleChanged += (_, _) =>
            {
                if (!Visible) { motion.Stop(); barProgress = 1; Dismiss(); }
                engine.SetCityBrowserOpen(Visible);
                if (Visible) RefreshView(engine.View);
            };
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (body == null || Width < 200 || Height < 200) return;
            float scale = Math.Min(DeviceDpi / 96f, Math.Min(Width / 824f, Height / 495f));
            int S(int px) => (int)Math.Round(px * scale);
            int pad = S(26), gap = S(22);
            int top = S(87), bottom = Height - S(91);
            int split = pad + (int)((Width - 2 * pad - gap) * (Width / scale < 940 ? .453 : .428));
            int right = split + gap, span = Width - right - pad;
            back.SetBounds(pad, S(24), S(110), S(38));
            heading.SetBounds(pad + S(127), S(18), Width - 2 * pad - S(525), S(48));
            count.SetBounds(Width - pad - S(394), S(21), S(212), S(43));
            probe.SetBounds(Width - pad - S(163), S(20), S(163), S(44));
            nodes.SetBounds(pad, top, split - pad, bottom - top);
            selected.SetBounds(right, top, span, S(27));
            detail.SetBounds(right, top + S(30), span, S(26));
            int chartTop = top + S(65);
            int chartHeight = (int)((bottom - chartTop) * .46);
            chart.SetBounds(right, chartTop, span, chartHeight);
            history.SetBounds(right, chartTop + chartHeight + S(12), span, bottom - chartTop - chartHeight - S(12));
            empty.SetBounds(right, chartTop, span, bottom - chartTop);
            action.SetBounds(Width - pad - S(166), bottom + S(21), S(166), S(46));
            pin.SetBounds(Width - pad - S(318), bottom + S(21), S(140), S(46));
            note.SetBounds(pad, bottom + S(9), Width - 2 * pad - S(331), S(68));
            int cw = Math.Min(Width - 2 * pad, S(550)), ch = S(345);
            card.SetBounds((Width - cw) / 2, (Height - ch) / 2, cw, ch);
            int inside = cw - 2 * pad;
            question.SetBounds(pad, S(20), inside, S(42));
            source.SetBounds(pad, S(76), inside, S(28));
            target.SetBounds(pad, S(108), inside, S(47));
            warning.SetBounds(pad, S(157), inside, S(101));
            decline.SetBounds(pad, ch - S(69), S(132), S(42));
            accept.SetBounds(cw - pad - S(162), ch - S(69), S(162), S(42));
        }

        internal void Open(RelayCity value)
        {
            Dismiss();
            result = null;
            FillCity(value, engine.View);
            Visible = true;
            BringToFront();
            nodes.Focus();
        }

        private void FillCity(RelayCity value, Dashboard view)
        {
            var keep = city?.CityCode == value.CityCode && city.CountryCode == value.CountryCode ? Choice?.Hostname : null;
            city = value;
            lastNode = view.Node;
            lastRun = view.LastRun;
            var round = engine.GetCityProbe(value);
            var changed = !ReferenceEquals(round, displayed);
            displayed = round;
            var scores = round?.Rows.ToDictionary(r => r.Hostname) ?? new Dictionary<string, CityProbeRow>();
            var best = scores.Values.Max(r => r.Mbps) ?? 0;
            heading.Text = $"{Places.Name(value)}  ·  {Places.Country(value)}";
            count.Text = round == null ? $"{value.Relays.Count} 个节点" :
                round.Running ? $"正在快测   {scores.Count} / {round.Total}" :
                $"{round.At.ToLocalTime():MM-dd HH:mm}  ·  {scores.Values.Count(x => round.PingWeight > 0 ? x.WeightedScore != null : x.Mbps != null)}/{round.Total} 有效";
            count.ForeColor = round == null ? Muted : Accent;
            nodes.Columns[0].Visible = round != null;
            bool weighted = round?.PingWeight > 0;
            nodes.Columns[4].Visible = weighted || view.Settings.PingWeight > 0 || round == null;
            nodes.Columns[3].HeaderText = round == null || weighted ? "Mb/s" : "Mb/s ↓";
            nodes.Columns[4].HeaderText = round?.PingWeight == 100 ? "ms ↑" : "Ping";
            nodes.Columns[3].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleRight;
            nodes.Columns[3].ToolTipText = round == null ? "最近一次有效下载速度，优先显示当前网络" :
                "双源快测平均下载速度（Mb/s），仅排列本轮有效结果";
            filling = true;
            nodes.SuspendLayout();
            int first = nodes.FirstDisplayedScrollingRowIndex;
            try
            {
                nodes.Rows.Clear();
                int chosen = 0, rank = 0;
                foreach (var relay in value.Relays.OrderByDescending(r => weighted ?
                    scores.GetValueOrDefault(r.Hostname)?.WeightedScore : scores.GetValueOrDefault(r.Hostname)?.Mbps)
                    .ThenByDescending(r => scores.ContainsKey(r.Hostname)))
                {
                    var score = scores.GetValueOrDefault(relay.Hostname);
                    bool current = view.State == "已连接" && relay.Hostname == view.Node;
                    var records = round == null ? engine.GetRelayHistory(relay.Hostname) : Array.Empty<RelayHistory>();
                    var latest = records.FirstOrDefault(r => r.Valid && r.SameNetwork) ?? records.FirstOrDefault(r => r.Valid);
                    var speed = round == null ? (latest == null ? (records.Count == 0 ? "未测" : "无有效值") : Value(latest.MeanMbps))
                        : score?.Mbps is double mbps ? Value(mbps) : score?.Status ?? (round.Running ? "待测" : "未测");
                    var number = (weighted ? score?.WeightedScore : score?.Mbps) != null ? (++rank).ToString("00") : "";
                    var pingSample = score?.Ping ?? latest?.Ping;
                    int i = nodes.Rows.Add(number, relay.Hostname, relay.Provider, speed, PingText(pingSample));
                    var row = nodes.Rows[i];
                    row.Cells[4].ToolTipText = PingHelp(pingSample);
                    if (score?.WeightedScore is double points) row.Cells[0].ToolTipText = $"本轮得分 {Value(points)}";
                    row.Tag = relay;
                    row.Cells[0].Style.ForeColor = rank <= 3 ? Accent : Muted;
                    if (current)
                    {
                        row.Cells[1].Style.ForeColor = row.Cells[1].Style.SelectionForeColor = Accent;
                        row.Cells[1].ToolTipText = "当前出口";
                    }
                    if (relay.Hostname == view.Settings.PinnedHostname)
                    {
                        row.Cells[1].Style.ForeColor = row.Cells[1].Style.SelectionForeColor = Theme.Amber;
                        row.Cells[1].ToolTipText = current ? "已固定 · 当前出口" : "已固定";
                    }
                    var cell = row.Cells[3];
                    cell.Style.ForeColor = score?.Mbps != null ? (rank == 1 ? Accent : Theme.Sky) :
                        latest != null ? Theme.Sky : score != null ? Theme.Amber : Muted;
                    if (score?.Mbps is double rate && best > 0) cell.Tag = rate / best;
                    if (latest != null)
                        cell.ToolTipText = $"{LocalDate(latest.At)} · {Kind(latest)} · {Network(latest)}网络";
                    if (relay.Hostname == (keep ?? view.Node)) chosen = i;
                }
                if (nodes.Rows.Count > 0)
                {
                    nodes.CurrentCell = nodes.Rows[chosen].Cells[1];
                    if (round != null && (changed || round.Running)) nodes.FirstDisplayedScrollingRowIndex = 0;
                    else if (first >= 0 && first < nodes.Rows.Count && keep != null) nodes.FirstDisplayedScrollingRowIndex = first;
                }
            }
            finally { nodes.ResumeLayout(); filling = false; }
            if (changed && round != null) AnimateRanking();
            ShowHistory();
        }

        private void AnimateRanking()
        {
            barProgress = 0;
            motion.Start(220, t => { barProgress = t; nodes.InvalidateColumn(3); });
        }

        private void DrawSpeed(object? sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex != 3 || nodes.Rows[e.RowIndex].Cells[3].Tag is not double portion) return;
            e.PaintBackground(e.CellBounds, true);
            var b = e.CellBounds;
            int w = (int)Math.Round((b.Width - 12) * portion * barProgress);
            if (w > 0)
            {
                using var brush = new SolidBrush(portion >= 1 ? Accent : Theme.Sky);
                e.Graphics!.FillRectangle(brush, b.Left + 5, b.Bottom - 5, w, 2);
            }
            e.PaintContent(e.CellBounds);
            e.Handled = true;
        }

        private static string Kind(RelayHistory row) => row.Deep ? "深测" : "快测";
        private static string Network(RelayHistory row) => row.SameNetwork ? "当前" : "其他";

        private void ShowHistory()
        {
            result = null;
            history.Rows.Clear();
            var host = Choice;
            var rows = host == null ? Array.Empty<RelayHistory>() : engine.GetRelayHistory(host.Hostname);
            selected.Text = host == null ? "暂无可用节点" : host.Hostname + (host.Hostname == lastNode ? "   ·   当前出口" : "") +
                (host.Hostname == engine.View.Settings.PinnedHostname ? "   ·   已固定" : "");
            detail.Text = host == null ? "" : $"{host.Provider}  ·  {(host.Owned ? "自有" : "租用")}  ·  历史 {rows.Count} 次  ·  Mb/s";
            empty.Visible = rows.Count == 0;
            empty.Text = host == null ? "当前城市已无可用节点" : "此节点暂无测速记录";
            history.Visible = chart.Visible = rows.Count > 0;
            foreach (var record in rows)
            {
                var i = history.Rows.Add(ShortDate(record.At), Kind(record), Network(record),
                    record.Valid ? Value(record.MeanMbps) : "无效",
                    record.Valid ? Value(record.P10Mbps) : "—",
                    record.Valid && record.UploadMbps is double up ? Value(up) : "—", PingText(record.Ping));
                history.Rows[i].Cells[6].ToolTipText = PingHelp(record.Ping);
                history.Rows[i].Cells[0].ToolTipText = LocalDate(record.At);
                history.Rows[i].Cells[3].Style.ForeColor = record.Valid ? Accent : Theme.Amber;
            }
            bool deep = displayed == null && rows.Any(r => r.SameNetwork && r.Deep && r.Valid) ||
                !rows.Any(r => r.SameNetwork && !r.Deep && r.Valid);
            chart.SetData(deep ? "深测 · 当前网络" : "快测 · 当前网络", rows.Where(r => r.SameNetwork && r.Deep == deep && r.Valid).Take(90).Reverse()
                .Select(r => new HistoryPoint(host!.Hostname, r.At, r.MeanMbps, r.P10Mbps, r.UploadMbps ?? 0)).ToArray());
            UpdateAction(engine.View);
        }

        internal void RefreshView(Dashboard view)
        {
            if (!Visible || city == null) return;
            var latest = view.Cities.FirstOrDefault(c => c.CountryCode == city.CountryCode && c.CityCode == city.CityCode);
            if (Confirming && ((pending?.SourceNode ?? testing?.SourceNode) != view.Node || !view.Settings.Approval ||
                latest == null || (pending != null && !latest.Relays.Contains(pending.Target)) ||
                view.Busy || !view.Compatible || view.RecoveryPending))
                Dismiss();
            if (latest == null)
            {
                action.Enabled = false;
                pin.Enabled = false;
                probe.Enabled = view.Busy && probing;
                note.Text = "当前城市清单不可用，请返回地球重新选择。";
                return;
            }
            if (!ReferenceEquals(city, latest) || lastNode != view.Node || lastRun != view.LastRun ||
                !ReferenceEquals(displayed, engine.GetCityProbe(latest)))
                FillCity(latest, view);
            UpdateAction(view);
        }

        private void UpdateAction(Dashboard view)
        {
            if (transientUntil != 0 && Environment.TickCount64 >= transientUntil)
            {
                transientUntil = 0;
                result = null;
            }
            var relay = Choice;
            bool monitor = view.Settings.Mode == RunMode.Monitor;
            bool current = relay != null && relay.Hostname == view.Node;
            bool ready = view.Compatible && !view.Busy && !view.RecoveryPending && !Confirming;
            string reason = relay == null ? "请选择节点。" : engine.ManualSwitchBlock(relay);
            action.Text = action.AccessibleName = current ? "当前出口" : "切换到此节点";
            var pinned = view.Settings.PinnedHostname;
            bool samePin = relay?.Hostname == pinned;
            pin.Text = pin.AccessibleName = samePin ? "解除固定" : pinned.Length > 0 ? "改为固定此节点" : "固定节点";
            pin.Enabled = relay != null && !view.Busy && !view.RecoveryPending && !Confirming;
            action.Enabled = !current && relay != null && ready && (pinned.Length == 0 || samePin) && (monitor || reason.Length == 0);
            action.Visible = !current && !view.Busy;
            bool ranked = displayed is { Running: false } && displayed.Rows.Any(r => r.Mbps.HasValue);
            ((SurfaceButton)action).Primary = ranked;
            ((SurfaceButton)probe).Primary = !ranked || probing;
            probe.Text = probe.AccessibleName = probing ? "停止测速" : "只测这个城市";
            probe.Enabled = probing ? view.Busy && !stopping : pinned.Length == 0 && ready && city?.Relays.Count > 0;
            if (view.Busy) note.Text = stopping ? "已请求停止，等待核验原位置和保护…" : view.Message;
            else if (view.RecoveryPending) note.Text = "原位置尚未核验。请返回全球概览，先核验恢复记录。";
            else if (result != null) note.Text = result;
            else if (pinned.Length != 0) note.Text = $"已固定 {pinned}，暂停优选。切换至固定节点仍需确认。";
            else if (!view.Compatible) note.Text = view.Message;
            else if (monitor) note.Text = "安全监控中。测速或切换需先开启手动优选，再单独确认。";
            else if (!current && reason.Length > 0) note.Text = reason;
            else if (view.Settings.Mode == RunMode.Automatic) note.Text = "浏览时暂停调度。城市测速需先改为手动优选。";
            else if (displayed != null) note.Text = displayed.PingWeight == 100 ? "本轮按有效 Ping 从低到高排名，单位 ms。" :
                displayed.PingWeight > 0 ? $"本轮按加权得分排名，Ping 占 {displayed.PingWeight}%。悬停名次查看分数。" :
                "本轮按平均下载速度排名。选中节点后需另行确认。";
            else note.Text = "双源下载快测，结束后恢复原位置。不会自动选用最快节点。";
        }

        private void RequestProbe()
        {
            if (probing)
            {
                stopping = true;
                engine.Cancel();
                UpdateAction(engine.View);
                return;
            }
            if (city == null || Confirming || !enableManual() || !Visible) return;
            testing = engine.PrepareCityProbe(city, out var reason);
            if (testing == null) { NotifyBlocked(reason); return; }
            bool risk = testing.ActivityWarning.Length != 0;
            question.Text = risk ? "本轮测速可能多次中断连接" : "确认城市测速";
            source.Text = "当前出口    " + testing.SourceNode;
            target.Text = $"{Places.Name(city)}   ·   {testing.Count} / {city.Relays.Count} 个节点   ·   最多 {testing.MaximumMiB} MiB";
            warning.Text = testing.ActivityWarning +
                (testing.Count < city.Relays.Count ? "受预算或失败等待期限制，仅测部分节点。" : "") +
                "逐个临时切换可能多次中断 SSH 和下载，也可能影响测速结果。结束后尝试恢复原位置，最终节点由您自选。仅本轮有效。";
            ShowConsent(risk ? "仍要测速" : "确认测速");
        }

        private void RequestSwitch()
        {
            if (Choice is not { } relay || Confirming || probing) return;
            if (engine.View.Settings.Mode == RunMode.Monitor && !enableManual()) return;
            if (Choice != relay || !Visible) return;
            pending = engine.PrepareManualSwitch(relay, out var reason);
            if (pending == null) { NotifyBlocked(reason); return; }
            bool risk = pending.ActivityWarning.Length != 0;
            question.Text = risk ? "切换可能中断正在进行的传输" : "确认手动切换节点";
            source.Text = "当前出口    " + pending.SourceNode;
            target.Text = "目标节点    " + pending.Target.Hostname + "   ·   " + Places.Name(city!);
            warning.Text = risk
                ? pending.ActivityWarning + " 若切换失败，会尝试恢复原位置并核验保护和出口，期间可能再次断网。仅本次操作有效。"
                : "切换可能短暂中断网络、SSH 和下载。若连接失败，助手会尝试恢复原位置并核验保护和出口。";
            ShowConsent(risk ? "仍要切换" : "确认切换");
        }

        private long transientUntil;
        private void NotifyBlocked(string reason)
        {
            result = reason;
            transientUntil = Environment.TickCount64 + 7500;
            UpdateAction(engine.View);
        }

        private void ShowConsent(string title)
        {
            accept.Text = accept.AccessibleName = title;
            body.Visible = false;
            confirmPane.Visible = true;
            confirmPane.BringToFront();
            decline.Focus();
        }

        private void Dismiss()
        {
            if (!Confirming) return;
            if (pending != null) engine.CancelManualSwitch(pending);
            if (testing != null) engine.CancelCityProbe(testing);
            testing = null;
            pending = null;
            confirmPane.Visible = false;
            body.Visible = true;
            UpdateAction(engine.View);
            if (Visible) nodes.Focus();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData != Keys.Escape) return base.ProcessCmdKey(ref msg, keyData);
            if (Confirming) Dismiss(); else back.PerformClick();
            return true;
        }

        private async Task AcceptAsync()
        {
            var change = pending;
            var test = testing;
            if (!Confirming) return;
            if (!Visible || (change != null && Choice != change.Target) ||
                (test != null && (city?.CityCode != test.City.CityCode || city.CountryCode != test.City.CountryCode)))
            { Dismiss(); return; }
            pending = null;
            testing = null;
            probing = test != null;
            stopping = false;
            confirmPane.Visible = false;
            body.Visible = true;
            action.Enabled = probe.Enabled = false;
            string message = test != null ? await testCity(test, test.ActivityWarning.Length != 0)
                : await switchNode(change!, change!.ActivityWarning.Length != 0);
            probing = stopping = false;
            if (IsDisposed) return;
            RefreshView(engine.View);
            transientUntil = Environment.TickCount64 + 30000;
            result = message;
            UpdateAction(engine.View);
        }
    }
}
