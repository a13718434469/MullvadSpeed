using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using MullvadSpeed.Core;

internal static partial class Program
{
    private static readonly Relay Original = Make("xa-wst-wg-004", "A");
    private static readonly Relay RelayB = Make("ca-mtr-wg-003", "B");
    private static readonly Relay RelayC = Make("se-got-wg-001", "C");

    private static async Task Main()
    {
        Console.WriteLine("offline-only; runtime " + Environment.Version);
        SshActivityChecks.Run();
        await MeasurementChecks.RunAsync();
        CheckPlanning();
        CheckParsers();
        await CheckTransportAsync();
        await CheckCitySwitchesAsync();
        await CheckCityProbesAsync();
        await CheckTransferRisksAsync();
        await CheckPinAndPingAsync();
        await RunScenarioAsync("remember the selected mode and interval across restarts", async f =>
        {
            var options = new Preferences { Mode = RunMode.Automatic, Approval = true, IntervalHours = 1 };
            Check(f.Engine.Configure(options) == "", "simulated authorization");
            f.Restart();
            await f.Engine.RefreshAsync(allowAutomatic: false);
            Check(f.Engine.View.Settings == options, "explicit automatic selection is remembered");
            foreach (var mode in new[] { RunMode.Manual, RunMode.Monitor })
            {
                options = options with { Mode = mode, Approval = mode != RunMode.Monitor };
                Check(f.Engine.Configure(options) == "", "persist a less active mode");
                f.Restart();
                await f.Engine.RefreshAsync();
                var disk = new Store(f.Path).Read();
                Check(f.Engine.View.Settings == options && disk.Settings == options && f.Engine.View.NextRun is null,
                    "boot restores settings and no automatic schedule");
                Check(disk.Logs.Last().Kind == "设置" && disk.Logs.Last().Message.Contains(mode.DisplayName()),
                    "mode change and preference commit together");
            }
            Check(f.Probes == 0 && f.Vpn.Switches == 0 && f.Vpn.Restores == 0, "no implicit network action");
        });
        await RunScenarioAsync("disable automatic mode before compatibility detection", async f =>
        {
            f.Arm(RunMode.Automatic);
            f.Restart();
            Check(f.Engine.Configure(f.Engine.View.Settings with { Mode = RunMode.Manual }) == "", "early manual choice");
            f.Vpn.Version = "2026.6";
            await f.Engine.RefreshAsync();
            var disk = new Store(f.Path).Read();
            Check(disk.Settings.Mode == RunMode.Manual && disk.ApprovedVersion == "2026.5" &&
                !f.Engine.View.Settings.Approval && f.Engine.View.NextRun is null, "no new version authorization");
        });
        await RunScenarioAsync("a stale passive report cannot restore automatic mode on read error", async f =>
        {
            f.Arm(RunMode.Automatic);
            using var report = new Engine(f.Vpn, f.Permit, () => throw new IOException(),
                (_, _, _, _, _) => throw new InvalidOperationException(), f.Path);
            Check(f.Engine.Configure(new Preferences()) == "", "switch to monitor");
            await report.RefreshAsync(allowAutomatic: false);
            f.Restart();
            await f.Engine.RefreshAsync();
            Check(f.Engine.View.Settings.Mode == RunMode.Monitor && !f.Engine.View.Settings.Approval &&
                f.Engine.View.NextRun is null && f.Probes == 0, "passive diagnostics cannot overwrite the newer preference");
        });
        await RunScenarioAsync("read timeout pauses scheduling and recovers quietly with bounded retries", async f =>
        {
            f.Arm(RunMode.Automatic);
            int initial = f.Vpn.StatusReads;
            f.Vpn.StatusFailures.Enqueue(MullvadCommandException.Timeout());
            var read = f.Engine.RefreshAsync();
            Check(f.Engine.View.State == "状态未确认" && f.Engine.View.NextRun is null &&
                f.Engine.View.Message.Contains("重试"), "unsafe stale state is hidden during retry");
            await f.Engine.RunNowAsync();
            await read;
            Check(f.Vpn.StatusReads == initial + 2 && f.Engine.View.State == "已连接" &&
                f.Engine.View.NextRun.HasValue, "one delayed retry succeeds");
            f.Vpn.StatusFailures.Enqueue(MullvadCommandException.Exit(1, "RPC deadline exceeded"));
            f.Vpn.StatusFailures.Enqueue(MullvadCommandException.Timeout());
            await f.Engine.RefreshAsync();
            Check(f.Vpn.StatusReads == initial + 5 && f.Engine.View.Logs.Count(x => x.Kind == "监控") == 1 &&
                f.Engine.View.Logs.All(x => x.Kind != "异常"), "a second retry succeeds without flooding logs");
            Check(f.Probes == 0 && f.Vpn.Switches == 0 && f.Vpn.Restores == 0 && f.Vpn.Verifications == 0,
                "automatic mode waits for a fresh poll before considering work");
        });
        await RunScenarioAsync("persistent status timeout logs deadline and count, then records recovery", async f =>
        {
            var initial = f.Vpn.StatusReads;
            for (int i = 0; i < 3; i++) f.Vpn.StatusFailures.Enqueue(MullvadCommandException.Timeout());
            await f.Engine.RefreshAsync();
            Check(f.Vpn.StatusReads == initial + 3 && f.Engine.View.State == "状态未确认" &&
                f.Engine.View.Logs.Single().Message.Contains("7 秒") && f.Engine.View.Logs.Single().Message.Contains("3 次"),
                "retries exhausted and diagnostic persisted");
            await f.Engine.RefreshAsync();
            Check(f.Engine.View.State == "已连接" && f.Engine.View.Logs.First().Message.Contains("已恢复"), "recovery visible");
        });
        await RunScenarioAsync("CLI exit codes are deduplicated and raw diagnostic output stays private", async f =>
        {
            const string marker = "private-error-fixture";
            var initial = f.Vpn.StatusReads;
            foreach (var error in new Exception[] { MullvadCommandException.Exit(27, "RPC " + marker),
                MullvadCommandException.Exit(27, "RPC " + marker), new IOException(marker), new JsonException(marker) })
            {
                f.Vpn.StatusFailures.Enqueue(error);
                await f.Engine.RefreshAsync();
            }
            var logs = f.Engine.View.Logs;
            Check(f.Vpn.StatusReads == initial + 4 && logs.Count == 3 &&
                logs.Last().Message.Contains("退出码 27") && logs.Last().Message.Contains("后台通信失败") &&
                logs.Any(l => l.Message.Contains("HRESULT")) && logs.First().Message.Contains("JSON") &&
                logs.All(l => !l.Message.Contains(marker)), "uncategorized output must never be logged or retried");
        });
        await RunScenarioAsync("diagnostic status failure cannot write state and shutdown cancels retry", async f =>
        {
            var initial = f.Vpn.StatusReads;
            f.Vpn.StatusFailures.Enqueue(MullvadCommandException.Timeout());
            await f.Engine.RefreshAsync(allowAutomatic: false);
            Check(f.Vpn.StatusReads == initial + 1 && !File.Exists(Path.Combine(f.Path, "state.json")), "passive report");
            f.Vpn.StatusFailures.Enqueue(MullvadCommandException.Timeout());
            var read = f.Engine.RefreshAsync();
            f.Engine.Dispose();
            await read;
            Check(f.Vpn.StatusReads == initial + 2 && f.Engine.View.Logs.Count == 0, "no retry after shutdown");
        });
        await RunScenarioAsync("monitor stays read-only", async f =>
        {
            Check(!f.Engine.View.Settings.Approval, "default approval false");
            Check(f.Engine.View.Settings.Mode == RunMode.Monitor && f.Engine.View.NextRun is null, "monitor without schedule");
            Check(f.Engine.Configure(new() { Mode = RunMode.Automatic }) != "", "approval gate");
            _ = await f.Engine.RunNowAsync();
            Check(f.Probes == 0 && f.Vpn.Switches == 0 && f.Vpn.Restores == 0 && f.Vpn.Verifications == 0, "no active commands");
        });
        await RunScenarioAsync("fast stable candidate, persistence and automatic cooldown after restart", async f =>
        {
            f.Arm();
            await f.Engine.RunNowAsync();
            Check(f.Vpn.Host == RelayB.Hostname && f.Vpn.Switches >= 2 && f.Vpn.Restores == 0, "best same-source relay was retained");
            Check(f.Engine.View.LastRun.HasValue && f.Engine.View.TotalBytes > 0 && f.Engine.View.Rankings.Count >= 2, "history and traffic");
            Check(f.Engine.View.Logs.Any(l => l.Kind == "切换"), "audit event");
            var loaded = new Store(f.Path).Read();
            Check(loaded.Recovery is null && loaded.LastSwitch.HasValue && loaded.Results.Length >= 3, "durable commit");
            var switches = f.Vpn.Switches;
            var probes = f.Probes;
            f.Arm(RunMode.Automatic);
            f.Restart();
            await f.Engine.RefreshAsync();
            Check(f.Vpn.Switches == switches && f.Probes == probes && !f.Engine.View.Busy &&
                f.Engine.View.NextRun >= loaded.LastSwitch?.AddMinutes(loaded.Settings.CooldownMinutes),
                "a successful run still delays background startup evaluation");
        });
        await RunScenarioAsync("automatic cooldown does not block a user-initiated global comparison", async f =>
        {
            var last = DateTimeOffset.Now.AddMinutes(-11);
            new Store(f.Path).Update(s => s with { LastSwitch = last });
            f.Restart();
            await f.Engine.RefreshAsync(allowAutomatic: false);
            f.Arm(RunMode.Automatic);
            await f.Engine.RefreshAsync();
            Check(f.Engine.View.NextRun >= last.AddMinutes(f.Engine.View.Settings.CooldownMinutes) &&
                f.Trace.IsEmpty && !f.Engine.View.Busy, "recent switch blocks background work");
            f.Busy = true;
            await f.Engine.RefreshAsync();
            await f.Engine.RunNowAsync();
            Check(f.Trace.IsEmpty && f.Vpn.Verifications == 0, "a requested run still respects protected activity");
            f.Busy = false;
            await f.Engine.RefreshAsync();
            Check(f.Trace.IsEmpty, "idle alone cannot override the automatic cooldown");
            await f.Engine.RunNowAsync();
            Check(f.Probes >= 3 && f.Vpn.Host == RelayB.Hostname && f.Vpn.Switches >= 2 &&
                new Store(f.Path).Read().LastSwitch > last, "manual invocation is independent of the selected automatic mode");
        });
        await RunScenarioAsync("below threshold restores", async f =>
        {
            f.CandidateRate = 109;
            f.Arm();
            _ = await f.Engine.RunNowAsync();
            Check(f.Vpn.Host == Original.Hostname && f.Vpn.Restores == 1, "restore after threshold miss");
        });
        await RunScenarioAsync("failed switch rolls back", async f =>
        {
            f.Vpn.FailSwitch = true;
            f.Arm();
            _ = await f.Engine.RunNowAsync();
            Check(f.Vpn.Host == Original.Hostname && f.Vpn.Restores == 1 && f.Vpn.Switches == 1 && f.Probes == 1,
                "generic partially applied switch recovers and terminates the batch");
        });
        await RunScenarioAsync("unavailable candidate rolls back before probing a different relay", async f =>
        {
            await f.PreferRelayBAsync();
            f.Vpn.UnavailableHost = RelayB.Hostname;
            f.SecondCandidateRate = 160;
            f.Arm();
            _ = await f.Engine.RunNowAsync();

            Check(f.Trace.SequenceEqual(new[]
            {
                $"probe:{Original.Hostname}:deep", $"switch:{RelayB.Hostname}", $"restore:{Original.Hostname}",
                $"restored:{Original.Hostname}", $"switch:{RelayC.Hostname}", $"probe:{RelayC.Hostname}:quick", $"probe:{RelayC.Hostname}:deep"
            }), "an unavailable relay receives no probe and verified rollback precedes the next candidate");
            DiskState state = new Store(f.Path).Read();
            CandidateChecks.CheckPersistedRetry(state, RelayB.Hostname);
            Check(f.Vpn.Host == RelayC.Hostname && state.Recovery is null && state.LastSwitch.HasValue,
                "another candidate can win the same run");
            Check(f.Engine.View.Logs.Any(entry => entry.Kind == "跳过" && entry.Message.Contains(RelayB.Hostname)),
                "skipped candidate logged by hostname");
        });
        await RunScenarioAsync("unverified recovery suspends automatic evaluations across restart", async f =>
        {
            const string safeReason = "模拟：原节点出口验证超时。";
            await f.PreferRelayBAsync();
            f.Vpn.UnavailableHost = RelayB.Hostname;
            f.Vpn.RecoveryFailure = safeReason;
            f.Arm(RunMode.Automatic);
            await f.Engine.RefreshAsync();
            for (int i = 0; i < 50 && f.Engine.View.Busy; i++) await Task.Delay(50);

            Check(f.Trace.SequenceEqual(new[]
            {
                $"probe:{Original.Hostname}:deep", $"switch:{RelayB.Hostname}", $"restore:{Original.Hostname}"
            }), "unverified recovery stops the batch before another probe or switch");
            DiskState afterFailure = new Store(f.Path).Read();
            Check(afterFailure.Recovery is not null && !afterFailure.LastSwitch.HasValue,
                "failed restore durably retains the journal, without a successful switch timestamp");
            Check(f.Engine.View.NextRun is null && f.Engine.View.RecoveryPending &&
                f.Engine.View.Logs.Any(entry => entry.Message.Contains(safeReason)), "paused schedule exposes a safe recovery diagnostic");

            f.Restart();
            await f.Engine.RefreshAsync();
            await f.Engine.RefreshAsync();
            for (int i = 0; i < 50 && f.Engine.View.Busy; i++) await Task.Delay(50);
            DiskState restarted = new Store(f.Path).Read();
            Check(f.Trace.Count == 3 && f.Engine.View.NextRun is null && f.Vpn.ReadOnlyChecks == 1 &&
                f.Engine.View.AutomationStatus.Contains("自动重试") &&
                restarted.Recovery == afterFailure.Recovery && restarted.Traffic.SequenceEqual(afterFailure.Traffic),
                "an unresolved read-only check backs off and leaves the journal and benchmark budget intact");

            f.Vpn.RecoveryFailure = null;
            _ = await f.Engine.RestorePendingAsync();
            Check(f.Vpn.Restores == 2 && f.Vpn.Switches == 1 && f.Probes == 1 && new Store(f.Path).Read().Recovery is null,
                "an explicit command can finish only the pending recovery");
        });
        await RunScenarioAsync("user cancellation during probing", async f =>
        {
            f.CancelCandidate = true;
            f.Arm();
            _ = await f.Engine.RunNowAsync();
            Check(f.Vpn.Host == Original.Hostname && f.Vpn.Restores == 1 && !f.Engine.View.Busy, "cancel waits for recovery");
        });
        await RunScenarioAsync("protected activity defers", async f =>
        {
            f.Busy = true;
            await f.Engine.RefreshAsync();
            f.Arm();
            _ = await f.Engine.RunNowAsync();
            Check(f.Probes == 0 && f.Vpn.Switches == 0, "busy gate");
        });
        await RunScenarioAsync("exit verification blocks all probes", async f =>
        {
            f.Vpn.ExitOk = false;
            f.Arm();
            _ = await f.Engine.RunNowAsync();
            Check(f.Probes == 0 && f.Vpn.Switches == 0 && f.Vpn.Verifications == 1, "exit gate");
        });
        await RunScenarioAsync("external selector update blocks rollback", async f =>
        {
            f.Vpn.FailSwitch = true;
            f.Vpn.ExternalChange = true;
            f.Arm();
            _ = await f.Engine.RunNowAsync();
            Check(f.Vpn.Restores == 0 && new Store(f.Path).Read().Recovery is not null, "parked journal");
        });
        await RunScenarioAsync("authorized crash recovery from disk", async f =>
        {
            var snapshot = await f.Vpn.CaptureAsync(default);
            f.Vpn.SetExternalHost(RelayB.Hostname);
            var disk = new Store(f.Path);
            disk.Update(s => s with { Recovery = new(snapshot, snapshot.Location, RelayB.Hostname, "2026.5") });
            f.Restart();
            await f.Engine.RefreshAsync();
            _ = await f.Engine.RunNowAsync();
            Check(f.Vpn.Restores == 0, "monitor did not resume recovery");
            f.Arm();
            _ = await f.Engine.RestorePendingAsync();
            Check(f.Vpn.Host == Original.Hostname && f.Vpn.Restores == 1 && new Store(f.Path).Read().Recovery is null, "read back recovered journal");
        });
        await RunScenarioAsync("monitor verifies a legacy journal only on request", async f =>
        {
            var snapshot = await f.Vpn.CaptureAsync(default);
            new Store(f.Path).Update(s => s with { Recovery = new(snapshot, snapshot.Location, RelayB.Hostname, "2026.5") });
            f.Restart();
            await f.Engine.RefreshAsync();
            Check(f.Vpn.ReadOnlyChecks == 0 && f.Engine.View.AutomationStatus.Contains("只读核验"), "monitor remains passive");
            f.Vpn.ExitOk = false;
            await f.Engine.VerifyPendingReadOnlyAsync();
            Check(f.Engine.View.RecoveryPending && f.Engine.View.Message.Contains("出口"), "failed proof is retained and explained");
            f.Vpn.ExitOk = true;
            await f.Engine.VerifyPendingReadOnlyAsync();
            var disk = new Store(f.Path).Read();
            Check(disk.Recovery is null && !disk.LastSwitch.HasValue && !disk.Settings.Approval && disk.Traffic.Length == 0,
                "read-only verification never grants approval, records a switch or consumes the benchmark budget");
            f.Arm();
            await f.Engine.RestorePendingAsync();
            Check(f.Vpn.ReadOnlyChecks == 2 && f.Probes == 0 && f.Vpn.Switches == 0 && f.Vpn.Restores == 0,
                "a stale restore button cannot benchmark or switch");
        });
        await RunScenarioAsync("automatic recovery first verifies then resumes scheduled optimization", async f =>
        {
            var snapshot = await f.Vpn.CaptureAsync(default);
            new Store(f.Path).Update(s => s with { Recovery = new(snapshot, snapshot.Location, RelayB.Hostname, "2026.5") });
            f.Restart();
            await f.Engine.RefreshAsync(false);
            f.Arm(RunMode.Automatic);
            f.Busy = true;
            await f.Engine.RefreshAsync(false);
            Check(f.Vpn.ReadOnlyChecks == 0 && f.Engine.View.RecoveryPending, "passive report cannot start an exit request");
            await f.Engine.RefreshAsync();
            Check(f.Vpn.ReadOnlyChecks == 1 && !f.Engine.View.RecoveryPending && f.Vpn.Switches == 0 &&
                f.Probes == 0 && f.Vpn.Restores == 0 && f.Engine.View.NextRun.HasValue, "one verification pass only");
            await f.Engine.RefreshAsync();
            Check(f.Probes == 0 && f.Vpn.Switches == 0 && f.Engine.View.AutomationStatus.Contains("受保护"), "active session allows only read-only verification");
            f.Busy = false;
            await f.Engine.RefreshAsync();
            for (int i = 0; i < 50 && f.Engine.View.Busy; i++) await Task.Delay(50);
            Check(f.Probes > 1 && f.Vpn.Host == RelayB.Hostname, "subsequent scheduled tick selects the fastest simulated candidate");
        });
        await RunScenarioAsync("read-only recovery accepts an automatic direct tunnel after a Shadowsocks baseline", async f =>
        {
            var snapshot = await f.Vpn.CaptureAsync(default);
            snapshot = snapshot with { AntiCensorshipMode = null, Original = snapshot.Original with { Obfuscated = true, ObfuscationProfile = "Shadowsocks" } };
            new Store(f.Path).Update(s => s with { Recovery = new(snapshot, snapshot.Location, RelayB.Hostname, "2026.5") });
            f.Restart();
            await f.Engine.RefreshAsync();
            f.Vpn.ConfiguredMode = "shadowsocks";
            await f.Engine.VerifyPendingReadOnlyAsync();
            Check(f.Engine.View.RecoveryPending, "a changed explicit setting keeps the journal");
            f.Vpn.ConfiguredMode = "auto";
            await f.Engine.VerifyPendingReadOnlyAsync();
            Check(!f.Engine.View.RecoveryPending && f.Vpn.Switches == 0 && f.Vpn.Restores == 0 && f.Probes == 0,
                "same-policy automatic recovery is independent of the originally negotiated method");
        });
        await RunScenarioAsync("automatic startup and downgrade to monitor", async f =>
        {
            f.Arm(RunMode.Automatic);
            await f.Engine.RefreshAsync();
            for (int i = 0; i < 30 && f.Engine.View.Busy; i++) await Task.Delay(50);
            Check(f.Vpn.Host == RelayB.Hostname && f.Engine.View.NextRun.HasValue, "automatic startup flow");
            Check(f.Engine.Configure(new Preferences()) == "", "return to safe mode");
            Check(!f.Engine.View.Settings.Approval && f.Engine.View.NextRun is null, "schedule disarmed");
        });
        await RunScenarioAsync("changed Mullvad version revokes run eligibility", async f =>
        {
            f.Arm();
            f.Vpn.Version = "2026.6";
            _ = await f.Engine.RunNowAsync();
            Check(f.Vpn.Switches == 0 && f.Probes == 0, "version gate");
        });
        Console.WriteLine("All offline checks passed.");
    }

