using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using MullvadSpeed.Core;

namespace MullvadSpeed.App;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--follow")
        {
            MullvadFollower.Run();
            return;
        }
        if (args.Length == 2 && args[0] == "--follow-probe")
        {
            File.WriteAllText(Path.GetFullPath(args[1]), JsonSerializer.Serialize(new { MullvadGuiPid = MullvadFollower.Probe() }));
            return;
        }
        using var identity = WindowsIdentity.GetCurrent();
        var key = "MullvadSpeed." + identity.User?.Value;
        var data = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Data"));
        if (args.Length == 2 && args[0] == "--report")
        {
            using var scope = CreateEngine(data);
            scope.RefreshAsync(allowAutomatic: false).GetAwaiter().GetResult();
            var view = scope.View;
            File.WriteAllText(Path.GetFullPath(args[1]), JsonSerializer.Serialize(new
            {
                Runtime = Environment.Version.ToString(), view.State, view.Node, view.Version, view.Compatible,
                Mode = view.Settings.Mode.ToString(), view.Settings.Approval, view.RecoveryPending, view.AutomationStatus,
                view.NextRun, view.TotalBytes, view.Busy
            }));
            return;
        }
        var hidden = args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
        using var instance = new Mutex(true, @"Global\" + key, out var first);
        if (!first)
        {
            if (!hidden)
            {
                try
                {
                    using var client = new NamedPipeClientStream(".", key, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                    client.Connect(2000);
                    client.WriteByte(1);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException) { }
            }
            return;
        }

        ApplicationConfiguration.Initialize();
        using var engine = CreateEngine(data);
        using var tray = new TrayApp(engine, hidden);
        using var alive = new CancellationTokenSource();
        // Invoke on the UI thread after a second launch from the Start menu.
        using var dispatcher = new Control();
        _ = dispatcher.Handle;
        _ = Task.Run(() => ListenAsync(key, dispatcher, tray, alive.Token));
        engine.Start();
        Application.Run(tray);
        alive.Cancel();
    }

    private static Engine CreateEngine(string data)
    {
        MullvadCli? cli = null;
        var network = new LocalNetwork();
        var permit = new MutationPermit();
        var transport = new BoundTransport(ct => cli!.StatusAsync(ct));
        cli = new(transport.Create, () => permit.Allowed, () => network.CheckBeforeLocationChange(permit));
        var ping = new TunnelPing(cli.StatusAsync);
        return new(cli, permit, network.Sample, (host, deep, budget, options, ct) =>
            new ThroughputMeasurer(() => transport.Create(host), token => cli.VerifyExitAsync(host, token), options)
                .MeasureAsync(deep, budget, ct), data, ping: ping.MeasureAsync);
    }

    private static async Task ListenAsync(string name, Control dispatcher, TrayApp tray, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var server = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct);
                var signal = new byte[1];
                if (await server.ReadAsync(signal, ct) == 1 && signal[0] == 1 && !dispatcher.IsDisposed)
                    dispatcher.BeginInvoke((Action)tray.ShowWindow);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
    }
}
