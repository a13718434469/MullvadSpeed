using System.Drawing.Imaging;
using System.Reflection;
using System.Text.Json;
using MullvadSpeed.App;
using MullvadSpeed.Core;

internal sealed class InvisibleHost : Form
{
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get { var c = base.CreateParams; c.ExStyle |= 0x08000000 | 0x80; return c; }
    }
    public InvisibleHost()
    {
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.None;
        Opacity = 0;
        Bounds = new Rectangle(-25000, -25000, 1650, 1200);
    }
}

internal static class Program
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
    private static T Field<T>(object source, string name) => (T)source.GetType().GetField(name, Flags)!.GetValue(source)!;

    // XA-XZ are private-use codes. Coordinates are rounded public city centres.
    // The fixture contains synthetic counts, providers and hostnames only.
    private const string Host = "xa-tyo-wg-006";
    private const string Measured = "xa-tyo-wg-002";
    private const string Untested = "xa-tyo-wg-018";

    private static RelayCity[] ReadFixtureCities(string root)
    {
        var cities = JsonSerializer.Deserialize<RelayCity[]>(File.ReadAllText(Path.Combine(root,"relay-cities.json")))!;
        Require(cities.Length==32 && cities.All(c=>c.CountryCode.Length==2 && c.CountryCode[0]=='x' && c.Count>0),
            "only the synthetic map fixture is allowed");
        var providers = new[] { "Demo A", "Demo B", "Demo C", "Demo D" };
        return cities.Select(c => c with {
            Relays = Enumerable.Range(1,c.Count).Select(i => new Relay(
                $"{c.CountryCode}-{c.CityCode}-wg-{i:D3}", c.Country,c.City,providers[(i-1)%providers.Length],(i%4)==1)
                { CityCode = c.CityCode, CountryCode = c.CountryCode }).ToArray()
        }).ToArray();
    }

    // Exercise the same JSON shape as saved measurements, without sending any packets.
    private static PingSample SyntheticPing(int milliseconds) =>
        JsonSerializer.Deserialize<PingSample>(JsonSerializer.Serialize(new {MedianMs=milliseconds,Sent=3,Received=3}))!;

    private static string PrepareSimulatedHistory(string root, RelayCity city)
    {
        string path = Directory.CreateDirectory(Path.Combine(root, "fixture-" + Guid.NewGuid().ToString("N"))).FullName;
        var now = DateTimeOffset.Now;
        var results = new List<object>();
        foreach (var relay in city.Relays.Take(9))
        {
            int n = int.Parse(relay.Hostname[^3..]);
            int samples = n == 2 ? 14 : n == 8 ? 1 : 3;
            for (int i = 0; i < samples; i++)
            {
                var when = now.AddMinutes(-9*n - 135*i);
                var deep = i % 3 != 2;
                var good = i != 4;
                var rate = 334 - n*14 + 31*Math.Sin(i*.8+n*.6);
                var stats = new SpeedStats(rate,rate*.95,.72*rate,rate*1.15,.07,20,10);
                var upload = new SpeedStats(.12*rate,.115*rate,rate*.092,rate*.132,.08,10,4);
                var sources = new[] {
                    new SourceMeasurement("A", stats, stats, good?0:1, 2, good, good && deep, 1024),
                    new SourceMeasurement("B", stats, stats, 0, 2, true, deep, 1024)
                };
                var measurement = new MeasurementResult(when,stats,stats,stats,deep?upload:null,good?0:1,4,2048,Array.Empty<string>(),sources,deep)
                    { Ping=i==5 ? null : SyntheticPing(38+2*n+i) };
                results.Add(new { Relay=relay, Context=i==3?"different-network":"offline-only", Hour=when.Hour, Result=measurement });
            }
        }
        results.Reverse();
        File.WriteAllText(Path.Combine(path,"state.json"),JsonSerializer.Serialize(new {Settings=new Preferences { IntervalHours=6 },Results=results}));
        return path;
    }
    private static void Require(bool ok, string message){ if(!ok) throw new InvalidOperationException(message); }
    private static void Mouse(Control a,string name,Point point, MouseButtons button=MouseButtons.Left, int delta=0) =>
        a.GetType().GetMethod(name, Flags)!.Invoke(a,new object[]{ new MouseEventArgs(button,1,point.X,point.Y,delta) });

    [STAThread]
    private static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.DpiUnaware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        var root=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","..",".."));
        if (Path.GetFileName(root)!="sprint-smoke") throw new InvalidOperationException("Folder mismatch");
        var version=typeof(TrayApp).Assembly.GetName().Version;
        Require(version?.ToString()=="1.4.0.0","unexpected helper version");
        Console.WriteLine($"Offline UI {version}. Fake VPN and synthetic speeds only. No physical network access.");
        // Use the same persistent message loop as the tray. DoEvents alone can uninstall
        // the UI synchronization context between the fake transfer and its continuation.
        Control.CheckForIllegalCrossThreadCalls = true;
        using var dispatcher = new Control();
        _ = dispatcher.Handle;
        dispatcher.BeginInvoke((Action)(() =>
        {
            try
            {
                Require(SynchronizationContext.Current is WindowsFormsSynchronizationContext, "missing UI dispatcher");
                foreach(var size in new[]{new Size(1100,760),new Size(880,640)}) CheckSize(root,size);
            }
            finally { Application.ExitThread(); }
        }));
        Application.Run();
    }
    private static void CheckSize(string root, Size size)
    {
        var output=Directory.CreateDirectory(Path.Combine(root,"shots")).FullName;
        var cities = ReadFixtureCities(root);
        var fixtureCity = cities.Single(c=>c.CityCode=="tyo"&&c.CountryCode=="xa");
        var permit = new MutationPermit();
        var vpn = new FakeVpn(cities,permit);
        var statePath=PrepareSimulatedHistory(root,fixtureCity);
        var idleSample=new NetworkSample("offline-only",true,.05,.01,.06,false,0);
        var network=idleSample;
        using var engine = new Engine(vpn,permit,
            ()=>network,
            vpn.MeasureAsync,
            statePath,TimeSpan.Zero,TimeSpan.Zero);
        engine.RefreshAsync(allowAutomatic:false).GetAwaiter().GetResult();
        Require(engine.View.Node==Host && !engine.View.Settings.Approval && engine.View.Cities.Count>0,"fixture state");
        using var container=new InvisibleHost();
        using var ui=new TrayApp(engine,startHidden:true);
        Field<NotifyIcon>(ui,"tray").Visible=false;
        Field<System.Windows.Forms.Timer>(ui,"timer").Stop();
        var form=Field<Form>(ui,"window");
        var overview=Field<Control>(ui,"overview");
        var atlas=Field<Control>(overview,"_atlas");
        var nav=Field<Control>(ui,"nav");
        var panel=Field<Control>(ui,"cityPanel");
        var render=typeof(TrayApp).GetMethod("Render",Flags)!;
        var select=nav.GetType().GetMethod("SelectPage",Flags)!;
        Action redraw=()=>{render.Invoke(ui,null); form.PerformLayout();Application.DoEvents();};
        form.TopLevel=false;
        form.FormBorderStyle=FormBorderStyle.None;
        form.StartPosition=FormStartPosition.Manual;
        form.Location=Point.Empty;
        container.Controls.Add(form);
        container.Show();form.Show();redraw();
        var nodes=Field<DataGridView>(panel,"nodes");
        var history=Field<DataGridView>(panel,"history");
        var action=Field<Button>(panel,"action");
        var pin=Field<Button>(panel,"pin");
        var back=Field<Button>(panel,"back");
        var confirm=Field<Control>(panel,"confirmPane");
        var decline=Field<Button>(panel,"decline");
        var probe=Field<Button>(panel,"probe");
        var accept=Field<Button>(panel,"accept");
        void WaitFor(Func<bool> check,string message)
        {
            long deadline=Environment.TickCount64+15000;
            while(!check() && Environment.TickCount64<deadline) { redraw(); Thread.Sleep(15); }
            redraw();
            Require(check(),message);
        }
        void Settle()
        {
            bool Running(object motion)=>(bool)motion.GetType().GetProperty("Running",Flags)!.GetValue(motion)!;
            redraw();
            // Allow the existing WinForms timers to finish without forcing a new render on every frame.
            bool Camera() => Running(Field<object>(atlas,"_camera"));
            bool Ranking() => Running(Field<object>(panel,"motion"));
            bool Navigation() => nav.Controls.OfType<Button>().Any(c=>
                c.GetType().GetField("_motion",Flags)?.GetValue(c) is { } motion && Running(motion));
            long deadline=Environment.TickCount64+15000;
            while ((Camera() || Ranking() || Navigation()) && Environment.TickCount64 < deadline)
            {
                Application.DoEvents();
                Thread.Sleep(15);
            }
            Require(!Camera() && !Ranking() && !Navigation(),
                $"animation still active: camera={Camera()}, ranking={Ranking()}, navigation={Navigation()}");
        }
        {
            form.ClientSize=size;
            select.Invoke(nav,new object[]{0});
            redraw();
            Require(form.ClientSize==size && form.DeviceDpi==96,"geometry");
            void Shot(string title, Control? overlay=null)
            {
                Application.DoEvents();
                form.PerformLayout();
                using var bitmap=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppArgb);
                bitmap.SetResolution(96,96);
                form.DrawToBitmap(bitmap,form.ClientRectangle);
                if(overlay!=null) overlay.DrawToBitmap(bitmap,overlay.Bounds);
                bitmap.Save(Path.Combine(output,$"{size.Width}-{title}.png"),ImageFormat.Png);
            }
            static IEnumerable<Control> Descendants(Control rootControl)
            {
                foreach(Control child in rootControl.Controls)
                {
                    yield return child;
                    foreach(var nested in Descendants(child)) yield return nested;
                }
            }
            Settle(); Shot("globe");
            Point PointFor(string code) => Point.Round(Field<List<(PointF Point,RelayCity City)>>(atlas,"_hits").Single(item=>item.City.CityCode==code).Point);
            var mark = PointFor("tyo");
            Mouse(atlas,"OnMouseMove",mark,MouseButtons.None);
            Require(Field<RelayCity?>(atlas,"_hover")?.CityCode=="tyo"&&!panel.Visible,"hover opened page");
            Shot("hover");
            atlas.Enabled=false;
            Mouse(atlas,"OnMouseDown",mark);
            Mouse(atlas,"OnMouseMove",new Point(mark.X+43,mark.Y+2));
            Mouse(atlas,"OnMouseUp",mark);
            Require(!panel.Visible,"drag opened city");
            Mouse(atlas,"OnMouseDown",Point.Empty);
            Mouse(atlas,"OnMouseUp",Point.Empty);
            Require(!panel.Visible,"empty space opened city");
            Mouse(atlas,"OnMouseWheel",mark,MouseButtons.None,120); Settle();
            Require(Field<double>(atlas,"_zoom")>1 && !panel.Visible,"zoom failed");
            var locate=(RectangleF)atlas.GetType().GetMethod("Tool",Flags)!.Invoke(atlas,new object[]{2})!;
            Point reset = Point.Round(new PointF(locate.Left+locate.Width/2,locate.Top+locate.Height/2));
            Mouse(atlas,"OnMouseDown",reset);Mouse(atlas,"OnMouseUp",reset);
            atlas.Enabled=true;
            Require(!panel.Visible,"locate opened city");
            Settle(); Shot("reset");
            Require(Math.Abs(Field<double>(atlas,"_zoom")-1)<.001 && !Field<bool>(atlas,"_turning"),
                "locate must settle and restore zoom");
            Mouse(atlas,"OnMouseWheel",mark,MouseButtons.None,120);
            select.Invoke(nav,new object[]{1});redraw();
            var camera=Field<object>(atlas,"_camera");
            Require(!(bool)camera.GetType().GetProperty("Running",Flags)!.GetValue(camera)!,
                "hidden map must stop animating");
            select.Invoke(nav,new object[]{0});redraw();
            Mouse(atlas,"OnMouseDown",reset);Mouse(atlas,"OnMouseUp",reset);Settle();Shot("located");
            Console.WriteLine($"PASS {size.Width} hover, drag, background, zoom, locate, hidden camera stops and no switch");
            void OpenCity()
            {
                atlas.Enabled=false;
                var target=PointFor("tyo");
                Mouse(atlas,"OnMouseDown",target);
                Require(!panel.Visible,"down opened city");
                Mouse(atlas,"OnMouseUp",target);
                atlas.Enabled=true;
                redraw();
                Require(panel.Visible&&nodes.Rows.Count==fixtureCity.Count&&nodes.Visible,"synthetic relay list");
                Require(!confirm.Visible,"selection must precede confirmation");
            }
            void Pick(string name)
            {
                var row=nodes.Rows.Cast<DataGridViewRow>().Single(row=>(row.Tag as Relay)?.Hostname==name);
                nodes.CurrentCell=row.Cells.Cast<DataGridViewCell>().First(c=>c.Visible);
                row.Selected=true;redraw();
            }
            Require(engine.Configure(new Preferences { Mode=RunMode.Monitor, Approval=false, IntervalHours=6 })=="","monitor fixture");
            redraw(); OpenCity(); Pick(Measured);
            Settle(); Shot("monitor");
            Require(probe.Visible && probe.Text=="只测这个城市" && action.Visible && action.Text=="切换到此节点","monitor actions");
            Require(vpn.BlockedCalls==0&&vpn.Probes.Count==0&&!engine.View.Settings.Approval,"monitor browsing must be passive");
            Require(pin.Visible && pin.Enabled && engine.View.Settings.PinnedHostname=="","pin available when monitoring");
            var monitorSettings=engine.View.Settings;
            pin.PerformClick(); Settle();
            Require(engine.View.Settings==(monitorSettings with { PinnedHostname=Measured }) && !confirm.Visible &&
                engine.View.Node==Host && vpn.Active==Host && vpn.Trace.Count==0 && vpn.BlockedCalls==0 &&
                vpn.Probes.Count==0 && vpn.SwitchCount==0 && !engine.View.Busy,"pinning must only change the saved preference");
            Shot("pinned");
            pin.PerformClick(); Settle();
            Require(engine.View.Settings==monitorSettings && engine.View.Settings.PinnedHostname=="" &&
                engine.View.Node==Host && vpn.Active==Host && !confirm.Visible && vpn.Trace.Count==0 &&
                vpn.BlockedCalls==0 && vpn.Probes.Count==0 && vpn.SwitchCount==0 && !engine.View.Busy,
                "unpinning must leave the original exit and permissions unchanged");
            Console.WriteLine($"PASS {size.Width} pin and unpin from monitor change only the preferred hostname with no switch or probe");
            back.PerformClick();redraw();
            Require(!panel.Visible&&atlas.Visible,"back to globe");
            select.Invoke(nav,new object[]{2}); Settle();
            Require(!panel.Visible && !overview.Visible && Field<ComboBox>(ui,"mode").Visible,
                "settings page did not open");
            Shot("settings");
            select.Invoke(nav,new object[]{0}); Settle();
            Shot("return-to-globe");
            Require(engine.Configure(new Preferences { Mode=RunMode.Manual, Approval=true, IntervalHours=6 })=="","manual fixture");
            redraw(); Settle(); Shot("manual"); OpenCity(); Pick(Host);
            Require(!action.Enabled || !action.Visible,"current relay must not reconnect");
            Pick(Untested); Shot("unmeasured");
            Require(!history.Visible || history.Rows.Count==0,"untested relay must have no measured values");
            Pick(Measured); Shot("history");
            Require(history.Visible && history.Rows.Count==14,"history failed to load");
            Require(history.Columns.Count>=7 && history.Columns[6].Visible &&
                history.Rows[0].Cells[6].Value?.ToString()?.Contains("42")==true &&
                history.Rows[5].Cells[6].Value?.ToString()=="—", "synthetic Ping or missing sample not displayed");
            Console.WriteLine($"PASS {size.Width} history shows the simulated 42 ms median and a dash for missing Ping");
            var sessionData=engine.GetRelayHistory(Measured);
            Require(sessionData.Count==14 && sessionData.Count(x=>!x.SameNetwork)==1 &&
                sessionData.Count(x=>!x.Valid)==1 && sessionData.Any(x=>!x.Deep),"mixed history lost");
            Require(history.Rows.Cast<DataGridViewRow>().Any(x => x.Cells[3].Value?.ToString()=="无效"), "bad measurement must be visible and not displayed as speed");
            Require(action.Enabled&&action.Visible,"manual node button not enabled");
            string stateFile=Path.Combine(statePath,"state.json");
            var before=File.ReadAllBytes(stateFile);
            action.PerformClick();redraw();
            Require(confirm.Visible&&decline.Visible&&decline.Enabled,"confirmation was not presented");
            var pending=Field<ManualSwitchRequest?>(engine,"_pendingSwitch");
            Require(pending?.SourceNode==Host&&pending.Target.Hostname==Measured,"unexpected source/target");
            Shot("confirmation");
            decline.PerformClick();redraw();
            Require(!confirm.Visible&&Field<ManualSwitchRequest?>(engine,"_pendingSwitch") is null,"cancel failed");
            Require(engine.SwitchConfirmedAsync(pending!).GetAwaiter().GetResult().Contains("失效"),"cancelled token must be unusable");
            Require(vpn.BlockedCalls==0&&vpn.Probes.Count==0&&!engine.View.Busy&&engine.View.Node==Host&&File.ReadAllBytes(stateFile).SequenceEqual(before),"cancel must leave the state untouched");
            action.PerformClick();redraw();
            Require(confirm.Visible,"confirmation did not reopen");
            select.Invoke(nav,new object[]{2});redraw();
            Require(!panel.Visible&&Field<ManualSwitchRequest?>(engine,"_pendingSwitch") is null, "leaving city must invalidate confirmation");
            select.Invoke(nav,new object[]{0});redraw();
            Shot("reopened");
            OpenCity();
            back.PerformClick();redraw();
            Require(!panel.Visible&&atlas.Visible,"return after cancel");
            Console.WriteLine($"PASS {size.Width} city click, {fixtureCity.Count} relays, untested, history, confirmation and cancel, no VPN or benchmark operation");
            var download=idleSample with { DownMbps=8, AnyMbps=8 };
            network=download;
            engine.RefreshAsync(allowAutomatic:false).GetAwaiter().GetResult();
            redraw();
            Require(!panel.Visible && engine.View.DownMbps==8,"global risk requires a simulated active download");
            var global=engine.PrepareGlobalProbe(out string reason)
                ?? throw new InvalidOperationException("Could not prepare simulated global confirmation: "+reason);
            try
            {
                // The modal runner is deliberately excluded. Host only the production dialog
                // inside the invisible fixture, with no path to start a global benchmark.
                var build=typeof(TrayApp).GetMethod("BuildGlobalConfirmation",Flags)!;
                using var dialog=(Form)build.Invoke(ui,new object[]{global})!;
                dialog.TopLevel=false;
                dialog.StartPosition=FormStartPosition.Manual;
                dialog.Location=new Point((size.Width-dialog.Width)/2,(size.Height-dialog.Height)/2);
                container.Controls.Add(dialog);
                dialog.Show();
                dialog.BringToFront();
                dialog.PerformLayout();
                Settle();
                var visible=Descendants(dialog).Where(c=>c.Visible).ToArray();
                var warningText=string.Join(" ",visible.OfType<Label>().Select(c=>c.Text));
                var cancelGlobal=visible.OfType<Button>().Single(c=>c.Text.Contains("取消"));
                var approveGlobal=visible.OfType<Button>().Single(c=>c.Text.Contains("仍要优选"));
                Require(warningText.Contains("下载") && warningText.Contains("多次") && warningText.Contains("中断") &&
                    cancelGlobal.Enabled && approveGlobal.Enabled && (cancelGlobal.Focused || dialog.ActiveControl==cancelGlobal) &&
                    !approveGlobal.Focused && dialog.AcceptButton!=approveGlobal, "global risk warning or default focus missing");
                Shot("global-risk",dialog);
                cancelGlobal.PerformClick();
                Application.DoEvents();
                Require(dialog.DialogResult==DialogResult.Cancel || !dialog.Visible, "global cancellation was not handled");
            }
            finally { engine.CancelGlobalProbe(global); }
            Require(vpn.Trace.Count==0 && vpn.Probes.Count==0 && vpn.BlockedCalls==0 && vpn.Active==Host &&
                !engine.View.Busy && engine.View.Node==Host && File.ReadAllBytes(stateFile).SequenceEqual(before),
                "global cancellation touched the simulated exit or disk");
            Console.WriteLine($"PASS {size.Width} global 8 Mbps download warning, repeated interruptions and default Cancel, no global operation");
            network=idleSample;
            engine.RefreshAsync(allowAutomatic:false).GetAwaiter().GetResult();
            redraw();
            Shot("pre-probe"); OpenCity(); Pick(Measured);
            Require(probe.Visible && probe.Enabled && probe.Text=="只测这个城市","city-only button not ready");
            probe.PerformClick(); Settle();
            Require(confirm.Visible && accept.Visible && accept.Enabled && accept.Text=="确认测速" &&
                decline.Visible && decline.Enabled && vpn.Trace.Count==0,"probe must require an explicit separate consent");
            var refused=Field<CityProbeRequest?>(engine,"_pendingProbe");
            Require(refused!=null && refused.City.CityCode=="tyo" && refused.City.CountryCode=="xa" &&
                refused.SourceNode==Host && refused.Count==fixtureCity.Count && refused.MaximumMiB>0,"unexpected probe scope");
            Shot("probe-confirmation");
            decline.PerformClick(); redraw();
            Require(Field<CityProbeRequest?>(engine,"_pendingProbe")==null &&
                engine.RunCityProbeAsync(refused!).GetAwaiter().GetResult().Contains("失效"), "cancelled probe key still active");
            Require(!confirm.Visible && vpn.Trace.Count==0 && vpn.Probes.Count==0 && !engine.View.Busy &&
                File.ReadAllBytes(stateFile).SequenceEqual(before),"probe decline touched state");
            Console.WriteLine($"PASS {size.Width} probe confirmation cancelled with no simulated calls or disk writes");
            probe.PerformClick(); redraw();
            Require(confirm.Visible && accept.Text=="确认测速","retry requires fresh probe approval");
            var ordinary=Field<CityProbeRequest?>(engine,"_pendingProbe");
            Require(ordinary!=null && !ReferenceEquals(refused,ordinary),"fresh probe confirmation token required");
            decline.PerformClick(); redraw();
            network=download;
            engine.RefreshAsync(allowAutomatic:false).GetAwaiter().GetResult();
            redraw();
            CityProbeRequest OpenCityRisk()
            {
                Require(probe.Enabled && probe.Visible && engine.View.DownMbps==8,"download should allow requesting city confirmation");
                probe.PerformClick(); Settle();
                var warning=Field<Label>(panel,"warning");
                var request=Field<CityProbeRequest?>(engine,"_pendingProbe");
                Require(request!=null && request.Count==fixtureCity.Count && request.SourceNode==Host && request.City.CityCode=="tyo" &&
                    confirm.Visible && accept.Visible && accept.Enabled && accept.Text.Contains("仍要测速") &&
                    warning.Visible && warning.Text.Contains("下载") && warning.Text.Contains("中断") &&
                    decline.Visible && decline.Enabled && (decline.Focused || form.ActiveControl==decline) &&
                    !accept.Focused && form.AcceptButton!=accept, "city risk warning or default focus missing");
                return request!;
            }
            var declinedCityRisk=OpenCityRisk();
            Shot("city-risk");
            decline.PerformClick(); redraw();
            Require(!confirm.Visible && Field<CityProbeRequest?>(engine,"_pendingProbe")==null &&
                engine.RunCityProbeAsync(declinedCityRisk).GetAwaiter().GetResult().Contains("失效") &&
                vpn.BlockedCalls==0 && vpn.Trace.Count==0 && vpn.Probes.Count==0 && !engine.View.Busy &&
                vpn.Active==Host && engine.View.Node==Host && File.ReadAllBytes(stateFile).SequenceEqual(before),
                "declined city risk must be passive and non-replayable");
            Console.WriteLine($"PASS {size.Width} city 8 Mbps download warning defaults to cancel, no action on decline and no replay");
            var approved=OpenCityRisk();
            Require(!ReferenceEquals(approved,declinedCityRisk) && !ReferenceEquals(approved,ordinary),
                "city override requires a fresh confirmation");
            vpn.EnableSimulatedChange=true;
            vpn.AllowProbe=true;
            accept.PerformClick();
            WaitFor(()=>vpn.Waiting || !engine.View.Busy, "probe timeout");
            Require(vpn.Waiting && engine.View.CityProbe?.Running==true && !action.Enabled,"probe progress and switch interlock");
            Settle(); Shot("progress");
            Require(nodes.FirstDisplayedScrollingRowIndex==0 && probe.Text=="停止测速","progress must show first rank and stop action");
            vpn.Resume();
            WaitFor(()=>!engine.View.Busy && !Field<bool>(ui,"runningRequest") &&
                !Field<bool>(panel,"probing") && Field<CityProbeProgress?>(panel,"displayed") is {Running:false} active &&
                active.Rows.Count==fixtureCity.Count && nodes.Rows.Count==fixtureCity.Count &&
                (nodes.Rows[0].Tag as Relay)?.Hostname==active.Rows[0].Hostname, "probe presentation did not finish");
            vpn.AllowProbe=false;
            vpn.EnableSimulatedChange=false;
            Settle(); Shot("final-ranking");
            Require(!Field<Label>(panel,"note").Text.Contains("10 分钟") && !engine.View.Message.Contains("10 分钟"),
                "the city results must not mention a ten-minute deadline");
            Require(nodes.FirstDisplayedScrollingRowIndex==0,"finished list should start at first rank");
            var summary=engine.View.CityProbe!;
            Require(summary!=null && !summary.Running && summary.Rows.Count==fixtureCity.Count &&
                vpn.Probes.OrderBy(x=>x).SequenceEqual(fixtureCity.Relays.Select(r=>r.Hostname).OrderBy(x=>x)), "city scope or result count");
            var expected=fixtureCity.Relays.Select(r=>r.Hostname).OrderByDescending(FakeVpn.Rate).ToArray();
            Require(expected[0]!=Measured && expected[0]!=Host, "fixture winner must be a third relay");
            Require(summary!.Rows.Select(x=>x.Hostname).SequenceEqual(expected) && summary.Rows.Last().Mbps==null &&
                summary.Rows.Take(fixtureCity.Count-1).All(x=>x.Mbps==FakeVpn.Rate(x.Hostname)),"probe ranking or invalid row");
            var actual = nodes.Rows.Cast<DataGridViewRow>().Select(r=>((Relay)r.Tag!).Hostname).ToArray();
            Require(actual.SequenceEqual(expected), "city grid must present test speeds in descending order. Actual ending IDs "+
                string.Join(",",actual.Select(x=>x[^3..]))+" expected "+string.Join(",",expected.Select(x=>x[^3..])));
            Require(engine.RunCityProbeAsync(approved!).GetAwaiter().GetResult().Contains("失效"),
                "completed probe confirmation must be single use");
            var invalid=nodes.Rows[nodes.Rows.Count-1];
            Require(invalid.Cells.Cast<DataGridViewCell>().Any(cell=>cell.Value?.ToString()?.Contains("无效")==true),
                "prior valid history cannot substitute for a failed local result");
            Require(engine.View.Node==Host && vpn.Active==Host && vpn.Trace.Last()=="restore" &&
                !engine.View.RecoveryPending && !engine.View.Logs.Any(l=>l.Kind=="切换") &&
                engine.View.TotalBytes==vpn.Probes.Count*FakeVpn.SampleBytes && vpn.BlockedCalls==0,
                "simulated exit must be restored with no winner auto-applied");
            Console.WriteLine($"PASS {size.Width} exactly {fixtureCity.Count} simulated city-only quick measurements, one invalid last, descending speeds, progress UI, restored original, no automatic selection");
            int completedCalls=vpn.Trace.Count;
            var followUp=OpenCityRisk();
            Require(!ReferenceEquals(followUp,approved),"completed approval must not persist for a subsequent city round");
            decline.PerformClick(); redraw();
            Require(vpn.Trace.Count==completedCalls && vpn.BlockedCalls==0 && vpn.Probes.Count==fixtureCity.Count &&
                vpn.Active==Host && engine.View.Node==Host && !engine.View.Busy,"city override escaped its approved round");
            Console.WriteLine($"PASS {size.Width} explicit risk override covers one simulated round and restoration only, another round requires fresh consent");
            network=idleSample;
            engine.RefreshAsync(allowAutomatic:false).GetAwaiter().GetResult();
            redraw();
            {
                Pick(Measured);
                nodes.FirstDisplayedScrollingRowIndex=0;
                Settle(); Shot("results");
                int switches=vpn.SwitchCount, calls=vpn.Trace.Count;
                long bytes=engine.View.TotalBytes;
                action.PerformClick();
                redraw();
                var confirmed = Field<ManualSwitchRequest?>(engine,"_pendingSwitch");
                Require(confirmed?.Target.Hostname == Measured && confirmed.SourceNode == Host &&
                    confirm.Visible && accept.Visible && accept.Enabled && accept.Text=="确认切换" &&
                    vpn.SwitchCount==switches && vpn.Trace.Count==calls, "final approval setup");
                Settle(); Shot("manual-confirmation");
                decline.PerformClick(); redraw();
                Require(!confirm.Visible && Field<ManualSwitchRequest?>(engine,"_pendingSwitch")==null,
                    "ordinary approval could not be cancelled");
                network=idleSample with { DownMbps=8, AnyMbps=8 };
                engine.RefreshAsync(allowAutomatic:false).GetAwaiter().GetResult();
                redraw();
                Require(engine.View.DownMbps==8 && action.Enabled && action.Visible,
                    "active download must offer a manual risk confirmation");
                var beforeRisk=File.ReadAllBytes(stateFile);
                ManualSwitchRequest OpenRiskDialog()
                {
                    action.PerformClick(); Settle();
                    var choice=Field<ManualSwitchRequest?>(engine,"_pendingSwitch");
                    var warning=Field<Label>(panel,"warning");
                    Require(choice?.SourceNode==Host && choice.Target.Hostname==Measured &&
                        confirm.Visible && warning.Visible && warning.Text.Contains("下载") &&
                        accept.Visible && accept.Enabled && accept.Text.Contains("仍要切换"),
                        "download requires an explicit risk warning and override button");
                    Require(decline.Visible && decline.Enabled && (decline.Focused || form.ActiveControl==decline) &&
                        !accept.Focused && form.AcceptButton!=accept, "Cancel must be the safe default");
                    return choice!;
                }
                var cancelledRisk=OpenRiskDialog();
                Shot("risk-confirmation");
                decline.PerformClick(); redraw();
                Require(!confirm.Visible && Field<ManualSwitchRequest?>(engine,"_pendingSwitch")==null &&
                    engine.SwitchConfirmedAsync(cancelledRisk).GetAwaiter().GetResult().Contains("失效") &&
                    vpn.SwitchCount==switches && vpn.Trace.Count==calls && vpn.BlockedCalls==0 &&
                    vpn.Probes.Count==fixtureCity.Count && vpn.Active==Host && engine.View.Node==Host &&
                    !engine.View.Busy && engine.View.TotalBytes==bytes && File.ReadAllBytes(stateFile).SequenceEqual(beforeRisk),
                    "declined risk must leave the exit, traffic and disk unchanged and invalidate the approval");
                Console.WriteLine($"PASS {size.Width} simulated 8 Mbps download shows risk warning, defaults to cancel, no action or persistence on decline");
                confirmed=OpenRiskDialog();
                Require(!ReferenceEquals(confirmed,cancelledRisk) && vpn.SwitchCount==switches && vpn.Trace.Count==calls,
                    "risk override requires a fresh, explicit confirmation");
                vpn.EnableSimulatedChange = true;
                accept.PerformClick();
                WaitFor(()=>!engine.View.Busy && !Field<bool>(ui,"runningRequest"),"manual acceptance timeout");
                vpn.EnableSimulatedChange = false;
                Require(!confirm.Visible && vpn.SwitchCount == switches+1 && vpn.Trace.Skip(calls).SequenceEqual(new[] { "capture", "list", "verify:"+Host,"change:"+Measured }),
                    "exactly one explicit simulated change and the expected prechecks");
                Require(vpn.BlockedCalls==0 && vpn.Probes.Count==fixtureCity.Count && !engine.View.Busy && engine.View.Node==Measured &&
                    !engine.View.RecoveryPending && engine.View.Settings.Mode==RunMode.Manual && !action.Enabled, "applied target must be the new current exit");
                Require(engine.SwitchConfirmedAsync(confirmed!).GetAwaiter().GetResult().Contains("失效") && vpn.SwitchCount==switches+1 && vpn.BlockedCalls==0,
                    "successful confirmation must also be single use");
                using var disk=JsonDocument.Parse(File.ReadAllBytes(stateFile));
                Require(disk.RootElement.GetProperty("Recovery").ValueKind==JsonValueKind.Null &&
                    disk.RootElement.GetProperty("LastSwitch").ValueKind==JsonValueKind.String &&
                    engine.View.TotalBytes==bytes &&
                    engine.View.Logs.Count(l=>l.Kind=="切换" && l.Message.Contains(Host) && l.Message.Contains(Measured))==1,
                    "simulated audit and no traffic");
                Shot("accepted-simulation");
                Console.WriteLine($"PASS {size.Width} explicit download risk override changed the simulated exit exactly once to a user-selected nonwinner, one audit event, no replay or further probe");
                network=idleSample;
                engine.RefreshAsync(allowAutomatic:false).GetAwaiter().GetResult();
                redraw();
                Require(engine.View.DownMbps==idleSample.DownMbps, "idle fixture not restored");
                Pick(Host);
                Require(action.Enabled && action.Visible, "second manual choice must not wait for automatic cooldown");
                action.PerformClick(); redraw();
                Require(confirm.Visible && accept.Text=="确认切换", "idle traffic must restore ordinary confirmation");
                decline.PerformClick(); redraw();
                Require(probe.Enabled, "manual city retest must not wait for automatic cooldown");
                probe.PerformClick(); redraw();
                Require(confirm.Visible && accept.Text=="确认测速", "retest needs a new confirmation");
                decline.PerformClick(); redraw();
                Require(vpn.SwitchCount==switches+1 && vpn.BlockedCalls==0 && vpn.Probes.Count==fixtureCity.Count &&
                    engine.View.Node==Measured && engine.View.TotalBytes==bytes, "declining both actions must be passive");
                Console.WriteLine($"PASS {size.Width} immediately reselect or retest with separate confirmations, declining keeps the exit unchanged");
            }
        }
        container.Hide();
    }
    private sealed class FakeVpn : IMullvad
    {
        private readonly RelayCity[] cities;
        private readonly MutationPermit permit;
        private string host = Host;
        private string selector = "city tyo, xa";
        private readonly TaskCompletionSource<bool> pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal volatile bool Waiting;
        internal bool AllowProbe { get; set; }
        internal string Active=>host;
        internal List<string> Probes { get; }=new();
        internal const int SampleBytes=2*1024*1024;
        internal void Resume()=>pause.TrySetResult(true);
        internal static double Rate(string h)
        {
            int n=int.Parse(h[^3..]);
            return n switch { 2=>465.54, 7=>518.36, 9=>-1, _=>Math.Round(132.92+((n*17)%29)*10.99,2) };
        }
        public async Task<MeasurementResult> MeasureAsync(string name, bool deep, TrafficBudget budget,
            ThroughputOptions options, CancellationToken ct)
        {
            if(!AllowProbe || !EnableSimulatedChange || permit.Allowed || host!=name || deep ||
                !name.StartsWith("xa-tyo-wg-") || Probes.Contains(name)) throw Blocked();
            ct.ThrowIfCancellationRequested();
            Probes.Add(name);
            if(Probes.Count==7)
            {
                Waiting=true;
                await pause.Task.WaitAsync(ct).ConfigureAwait(false);
                Waiting=false;
            }
            var reserved=(int)typeof(TrafficBudget).GetMethod("Reserve",Flags)!.Invoke(budget,new object[]{SampleBytes})!;
            Require(reserved==SampleBytes,"simulation budget insufficient");
            typeof(TrafficBudget).GetMethod("Return",Flags)!.Invoke(budget,new object[]{reserved,reserved});
            double speed=Rate(name);
            bool valid=speed>0;
            var stats=valid ? new SpeedStats(speed,.97*speed,.81*speed,1.11*speed,.052,10,4) : SpeedStats.Empty;
            var sources=new[]{"A","B"}.Select(x=>new SourceMeasurement(x,stats,SpeedStats.Empty,
                valid?0:1,1,valid,false,reserved/2)).ToArray();
            return new MeasurementResult(DateTimeOffset.Now,stats,stats,SpeedStats.Empty,null,valid?0:2,2,reserved,
                Array.Empty<string>(),sources,false)
                { Ping=SyntheticPing(24+int.Parse(name[^3..])) };
        }
        internal bool EnableSimulatedChange { get; set; }
        internal int SwitchCount { get; private set; }
        internal List<string> Trace { get; } = new();
        internal FakeVpn(RelayCity[] cities, MutationPermit permit)
        {
            this.cities = cities;
            this.permit = permit;
        }
        public Task<Compatibility> DetectAsync(CancellationToken ct) =>
            Task.FromResult(new Compatibility("DEMO", "fixture", true, "fixture") { Cities=cities });
        public Task<VpnStatus> StatusAsync(CancellationToken ct) =>
            Task.FromResult(new VpnStatus("connected", host, "日本", "Tokyo", "WireGuard", "DemoTunnel"){ QuantumResistant = true });
        public int BlockedCalls { get; private set; }
        private InvalidOperationException Blocked() { BlockedCalls++; return new("No VPN operations permitted."); }
        public Task<IReadOnlyList<Relay>> RelaysAsync(CancellationToken ct)
        {
            if(!EnableSimulatedChange || permit.Allowed) throw Blocked();
            Trace.Add("list");
            return Task.FromResult<IReadOnlyList<Relay>>(cities.SelectMany(c=>c.Relays).ToArray());
        }
        public async Task<SwitchSnapshot> CaptureAsync(CancellationToken ct)
        {
            if(!EnableSimulatedChange || permit.Allowed) throw Blocked();
            Trace.Add("capture");
            return new SwitchSnapshot(await StatusAsync(ct), selector, new string('A',64), false) { AntiCensorshipMode = "auto" };
        }
        public Task SwitchAsync(Relay r, SwitchSnapshot s, CancellationToken ct)
        {
            if(!EnableSimulatedChange || !permit.Allowed || s.Original.Hostname!=Host ||
                r.CityCode!="tyo" || r.CountryCode!="xa" || (!AllowProbe && (host != Host || r.Hostname!=Measured))) throw Blocked();
            ct.ThrowIfCancellationRequested();
            Trace.Add("change:"+r.Hostname);
            selector=host=r.Hostname;
            SwitchCount++;
            return Task.CompletedTask;
        }
        public Task<VpnStatus> RestoreAsync(SwitchSnapshot s, CancellationToken ct)
        {
            if(!EnableSimulatedChange || !AllowProbe || !permit.Allowed || s.Original.Hostname!=Host) throw Blocked();
            ct.ThrowIfCancellationRequested();
            host=Host;
            selector=s.Location;
            Trace.Add("restore");
            return StatusAsync(ct);
        }
        public Task<VpnStatus> VerifyRestoredReadOnlyAsync(SwitchSnapshot s, CancellationToken ct)=>throw Blocked();
        public Task<bool> OwnsSelectorAsync(SwitchSnapshot s, string h, CancellationToken ct)
        {
            if(!EnableSimulatedChange || !AllowProbe || permit.Allowed) throw Blocked();
            return Task.FromResult(h==selector);
        }
        public Task<bool> VerifyExitAsync(string h, CancellationToken ct)
        {
            if(!EnableSimulatedChange || permit.Allowed) throw Blocked();
            Trace.Add("verify:"+h);
            return Task.FromResult(h==host);
        }
    }
}