    private static async Task CheckTransferRisksAsync()
    {
        await RunScenarioAsync("final activity gate preserves other protections alongside SSH and downloads", async f =>
        {
            var both = TransferRisk.Download | TransferRisk.Ssh;
            var idle = LocalNetwork.ClassifyActivity(true, false, new[] { -1 }, null);
            Check(idle.Transfers == TransferRisk.Ssh && idle.Reason == null && idle.BlockReason(TransferRisk.None) == null,
                "manual warning on an idle SSH connection must not pause the automatic scheduler");
            var current = LocalNetwork.ClassifyActivity(true, false, new[] { 2, -1 }, "SSH active");
            Check(current.Transfers == both && current.BlockReason(TransferRisk.None) != null &&
                current.BlockReason(TransferRisk.Ssh) != null && current.BlockReason(TransferRisk.Download) != null &&
                current.BlockReason(both) == null, "the final check requires all current transfer types");
            foreach (var group in new[] { 0, 1, 3 })
            {
                var hard = LocalNetwork.ClassifyActivity(true, false, new[] { 2, -1, group }, "SSH active");
                Check(hard.Transfers == TransferRisk.None && hard.BlockReason(both) != null,
                    "concurrent remote desktop, remote control or meeting remains protected");
            }
            Check(LocalNetwork.ClassifyActivity(false, false, new[] { 2 }, "SSH").BlockReason(both) != null &&
                LocalNetwork.ClassifyActivity(true, true, new[] { 2 }, "SSH").BlockReason(both) != null,
                "missing TCP table or remote session cannot be waived");
            await f.Permit.ExecuteAsync(async () =>
            {
                await Task.Yield();
                Check(current.BlockReason(f.Permit.AcceptedRisk) == null, "transfer consent survives asynchronous CLI checks");
                await f.Permit.ExecuteAsync(() =>
                {
                    Check(current.BlockReason(f.Permit.AcceptedRisk) != null, "an unrelated operation cannot inherit consent");
                    return Task.CompletedTask;
                });
            }, both);
            Check(!f.Permit.Allowed && f.Permit.AcceptedRisk == TransferRisk.None, "risk is scoped to one mutation");
        });

        static ManualSwitchRequest Prepare(Fixture f, Relay target) =>
            f.Engine.PrepareManualSwitch(target, out var reason) ?? throw new InvalidOperationException(reason);

        static async Task Observe(Fixture f, TransferRisk transfers, double mbps = 0)
        {
            f.Busy = transfers != TransferRisk.None;
            f.Transfers = transfers;
            f.AnyMbps = mbps;
            await f.Engine.RefreshAsync();
        }

        await RunScenarioAsync("manual SSH and download warnings need explicit one-time approval", async f =>
        {
            f.Arm();
            f.Engine.SetCityBrowserOpen(true);
            foreach (var risk in new[] { TransferRisk.Ssh, TransferRisk.Download, TransferRisk.Ssh | TransferRisk.Download })
            {
                await Observe(f, risk);
                var request = Prepare(f, RelayB);
                Check(!string.IsNullOrWhiteSpace(request.ActivityWarning) &&
                    (!risk.HasFlag(TransferRisk.Ssh) || request.ActivityWarning.Contains("SSH")) &&
                    (!risk.HasFlag(TransferRisk.Download) || request.ActivityWarning.Contains("下载")),
                    "explain the detected transfer types before asking for consent");
                await f.Engine.SwitchConfirmedAsync(request);
                var cancelled = Prepare(f, RelayB);
                f.Engine.CancelManualSwitch(cancelled);
                await f.Engine.SwitchConfirmedAsync(cancelled, acceptRisk: true);
            }
            Check(f.Trace.IsEmpty && f.Vpn.Verifications == 0 && f.Vpn.Host == Original.Hostname &&
                !f.Engine.View.RecoveryPending && f.Permit.AcceptedRisk == TransferRisk.None,
                "ordinary confirmation and cancellation cannot bypass a warning");
        });

        await RunScenarioAsync("new transfer types invalidate the pending manual approval", async f =>
        {
            f.Arm();
            f.Engine.SetCityBrowserOpen(true);
            var quiet = Prepare(f, RelayB);
            Check(quiet.ActivityWarning == "", "no extra warning when idle");
            await Observe(f, TransferRisk.Ssh);
            await f.Engine.SwitchConfirmedAsync(quiet, acceptRisk: true);
            var ssh = Prepare(f, RelayB);
            await Observe(f, TransferRisk.Ssh | TransferRisk.Download);
            await f.Engine.SwitchConfirmedAsync(ssh, acceptRisk: true);
            var both = Prepare(f, RelayB);
            f.Transfers = TransferRisk.None;
            f.AnyMbps = 4;
            await f.Engine.RefreshAsync();
            await f.Engine.SwitchConfirmedAsync(both, acceptRisk: true);
            Check(f.Trace.IsEmpty && f.Vpn.Verifications == 0 && !f.Engine.View.RecoveryPending &&
                f.Engine.PrepareManualSwitch(RelayB, out _) is null,
                "a new transfer or unrelated protected activity cannot inherit consent, even at high throughput");
        });

        await RunScenarioAsync("accepted SSH activity survives a polling cycle during the manual switch", async f =>
        {
            f.Arm();
            f.Engine.SetCityBrowserOpen(true);
            await Observe(f, TransferRisk.Ssh);
            var request = Prepare(f, RelayB);
            var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Vpn.SwitchBarrier = barrier;
            var active = f.Engine.SwitchConfirmedAsync(request, acceptRisk: true);
            try
            {
                await f.Vpn.EnteredSwitch.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await f.Engine.RefreshAsync();
                Check(f.Engine.View.Busy && !active.IsCompleted && f.Vpn.SwitchRisk == TransferRisk.Ssh &&
                    f.Permit.AcceptedRisk == TransferRisk.None, "observer keeps running without inheriting the setter permit");
            }
            finally { barrier.TrySetResult(true); }
            await active;
            await f.Engine.SwitchConfirmedAsync(request, acceptRisk: true);
            await f.Engine.SwitchConfirmedAsync(Prepare(f, RelayC));
            Check(f.Vpn.Switches == 1 && f.Vpn.Host == RelayB.Hostname && f.Vpn.Restores == 0 &&
                !f.Engine.View.RecoveryPending && f.Probes == 0 && f.Permit.AcceptedRisk == TransferRisk.None,
                "one successful target only, no replay or implicit consent for a different exit");
        });

        await RunScenarioAsync("the two Mbps threshold needs download consent even without a known transfer process", async f =>
        {
            f.Arm();
            f.Engine.SetCityBrowserOpen(true);
            await Observe(f, TransferRisk.None, 2);
            var request = Prepare(f, RelayB);
            Check(request.ActivityWarning.Length != 0, "threshold warns before switching");
            await f.Engine.SwitchConfirmedAsync(request);
            Check(f.Trace.IsEmpty, "ordinary confirmation is insufficient at the threshold");
            await f.Engine.SwitchConfirmedAsync(Prepare(f, RelayB), acceptRisk: true);
            Check(f.Vpn.Host == RelayB.Hostname && f.Vpn.Switches == 1 && f.Vpn.SwitchRisk == TransferRisk.Download &&
                f.Permit.AcceptedRisk == TransferRisk.None, "threshold permits only the confirmed download risk");
        });

        await RunScenarioAsync("the accepted transfer applies to the failed attempt and necessary rollback only", async f =>
        {
            f.Arm();
            f.Engine.SetCityBrowserOpen(true);
            await Observe(f, TransferRisk.Download);
            f.Vpn.UnavailableHost = RelayB.Hostname;
            await f.Engine.SwitchConfirmedAsync(Prepare(f, RelayB), acceptRisk: true);
            Check(f.Vpn.Switches == 1 && f.Vpn.Restores == 1 && f.Vpn.Host == Original.Hostname &&
                f.Vpn.SwitchRisk == TransferRisk.Download && f.Vpn.RestoreRisk == TransferRisk.Download &&
                !f.Engine.View.RecoveryPending && f.Permit.AcceptedRisk == TransferRisk.None && f.Probes == 0,
                "failure restores the original exit under the same scoped consent");
            await f.Engine.SwitchConfirmedAsync(Prepare(f, RelayC));
            Check(f.Vpn.Switches == 1, "rollback must not grant the next switch permission");
        });

        await RunScenarioAsync("automatic and unconfirmed requests cannot use a manual transfer override", async f =>
        {
            f.Arm(RunMode.Automatic);
            await Observe(f, TransferRisk.Ssh);
            await Observe(f, TransferRisk.Download);
            await Observe(f, TransferRisk.None, 2);
            await f.Engine.RunNowAsync();
            f.Arm();
            await Observe(f, TransferRisk.Ssh);
            await f.Engine.RunNowAsync();
            f.Engine.SetCityBrowserOpen(true);
            var city = f.Engine.View.Cities.Single(c => c.Relays.Contains(RelayB));
            var request = f.Engine.PrepareCityProbe(city, out var reason) ?? throw new InvalidOperationException(reason);
            Check(request.ActivityWarning.Contains("SSH"), "the city test prompts before starting");
            await f.Engine.RunCityProbeAsync(request);
            Check(f.Trace.IsEmpty && f.Vpn.Verifications == 0 && f.Permit.AcceptedRisk == TransferRisk.None,
                "automatic, legacy and unconfirmed city runs cannot override active transfers");
            f.Arm(RunMode.Automatic);
            await f.Engine.SwitchConfirmedAsync(Prepare(f, RelayB), acceptRisk: true);
            Check(f.Engine.View.Settings.Mode == RunMode.Automatic && f.Vpn.Host == RelayB.Hostname &&
                f.Vpn.SwitchRisk == TransferRisk.Ssh && f.Vpn.Switches == 1 && f.Probes == 0,
                "an explicit single-node decision remains available in automatic mode");
        });

        static GlobalProbeRequest Global(Fixture f) =>
            f.Engine.PrepareGlobalProbe(out var reason) ?? throw new InvalidOperationException(reason);

        static CityProbeRequest City(Fixture f) =>
            f.Engine.PrepareCityProbe(f.Engine.View.Cities.Single(c => c.Relays.Contains(RelayB)), out var reason)
                ?? throw new InvalidOperationException(reason);

        static void Expire(object request) => request.GetType().GetProperty("Created",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(request, Environment.TickCount64 - 91000);

        const TransferRisk bothRisks = TransferRisk.Ssh | TransferRisk.Download;
        await RunScenarioAsync("global and city batch confirmation is explicit, cancellable and time limited", async f =>
        {
            await Observe(f, bothRisks, 5);
            Check(f.Engine.PrepareGlobalProbe(out _) is null, "monitor cannot arm a batch");
            f.Arm();
            var global = Global(f);
            Check(global.ActivityWarning.Contains("SSH") && global.ActivityWarning.Contains("下载"), "global risk warning");
            await f.Engine.RunGlobalProbeAsync(global);
            global = Global(f);
            f.Engine.CancelGlobalProbe(global);
            await f.Engine.RunGlobalProbeAsync(global, acceptRisk: true);
            global = Global(f);
            Expire(global);
            await f.Engine.RunGlobalProbeAsync(global, acceptRisk: true);
            f.Engine.SetCityBrowserOpen(true);
            var city = City(f);
            Check(city.ActivityWarning.Contains("SSH") && city.ActivityWarning.Contains("下载"), "city risk warning");
            await f.Engine.RunCityProbeAsync(city);
            city = City(f);
            f.Engine.CancelCityProbe(city);
            await f.Engine.RunCityProbeAsync(city, acceptRisk: true);
            city = City(f);
            Expire(city);
            await f.Engine.RunCityProbeAsync(city, acceptRisk: true);
            Check(f.Trace.IsEmpty && f.Vpn.Verifications == 0 && f.Engine.View.TotalBytes == 0 &&
                !f.Engine.View.RecoveryPending && f.Permit.AcceptedRisk == TransferRisk.None,
                "missing risk approval, cancellation and expiry are passive in both flows");
        });

        await RunScenarioAsync("batch requests reject changed risk, network, authorization and hard protection", async f =>
        {
            f.Arm();
            var global = Global(f);
            Check(global.ActivityWarning == "", "idle confirmation needs no transfer exception");
            await Observe(f, TransferRisk.Ssh);
            await f.Engine.RunGlobalProbeAsync(global, acceptRisk: true);
            global = Global(f);
            await Observe(f, bothRisks);
            await f.Engine.RunGlobalProbeAsync(global, acceptRisk: true);
            global = Global(f);
            f.Network = "new";
            await f.Engine.RefreshAsync();
            await f.Engine.RunGlobalProbeAsync(global, acceptRisk: true);
            global = Global(f);
            Check(f.Engine.Configure(new Preferences()) == "", "revoke global authorization");
            await f.Engine.RunGlobalProbeAsync(global, acceptRisk: true);
            f.Arm();
            f.Engine.SetCityBrowserOpen(true);
            await Observe(f, TransferRisk.Ssh);
            var city = City(f);
            await Observe(f, bothRisks);
            await f.Engine.RunCityProbeAsync(city, acceptRisk: true);
            city = City(f);
            f.Transfers = TransferRisk.None; // Busy without a known transfer remains a hard block.
            await f.Engine.RefreshAsync();
            await f.Engine.RunCityProbeAsync(city, acceptRisk: true);
            f.Engine.SetCityBrowserOpen(false);
            Check(f.Engine.PrepareGlobalProbe(out _) is null && f.Trace.IsEmpty && f.Vpn.Verifications == 0 &&
                !f.Engine.View.RecoveryPending, "a confirmation cannot authorize a different risk or environment");
        });

        await RunScenarioAsync("explicit global run in automatic mode covers all candidates but no later run", async f =>
        {
            f.Arm(RunMode.Automatic);
            await Observe(f, bothRisks, 5);
            Check(f.Trace.IsEmpty && !f.Engine.View.Busy, "automatic trigger obeys transfer protection");
            var global = Global(f);
            var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Vpn.SwitchBarrier = barrier;
            var active = f.Engine.RunGlobalProbeAsync(global, acceptRisk: true);
            try
            {
                await f.Vpn.EnteredSwitch.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await f.Engine.RefreshAsync();
                Check(f.Engine.View.Busy && !active.IsCompleted && f.Permit.AcceptedRisk == TransferRisk.None,
                    "the same ongoing transfers do not cancel the run or leak consent into the observer");
            }
            finally { barrier.TrySetResult(true); }
            await active;
            Check(f.Engine.View.Settings.Mode == RunMode.Automatic && f.Vpn.Host == RelayB.Hostname &&
                f.Vpn.Switches >= 2 && f.Probes >= 4 && f.Vpn.MutationRisks.All(r => r == bothRisks) &&
                !f.Engine.View.RecoveryPending && f.Permit.AcceptedRisk == TransferRisk.None,
                "baseline, candidates and winner are scoped to the one approved global run");
            int count = f.Trace.Count;
            await f.Engine.RunGlobalProbeAsync(global, acceptRisk: true);
            await f.Engine.RunGlobalProbeAsync(Global(f));
            await f.Engine.RunNowAsync();
            Check(f.Trace.Count == count, "a completed global approval cannot be reused or inherited");
        });

        await RunScenarioAsync("download approval follows a failed candidate, rollback and the rest of one global round", async f =>
        {
            await f.PreferRelayBAsync();
            f.Arm();
            f.Vpn.UnavailableHost = RelayB.Hostname;
            f.SecondCandidateRate = 160;
            await Observe(f, TransferRisk.Download);
            await f.Engine.RunGlobalProbeAsync(Global(f), acceptRisk: true);
            Check(f.Vpn.Restores == 1 && f.Vpn.Switches >= 2 && f.Vpn.Host == RelayC.Hostname &&
                f.Vpn.RestoreRisk == TransferRisk.Download && f.Vpn.MutationRisks.All(r => r == TransferRisk.Download) &&
                !f.Engine.View.RecoveryPending && f.Permit.AcceptedRisk == TransferRisk.None,
                "the skipped relay is restored safely before another candidate wins");
        });

        await RunScenarioAsync("confirmed city activity survives observation through every candidate and return", async f =>
        {
            f.Vpn.ListedRelays = new[] { Original, RelayB, Make("ca-mtr-wg-002", "D"), RelayC };
            f.Restart();
            f.Transfers = TransferRisk.Ssh;
            f.Busy = true;
            f.AnyMbps = 2;
            await f.Engine.RefreshAsync();
            f.Arm();
            f.Engine.SetCityBrowserOpen(true);
            var city = City(f);
            Check(city.ActivityWarning.Contains("SSH") && city.ActivityWarning.Contains("下载"),
                "the two Mbps boundary adds download risk");
            var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Vpn.SwitchBarrier = barrier;
            var active = f.Engine.RunCityProbeAsync(city, acceptRisk: true);
            try
            {
                await f.Vpn.EnteredSwitch.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await f.Engine.RefreshAsync();
                Check(f.Engine.View.Busy && !active.IsCompleted, "unchanged confirmed activity is allowed during a city run");
            }
            finally { barrier.TrySetResult(true); }
            await active;
            await f.Engine.RunCityProbeAsync(city, acceptRisk: true);
            await f.Engine.RunCityProbeAsync(City(f));
            await f.Engine.SwitchConfirmedAsync(Prepare(f, RelayB));
            Check(f.Vpn.Switches == 2 && f.Probes == 2 && f.Vpn.Restores == 1 && f.Vpn.Host == Original.Hostname &&
                f.Vpn.MutationRisks.SequenceEqual(new[] { bothRisks, bothRisks, bothRisks }) &&
                !f.Engine.View.RecoveryPending && f.Permit.AcceptedRisk == TransferRisk.None,
                "all temporary changes and the return share one consent, never a repeat or final choice");
        });

        await RunScenarioAsync("a manual batch cannot cancel itself on sampled test traffic", async f =>
        {
            f.Arm();
            var request = Global(f);
            var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Vpn.SwitchBarrier = barrier;
            var active = f.Engine.RunGlobalProbeAsync(request);
            try
            {
                await f.Vpn.EnteredSwitch.Task.WaitAsync(TimeSpan.FromSeconds(3));
                f.AnyMbps = 35;
                await f.Engine.RefreshAsync();
                Check(f.Probes == 1 && f.Engine.View.Busy, "a sample containing the baseline is not external traffic");
            }
            finally { barrier.TrySetResult(true); }
            await active;
            Check(f.Vpn.Host == RelayB.Hostname && f.Probes >= 4 && !f.Engine.View.RecoveryPending &&
                f.Vpn.MutationRisks.All(r => r == TransferRisk.None),
                "own traffic must not create transfer consent");
            var next = Global(f);
            Check(next.ActivityWarning.Contains("下载"), "a fresh request must check traffic independently");
            f.Engine.CancelGlobalProbe(next);
        });

        await RunScenarioAsync("a pending manual prompt holds off an automatic startup trigger", async f =>
        {
            f.Arm(RunMode.Automatic);
            var prompt = Global(f);
            await f.Engine.RefreshAsync();
            Check(!f.Engine.View.Busy && f.Trace.IsEmpty && f.Probes == 0, "no automatic race with a visible prompt");
            f.Engine.CancelGlobalProbe(prompt);
            await f.Engine.RunGlobalProbeAsync(prompt, acceptRisk: true);
            Check(f.Trace.IsEmpty && f.Probes == 0, "dismissing the prompt cannot start a manual task");
        });

        await RunScenarioAsync("unrelated protection arising mid-batch stops all further changes", async f =>
        {
            f.Arm();
            await Observe(f, TransferRisk.Download);
            var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Vpn.SwitchBarrier = barrier;
            var active = f.Engine.RunGlobalProbeAsync(Global(f), acceptRisk: true);
            try
            {
                await f.Vpn.EnteredSwitch.Task.WaitAsync(TimeSpan.FromSeconds(3));
                f.Transfers = TransferRisk.None;
                await f.Engine.RefreshAsync();
            }
            finally { barrier.TrySetResult(true); }
            await active;
            Check(f.Probes == 1 && f.Vpn.Switches == 1 && f.Vpn.Restores == 0 &&
                f.Engine.View.RecoveryPending && new Store(f.Path).Read().Recovery != null &&
                f.Permit.AcceptedRisk == TransferRisk.None, "preserve the journal when protected activity prevents rollback");
        });
    }

    private static async Task CheckCitySwitchesAsync()
    {
        await RunScenarioAsync("city history is local, scoped to the relay and distinguishes networks", async f =>
        {
            var now = DateTimeOffset.Now;
            var rows = new[]
            {
                new ResultRow(RelayB, "net", now.Hour, Measurement(135, true) with { At = now }),
                new ResultRow(RelayC, "net", now.Hour, Measurement(250, true)),
                new ResultRow(RelayB, "other", now.Hour, Measurement(35, false) with { At = now.AddHours(-1), Upload = null }),
                new ResultRow(RelayB, "net", now.Hour, Measurement(5, false) with { At = now.AddHours(-2), Sources = Array.Empty<SourceMeasurement>() })
            };
            new Store(f.Path).Update(state => state with { Results = rows });
            f.Restart();
            await f.Engine.RefreshAsync();
            f.Engine.SetCityBrowserOpen(true);
            var history = f.Engine.GetRelayHistory(RelayB.Hostname);
            Check(history.Count == 3 && history.Any(h => h.Deep && h.Valid && h.SameNetwork && h.MeanMbps == 135 &&
                h.P10Mbps == 121.5 && h.UploadMbps == 135), "only selected relay data and real metrics");
            Check(history.Any(h => !h.Deep && h.Valid && !h.SameNetwork && h.MeanMbps == 35 && h.UploadMbps is null)
                && history.Any(h => !h.Valid) && f.Engine.GetRelayHistory(Original.Hostname).Count == 0,
                "quick, other network, invalid and absent results remain distinguishable");
            Check(f.Engine.PrepareManualSwitch(RelayB, out _) is null && f.Probes == 0 && f.Vpn.Switches == 0 &&
                f.Vpn.Verifications == 0 && f.Vpn.Restores == 0, "monitor only browses");
        });
        await RunScenarioAsync("browsing suppresses automatic runs and cancellation invalidates the confirmation", async f =>
        {
            f.Arm(RunMode.Automatic);
            Check(f.Engine.PrepareManualSwitch(RelayB, out _) is null, "hidden browser cannot create a request");
            f.Engine.SetCityBrowserOpen(true);
            await f.Engine.RefreshAsync();
            var cancelled = f.Engine.PrepareManualSwitch(RelayB, out var reason) ?? throw new InvalidOperationException(reason);
            f.Engine.CancelManualSwitch(cancelled);
            await f.Engine.SwitchConfirmedAsync(cancelled);
            var stale = f.Engine.PrepareManualSwitch(RelayB, out reason) ?? throw new InvalidOperationException(reason);
            f.Engine.SetCityBrowserOpen(false);
            f.Engine.SetCityBrowserOpen(true);
            await f.Engine.SwitchConfirmedAsync(stale);
            Check(f.Probes == 0 && f.Vpn.Switches == 0 && f.Vpn.Restores == 0 && f.Vpn.Verifications == 0 &&
                new Store(f.Path).Read().Recovery is null, "no network action or journal until a valid confirmation");
        });
        await RunScenarioAsync("confirmed city choice switches exactly once, with no benchmark or automatic fallback", async f =>
        {
            f.Arm();
            f.Engine.SetCityBrowserOpen(true);
            Check(f.Engine.PrepareManualSwitch(Original, out _) is null &&
                f.Engine.PrepareManualSwitch(Make("ca-mtr-wg-999", "B"), out _) is null, "reject current and unlisted nodes");
            var request = f.Engine.PrepareManualSwitch(RelayC, out var reason) ?? throw new InvalidOperationException(reason);
            Check(f.Vpn.Switches == 0 && f.Probes == 0, "preparation is passive");
            var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Vpn.SwitchBarrier = barrier;
            var first = f.Engine.SwitchConfirmedAsync(request);
            try
            {
                await f.Vpn.EnteredSwitch.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Check(f.Engine.PrepareManualSwitch(RelayB, out _) is null, "cannot prepare a second switch while busy");
            }
            finally { barrier.TrySetResult(true); }
            await first;
            await f.Engine.SwitchConfirmedAsync(request);
            var disk = new Store(f.Path).Read();
            Check(f.Trace.SequenceEqual(new[] { $"switch:{RelayC.Hostname}" }) && f.Vpn.Host == RelayC.Hostname &&
                f.Vpn.Switches == 1 && f.Vpn.Restores == 0 && f.Probes == 0, "one-shot request targets only the chosen relay");
            Check(disk.LastSwitch.HasValue && disk.Recovery is null && disk.Traffic.Length == 0 &&
                disk.Results.Length == 0 && disk.Settings.Mode == RunMode.Manual, "manual switch leaves benchmark data and settings intact");
        });
        await RunScenarioAsync("city switch rejects a changed original tunnel or a new protected activity", async f =>
        {
            f.Arm();
            f.Engine.SetCityBrowserOpen(true);
            var request = f.Engine.PrepareManualSwitch(RelayB, out var reason) ?? throw new InvalidOperationException(reason);
            f.Busy = true;
            await f.Engine.RefreshAsync();
            await f.Engine.SwitchConfirmedAsync(request);
            Check(f.Engine.PrepareManualSwitch(RelayB, out _) is null, "protected activity blocks preparation");
            f.Busy = false;
            await f.Engine.RefreshAsync();
            request = f.Engine.PrepareManualSwitch(RelayB, out reason) ?? throw new InvalidOperationException(reason);
            f.Vpn.SetExternalHost(RelayC.Hostname);
            await f.Engine.SwitchConfirmedAsync(request);
            Check(f.Vpn.Host == RelayC.Hostname && f.Vpn.Switches == 0 && f.Vpn.Restores == 0 && f.Probes == 0 &&
                new Store(f.Path).Read().Recovery is null, "external source change is preserved");
        });
        await RunScenarioAsync("city choice rechecks the live catalogue and authorization at confirmation", async f =>
        {
            f.Arm();
            f.Engine.SetCityBrowserOpen(true);
            var request = f.Engine.PrepareManualSwitch(RelayB, out var reason) ?? throw new InvalidOperationException(reason);
            f.Vpn.ListedRelays = new[] { Original, RelayC };
            await f.Engine.SwitchConfirmedAsync(request);
            request = f.Engine.PrepareManualSwitch(RelayC, out reason) ?? throw new InvalidOperationException(reason);
            Check(f.Engine.Configure(new Preferences()) == "", "withdraw switch authorization");
            await f.Engine.SwitchConfirmedAsync(request);
            Check(f.Vpn.Switches == 0 && f.Vpn.Restores == 0 && f.Probes == 0 && f.Vpn.Host == Original.Hostname &&
                new Store(f.Path).Read().Recovery is null, "an offline target or withdrawn consent invalidates confirmation");
        });
        await RunScenarioAsync("failed city switch rolls back instead of trying a different candidate", async f =>
        {
            f.Arm();
            f.Engine.SetCityBrowserOpen(true);
            f.Vpn.UnavailableHost = RelayB.Hostname;
            var request = f.Engine.PrepareManualSwitch(RelayB, out var reason) ?? throw new InvalidOperationException(reason);
            await f.Engine.SwitchConfirmedAsync(request);
            Check(f.Vpn.Switches == 1 && f.Vpn.Restores == 1 && f.Probes == 0 && f.Vpn.Host == Original.Hostname &&
                new Store(f.Path).Read().Recovery is null, "the original selector was restored and verified");
        });
        await RunScenarioAsync("unverified rollback keeps the city picker locked across restart", async f =>
        {
            f.Arm();
            f.Engine.SetCityBrowserOpen(true);
            f.Vpn.FailSwitch = true;
            f.Vpn.RecoveryFailure = "模拟：恢复核验失败。";
            var request = f.Engine.PrepareManualSwitch(RelayB, out var reason) ?? throw new InvalidOperationException(reason);
            await f.Engine.SwitchConfirmedAsync(request);
            f.Restart();
            await f.Engine.RefreshAsync();
            f.Engine.SetCityBrowserOpen(true);
            Check(f.Engine.View.RecoveryPending && f.Engine.PrepareManualSwitch(RelayC, out _) is null &&
                f.Vpn.Switches == 1 && f.Vpn.Restores == 1 && f.Probes == 0, "unverified rollback blocks another manual switch");
        });
    }

    private static void CheckPlanning()
    {
        const int mib = 1024 * 1024;
        for (int cap = 128; cap <= 8192; cap += 101)
        foreach (var speed in new[] { 0d, 400, 950 })
        {
            var plan = Engine.Plan(cap * (long)mib, 10, speed);
            plan.Options.Validate();
            Check((plan.DeepFinalists + 1) * plan.Options.DeepMaximumBytes + plan.Candidates * plan.Options.QuickMaximumBytes <= cap * (long)mib, "whole-round byte budget");
        }
        var now = DateTimeOffset.Now;
        var result = Measurement(200, true);
        var history = new[] { new ResultRow(RelayB, "net", now.Hour, result) };
        var selection = Engine.Select(new[] { Original, RelayB, RelayC }, history, "net", Original.Hostname, 2, now, new());
        Check(selection[0] == RelayB && selection[1] == RelayC, "history and exploration");
        CandidateChecks.CheckSelection(result, now);
        Console.WriteLine("PASS batch planning, diversity and exploration");
    }

    private static void CheckParsers()
    {
        RelayCityChecks.Run();
        const string status = "{\"state\":\"connected\",\"details\":{\"endpoint\":{\"tunnel_interface\":\"Mullvad\",\"quantum_resistant\":true,\"obfuscation\":{}},\"location\":{\"hostname\":\"xa-wst-wg-004\",\"mullvad_exit_ip\":true,\"ipv4\":\"203.0.113.1\"}}}";
        var parsed = MullvadCli.ParseStatus(status);
        Check(parsed.Connected && parsed.QuantumResistant && parsed.Obfuscated && parsed.TunnelInterface == "Mullvad", "status schema");
        Check(MullvadCli.LocationArguments("city wst, xa").SequenceEqual(new[] { "xa", "wst" }), "original location restore arguments");
        const string relays = "Example (xa)\r\n\tTest West (wst) @ 12.0, 10.0\r\n\t\txa-wst-wg-004 (192.0.2.2) - hosted by Example (rented)";
        Check(MullvadCli.ParseRelays(relays).Single().Hostname == parsed.Hostname, "relay parser");
        using var yes = JsonDocument.Parse("{\"mullvad_exit_ip\":true,\"ip\":\"203.0.113.1\"}");
        using var no = JsonDocument.Parse("{\"mullvad_exit_ip\":false,\"ip\":\"203.0.113.1\"}");
        Check(MullvadCli.VerifyExitDocument(yes.RootElement, Original.Hostname, IPAddress.Parse("203.0.113.1")) &&
            !MullvadCli.VerifyExitDocument(no.RootElement, Original.Hostname, IPAddress.Parse("203.0.113.1")), "fail-closed exit parser");
        Console.WriteLine("PASS CLI and exit fixtures");
        var obfuscated = MullvadCli.ParseStatus(status.Replace("\"obfuscation\":{}",
            "\"obfuscation\":{\"Single\":{\"endpoint\":{\"address\":\"203.0.113.1:443\",\"protocol\":\"tcp\"},\"obfuscation_type\":\"Shadowsocks\"}}"));
        var restored = obfuscated with { Hostname = "xa-wst-wg-005" };
        var snapshot = new SwitchSnapshot(obfuscated, "city wst, xa", "policy", false);
        Check(obfuscated.ObfuscationProfile == "Shadowsocks" &&
            JsonSerializer.Deserialize<VpnStatus>(JsonSerializer.Serialize(obfuscated))?.ObfuscationProfile == "Shadowsocks", "exact obfuscation is saved");
        CheckObfuscationPolicy(obfuscated, restored);
        Check(!MullvadCli.CanStartFromOriginal(snapshot, restored, null) &&
            MullvadCli.CanStartFromOriginal(snapshot, restored, (snapshot, restored)) &&
            !MullvadCli.CanStartFromOriginal(snapshot, restored with { ObfuscationProfile = "Lwo" }, (snapshot, restored)),
            "only the verified same-city restoration lets subsequent candidates continue");
        Console.WriteLine("PASS exact persisted obfuscation and verified same-city recovery fixtures");
    }

    private static void CheckObfuscationPolicy(VpnStatus baseline, VpnStatus restored)
    {
        static void Reject(Action action, string message)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException(message);
        }

        var direct = restored with { Obfuscated = false, ObfuscationProfile = null };
        var other = restored with { ObfuscationProfile = "Lwo" };
        Check(MullvadCli.ProtectionProblem(baseline, direct, "auto") is null &&
            MullvadCli.ProtectionProblem(baseline, other, "auto") is null &&
            MullvadCli.ProtectionProblem(direct, restored, "auto") is null,
            "automatic policy accepts both direct and recognized obfuscated tunnels");
        foreach (var (mode, profile) in new[] { ("shadowsocks", "Shadowsocks"), ("quic", "Quic"), ("lwo", "Lwo"), ("udp2tcp", "udp2tcp") })
        {
            Check(MullvadCli.ProtectionProblem(baseline, restored with { ObfuscationProfile = profile }, mode) is null &&
                MullvadCli.ProtectionProblem(baseline, direct, mode) is not null &&
                MullvadCli.ProtectionProblem(baseline, restored with { ObfuscationProfile = null }, mode) is not null &&
                MullvadCli.ProtectionProblem(baseline, profile == "Lwo" ? restored : other, mode) is not null,
                "forced " + mode + " requires its exact active profile");
        }
        Check(MullvadCli.ProtectionProblem(baseline, direct, "off") is null &&
            MullvadCli.ProtectionProblem(baseline, restored, "off") is not null &&
            MullvadCli.ProtectionProblem(baseline, direct with { QuantumResistant = false }, "auto") is not null &&
            MullvadCli.ProtectionProblem(baseline with { Daita = true }, direct, "auto") is not null,
            "disabled obfuscation, quantum resistance and DAITA remain independently verified");
        Console.WriteLine("PASS automatic versus forced obfuscation, quantum resistance and DAITA");

        var fingerprint = new string('A', 64);
        var legacyJson = JsonSerializer.Serialize(new { Original = baseline, Location = "city wst, xa", PolicyFingerprint = fingerprint, LockdownEnabled = false });
        var legacy = JsonSerializer.Deserialize<SwitchSnapshot>(legacyJson)!;
        Check(legacy.AntiCensorshipMode is null && MullvadCli.ResolveAntiCensorshipMode(legacy, fingerprint, "auto") == "auto",
            "matching complete policy fingerprint proves the mode of an old journal");
        var saved = legacy with { AntiCensorshipMode = "shadowsocks" };
        Check(JsonSerializer.Deserialize<SwitchSnapshot>(JsonSerializer.Serialize(saved))?.AntiCensorshipMode == "shadowsocks", "new journal saves the configured mode");
        Reject(() => MullvadCli.ResolveAntiCensorshipMode(legacy, new string('B', 64), "auto"), "a changed fingerprint cannot infer the original mode");
        Reject(() => MullvadCli.ResolveAntiCensorshipMode(saved, fingerprint, "auto"), "conflicting saved mode must stop recovery");
        Reject(() => MullvadCli.ResolveAntiCensorshipMode(legacy, fingerprint, "future-mode"), "unrecognized original mode must stop recovery");
        Check(MullvadCli.ParseAntiCensorshipMode("mode: auto\nshadowsocks port: any") == "auto" &&
            MullvadCli.ParseAntiCensorshipMode("mode: shadowsocks") == "shadowsocks" &&
            MullvadCli.ParseAntiCensorshipMode("mode: wireguard port") == "wireguard-port", "CLI mode names");
        Reject(() => MullvadCli.ParseAntiCensorshipMode("shadowsocks port: any"), "missing mode");
        Reject(() => MullvadCli.ParseAntiCensorshipMode("mode: auto\nmode: off"), "ambiguous mode");
        Reject(() => MullvadCli.ParseAntiCensorshipMode("mode: experimental"), "unknown mode");
        Console.WriteLine("PASS saved and legacy policy evidence, CLI mode parsing and unknown settings");

        VpnStatus ParseEndpoint(string endpoint)
        {
            var json = "{\"state\":\"connected\",\"details\":{\"location\":{\"hostname\":\"xa-wst-wg-005\"},\"endpoint\":" + endpoint + "}}";
            return MullvadCli.ParseStatus(json);
        }
        const string endpoint = "{\"address\":\"203.0.113.1:53\",\"protocol\":\"udp\",\"quantum_resistant\":true,\"obfuscation\":null}";
        var directUdp = ParseEndpoint(endpoint);
        var multiHop = ParseEndpoint(endpoint.Replace("\"obfuscation\":", "\"entry_endpoint\":{\"address\":\"[2001:db8::1]:443\",\"protocol\":\"udp\"},\"obfuscation\":"));
        Check(MullvadCli.ParseWireguardPort("wireguard-port settings: any port") is null &&
            MullvadCli.ParseWireguardPort("wireguard-port settings: port 443") == 443, "WireGuard port selection");
        Reject(() => MullvadCli.ParseWireguardPort("wireguard-port settings: port 99999"), "invalid WireGuard port");
        Check(directUdp.WireguardUdpPort == 53 && multiHop.WireguardUdpPort == 443 &&
            MullvadCli.ProtectionProblem(baseline, directUdp, "wireguard-port") is null &&
            MullvadCli.ProtectionProblem(baseline, multiHop, "wireguard-port", 443) is null &&
            MullvadCli.ProtectionProblem(baseline, directUdp, "wireguard-port", 443) is not null &&
            MullvadCli.ProtectionProblem(baseline, ParseEndpoint(endpoint.Replace("\"udp\"", "\"tcp\"")), "wireguard-port") is not null,
            "direct UDP and multihop verify the configured outer WireGuard port");
        const string mux = "{\"Multiplexer\":{\"direct\":null,\"obfuscators\":[{\"endpoint\":{\"address\":\"203.0.113.2:443\",\"protocol\":\"tcp\"},\"obfuscation_type\":\"Shadowsocks\"}]}}";
        var multiplexed = ParseEndpoint(endpoint.Replace("null", mux));
        Check(MullvadCli.ProtectionProblem(baseline, multiplexed, "auto") is null &&
            MullvadCli.ProtectionProblem(baseline, multiplexed, "shadowsocks") is not null &&
            MullvadCli.ProtectionProblem(baseline, ParseEndpoint(endpoint.Replace(",\"obfuscation\":null", "")), "auto") is not null &&
            MullvadCli.ProtectionProblem(baseline, ParseEndpoint(endpoint.Replace("null", "{\"UnknownMethod\":{}}")), "auto") is not null,
            "recognized multiplexing is an automatic option; missing and unknown telemetry are inconclusive");
        Console.WriteLine("PASS explicit WireGuard port selection, multiplexing and unknown status");
    }

