using MullvadSpeed.Core;

internal static partial class Program
{
    private static async Task CheckPinAndPingAsync()
    {
        await RunScenarioAsync("pinning in monitor mode is passive and survives a restart", async f =>
        {
            Check(f.Engine.View.Settings.PinnedHostname == "" && f.Engine.View.Settings.PingWeight == 0,
                "new installs start unpinned with no latency traffic");
            Check(f.Engine.SetPinnedRelay(RelayB) == "", "pin a listed relay while monitoring");
            f.Restart();
            await f.Engine.RefreshAsync();
            f.Engine.SetCityBrowserOpen(true);
            Check(f.Engine.View.Settings.PinnedHostname == RelayB.Hostname &&
                f.Engine.View.Settings.Mode == RunMode.Monitor && !f.Engine.View.Settings.Approval &&
                f.Engine.PrepareManualSwitch(RelayB, out _) == null && f.Engine.View.NextRun == null,
                "a persisted pin is not permission to switch");
            Check(f.Engine.SetPinnedRelay(null) == "" && new Store(f.Path).Read().Settings.PinnedHostname == "",
                "unpin is also durable");
            Check(f.Trace.IsEmpty && f.PingHosts.IsEmpty && f.Vpn.Verifications == 0 &&
                f.Vpn.Host == Original.Hostname, "pin and unpin never invoke the VPN");
        });

        await RunScenarioAsync("a pinned relay blocks automatic startup and both manual batch paths", async f =>
        {
            f.Arm(RunMode.Automatic);
            Check(f.Engine.SetPinnedRelay(RelayB) == "", "pin before a due automatic evaluation");
            f.Restart();
            await f.Engine.RefreshAsync();
            Check(!f.Engine.View.Busy && f.Engine.View.NextRun == null &&
                f.Engine.PrepareGlobalProbe(out _) == null, "no scheduled or requested global test while pinned");
            await f.Engine.RunNowAsync();
            Check(f.Engine.Configure(f.Engine.View.Settings with { Mode = RunMode.Manual }) == "", "choose manual mode");
            f.Engine.SetCityBrowserOpen(true);
            var city = f.Engine.View.Cities.Single(c => c.Relays.Contains(RelayB));
            Check(f.Engine.PrepareCityProbe(city, out _) == null && f.Engine.PrepareManualSwitch(RelayC, out _) == null,
                "pin blocks city testing and unrelated relays");
            var request = f.Engine.PrepareManualSwitch(RelayB, out var reason) ?? throw new InvalidOperationException(reason);
            Check(f.Trace.IsEmpty && f.Vpn.Verifications == 0, "even the pinned target waits for explicit confirmation");
            await f.Engine.SwitchConfirmedAsync(request);
            Check(f.Vpn.Host == RelayB.Hostname && f.Vpn.Switches == 1 && f.Probes == 0 && f.PingHosts.IsEmpty &&
                f.Engine.View.Settings.PinnedHostname == RelayB.Hostname, "only the confirmed pinned target was selected");
            Check(f.Engine.SetPinnedRelay(null) == "" && f.Engine.PrepareManualSwitch(RelayC, out _) != null,
                "removing the pin restores manual choice");
        });

        await RunScenarioAsync("a new pin invalidates outstanding switch and batch requests", async f =>
        {
            f.Arm();
            var global = f.Engine.PrepareGlobalProbe(out var reason) ?? throw new InvalidOperationException(reason);
            Check(f.Engine.SetPinnedRelay(RelayC) == "", "pin after opening global confirmation");
            await f.Engine.RunGlobalProbeAsync(global);
            Check(f.Engine.SetPinnedRelay(null) == "", "remove global lock");
            f.Engine.SetCityBrowserOpen(true);
            var city = f.Engine.View.Cities.Single(c => c.Relays.Contains(RelayB));
            var probe = f.Engine.PrepareCityProbe(city, out reason) ?? throw new InvalidOperationException(reason);
            Check(f.Engine.SetPinnedRelay(RelayC) == "", "pin after opening city confirmation");
            await f.Engine.RunCityProbeAsync(probe);
            Check(f.Engine.SetPinnedRelay(null) == "", "remove city lock");
            var choice = f.Engine.PrepareManualSwitch(RelayB, out reason) ?? throw new InvalidOperationException(reason);
            Check(f.Engine.SetPinnedRelay(RelayC) == "", "change pin before accepting a different target");
            await f.Engine.SwitchConfirmedAsync(choice);
            Check(f.Trace.IsEmpty && f.Vpn.Verifications == 0 && f.Engine.View.TotalBytes == 0 &&
                f.Engine.View.Settings.PinnedHostname == RelayC.Hostname, "no stale request bypasses the pin");
        });

        await RunScenarioAsync("busy and unresolved recovery lock pin changes", async f =>
        {
            f.Arm();
            f.Engine.SetCityBrowserOpen(true);
            Check(f.Engine.SetPinnedRelay(RelayB) == "", "pin selected relay");
            var request = f.Engine.PrepareManualSwitch(RelayB, out var reason) ?? throw new InvalidOperationException(reason);
            var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Vpn.SwitchBarrier = barrier;
            f.Vpn.RecoveryFailure = "模拟恢复核验失败。";
            var running = f.Engine.SwitchConfirmedAsync(request);
            try
            {
                await f.Vpn.EnteredSwitch.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Check(f.Engine.SetPinnedRelay(null) != "" && f.Engine.SetPinnedRelay(RelayC) != "",
                    "busy operation rejects unpin and replacement");
            }
            finally { barrier.TrySetException(new IOException("simulated partial switch")); }
            await running;
            Check(f.Engine.View.RecoveryPending && f.Engine.SetPinnedRelay(null) != "" &&
                f.Engine.SetPinnedRelay(RelayC) != "" && new Store(f.Path).Read().Settings.PinnedHostname == RelayB.Hostname,
                "unverified rollback retains the original pin");
        });

        var median = PingSample.Summarize(new double?[] { 90, null, 3, 10, 20 });
        Check(median.Sent == 5 && median.Received == 4 && median.MedianMs == 15 &&
            PingSample.Summarize(new double?[] { 99, 10, 1 }).MedianMs == 10 &&
            PingSample.Summarize(new double?[] { null, 5, null }).MedianMs == null &&
            PingSample.Summarize(Array.Empty<double?>()).MedianMs == null, "count replies and require two for a median");
        Console.WriteLine("PASS ping summary handles timeouts and odd and even medians");

        var pingOnly = new ScoreWeights(0, 0, 0, 100);
        var mixed = new ScoreWeights(50, 20, 5, 25);
        var latencyPreferences = new Preferences
        {
            Mode = RunMode.Manual, Approval = true, PingWeight = 100,
            DownloadWeight = 0, StabilityWeight = 0, UploadWeight = 0
        };
        Check(Engine.ValidPreferences(latencyPreferences) &&
            Engine.ValidPreferences(new Preferences { DownloadWeight = 50, PingWeight = 25 }) &&
            !Engine.ValidPreferences(new Preferences { PingWeight = 1 }) &&
            !Engine.ValidPreferences(latencyPreferences with { PingWeight = double.NaN }) &&
            !Engine.ValidPreferences(latencyPreferences with { PingWeight = -1 }),
            "four finite nonnegative weights must sum to 100");
        var slow = Measurement(40, true) with { Ping = new PingSample(5, 3, 3) };
        var distant = slow with { Ping = new PingSample(250, 3, 3) };
        var fast = Measurement(180, true) with { Ping = distant.Ping };
        var missing = fast with { Ping = new PingSample(null, 3, 1) };
        Check(MeasurementScoring.Score(slow) == MeasurementScoring.Score(distant) &&
            MeasurementScoring.Score(slow, mixed) > MeasurementScoring.Score(distant, mixed) &&
            MeasurementScoring.Score(fast, mixed) > MeasurementScoring.Score(distant, mixed),
            "mixed scoring respects both latency and download, and zero latency weight ignores ping");
        Check(MeasurementScoring.Compare(fast, slow, pingOnly) is { Improvement: > 0.2 } &&
            MeasurementScoring.Compare(fast, slow) is { Improvement: < 0 } &&
            MeasurementScoring.Score(missing, mixed) == 0 &&
            MeasurementScoring.Score(fast with { Ping = null }, pingOnly) == 0 &&
            MeasurementScoring.Compare(slow, missing, mixed) is not { Improvement: > 0 } &&
            MeasurementScoring.Compare(missing, slow, pingOnly) == null,
            "missing required latency cannot justify a selection or supply a baseline");
        Check(MeasurementScoring.Compare(fast, slow with { Sources = slow.Sources.Take(1).ToArray() }, pingOnly) == null &&
            MeasurementScoring.Compare(fast, slow with { IsDeep = false }, pingOnly) == null,
            "a low latency cannot replace two deep HTTPS measurements");
        Console.WriteLine("PASS mixed and latency-only scoring, missing measurements and HTTPS evidence");

        var uploadPing = new ScoreWeights(0, 0, 20, 80);
        var quickLow = slow with { IsDeep = false, Upload = null };
        var quickHigh = fast with { IsDeep = false, Upload = null };
        Check(MeasurementScoring.Score(quickLow, uploadPing) > MeasurementScoring.Score(quickHigh, uploadPing) &&
            MeasurementScoring.Score(quickHigh, uploadPing) > 0 &&
            MeasurementScoring.Score(quickLow with { Ping = null }, uploadPing) == 0 &&
            MeasurementScoring.Compare(slow, fast with { Upload = null }, uploadPing) == null &&
            MeasurementScoring.Compare(slow, fast with { Ping = slow.Ping }, uploadPing) is { Improvement: > 0 },
            "Ping shortlists without upload in quick tests, both uploads are required in deep tests");
        Console.WriteLine("PASS upload and Ping only shortlisting and deep evidence");

        await RunScenarioAsync("default throughput scoring runs without sending any pings", async f =>
        {
            f.Arm();
            await f.Engine.RunNowAsync();
            Check(f.PingHosts.IsEmpty && f.Probes >= 3 && f.Vpn.Host == RelayB.Hostname &&
                new Store(f.Path).Read().Results.All(row => row.Result.Ping == null),
                "latency is opt-in and default selection remains throughput-driven");
        });

        await RunScenarioAsync("100 percent ping favors the lower-latency relay despite slower download", async f =>
        {
            f.PingFor = host => new PingSample(host == RelayC.Hostname ? 5 : 250, 3, 3);
            Check(f.Engine.Configure(latencyPreferences) == "", "enable latency-only weighting");
            await f.Engine.RunNowAsync();
            var stored = new Store(f.Path).Read();
            Check(stored.Settings.PingWeight == 100 && f.Vpn.Host == RelayC.Hostname &&
                f.SecondCandidateRate < 100 && f.CandidateRate > 100 && !f.PingTunnelMismatch &&
                new[] { Original, RelayB, RelayC }.All(r => f.PingHosts.Contains(r.Hostname)) &&
                stored.Results.Any(r => r.Relay == RelayC && r.Result.SuitableForSwitch && r.Result.Ping?.MedianMs == 5),
                "the selected relay has measured ping and deep throughput evidence on its own tunnel");
        });

        await RunScenarioAsync("a candidate without a usable ping cannot win when latency is required", async f =>
        {
            f.CandidateRate = 950;
            f.PingFor = host => host == Original.Hostname ? new PingSample(50, 3, 3) : new PingSample(null, 3, 1);
            Check(f.Engine.Configure(latencyPreferences with { DownloadWeight = 75, PingWeight = 25 }) == "",
                "require both download and latency");
            await f.Engine.RunNowAsync();
            Check(f.PingHosts.Contains(RelayB.Hostname) && !f.PingTunnelMismatch && f.Vpn.Host == Original.Hostname &&
                !f.Engine.View.RecoveryPending && f.Engine.View.Logs.All(l => l.Kind != "切换"),
                "an unanswered ping is not interpreted as zero milliseconds or a throughput-only fallback");
        });

        await RunScenarioAsync("an unverified starting exit blocks ping as well as HTTPS", async f =>
        {
            f.Vpn.ExitOk = false;
            Check(f.Engine.Configure(latencyPreferences) == "", "enable latency check");
            await f.Engine.RunNowAsync();
            Check(f.Vpn.Verifications > 0 && f.PingHosts.IsEmpty && f.Probes == 0 && f.Vpn.Switches == 0,
                "no active probe until the exit is verified");
        });

        await RunScenarioAsync("city results follow Ping order, missing replies stay last, no automatic winner", async f =>
        {
            var fast = Make("xa-wst-wg-031", "Demo");
            var missing = Make("xa-wst-wg-032", "Demo");
            f.Vpn.ListedRelays = new[] { Original, fast, missing, RelayB };
            f.Restart();
            await f.Engine.RefreshAsync(allowAutomatic: false);
            f.PingFor = host => host == missing.Hostname ? new(null, 3, 1) :
                new(host == fast.Hostname ? 12 : 170, 3, 3);
            Check(f.Engine.Configure(latencyPreferences) == "", "select latency ranking");
            f.Engine.SetCityBrowserOpen(true);
            var city = f.Engine.View.Cities.Single(x => x.Relays.Contains(Original));
            var request = f.Engine.PrepareCityProbe(city, out var reason) ?? throw new InvalidOperationException(reason);
            await f.Engine.RunCityProbeAsync(request);
            var rows = f.Engine.GetCityProbe(city)!.Rows;
            Check(rows.Count == 3 && rows[0].Hostname == fast.Hostname && rows[1].Hostname == Original.Hostname &&
                rows[2].Hostname == missing.Hostname && rows[2].WeightedScore == null && f.Vpn.Host == Original.Hostname,
                "the city winner is for display, with unranked missing pings");
        });

        var verified = new VpnStatus("connected", Original.Hostname, "XA", "Example", "WireGuard", "Mullvad")
            { QuantumResistant = true };
        TunnelPing.RequireSameTunnel(Original.Hostname, verified, verified);
        void RejectTunnel(string expected, VpnStatus current)
        {
            try { TunnelPing.RequireSameTunnel(expected, verified, current); }
            catch (MeasurementPathException) { return; }
            throw new InvalidOperationException("changed ping tunnel was not rejected");
        }
        RejectTunnel(RelayC.Hostname, verified);
        RejectTunnel(Original.Hostname, verified with { Hostname = RelayB.Hostname });
        RejectTunnel(Original.Hostname, verified with { State = "disconnected" });
        RejectTunnel(Original.Hostname, verified with { TunnelInterface = "Other" });
        Console.WriteLine("PASS ping tunnel identity checked without opening sockets");
    }
}
