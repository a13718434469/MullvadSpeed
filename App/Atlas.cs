using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using MullvadSpeed.Core;

namespace MullvadSpeed.App;

internal static class Places
{
    private static readonly Dictionary<string, string> Cities = (
        "tia地拉那 bue布宜诺斯艾利斯 adl阿德莱德 bne布里斯班 mel墨尔本 per珀斯 syd悉尼 vie维也纳 bru布鲁塞尔 for福塔莱萨 sao圣保罗 sof索非亚 " +
        "yyc卡尔加里 mtr蒙特利尔 tor多伦多 van温哥华 scl圣地亚哥 bog波哥大 zag萨格勒布 prg布拉格 cph哥本哈根 tll塔林 hel赫尔辛基 bod波尔多 " +
        "mrs马赛 par巴黎 ber柏林 dus杜塞尔多夫 fra法兰克福 ath雅典 hkg香港 bud布达佩斯 jpu雅加达 dub都柏林 tlv特拉维夫 mil米兰 pmo巴勒莫 " +
        "osa大阪 tyo东京 kul吉隆坡 qro克雷塔罗 ams阿姆斯特丹 akl奥克兰 los拉各斯 osl奥斯陆 svg斯塔万格 lim利马 mnl马尼拉 waw华沙 lis里斯本 " +
        "buh布加勒斯特 beg贝尔格莱德 sin新加坡 bts布拉迪斯拉发 lju卢布尔雅那 jnb约翰内斯堡 bcn巴塞罗那 mad马德里 vlc瓦伦西亚 got哥德堡 mma马尔默 " +
        "sto斯德哥尔摩 zrh苏黎世 bkk曼谷 ist伊斯坦布尔 glw格拉斯哥 lon伦敦 mnc曼彻斯特 iev基辅 qas阿什本 atl亚特兰大 bos波士顿 chi芝加哥 " +
        "dal达拉斯 den丹佛 det底特律 hou休斯敦 mkc堪萨斯城 lax洛杉矶 txc麦卡伦 mia迈阿密 nyc纽约 okc俄克拉何马城 phx菲尼克斯 pdx波特兰 " +
        "rag罗利 slc盐湖城 sfo旧金山 sjc圣何塞 sea西雅图 uyk锡考克斯 was华盛顿").Split(' ').ToDictionary(s => s[..3], s => s[3..]);

    private static readonly Dictionary<string, string> Countries = (
        "al阿尔巴尼亚 ar阿根廷 au澳大利亚 at奥地利 be比利时 br巴西 bg保加利亚 ca加拿大 cl智利 co哥伦比亚 hr克罗地亚 cz捷克 dk丹麦 ee爱沙尼亚 " +
        "fi芬兰 fr法国 de德国 gr希腊 hk中国香港 hu匈牙利 id印度尼西亚 ie爱尔兰 il以色列 it意大利 jp日本 my马来西亚 mx墨西哥 nl荷兰 nz新西兰 " +
        "ng尼日利亚 no挪威 pe秘鲁 ph菲律宾 pl波兰 pt葡萄牙 ro罗马尼亚 rs塞尔维亚 sg新加坡 sk斯洛伐克 si斯洛文尼亚 za南非 es西班牙 se瑞典 " +
        "ch瑞士 th泰国 tr土耳其 gb英国 ua乌克兰 us美国").Split(' ').ToDictionary(s => s[..2], s => s[2..]);

    internal static string Name(RelayCity c) => Cities.GetValueOrDefault(c.CityCode, c.City);
    internal static string Country(RelayCity c) => Countries.GetValueOrDefault(c.CountryCode, c.Country);
    internal static RelayCity? Active(Dashboard d) => d.State == "已连接"
        ? d.Cities.FirstOrDefault(c => d.Node.StartsWith(c.CountryCode + "-" + c.CityCode + "-", StringComparison.OrdinalIgnoreCase))
        : null;
}

