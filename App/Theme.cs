using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace MullvadSpeed.App;

internal static class Theme
{
    internal static readonly Color Base = Color.FromArgb(7, 14, 26);
    internal static readonly Color Panel = Color.FromArgb(14, 25, 42);
    internal static readonly Color Hover = Color.FromArgb(24, 47, 67);
    internal static readonly Color Border = Color.FromArgb(34, 52, 73);
    internal static readonly Color White = Color.FromArgb(235, 244, 252);
    internal static readonly Color Muted = Color.FromArgb(149, 171, 195);
    internal static readonly Color Mint = Color.FromArgb(67, 233, 193);
    internal static readonly Color Sky = Color.FromArgb(106, 175, 255);
    internal static readonly Color Lilac = Color.FromArgb(175, 151, 255);
    internal static readonly Color Amber = Color.FromArgb(255, 193, 100);
    internal const string Latin = "Segoe UI";
    internal const string Mono = "Consolas";
    internal const string Chinese = "Microsoft YaHei UI";
    internal static Color Blend(Color a, Color b, float amount) => Color.FromArgb(
        (int)Math.Round(a.R + (b.R - a.R) * amount),
        (int)Math.Round(a.G + (b.G - a.G) * amount),
        (int)Math.Round(a.B + (b.B - a.B) * amount));
    internal static GraphicsPath Round(RectangleF box, float r)
    {
        var path = new GraphicsPath();
        float d = Math.Max(1, Math.Min(2 * r, Math.Min(box.Width, box.Height)));
        path.AddArc(box.Left, box.Top, d, d, 180, 90);
        path.AddArc(box.Right - d, box.Top, d, d, 270, 90);
        path.AddArc(box.Right - d, box.Bottom - d, d, d, 0, 90);
        path.AddArc(box.Left, box.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
    internal static void Box(Graphics g, RectangleF rect, float radius, Color fill, Color outline)
    {
        using var path = Round(rect, radius);
        using var brush = new SolidBrush(fill);
        using var pen = new Pen(outline);
        g.FillPath(brush, path);
        if (outline.A > 0) g.DrawPath(pen, path);
    }
    internal static void Text(Graphics g, string value, float size, Color color, float x, float y, float width, float height,
        bool bold = false, bool center = false, string face = Chinese, bool wrap = false, bool right = false)
    {
        if (width <= 1 || height <= 1 || size <= 1 || string.IsNullOrEmpty(value)) return;
        using var font = new Font(face, size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(color);
        using var typographic = StringFormat.GenericTypographic;
        using var format = new StringFormat(typographic)
        {
            Alignment = right ? StringAlignment.Far : center ? StringAlignment.Center : StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = wrap ? StringFormatFlags.LineLimit : StringFormatFlags.NoWrap
        };
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.DrawString(value, font, brush, new RectangleF(x, y, width, height), format);
    }
    internal static float Measure(Graphics g, string value, float size, bool bold = false, string face = Chinese)
    {
        using var font = new Font(face, size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        using var format = StringFormat.GenericTypographic;
        return g.MeasureString(value, font, 10000, format).Width;
    }
    internal static void Glyph(Graphics g, string icon, float size, Color color, float x, float y, float width, float height) =>
        Text(g, icon, size, color, x, y, width, height, center: true, face: "Segoe MDL2 Assets");

    internal static void Planet(Graphics g, float x, float y, float size)
    {
        var state = g.Save();
        g.TranslateTransform(x, y);
        g.ScaleTransform(size / 40, size / 40);
        g.RotateTransform(-27);
        using var outer = new Pen(Mint, 2.6f);
        using var orbit = new Pen(White, 2.1f);
        using var brush = new LinearGradientBrush(new Point(-10, -14), new Point(11, 16), Mint, Color.FromArgb(23, 121, 188));
        using var night = new SolidBrush(Base);
        g.DrawEllipse(orbit, -21, -6.5f, 42, 13);
        g.FillEllipse(brush, -14, -14, 28, 28);
        g.FillEllipse(night, -10, -11, 25, 24);
        g.DrawArc(outer, -14, -14, 28, 28, 32, 121);
        g.DrawArc(orbit, -21, -6.5f, 42, 13, 0, 180);
        using var star = new SolidBrush(Mint);
        g.FillEllipse(star, 3, -14, 6, 6);
        g.Restore(state);
    }
}

// UI-thread, one-shot transitions. No polling between interactions, even in the tray.
internal sealed class Motion : IDisposable
{
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SystemParametersInfo(uint action, uint size, out int enabled, uint flags);
    private readonly Control _owner;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 16 };
    private Action<float>? _frame;
    private long _start;
    private int _duration;
    internal bool Running => _frame != null;
    internal Motion(Control owner)
    {
        _owner = owner;
        _timer.Tick += Tick;
    }
    internal void Start(int duration, Action<float> frame)
    {
        Stop();
        const uint SPI_GETCLIENTAREAANIMATION = 0x1042;
        if (!_owner.Visible || !_owner.Enabled || !_owner.IsHandleCreated ||
            SystemInformation.HighContrast || SystemInformation.TerminalServerSession ||
            !SystemParametersInfo(SPI_GETCLIENTAREAANIMATION, 0, out var animate, 0) || animate == 0)
        {
            frame(1);
            return;
        }
        _start = Environment.TickCount64;
        _duration = duration;
        _frame = frame;
        _timer.Start();
    }
    private void Tick(object? sender, EventArgs e)
    {
        if (_frame is not { } frame) return;
        float t = (Environment.TickCount64 - _start) / (float)_duration;
        if (t >= 1 || !_owner.Visible || _owner.FindForm()?.WindowState == FormWindowState.Minimized)
        {
            Stop();
            frame(1);
        }
        else frame(1 - (1 - t) * (1 - t) * (1 - t));
    }
    internal void Stop() { _timer.Stop(); _frame = null; }
    public void Dispose() { _frame = null; _timer.Dispose(); }
}

internal sealed class SurfaceButton : Button
{
    private bool _primary;
    internal bool Primary
    {
        get => _primary;
        set { if (_primary != value) { _primary = value; Invalidate(); } }
    }
    internal bool Navigation { get; init; }
    internal bool Selected
    {
        get => _selected;
        set { if (_selected != value) { _selected = value; Transition(); } }
    }
    internal string Symbol { get; init; } = "";
    private readonly Motion _motion;
    private bool _hover, _selected;
    private float _warmth, _selection;
    internal SurfaceButton()
    {
        _motion = new(this);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        BackColor = Theme.Base; ForeColor = Theme.White;
        DoubleBuffered = true; ResizeRedraw = true; Cursor = Cursors.Hand;
        UseVisualStyleBackColor = false;
    }
    private void Transition()
    {
        float from = _warmth, to = _hover && Enabled ? 1 : 0;
        float fromSelection = _selection, toSelection = Selected ? 1 : 0;
        _motion.Start(155, t =>
        {
            _warmth = from + (to - from) * t;
            _selection = fromSelection + (toSelection - fromSelection) * t;
            Invalidate();
        });
    }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Transition(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Transition(); }
    protected override void OnVisibleChanged(EventArgs e)
    {
        if (!Visible)
        {
            _motion?.Stop();
            _hover = false;
            _warmth = 0;
            _selection = Selected ? 1 : 0;
        }
        base.OnVisibleChanged(e);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) _motion.Dispose();
        base.Dispose(disposing);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width < 4 || Height < 4) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Theme.Base);
        float s = Math.Min(DeviceDpi / 96f, Height / (Navigation ? 44f : 36f));
        var rect = new RectangleF(1, 1, Width - 2, Height - 2);
        if (!Navigation && Primary && Enabled)
        {
            using var path = Theme.Round(rect, 10 * s);
            using var gradient = new LinearGradientBrush(rect, Theme.Blend(Theme.Mint, Color.FromArgb(131, 255, 222), _warmth),
                Theme.Blend(Color.FromArgb(48, 205, 214), Color.FromArgb(105, 229, 228), _warmth), 10);
            g.FillPath(gradient, path);
        }
        else if (!Navigation) Theme.Box(g, rect, 10 * s, Enabled ? Theme.Blend(Theme.Panel, Theme.Hover, _warmth) : Theme.Panel, Theme.Border);
        var ink = !Enabled ? Theme.Muted : Navigation ?
            Theme.Blend(Theme.Blend(Theme.Muted, Theme.White, _warmth), Theme.Mint, _selection) :
            Primary ? Theme.Base : Theme.White;
        bool icon = Symbol.Length > 0;
        var size = (Navigation ? 14 : 14.5f) * s;
        float gap = icon ? 24 * s : 0;
        float tw = Theme.Measure(g, Text, size, !Navigation || Selected);
        if (tw + gap + 8 * s > Width) { gap = 0; icon = false; }
        float left = Math.Max(3, (Width - tw - gap) / 2);
        if (icon) Theme.Glyph(g, Symbol, 16 * s, ink, left - 1, 0, 18 * s, Height);
        Theme.Text(g, Text, size, ink, gap, 0, Width - gap, Height, !Navigation || Selected, true);
        if (Navigation && _selection > 0)
        {
            float half = (Width / 2f - left) * _selection;
            using var pen = new Pen(Theme.Mint, Math.Max(2, 2 * s));
            g.DrawLine(pen, Width / 2f - half, Height - 2, Width / 2f + half, Height - 2);
        }
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -5, -5), ink, BackColor);
    }
}

