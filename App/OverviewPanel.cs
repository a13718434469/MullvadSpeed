using System.Drawing.Drawing2D;
using MullvadSpeed.Core;

namespace MullvadSpeed.App;

internal sealed class OverviewPanel : Panel
{
    private readonly Atlas _atlas = new();
    internal event Action<RelayCity>? CityClicked;
    private readonly Button _run, _verify, _restore, _cancel;
    private readonly SurfaceButton _choose = new() { Text = "设置优选模式", Primary = true, Symbol = "\uE774" };
    private readonly Queue<(double Down, double Up)> _samples = new();
    private readonly ToolTip _details = new() { AutoPopDelay = 15000 };
    private Dashboard? _view;
    private string _message = "";
    private long _lastTick;
    private int Footer => Math.Min((int)(136 * DeviceDpi / 96f), Height / 4);
    private int Split => (int)(Width * .400);
    private float Unit => Math.Min(Math.Min(Width / 950f, (Height - Footer) / 452f), DeviceDpi / 96f * 1.2f);
    private float LeftPad => Split * .117f;

    internal OverviewPanel(Button run, Button verify, Button restore, Button cancel, Action chooseMode)
    {
        DoubleBuffered = ResizeRedraw = true;
        BackColor = Theme.Base;
        _run = run; _verify = verify; _restore = restore; _cancel = cancel;
        _atlas.CityClicked += city => CityClicked?.Invoke(city);
        _choose.Click += (_, _) =>
        {
            if (_view != null && Places.Active(_view) is { } city) CityClicked?.Invoke(city);
            else chooseMode();
        };
        Controls.AddRange(new Control[] { _atlas, _run, _verify, _restore, _cancel, _choose });
        AccessibleName = "当前连接、实时速率和测速计划";
    }