    private static async Task CheckTransportAsync()
    {
        var called = false;
        var transport = new BoundTransport(_ =>
        {
            called = true;
            return Task.FromResult(new VpnStatus("disconnected", null, null, null, null));
        });
        using var client = new HttpClient(transport.Create(Original.Hostname));
        try
        {
            using var reply = await client.GetAsync("https://offline-fixture.invalid/");
            throw new InvalidOperationException("disconnected test unexpectedly proceeded");
        }
        catch (HttpRequestException) when (called) { }
        Console.WriteLine("PASS tunnel transport fails before socket creation without connected VPN");
    }

    private static async Task RunScenarioAsync(string name, Func<Fixture, Task> run)
    {
        using var fixture = new Fixture();
        await fixture.Engine.RefreshAsync();
        await run(fixture);
        Console.WriteLine("PASS " + name);
    }

    private static Relay Make(string name, string provider) =>
        new(name, name[..2], name.Substring(3, 3), provider, true) { CountryCode = name[..2], CityCode = name.Substring(3, 3) };

    private static MeasurementResult Measurement(double rate, bool deep)
    {
        var stats = new SpeedStats(rate, rate, rate * .9, rate * 1.15, .06, 20, 10);
        return new(DateTimeOffset.Now, stats, stats, stats, stats, 0, 2, 128, Array.Empty<string>(),
            new[] { new SourceMeasurement("A", stats, stats, 0, 1, true, deep, 64),
                new SourceMeasurement("B", stats, stats, 0, 1, true, deep, 64) }, deep);
    }

