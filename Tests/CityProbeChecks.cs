using System.Reflection;
using MullvadSpeed.Core;

internal static partial class Program
{
    private static async Task CheckCityProbesAsync()
    {
        const long MiB = 1024L * 1024;
        var slow = Make("ca-mtr-wg-001", "D");
        var partial = Make("ca-mtr-wg-002", "E");
        var foreign = Make("us-mtr-wg-001", "D");

        static RelayCity City(Fixture f, Relay relay) => f.Engine.View.Cities.Single(c =>
            c.CountryCode == relay.CountryCode && c.CityCode == relay.CityCode);

        static CityProbeRequest Prepare(Fixture f, Relay cityRelay) =>
            f.Engine.PrepareCityProbe(City(f, cityRelay), out var reason) ?? throw new InvalidOperationException(reason);

        static async Task OpenAsync(Fixture f, params Relay[] nodes)
        {
            f.Vpn.ListedRelays = nodes;
            f.Restart();
            await f.Engine.RefreshAsync(allowAutomatic: false);
            f.Arm();
            f.Engine.SetCityBrowserOpen(true);
        }

        await RunScenarioAsync("city probe needs manual mode, a visible city and intact membership", async f =>
        {
            var city = City(f, RelayB);
            f.Engine.SetCityBrowserOpen(true);
            Check(f.Engine.PrepareCityProbe(city, out _) is null, "monitor stays passive");
            f.Arm(RunMode.Automatic);
            Check(f.Engine.PrepareCityProbe(city, out _) is null, "automatic scheduling cannot make the user's choice");
            f.Arm();
            f.Engine.SetCityBrowserOpen(false);
            Check(f.Engine.PrepareCityProbe(city, out _) is null, "hidden city");
            f.Engine.SetCityBrowserOpen(true);
            Check(f.Engine.PrepareCityProbe(city with { Relays = new[] { RelayC } }, out _) is null, "forged membership");
            var request = Prepare(f, RelayB);
            f.Engine.CancelCityProbe(request);
            await f.Engine.RunCityProbeAsync(request);
            request = Prepare(f, RelayB);
            f.Engine.SetCityBrowserOpen(false);
            f.Engine.SetCityBrowserOpen(true);
            await f.Engine.RunCityProbeAsync(request);
            request = Prepare(f, RelayB);
            typeof(CityProbeRequest).GetProperty("Created", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(request, Environment.TickCount64 - 91000);
            await f.Engine.RunCityProbeAsync(request);
            Check(f.Trace.IsEmpty && f.Vpn.Verifications == 0 && f.Engine.View.TotalBytes == 0 &&
                !f.Engine.View.RecoveryPending, "cancel, navigate and timeout are all passive");
        });

        await RunScenarioAsync("city probe rechecks activity, network, approval and original tunnel", async f =>
        {
            await OpenAsync(f, Original, RelayB, RelayC);
            var request = Prepare(f, RelayB);
            f.Busy = true;
            await f.Engine.RefreshAsync();
            await f.Engine.RunCityProbeAsync(request);
            Check(f.Engine.PrepareCityProbe(City(f, RelayB), out _) is null, "protected activity");
            f.Busy = false;
            await f.Engine.RefreshAsync();
            request = Prepare(f, RelayB);
            f.Network = "other";
            await f.Engine.RefreshAsync();
            await f.Engine.RunCityProbeAsync(request);
            request = Prepare(f, RelayB);
            Check(f.Engine.Configure(new Preferences()) == "", "revoke approval");
            await f.Engine.RunCityProbeAsync(request);
            f.Arm();
            request = Prepare(f, RelayB);
            f.Vpn.SetExternalHost(RelayC.Hostname);
            await f.Engine.RunCityProbeAsync(request);
            Check(f.Trace.IsEmpty && f.Vpn.Host == RelayC.Hostname && f.Engine.View.TotalBytes == 0 &&
                !f.Engine.View.RecoveryPending, "stale confirmation cannot spend budget or change an external selection");
        });

        await RunScenarioAsync("city probe ranks only this round's valid downloads, restores, waits for a separate choice", async f =>
        {
            var old = Measurement(999, true);
            new Store(f.Path).Update(s => s with { Results = new[] { new ResultRow(partial, "net", old.At.Hour, old) } });
            await OpenAsync(f, Original, slow, RelayB, RelayC, partial, foreign);
            f.InvalidProbeHost = partial.Hostname;
            var request = Prepare(f, RelayB);
            await f.Engine.RunCityProbeAsync(request);
            var view = f.Engine.View;
            var result = view.CityProbe ?? throw new InvalidOperationException("missing city ranking");
            Check(!view.Busy && !result.Running && result.Total == 3 && result.Rows.Count == 3 &&
                result.Rows[0].Hostname == RelayB.Hostname && result.Rows[0].Mbps == 160 &&
                result.Rows[1].Hostname == slow.Hostname && result.Rows[1].Mbps == 87 &&
                result.Rows[2].Hostname == partial.Hostname && result.Rows[2].Mbps is null,
                "descending mean, single-source failure is not substituted by old speed");
            Check(f.Trace.Where(t => t.StartsWith("probe:")).OrderBy(t => t).SequenceEqual(
                new[] { slow, partial, RelayB }.Select(r => $"probe:{r.Hostname}:quick")) &&
                f.Vpn.Switches == 3 && f.Vpn.Restores == 1 && f.Vpn.Host == Original.Hostname &&
                view.Node == Original.Hostname, "no other city, out-of-city baseline or automatic winner");
            var disk = new Store(f.Path).Read();
            Check(disk.Recovery is null && disk.Results.Length == 4 && view.TotalBytes == 3 * 128 &&
                disk.Traffic.Sum(s => s.Bytes) == view.TotalBytes && disk.Logs.All(l => l.Kind != "切换"),
                "history and actual byte cost persist, no winner is committed");
            await f.Engine.RunCityProbeAsync(request);
            Check(f.Engine.ManualSwitchBlock(partial) == "" && f.Engine.ManualSwitchBlock(foreign) == "",
                "manual selection is independent of the latest ranking and city");
            var choice = f.Engine.PrepareManualSwitch(slow, out var reason) ?? throw new InvalidOperationException(reason);
            Check(f.Probes == 3 && f.Vpn.Switches == 3 && f.Vpn.Host == Original.Hostname, "replay and selection do nothing");
            await f.Engine.SwitchConfirmedAsync(choice);
            Check(f.Probes == 3 && f.Vpn.Switches == 4 && f.Vpn.Host == slow.Hostname &&
                new Store(f.Path).Read().LastSwitch.HasValue && f.Engine.ManualSwitchBlock(RelayB) == "",
                "a separately confirmed slower relay wins immediately without disabling further manual choices");
        });

        await RunScenarioAsync("a city ranking older than ten minutes permits fresh manual consent after restart", async f =>
        {
            await OpenAsync(f, Original, RelayB, slow);
            await f.Engine.RunCityProbeAsync(Prepare(f, RelayB));
            var stale = f.Engine.PrepareManualSwitch(RelayB, out var reason) ?? throw new InvalidOperationException(reason);
            var past = DateTimeOffset.Now.AddMinutes(-11);
            new Store(f.Path).Update(s => s with
            {
                LastSwitch = past, LastRun = past,
                CityRounds = s.CityRounds.Select(r => r with { Progress = r.Progress with { At = past } }).ToArray()
            });
            f.Restart();
            await f.Engine.RefreshAsync();
            f.Engine.SetCityBrowserOpen(true);
            await f.Engine.SwitchConfirmedAsync(stale);
            var city = City(f, RelayB);
            var saved = f.Engine.GetCityProbe(city);
            Check(saved is { Running: false, Total: 2 } && saved.At == past && saved.Rows[0].Hostname == RelayB.Hostname &&
                saved.Rows[0].Mbps == 160 && f.Engine.GetCityProbe(City(f, Original)) is null &&
                f.Vpn.Host == Original.Hostname && f.Vpn.Switches == 2, "restart retains the city ranking without reusing consent");
            var fresh = f.Engine.PrepareManualSwitch(RelayB, out reason) ?? throw new InvalidOperationException(reason);
            await f.Engine.SwitchConfirmedAsync(fresh);
            Check(f.Vpn.Host == RelayB.Hostname && f.Vpn.Switches == 3, "a fresh manual choice works beyond ten minutes");
            f.Network = "other";
            await f.Engine.RefreshAsync();
            Check(f.Engine.GetCityProbe(city) is null && f.Probes == 2 && f.Vpn.Switches == 3,
                "a new network does not show the previous network's city results or remeasure");
        });

        await RunScenarioAsync("repeated manual choices require independent, unexpired confirmations", async f =>
        {
            await OpenAsync(f, Original, RelayB, RelayC);
            var first = f.Engine.PrepareManualSwitch(RelayB, out var reason) ?? throw new InvalidOperationException(reason);
            await f.Engine.SwitchConfirmedAsync(first);
            var expired = f.Engine.PrepareManualSwitch(RelayC, out reason) ?? throw new InvalidOperationException(reason);
            typeof(ManualSwitchRequest).GetField("<Created>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(expired, Environment.TickCount64 - 91000);
            await f.Engine.SwitchConfirmedAsync(expired);
            Check(f.Vpn.Switches == 1 && f.Vpn.Host == RelayB.Hostname, "the 90-second confirmation still expires");
            var second = f.Engine.PrepareManualSwitch(RelayC, out reason) ?? throw new InvalidOperationException(reason);
            await f.Engine.SwitchConfirmedAsync(second);
            await f.Engine.SwitchConfirmedAsync(first);
            await f.Engine.SwitchConfirmedAsync(second);
            Check(f.Trace.SequenceEqual(new[] { $"switch:{RelayB.Hostname}", $"switch:{RelayC.Hostname}" }) &&
                f.Vpn.Host == RelayC.Hostname && f.Probes == 0, "one switch per fresh confirmation, never replayed");
            f.Busy = true;
            await f.Engine.RefreshAsync();
            Check(f.Engine.PrepareManualSwitch(Original, out _) is null, "protected activity still blocks a third request");
        });

        await RunScenarioAsync("a second manually confirmed city test can start during automatic cooldown", async f =>
        {
            await OpenAsync(f, Original, RelayB, slow);
            await f.Engine.RunCityProbeAsync(Prepare(f, RelayB));
            Check(new Store(f.Path).Read().LastSwitch.HasValue, "the first return starts automatic cooldown");
            f.CandidateRate = 44;
            var next = Prepare(f, RelayB);
            Check(f.Probes == 2, "preparing a new round is passive");
            await f.Engine.RunCityProbeAsync(next);
            await f.Engine.RunCityProbeAsync(next);
            Check(f.Probes == 4 && f.Vpn.Restores == 2 && f.Vpn.Host == Original.Hostname &&
                f.Engine.GetCityProbe(City(f, RelayB))?.Rows[0].Hostname == slow.Hostname,
                "new data replaces the previous ranking, with no replay or implicit selection");
        });

        await RunScenarioAsync("city probe ignores offline and newly added relays after confirmation", async f =>
        {
            await OpenAsync(f, Original, slow, RelayB);
            var request = Prepare(f, RelayB);
            f.Vpn.ListedRelays = new[] { Original, RelayB, partial, foreign };
            await f.Engine.RunCityProbeAsync(request);
            Check(f.Probes == 1 && f.Vpn.Switches == 1 && f.Trace.Contains($"probe:{RelayB.Hostname}:quick") &&
                f.Vpn.Host == Original.Hostname, "new relays are outside the request and removed relays cannot be contacted");
        });

        await RunScenarioAsync("city probe measures an in-city exit first with no preliminary switch", async f =>
        {
            var neighbor = Make("xa-wst-wg-001", "F");
            await OpenAsync(f, Original, neighbor, RelayC);
            await f.Engine.RunCityProbeAsync(Prepare(f, Original));
            Check(f.Trace.First() == $"probe:{Original.Hostname}:quick" && f.Probes == 2 && f.Vpn.Switches == 1 &&
                f.Vpn.Host == Original.Hostname && f.Engine.View.CityProbe?.Rows.Count(r => r.Mbps.HasValue) == 2,
                "original appears once and uses the same quick test as its neighbor");
        });

        await RunScenarioAsync("city probe skips an unreachable relay and verifies recovery before continuing", async f =>
        {
            await OpenAsync(f, Original, slow, RelayB);
            f.Vpn.UnavailableHost = slow.Hostname;
            await f.Engine.RunCityProbeAsync(Prepare(f, RelayB));
            var result = f.Engine.View.CityProbe ?? throw new InvalidOperationException("missing failed relay");
            Check(f.Probes == 1 && f.Trace.Contains($"probe:{RelayB.Hostname}:quick") &&
                f.Trace.Contains($"restored:{Original.Hostname}") && f.Vpn.Host == Original.Hostname &&
                !f.Engine.View.RecoveryPending && result.Rows.First().Hostname == RelayB.Hostname &&
                result.Rows.Last().Hostname == slow.Hostname && result.Rows.Last().Mbps is null,
                "unreachable exit has no speed, verified exit is ranked");
        });

        await RunScenarioAsync("city probe cancellation consumes its approval once and restores the source", async f =>
        {
            await OpenAsync(f, Original, slow, RelayB);
            f.Vpn.SwitchBarrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var request = Prepare(f, RelayB);
            var running = f.Engine.RunCityProbeAsync(request);
            await f.Vpn.EnteredSwitch.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(f.Engine.View.Busy && f.Engine.View.CityProbe?.Running == true &&
                new Store(f.Path).Read().Recovery != null, "journal is durable and progress is visible before switch completes");
            await f.Engine.RunCityProbeAsync(request);
            f.Engine.Cancel();
            await running;
            Check(!f.Engine.View.Busy && !f.Engine.View.RecoveryPending && f.Probes == 0 && f.Vpn.Switches == 1 &&
                f.Vpn.Restores == 1 && f.Vpn.Host == Original.Hostname && f.Engine.View.TotalBytes == 0,
                "cancel releases unspent bytes and cannot launch a duplicate probe");
        });

        await RunScenarioAsync("city probe blocks manual decisions after an unverified return", async f =>
        {
            await OpenAsync(f, Original, RelayB);
            f.Vpn.RecoveryFailure = "模拟：恢复出口未核验。";
            await f.Engine.RunCityProbeAsync(Prepare(f, RelayB));
            Check(f.Probes == 1 && f.Vpn.Restores == 1 && f.Engine.View.RecoveryPending &&
                new Store(f.Path).Read().Recovery != null && f.Engine.PrepareManualSwitch(RelayB, out _) is null &&
                f.Engine.PrepareCityProbe(City(f, RelayB), out _) is null, "recovery lock outlives the run");
        });

        await RunScenarioAsync("city probe applies the rolling byte budget before switching", async f =>
        {
            var now = DateTimeOffset.Now;
            new Store(f.Path).Update(s => s with { Traffic = new[] { new Spend(now, 1536 * MiB - 1, Guid.NewGuid()) } });
            await OpenAsync(f, Original, slow, RelayB);
            Check(f.Engine.PrepareCityProbe(City(f, RelayB), out _) is null && f.Trace.IsEmpty, "no budget, no consent");
            new Store(f.Path).Update(s => s with { Traffic = new[] { new Spend(now, 1528 * MiB, Guid.NewGuid()) } });
            await OpenAsync(f, Original, slow, RelayB);
            await f.Engine.RunCityProbeAsync(Prepare(f, RelayB));
            Check(f.Probes == 1 && f.Vpn.Switches == 1 && f.Vpn.Host == Original.Hostname &&
                f.Engine.View.WindowBytes == 1528 * MiB + 128, "8 MiB allows one paired probe and charges actual use");
        });
    }
}