// Orthographic projection. A drag changes the camera, never the VPN location.
internal sealed class Atlas : Control
{
    private static readonly Lazy<byte[]> Mask = new(() =>
    {
        using var resource = typeof(Atlas).Assembly.GetManifestResourceStream("MullvadSpeed.Land.bin")
            ?? throw new InvalidOperationException("缺少地球轮廓。");
        using var data = new MemoryStream();
        resource.CopyTo(data);
        return data.ToArray();
    });
    private const double Rad = Math.PI / 180;
    private double _lat = 29, _lon = 18, _zoom = 1;
    private double _zoomGoal = 1;
    private readonly Motion _camera;
    private bool _turning;
    private Bitmap? _earth;
    private RelayCity? _active, _hover;
    private IReadOnlyList<RelayCity> _cities = Array.Empty<RelayCity>();
    private readonly List<(PointF Point, RelayCity City)> _hits = new();
    private bool _pressed, _drag;
    private Point _origin, _last;
    private RelayCity? _pressedCity;
    private int _hot = -1;
    private readonly ToolTip _tips = new();
    private string _legend = "";
    private float ScaleUnit => DeviceDpi / 96f;
    private float Radius => Math.Min(Width * .39f, Height * .428f) * (float)_zoom;
    private float CX => Width * .49f;
    private float CY => Height * .486f;

    internal event Action<RelayCity>? CityClicked;

    internal Atlas()
    {
        _camera = new(this);
        BackColor = Theme.Base;
        DoubleBuffered = ResizeRedraw = true;
        TabStop = true;
        AccessibleName = "全球节点地图。点击城市查看节点和测速历史，方向键旋转，正负键缩放，Home 回到当前节点。";
    }

    internal void UpdateData(Dashboard view)
    {
        var selected = Places.Active(view);
        if (ReferenceEquals(_cities, view.Cities) && selected == _active) return;
        _pressedCity = null;
        _cities = view.Cities;
        _legend = _cities.Count == 0 ? "等待节点列表" :
            $"{_cities.Select(c => c.CountryCode).Distinct().Count()} 个国家和地区   ·   {_cities.Count} 座城市   ·   {_cities.Sum(c => c.Count)} 个节点";
        // A refreshed list carries new relay objects, even when the city is unchanged.
        bool moved = _active?.CountryCode != selected?.CountryCode || _active?.CityCode != selected?.CityCode;
        _active = selected;
        if (moved && selected != null) Center(animate: false);
        _hover = null;
        Invalidate();
    }