    private static void Check(bool condition, string context) { if (!condition) throw new InvalidOperationException(context); }

    private sealed class Fixture : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "MullvadSpeed-test-" + Guid.NewGuid().ToString("N"));
        public MutationPermit Permit { get; } = new();
        public ConcurrentQueue<string> Trace { get; } = new();
        public FakeVpn Vpn { get; }
        public Engine Engine { get; private set; }
        public double CandidateRate = 160;
        public double SecondCandidateRate = 87;
        public bool Busy, CancelCandidate;
        public TransferRisk Transfers;
        public double AnyMbps;
        public string Network = "net";
        public string? InvalidProbeHost;
        public int Probes;
        public ConcurrentQueue<string> PingHosts { get; } = new();
        public Func<string, PingSample> PingFor = _ => new PingSample(null, 3, 0);
        public bool PingTunnelMismatch;

        public Fixture() { Vpn = new(Permit, Trace); Engine = Create(); }
        private Engine Create() => new(Vpn, Permit, () => new(Network, true, 0, 0, AnyMbps, Busy, 0)
            { Transfers = this.Transfers }, async (host, deep, budget, _, ct) =>
        {
            Probes++;
            Trace.Enqueue($"probe:{host}:{(deep ? "deep" : "quick")}");
            if (CancelCandidate && host != Original.Hostname) Engine.Cancel();
            await Task.Delay(10, ct);
            var reservation = budget.Reserve(128);
            budget.Return(reservation, reservation);
            double rate = host == Original.Hostname ? 100 : host == RelayB.Hostname ? CandidateRate : SecondCandidateRate;
            var result = Measurement(rate, deep);
            return host == InvalidProbeHost ? result with { Sources = result.Sources.Take(1).ToArray() } : result;
        }, Path, TimeSpan.Zero, TimeSpan.Zero, ping: (host, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            PingHosts.Enqueue(host);
            if (host != Vpn.Host || !Vpn.ExitOk) PingTunnelMismatch = true;
            return Task.FromResult(PingFor(host));
        });

        public async Task PreferRelayBAsync()
        {
            var result = Measurement(200, true);
            new Store(Path).Update(s => s with { Results = new[] { new ResultRow(RelayB, "net", result.At.Hour, result) } });
            Restart();
            await Engine.RefreshAsync();
        }

        public void Arm(RunMode mode = RunMode.Manual) => Check(Engine.Configure(new Preferences { Mode = mode, Approval = true }) == "", "simulated explicit approval");
        public void Restart() { Engine.Dispose(); Engine = Create(); }
        public void Dispose() { Engine.Dispose(); Directory.Delete(Path, true); }
    }

    private sealed class FakeVpn : IMullvad
    {
        private readonly MutationPermit _permit;
        private readonly ConcurrentQueue<string> _trace;
        private const string Selector = "city wst, xa";
        private string _choice = Selector;
        public string Host = Original.Hostname;
        public string Version = "2026.5";
        public string ConfiguredMode = "auto";
        private string PolicyFingerprint => new string(ConfiguredMode == "auto" ? 'A' : 'B', 64);
        public int Switches, Restores, Verifications, ReadOnlyChecks;
        public TransferRisk SwitchRisk, RestoreRisk;
        public ConcurrentQueue<TransferRisk> MutationRisks { get; } = new();
        public bool FailSwitch, ExternalChange;
        public bool ExitOk = true;
        public string? UnavailableHost, RecoveryFailure;

        public FakeVpn(MutationPermit permit, ConcurrentQueue<string> trace) { _permit = permit; _trace = trace; }
        public TaskCompletionSource<bool>? SwitchBarrier;
        public IReadOnlyList<Relay> ListedRelays = new[] { Original, RelayB, RelayC };
        public TaskCompletionSource<bool> EnteredSwitch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<Compatibility> DetectAsync(CancellationToken ct) => Task.FromResult(new Compatibility(Version, "fixture", Version == "2026.5", "fixture")
        {
            Cities = ListedRelays.GroupBy(r => (r.CountryCode, r.CityCode)).Select(g =>
                new RelayCity(g.Key.CountryCode, g.Key.CityCode, g.First().Country, g.First().City, 0, 0, g.Count())
                { Relays = g.OrderBy(r => r.Hostname).ToArray() }).ToArray()
        });
        public int StatusReads;
        public Queue<Exception> StatusFailures { get; } = new();
        public Task<VpnStatus> StatusAsync(CancellationToken ct)
        {
            StatusReads++;
            if (StatusFailures.TryDequeue(out var failure)) return Task.FromException<VpnStatus>(failure);
            return Task.FromResult(new VpnStatus("connected", Host, "", "", "WireGuard", "Mullvad")
                { ObfuscationStatusKnown = true });
        }
        public Task<IReadOnlyList<Relay>> RelaysAsync(CancellationToken ct) => Task.FromResult(ListedRelays);
        public async Task<SwitchSnapshot> CaptureAsync(CancellationToken ct) =>
            new(await StatusAsync(ct), Selector, PolicyFingerprint, false) { AntiCensorshipMode = ConfiguredMode };
        public Task<bool> OwnsSelectorAsync(SwitchSnapshot snap, string choice, CancellationToken ct) => Task.FromResult(_choice == choice);
        public void SetExternalHost(string host) => Host = _choice = host;

        public Task SwitchAsync(Relay relay, SwitchSnapshot snapshot, CancellationToken ct)
        {
            Check(_permit.Allowed, "switch requires scoped authorization");
            SwitchRisk = _permit.AcceptedRisk;
            MutationRisks.Enqueue(SwitchRisk);
            if (_choice == relay.Hostname && Host == relay.Hostname)
            {
                Verifications++;
                return Task.CompletedTask;
            }
            Switches++;
            SetExternalHost(relay.Hostname);
            _trace.Enqueue($"switch:{relay.Hostname}");
            if (ExternalChange) SetExternalHost("manual-switch");
            if (FailSwitch) throw new IOException("simulated RPC failure after commit");
            if (relay.Hostname == UnavailableHost) throw new CandidateConnectionException("模拟：候选节点连接超时。");
            EnteredSwitch.TrySetResult(true);
            return SwitchBarrier?.Task.WaitAsync(ct) ?? Task.CompletedTask;
        }

        public Task<VpnStatus> RestoreAsync(SwitchSnapshot snapshot, CancellationToken ct)
        {
            Check(_permit.Allowed, "restore requires scoped authorization");
            RestoreRisk = _permit.AcceptedRisk;
            MutationRisks.Enqueue(RestoreRisk);
            Restores++;
            _trace.Enqueue($"restore:{snapshot.Original.Hostname}");
            _choice = snapshot.Location;
            Host = snapshot.Original.Hostname!;
            if (RecoveryFailure is not null) throw new RecoveryVerificationException(RecoveryFailure);
            _trace.Enqueue($"restored:{Host}");
            return VerifiedStatusAsync(snapshot, ct);
        }

        public Task<bool> VerifyExitAsync(string hostname, CancellationToken ct)
        { Verifications++; return Task.FromResult(ExitOk && Host == hostname); }
        public Task<VpnStatus> VerifyRestoredReadOnlyAsync(SwitchSnapshot snapshot, CancellationToken ct)
        {
            Check(!_permit.Allowed, "read-only verification has no permission to mutate");
            ReadOnlyChecks++;
            if (_choice != snapshot.Location || RecoveryFailure != null || !ExitOk)
                throw new RecoveryVerificationException(RecoveryFailure ?? "模拟出口核验失败。");
            return VerifiedStatusAsync(snapshot, ct);
        }
        private async Task<VpnStatus> VerifiedStatusAsync(SwitchSnapshot snapshot, CancellationToken ct)
        {
            var mode = MullvadCli.ResolveAntiCensorshipMode(snapshot, PolicyFingerprint, ConfiguredMode);
            var status = await StatusAsync(ct);
            if (MullvadCli.ProtectionProblem(snapshot.Original, status, mode) is { } reason)
                throw new RecoveryVerificationException(reason);
            return status;
        }
    }
}