    internal void Display(Dashboard view, string message, bool checking, bool exiting)
    {
        var before = _view;
        _view = view;
        _message = message;
        if (before?.Node != view.Node) _samples.Clear();
        if (view.State == "已连接" && (Environment.TickCount64 - _lastTick >= 2500 || _samples.Count == 0) && !ReferenceEquals(before, view))
        {
            _lastTick = Environment.TickCount64;
            _samples.Enqueue((view.DownMbps, view.UpMbps));
            while (_samples.Count > 36) _samples.Dequeue();
        }
        _atlas.UpdateData(view);
        bool busy = view.Busy || checking || exiting;
        bool needMode = view.Settings.Mode == RunMode.Monitor || !view.Settings.Approval;
        _choose.Text = Places.Active(view) is { } city ? $"查看{Places.Name(city)}节点" : "设置优选模式";
        _choose.Visible = !view.RecoveryPending && !busy && needMode;
        _run.Visible = !view.RecoveryPending && !busy && !needMode;
        _cancel.Visible = busy && !checking && !exiting;
        _verify.Visible = view.RecoveryPending && !busy;
        _restore.Visible = view.RecoveryPending && !busy && !needMode && view.Compatible;
        _choose.Enabled = !exiting;
        if (before?.AutomationStatus != view.AutomationStatus || before?.Message != view.Message)
            _details.SetToolTip(this, view.AutomationStatus + Environment.NewLine + message);
        AccessibleDescription = $"{view.State}，{view.Node}。下载 {view.DownMbps:0.00}，上传 {view.UpMbps:0.00} 兆比特每秒。{view.AutomationStatus}";
        if (before?.RecoveryPending != view.RecoveryPending || before?.Settings != view.Settings || before?.Compatible != view.Compatible)
            PerformLayout();
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _details.Dispose();
        base.Dispose(disposing);
    }
    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_run == null || Width < 140 || Height < 100) return;
        int height = Height - Footer;
        _atlas.SetBounds(Split, 0, Width - Split, height);
        int x = (int)LeftPad, width = Split - x - (int)(14 * Unit), y = (int)(height * .737f), h = (int)(46 * Unit);
        foreach (var button in new Button[] { _run, _verify, _cancel, _choose })
            button.SetBounds(x, y, width, h);
        if (_view is { RecoveryPending: true, Compatible: true, Settings.Approval: true } && _view.Settings.Mode != RunMode.Monitor)
        {
            int first = (int)(width * .54f), gap = (int)(7 * Unit);
            _verify.SetBounds(x, y, first, h);
            _restore.SetBounds(x + first + gap, y, width - first - gap, h);
        }
    }

    private static string Time(DateTimeOffset? value) => value?.ToLocalTime().ToString("MM-dd  HH:mm") ?? "未安排";
    private static string Volume(long bytes)
    {
        double mib = Math.Max(0, bytes) / 1048576d;
        return mib >= 1024 ? $"{mib / 1024:0.##} GiB" : $"{mib:0.#} MiB";
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_view is not { } v || Width < 300 || Height < 260) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float s = Unit, h = Height - Footer, x = LeftPad, width = Split - x - 14 * s;
        bool connected = v.State == "已连接";
        Color status = connected ? Theme.Mint : Theme.Amber;
        var city = Places.Active(v);
        var label = city == null ? (connected ? "当前出口" : v.State) : Places.Name(city);
        var country = city == null ? "" : Places.Country(city);
        float badgeY = h * .118f;
        using var lamp = new SolidBrush(Color.FromArgb(32, status));
        g.FillEllipse(lamp, x, badgeY - 9 * s, 18 * s, 18 * s);
        lamp.Color = status;
        g.FillEllipse(lamp, x + 5 * s, badgeY - 4 * s, 8 * s, 8 * s);
        Theme.Text(g, connected ? "VPN 已连接" : "VPN  ·  " + v.State, 13 * s, status, x + 26 * s, badgeY - 13 * s, width - 26 * s, 26 * s, true);
        float titleSize = Math.Min(42 * s, 42 * s * width / Math.Max(width, Theme.Measure(g, label, 42 * s, true)));
        float titleW = Theme.Measure(g, label, titleSize, true) + 4 * s;
        Theme.Text(g, label, titleSize, Theme.White, x - 2 * s, h * .175f, width, h * .135f, true);
        if (width - titleW > 68 * s)
            Theme.Text(g, country, 16 * s, Theme.Muted, x + titleW + 9 * s, h * .204f, width - titleW - 10 * s, h * .105f);
        Theme.Glyph(g, "\uE968", 15 * s, Theme.Muted, x, h * .318f, 18 * s, h * .056f);
        Theme.Text(g, v.Node, 16 * s, Theme.Muted, x + 26 * s, h * .318f, width - 28 * s, h * .056f, face: Theme.Mono);
        using var rule = new Pen(Theme.Border);
        g.DrawLine(rule, x, h * .421f, x + width, h * .421f);
        float gap = width * .085f, column = (width - gap) * .5f;
        DrawRate(g, x, h * .465f, column, h * .212f, true, v.DownMbps, Theme.Mint, s);
        DrawRate(g, x + column + gap, h * .465f, column, h * .212f, false, v.UpMbps, Theme.Sky, s);
        var prompt = v.Busy ? _message : v.AutomationStatus;
        if (v.Busy && !_cancel.Visible)
            Theme.Text(g, "正在核验或恢复连接…", 14 * s, Theme.Amber, x, h * .737f, width, 46 * s, true);
        Theme.Text(g, prompt, 12.5f * s, Theme.Muted, x, h * .847f, width, h * .128f, wrap: true);
        DrawFooter(g, v, h, Math.Min(s, Footer / 124f));
    }

    private void DrawRate(Graphics g, float x, float y, float w, float h, bool down, double speed, Color color, float s)
    {
        Theme.Glyph(g, down ? "\uE896" : "\uE898", 14 * s, color, x, y, 16 * s, 20 * s);
        Theme.Text(g, down ? "实时下载" : "实时上传", 13 * s, Theme.Muted, x + 21 * s, y, w - 21 * s, 20 * s);
        string value = speed.ToString(speed >= 1000 ? "0" : speed >= 100 ? "0.0" : "0.00", System.Globalization.CultureInfo.InvariantCulture);
        float size = 30 * s;
        float valueWidth = Theme.Measure(g, value, size, true, Theme.Latin);
        if (valueWidth > w - 47 * s) size *= Math.Max(.64f, (w - 47 * s) / valueWidth);
        valueWidth = Theme.Measure(g, value, size, true, Theme.Latin);
        Theme.Text(g, value, size, Theme.White, x - 1 * s, y + h * .2f, w, h * .415f, true, face: Theme.Latin);
        Theme.Text(g, "Mb/s", 12 * s, Theme.Muted, x + valueWidth + 6 * s, y + h * .31f, 39 * s, h * .26f, face: Theme.Latin);
        double max = Math.Max(.1, _samples.Select(t => down ? t.Down : t.Up).DefaultIfEmpty(0).Max());
        float bottom = y + h;
        var points = _samples.Select((t, i) => new PointF(x + w - w * (_samples.Count - i - 1) / Math.Max(1, _samples.Count - 1),
            bottom - (float)(Math.Clamp((down ? t.Down : t.Up) / max, 0, 1) * h * .315))).ToArray();
        using var axis = new Pen(Color.FromArgb(48, color));
        g.DrawLine(axis, x, bottom, x + w, bottom);
        if (points.Length < 2) return;
        {
            using var line = new Pen(color, 1.7f * s) { LineJoin = LineJoin.Round };
            using var shade = new LinearGradientBrush(new RectangleF(x, y + h * .65f, w, h * .36f), Color.FromArgb(69, color), Color.FromArgb(1, color), 90);
            using var fill = new GraphicsPath();
            fill.AddLines(points);
            fill.AddLine(points[^1].X, bottom, points[0].X, bottom);
            fill.CloseFigure();
            g.FillPath(shade, fill);
            g.DrawLines(line, points);
        }
        using var dot = new SolidBrush(color);
        g.FillEllipse(dot, points[^1].X - 2.5f * s, points[^1].Y - 2.5f * s, 5 * s, 5 * s);
    }
    private void DrawFooter(Graphics g, Dashboard v, float top, float s)
    {
        using var panelBrush = new SolidBrush(Color.FromArgb(11, 21, 36));
        using var border = new Pen(Theme.Border);
        g.FillRectangle(panelBrush, 0, top, Width, Footer);
        g.DrawLine(border, 0, top, Width, top);
        float x = LeftPad, w = Width - 2 * x, y = top + Footer * .12f;
        void Fact(float left, string icon, string name, string value)
        {
            Theme.Glyph(g, icon, 14 * s, Theme.Muted, left, y, 16 * s, 21 * s);
            Theme.Text(g, name, 12.5f * s, Theme.Muted, left + 22 * s, y, w * .23f, 21 * s);
            Theme.Text(g, value, 17 * s, Theme.White, left, y + 24 * s, w * .246f, 28 * s, true, face: value.Contains('未') || value.Contains('暂') ? Theme.Chinese : Theme.Latin);
        }
        Fact(x, "\uE81C", "上次测速", v.LastRun.HasValue ? Time(v.LastRun) : "暂无记录");
        Fact(x + w * .235f, "\uE823", "下次评估", Time(v.NextRun));
        Fact(x + w * .47f, "\uE9D9", "累计测速流量", Volume(v.TotalBytes));
        float left = x + w * .712f, span = w * .288f;
        Theme.Text(g, "本期测速预算", 12.5f * s, Theme.Muted, left, y, span, 21 * s);
        long cap = v.Settings.BudgetMiB * 1048576L;
        Theme.Text(g, $"{Volume(v.WindowBytes)} / {Volume(cap)}", 12 * s, Theme.White, left, y, span, 21 * s, right: true, face: Theme.Latin);
        var track = new RectangleF(left, y + 35 * s, span, 5 * s);
        Theme.Box(g, track, 2.5f * s, Theme.Border, Color.Transparent);
        track.Width *= (float)Math.Clamp((double)v.WindowBytes / cap, 0, 1);
        if (track.Width > 1) Theme.Box(g, track, 2.5f * s, Theme.Mint, Color.Transparent);
        float line = top + Footer * .655f;
        g.DrawLine(border, x, line, x + w, line);
        Theme.Text(g, "最近任务", 12 * s, Theme.Muted, x, line, 60 * s, Height - line);
        Theme.Text(g, _message, 12 * s, Color.FromArgb(180, 199, 218), x + 67 * s, line, w - 230 * s, Height - line);
        Theme.Text(g, "Mullvad CLI  " + v.Version, 12 * s, Theme.Muted, x + w - 170 * s, line, 170 * s, Height - line, right: true, face: Theme.Latin);
    }
}