    private void Center(bool animate = true)
    {
        double lat = Math.Clamp((_active?.Latitude ?? 32) - 5, -64, 64);
        double lon = (_active?.Longitude ?? 0) + 17;
        if (animate) MoveTo(lat, lon, 1);
        else
        {
            StopMotion();
            _lat = lat; _lon = lon; _zoom = _zoomGoal = 1;
            ResetImage();
        }
    }
    private void StopMotion()
    {
        if (!_camera.Running) return;
        _camera.Stop();
        _turning = false;
        _zoomGoal = _zoom;
        ResetImage();
    }
    private void MoveTo(double lat, double lon, double zoom)
    {
        StopMotion();
        _hover = _pressedCity = null;
        var fromLat = _lat;
        var fromLon = _lon;
        var fromZoom = _zoom;
        var delta = Math.IEEERemainder(lon - fromLon, 360);
        _zoomGoal = zoom;
        _turning = delta != 0 || fromLat != lat;
        // A zoom only scales the cached sphere. Rebuild at full resolution on the last frame.
        _camera.Start(_turning ? 280 : 160, t =>
        {
            _zoom = fromZoom + (zoom - fromZoom) * t;
            _lat = fromLat + (lat - fromLat) * t;
            _lon = Math.IEEERemainder(fromLon + delta * t, 360);
            if (!_camera.Running) _turning = false;
            if (_turning || !_camera.Running) ResetImage();
            else Invalidate();
        });
    }
    private void ResetImage()
    {
        _pressedCity = null;
        _hover = null;
        _earth?.Dispose();
        _earth = null;
        Invalidate();
    }
    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); ResetImage(); }
    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible) { StopMotion(); EndGesture(); ResetImage(); }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { _camera.Dispose(); _earth?.Dispose(); _tips.Dispose(); }
        base.Dispose(disposing);
    }

    private static bool Land(byte[] mask, int x, int y)
    {
        int i = Math.Clamp(y, 0, 719) * 1440 + (x + 1440) % 1440;
        return (mask[i >> 3] & (128 >> (i & 7))) != 0;
    }
    private static int Rgb(double red, double green, double blue) =>
        unchecked((int)0xff000000) | ((int)Math.Clamp(red, 0, 255) << 16) |
        ((int)Math.Clamp(green, 0, 255) << 8) | (int)Math.Clamp(blue, 0, 255);

    private Bitmap RenderSphere(int side)
    {
        var bitmap = new Bitmap(side, side, PixelFormat.Format32bppPArgb);
        var mask = Mask.Value;
        var data = new int[side * side];
        double sin = Math.Sin(_lat * Rad), cos = Math.Cos(_lat * Rad), radius = side / 2.0;
        for (int row = 0; row < side; row++)
        {
            double y = (radius - row - .5) / radius;
            for (int col = 0; col < side; col++)
            {
                double x = (col + .5 - radius) / radius;
                double depth = 1 - x * x - y * y;
                if (depth < 0) continue;
                double z = Math.Sqrt(depth);
                double lat = Math.Asin(Math.Clamp(y * cos + z * sin, -1, 1)) / Rad;
                double lon = Math.Atan2(x, z * cos - y * sin) / Rad + _lon;
                double u = ((lon + 540) % 360) * 4, v = (90 - lat) * 4;
                int i = (int)u, j = (int)v;
                bool land = Land(mask, i, j);
                bool coast = land && (!Land(mask, i - 1, j) || !Land(mask, i + 1, j) || !Land(mask, i, j - 1) || !Land(mask, i, j + 1));
                double light = Math.Clamp(.54 - x * .4 + y * .43 + z * .16, .08, 1);
                double rim = 1 - z;
                double haze = rim * rim * (.35 + light);
                double glint = Math.Pow(rim, 5) * (.55 + light);
                double detail = 0;
                if (land)
                {
                    double px = (u + ((j / 4) & 1) * 2) % 4 - 2, py = v % 4 - 2;
                    double fleck = Math.Max(0, 1 - (px * px + py * py) / 2.55);
                    detail = .48 + .7 * fleck + (coast ? .39 : 0);
                    detail *= .28 + .72 * light;
                }
                double grid = (Math.Abs(Math.IEEERemainder(lon, 15)) < .105 ||
                               Math.Abs(Math.IEEERemainder(lat, 15)) < .105) ? .42 + z * .58 : 0;
                data[row * side + col] = Rgb(6 + light * 4 + detail * 24 + haze * 21 + glint * 87 + grid * 10,
                    15 + light * 27 + detail * 113 + haze * 76 + glint * 90 + grid * 19,
                    33 + light * 43 + detail * 125 + haze * 107 + glint * 67 + grid * 22);
            }
        }
        var bits = bitmap.LockBits(new Rectangle(0, 0, side, side), ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try { Marshal.Copy(data, 0, bits.Scan0, data.Length); }
        finally { bitmap.UnlockBits(bits); }
        return bitmap;
    }

    private bool Project(RelayCity city, out PointF point)
    {
        double lon = (city.Longitude - _lon) * Rad, lat = city.Latitude * Rad;
        double a = Math.Cos(lat) * Math.Cos(lon), b = Math.Sin(lat), tilt = _lat * Rad;
        point = new(CX + Radius * (float)(Math.Cos(lat) * Math.Sin(lon)),
            CY - Radius * (float)(b * Math.Cos(tilt) - a * Math.Sin(tilt)));
        return a * Math.Cos(tilt) + b * Math.Sin(tilt) > .025;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width < 60 || Height < 60) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float r = Radius, s = ScaleUnit;
        var sphere = new RectangleF(CX - r, CY - r, 2 * r, 2 * r);
        float halo = r * 1.29f;
        using (var path = new GraphicsPath())
        {
            path.AddEllipse(CX - halo, CY - halo, halo * 2, halo * 2);
            using var glow = new PathGradientBrush(path) { CenterColor = Color.FromArgb(8, 108, 186), SurroundColors = new[] { Theme.Base } };
            glow.InterpolationColors = new ColorBlend
            {
                Colors = new[] { Theme.Base, Color.FromArgb(9, 25, 47), Color.FromArgb(16, 61, 100), Color.FromArgb(36, 135, 190), Theme.Base },
                Positions = new[] { 0f, .12f, .20f, .226f, 1f }
            };
            g.FillPath(glow, path);
        }
        var stars = new Random(778);
        using var star = new SolidBrush(Color.White);
        for (int i = 0; i < 260; i++)
        {
            int x = stars.Next(Width), y = stars.Next(Height);
            star.Color = Color.FromArgb((int)(Math.Min(1, x / (Width * .18)) * stars.Next(28, 133)), 150, 198, 242);
            float size = (i % 13 == 0 ? 1.8f : 1f) * s;
            g.FillEllipse(star, x, y, size, size);
        }
        int side = Math.Clamp((int)Math.Ceiling(2 * r * 1.12), 96, _turning ? 256 : _drag ? 350 : 1120);
        _earth ??= RenderSphere(side);
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.DrawImage(_earth, sphere);
        using var edge = new Pen(Color.FromArgb(185, 99, 209, 255), 1.1f * s);
        g.DrawEllipse(edge, sphere);
        _hits.Clear();
        foreach (var c in _cities)
        {
            if (!Project(c, out var p)) continue;
            _hits.Add((p, c));
            if (c == _active || c == _hover) continue;
            Marker(g, p, Color.FromArgb(176, 227, 255), false, s);
        }
        if (_active is not null && Project(_active, out var selected))
        {
            Marker(g, selected, Theme.Mint, true, s);
            if (_hover is null && !_drag && !_turning) DrawCallout(g, selected, _active, true, s);
        }
        if (_hover is not null && Project(_hover, out var hovered))
        {
            Marker(g, hovered, Theme.Mint, true, s);
            DrawCallout(g, hovered, _hover, _hover == _active, s);
        }
        DrawTools(g, s);
        if (CY + r > Height - 35 * s)
        {
            using var fade = new LinearGradientBrush(new RectangleF(0, Height - 49 * s, Width, 50 * s), Color.FromArgb(0, Theme.Base), Theme.Base, 90);
            fade.InterpolationColors = new ColorBlend
            {
                Colors = new[] { Color.FromArgb(0, Theme.Base), Color.FromArgb(218, Theme.Base), Theme.Base },
                Positions = new[] { 0f, .50f, 1f }
            };
            g.FillRectangle(fade, 0, Height - 49 * s, Width, 49 * s);
        }
        Theme.Text(g, _legend, 11.5f * s, Theme.Muted, 0, Height - 30 * s, Width - 4 * s, 21 * s, center: true);
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, ClientRectangle, Theme.Mint, BackColor);
    }

    private static void Marker(Graphics g, PointF p, Color color, bool main, float s)
    {
        using var brush = new SolidBrush(Color.FromArgb(main ? 56 : 32, color));
        float a = (main ? 15 : 6) * s;
        g.FillEllipse(brush, p.X - a, p.Y - a, 2 * a, 2 * a);
        if (main)
        {
            using var ring = new Pen(color, 1.35f * s);
            g.DrawEllipse(ring, p.X - 10 * s, p.Y - 10 * s, 20 * s, 20 * s);
        }
        a = (main ? 6 : 2.65f) * s;
        brush.Color = Color.FromArgb(8, 33, 60);
        g.FillEllipse(brush, p.X - a, p.Y - a, 2 * a, 2 * a);
        a -= (main ? 1.5f : .85f) * s;
        brush.Color = color;
        g.FillEllipse(brush, p.X - a, p.Y - a, 2 * a, 2 * a);
    }
    private void DrawCallout(Graphics g, PointF p, RelayCity city, bool current, float s)
    {
        string name = Places.Name(city);
        string caption = city == _hover ? $"{name}  ·  {city.Count} 个节点  ·  点击查看" :
            name + "  ·  " + city.CityCode.ToUpperInvariant();
        var color = current ? Theme.Mint : Color.White;
        float w = Math.Min(Width - 20 * s, Theme.Measure(g, caption, 12 * s, true) + 28 * s), h = 31 * s;
        bool left = p.X > Width * .45f || p.X > w + 72 * s;
        float dy = p.Y > 80 * s ? -52 * s : 52 * s;
        var box = new RectangleF(Math.Clamp(left ? p.X - w - 39 * s : p.X + 39 * s, 6 * s, Math.Max(6 * s, Width - w - 6 * s)),
            Math.Clamp(p.Y + dy - h / 2, 6 * s, Math.Max(6 * s, Height - h - 34 * s)), w, h);
        using var pen = new Pen(Color.FromArgb(182, color), s);
        g.DrawLine(pen, p.X, p.Y, left ? box.Right - 6 * s : box.Left + 6 * s, box.Top + h / 2);
        Theme.Box(g, box, 7 * s, Color.FromArgb(249, 8, 26, 42), Color.FromArgb(148, color));
        Theme.Text(g, caption, 12 * s, color, box.X, box.Y, w, h, bold: true, center: true);
    }
    private RectangleF Tool(int n) => new(Width - 51 * ScaleUnit, Height - (148 - n * 35) * ScaleUnit, 32 * ScaleUnit, 32 * ScaleUnit);
    private int ToolAt(Point p)
    {
        for (int i = 0; i < 3; i++) if (Tool(i).Contains(p)) return i;
        return -1;
    }
    private void DrawTools(Graphics g, float s)
    {
        for (int i = 0; i < 3; i++)
        {
            var b = Tool(i);
            Theme.Box(g, b, 8 * s, i == _hot ? Theme.Hover : Theme.Panel, Theme.Border);
            float x = b.X + b.Width / 2, y = b.Y + b.Height / 2;
            using var p = new Pen(i == _hot ? Theme.Mint : Theme.White, 1.45f * s);
            if (i == 2)
            {
                g.DrawEllipse(p, x - 5 * s, y - 5 * s, 10 * s, 10 * s);
                g.DrawLine(p, x, y - 8 * s, x, y - 4 * s); g.DrawLine(p, x, y + 4 * s, x, y + 8 * s);
                g.DrawLine(p, x - 8 * s, y, x - 4 * s, y); g.DrawLine(p, x + 4 * s, y, x + 8 * s, y);
            }
            else
            {
                g.DrawLine(p, x - 5 * s, y, x + 5 * s, y);
                if (i == 0) g.DrawLine(p, x, y - 5 * s, x, y + 5 * s);
            }
        }
    }
    private RelayCity? CityAt(Point pointer)
    {
        if (!ClientRectangle.Contains(pointer) || pointer.Y >= Height - 32 * ScaleUnit || ToolAt(pointer) >= 0)
            return null;

        // Use the current camera even if a resize or zoom is waiting for a repaint.
        // The nearest visible centre wins when markers overlap.
        RelayCity? nearest = null;
        float distance = 100 * ScaleUnit * ScaleUnit;
        foreach (var city in _cities)
        {
            if (!Project(city, out var p) || p.X < 0 || p.X >= Width || p.Y < 0 ||
                p.Y >= Height - 32 * ScaleUnit || ToolAt(Point.Round(p)) >= 0) continue;
            float dx = p.X - pointer.X, dy = p.Y - pointer.Y;
            float squared = dx * dx + dy * dy;
            if (squared >= distance) continue;
            nearest = city;
            distance = squared;
        }
        return nearest;
    }

    private bool MovedBeyondClick(Point pointer)
    {
        float threshold = 4 * ScaleUnit;
        return Math.Abs(pointer.X - _origin.X) >= threshold || Math.Abs(pointer.Y - _origin.Y) >= threshold;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        Focus();
        int tool = ToolAt(e.Location);
        if (tool >= 0) { if (tool == 2) Center(); else Zoom(tool == 0 ? 1 : -1); return; }
        StopMotion();
        _origin = _last = e.Location;
        _pressedCity = CityAt(e.Location);
        _pressed = true;
        Capture = true;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_pressed && !_drag)
        {
            if (!MovedBeyondClick(e.Location)) return;
            _drag = true;
            Cursor = Cursors.SizeAll;
        }
        if (_drag)
        {
            if (Radius <= 0) return;
            _lon = Math.IEEERemainder(_lon - (e.X - _last.X) * 65 / Radius, 360);
            _lat = Math.Clamp(_lat + (e.Y - _last.Y) * 65 / Radius, -88, 88);
            _last = e.Location; ResetImage(); return;
        }
        int next = ToolAt(e.Location);
        var hit = _camera.Running ? null : CityAt(e.Location);
        if (_hover == hit && next == _hot) return;
        _hover = hit; _hot = next;
        _tips.SetToolTip(this, next switch { 0 => "放大", 1 => "缩小", 2 => "定位当前出口", _ => "" });
        Cursor = next >= 0 || hit != null ? Cursors.Hand : Cursors.SizeAll;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || !_pressed) return;
        var city = _pressedCity;
        bool clicked = city is not null && !_drag && !MovedBeyondClick(e.Location) && CityAt(e.Location) == city;
        EndGesture();
        if (clicked) CityClicked?.Invoke(city!);
    }

    private void EndGesture()
    {
        bool redraw = _drag;
        _pressedCity = null;
        _pressed = _drag = false;
        if (Capture) Capture = false;
        if (redraw) ResetImage();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && (_pressed || _drag)) EndGesture();
    }
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e); _hover = null; _hot = -1; Invalidate();
    }
    private void Zoom(int steps)
    {
        if (!_pressed) MoveTo(_lat, _lon, Math.Clamp(_zoomGoal * Math.Pow(1.14, steps), .67, 2.6));
        else _pressedCity = null;
    }
    protected override void OnMouseWheel(MouseEventArgs e) { Zoom(Math.Sign(e.Delta)); base.OnMouseWheel(e); }
    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Left or Keys.Right or Keys.Up or Keys.Down || base.IsInputKey(keyData);
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.KeyCode)
        {
            case Keys.Left: StopMotion(); _lon -= 10; break;
            case Keys.Right: StopMotion(); _lon += 10; break;
            case Keys.Up: StopMotion(); _lat = Math.Min(88, _lat + 8); break;
            case Keys.Down: StopMotion(); _lat = Math.Max(-88, _lat - 8); break;
            case Keys.Home: Center(); break;
            case Keys.Add: case Keys.Oemplus: Zoom(1); break;
            case Keys.Subtract: case Keys.OemMinus: Zoom(-1); break;
            default: return;
        }
        _lon = Math.IEEERemainder(_lon, 360);
        e.Handled = true;
        if (!_camera.Running) ResetImage();
    }
}