internal sealed class NavigationBar : Panel
{
    private readonly SurfaceButton[] _pages;
    private string _mode = "安全监控";
    private readonly Action<int> _select;
    internal NavigationBar(Action<int> select)
    {
        _select = select;
        DoubleBuffered = ResizeRedraw = true;
        BackColor = Theme.Base;
        var pages = new[] { ("全球概览", "\uE774"), ("排行与历史", "\uE9D9"), ("设置", "\uE713"), ("日志", "\uE8FD") };
        _pages = pages.Select((item, i) =>
        {
            var b = new SurfaceButton { Text = item.Item1, Symbol = item.Item2, Navigation = true, AccessibleName = item.Item1 };
            b.Click += (_, _) => SelectPage(i);
            return b;
        }).ToArray();
        Controls.AddRange(_pages);
    }
    internal void SelectPage(int index)
    {
        for (int i = 0; i < _pages.Length; i++)
        {
            _pages[i].Selected = i == index;
            _pages[i].Invalidate();
        }
        _select(index);
    }
    internal void SetMode(string mode)
    {
        string title = mode.Replace("模式", "").Replace("（待授权）", " · 待授权");
        if (_mode == title) return;
        _mode = title;
        AccessibleDescription = "当前模式 " + _mode;
        Invalidate();
    }
    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_pages == null) return;
        float s = Math.Min(Width / 895f, DeviceDpi / 96f);
        int[] widths = { 116, 140, 92, 92 };
        int left = (int)Math.Max(221 * s, (Width - 440 * s) / 2);
        for (int i = 0; i < _pages.Length; i++)
        {
            int width = (int)(widths[i] * s);
            _pages[i].SetBounds(left, 0, width, Height - 1);
            left += width;
        }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        float s = Math.Min(Width / 895f, DeviceDpi / 96f);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Theme.Planet(g, 47 * s, Height * .5f, 38 * s);
        Theme.Text(g, "Mullvad Speed", 19 * s, Theme.White, 76 * s, 0, 158 * s, Height, true, face: Theme.Latin);
        var color = _mode.Contains("待授权") ? Theme.Amber : _mode.Contains("全自动") ? Theme.Lilac :
            _mode.Contains("手动") ? Theme.Sky : Theme.Mint;
        float span = Math.Min(162 * s, Theme.Measure(g, _mode, 13 * s, true) + 5 * s);
        float left = Width - 29 * s - span;
        using var dot = new SolidBrush(Color.FromArgb(35, color));
        g.FillEllipse(dot, left - 24 * s, Height / 2f - 8 * s, 16 * s, 16 * s);
        dot.Color = color;
        g.FillEllipse(dot, left - 19.5f * s, Height / 2f - 3.5f * s, 7 * s, 7 * s);
        Theme.Text(g, _mode, 13 * s, color, left, 0, span, Height, true);
        using var line = new Pen(Theme.Border);
        g.DrawLine(line, 0, Height - 1, Width, Height - 1);
    }
}
