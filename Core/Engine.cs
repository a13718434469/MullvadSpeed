namespace MullvadSpeed.Core;

internal sealed class ActivityDeferredException : InvalidOperationException
{
    internal ActivityDeferredException(string message) : base(message) { }
}

public sealed partial class Engine : IDisposable
{
    private const long MiB = 1024 * 1024;
    private readonly IMullvad _vpn;
    private readonly MutationPermit _permit;
    private readonly Func<NetworkSample> _sample;
    private readonly Func<string, CancellationToken, Task<PingSample>>? _ping;
    private readonly Func<string, bool, TrafficBudget, ThroughputOptions, CancellationToken, Task<MeasurementResult>> _measure;
    private readonly Store _store;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _poll = new(1, 1);
    private readonly object _gate = new();
    private readonly TimeSpan _quietPeriod;
    private readonly TimeSpan _startupGrace;
    private readonly DateTimeOffset _started = DateTimeOffset.Now;
    private volatile Dashboard _view;
    private volatile NetworkSample _net = new("", false, 0, 0, 0, true, 0);
    private volatile Compatibility _capability = new("", "", false, "正在读取 Mullvad 接口…");
    private volatile VpnStatus _status = new("unknown", null, null, null, null);
    private CancellationTokenSource? _run;
    private DateTimeOffset _checkAt, _quietSince, _contextSince, _retryAfter, _lastStrong, _lowSince, _anomalyAfter;
    private volatile string? _message;
    private volatile string _measuredContext = "";
    private volatile TrafficBudget? _activeBudget;
    // One exclusive operation owns this value. Null means no foreground consent.
    private TransferRisk? _manualRisk;
    private TrafficBudget? _sampledBudget;
    private long _sampledBytes;

    private NetworkSample SampleNetwork()
    {
        var sample = _sample();
        var budget = _activeBudget;
        var used = budget?.UsedBytes ?? 0;
        // Interface counters include our own HTTPS probes. Never mask a recognized
        // process, SSH, remote session or unknown state, even in an overlapping sample.
        var includesProbe = budget != null && (budget.HasOutstandingTransfer ||
            used > (ReferenceEquals(budget, _sampledBudget) ? _sampledBytes : 0));
        _sampledBudget = budget;
        _sampledBytes = used;
        return includesProbe ? sample with { IncludesProbe = true } : sample;
    }

    private bool ActivityAllowed(NetworkSample sample) => _manualRisk is { } accepted
        ? sample.CoveredBy(accepted, probing: _activeBudget != null)
        : !sample.ProtectedActivity;
    private Task? _watch;
    private volatile string? _monitorNotice;
    private string? _lastMonitorFailure;
    private DateTimeOffset _nextRetryNote;
    private volatile bool _bootEvaluationPending = true;
    private volatile bool _checkingRecovery;
    private DateTimeOffset _verifyAfter;
    private int _failedChecks;
    private string? _lastCheckError, _lastDeferral;

    public Engine(IMullvad vpn, MutationPermit permit, Func<NetworkSample> sample,
        Func<string, bool, TrafficBudget, ThroughputOptions, CancellationToken, Task<MeasurementResult>> measure, string dataPath,
        TimeSpan? quietPeriod = null, TimeSpan? startupGrace = null,
        Func<string, CancellationToken, Task<PingSample>>? ping = null)
    {
        _vpn = vpn; _permit = permit; _sample = sample; _measure = measure;
        _ping = ping;
        _store = new(dataPath);
        _quietPeriod = quietPeriod ?? TimeSpan.FromSeconds(12);
        _startupGrace = startupGrace ?? TimeSpan.FromSeconds(45);
        _view = new(new(), "正在连接 Mullvad CLI", "—", "—", 0, 0, null, null, 0, 0, false, false, "",
            Array.Empty<RankRow>(), Array.Empty<HistoryPoint>(), Array.Empty<LogEntry>());
        Publish();
    }

    public Dashboard View => _view;

    public void Start() => _watch ??= Task.Run(ObserveAsync);

    private async Task ObserveAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            do { await RefreshAsync().ConfigureAwait(false); }
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    public async Task RefreshAsync(bool allowAutomatic = true)
    {
        if (!await _poll.WaitAsync(0).ConfigureAwait(false)) return;
        var stage = "检查官方 CLI 兼容性";
        int attempts = 0;
        string? firstTimeout = null;
        try
        {
            var now = DateTimeOffset.Now;
            if (now >= _checkAt)
            {
                _capability = await _vpn.DetectAsync(_stop.Token).ConfigureAwait(false);
                _checkAt = now.AddMinutes(10);
            }
            var previous = _net;
            stage = "读取 Windows 网卡计数和活动连接";
            var current = SampleNetwork();
            _net = current;
            stage = "读取 Mullvad 隧道状态";
            // Only the observer repeats an idempotent status read. Selector changes, exit
            // verification and throughput tests have their own separate failure handling.
            while (true)
            {
                _stop.Token.ThrowIfCancellationRequested();
                attempts++;
                try
                {
                    _status = await _vpn.StatusAsync(_stop.Token).ConfigureAwait(false);
                    break;
                }
                catch (MullvadCommandException ex) when (ex.TimedOut && attempts < 3 && allowAutomatic)
                {
                    firstTimeout ??= ex.Message;
                    MarkMonitorUnconfirmed($"正在重新读取 Mullvad 状态（第 {attempts}/2 次重试）…");
                    await Task.Delay(attempts == 1 ? 400 : 1200, _stop.Token).ConfigureAwait(false);
                }
            }
            _stop.Token.ThrowIfCancellationRequested();
            if (firstTimeout is not null)
            {
                // A delayed CLI response invalidates the network sample taken before it.
                stage = "重试后读取 Windows 网卡计数和活动连接";
                now = DateTimeOffset.Now;
                current = SampleNetwork();
                _net = current;
            }
            lock (_gate)
            {
                if (!string.Equals(previous.Context, current.Context, StringComparison.Ordinal))
                {
                    _contextSince = now;
                    _pendingSwitch = null;
                    _pendingProbe = null;
                    _pendingGlobal = null;
                    _quietSince = default;
                    _lastStrong = _lowSince = default;
                    _run?.Cancel();
                }
                if (current.Available && !current.ProtectedActivity && current.AnyMbps < 2)
                { if (_quietSince == default) _quietSince = now; }
                else _quietSince = default;
                bool blocked = !_checkingRecovery && !ActivityAllowed(current);
                if (!current.Available || blocked) _run?.Cancel();
                if (_run is null)
                {
                    if (current.DownMbps >= 8) { _lastStrong = now; _lowSince = default; }
                    else if (current.DownMbps < 0.25 && current.Established >= 2 && now - _lastStrong < TimeSpan.FromMinutes(15))
                    { if (_lowSince == default) _lowSince = now; }
                    else _lowSince = default;
                }
            }
            if (allowAutomatic && _lastMonitorFailure is not null)
                Log("监控", "Mullvad 状态读取已恢复。");
            else if (allowAutomatic && firstTimeout is not null && now >= _nextRetryNote)
            {
                Log("监控", $"读取 Mullvad 隧道状态时{firstTimeout}，第 {attempts - 1} 次重试成功。");
                _nextRetryNote = now.AddMinutes(10);
            }
            _lastMonitorFailure = _monitorNotice = null;
            Publish();
            if (firstTimeout is not null) return;
            stage = "检查自动优选计划";
            attempts = 0;
            var disk = _store.Read();
            if (!allowAutomatic || _cityBrowserOpen || _pendingGlobal != null ||
                disk.Settings.Mode != RunMode.Automatic || !Approved(disk)) return;
            if (disk.Recovery is not null)
            {
                if (now >= _verifyAfter && now >= _started + _startupGrace && _status.Connected && current.Available)
                    await VerifyPendingReadOnlyAsync(automatic: true).ConfigureAwait(false);
                return;
            }
            if (disk.Settings.PinnedHostname.Length != 0) return;
            var changed = _measuredContext.Length > 0 && current.Context != _measuredContext && now - _contextSince > TimeSpan.FromSeconds(30);
            var anomaly = _lowSince != default && now >= _anomalyAfter && now - _lowSince >= TimeSpan.FromMinutes(3);
            if (changed || anomaly || View.NextRun <= now)
            {
                if (SafeToStart(now))
                {
                    _lastDeferral = null;
                    _retryAfter = now.AddMinutes(10);
                    if (anomaly) _anomalyAfter = now.AddHours(1);
                    _ = RunAsync(automatic: true, anomaly: anomaly && !changed && View.NextRun > now);
                }
                else if (!View.Busy && View.AutomationStatus != _lastDeferral)
                {
                    _lastDeferral = View.AutomationStatus;
                    Log("计划", _lastDeferral);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_stop.IsCancellationRequested) return;
            if (!_capability.CanSwitch) _checkAt = default;
            var detail = MonitorFailureReason(ex);
            var count = attempts > 0 ? $"（共尝试 {attempts} 次）" : "";
            var prior = firstTimeout is not null && firstTimeout != detail ? $"首次{firstTimeout}，最后" : "";
            var failure = $"{stage}失败{count}。{prior}{detail}。";
            // --report can run in another process with an older copy of the settings.
            if (allowAutomatic && _lastMonitorFailure != failure) Log("异常", failure);
            _lastMonitorFailure = failure;
            MarkMonitorUnconfirmed(failure);
        }
        finally { _poll.Release(); }
    }

    private void MarkMonitorUnconfirmed(string notice)
    {
        lock (_gate)
        {
            _monitorNotice = notice;
            _pendingSwitch = null;
            _pendingProbe = null;
            _pendingGlobal = null;
            _status = new("unknown", null, null, null, null);
            _net = _net with { Available = false, ProtectedActivity = true };
            _quietSince = _lastStrong = _lowSince = default;
            PublishLocked();
        }
    }

    private static string MonitorFailureReason(Exception ex) => ex switch
    {
        MullvadCommandException command => command.Message,
        System.ComponentModel.Win32Exception win32 => $"Windows 调用失败（系统错误码 {win32.NativeErrorCode}）",
        UnauthorizedAccessException => "本机访问被拒绝",
        System.Text.Json.JsonException => "Mullvad CLI 返回的 JSON 格式无效",
        InvalidOperationException => "返回状态与预期不符（InvalidOperationException）",
        IOException io => $"本机输入输出失败（HRESULT 0x{io.HResult:X8}）",
        _ => $"本机调用失败（{ex.GetType().Name}）"
    };

    public string Configure(Preferences settings)
    {
        lock (_gate) return SaveSettings(settings);
    }

    private string SaveSettings(Preferences settings)
    {
        if (!ValidPreferences(settings)) return "请检查参数。四项合计 100%，下载或 Ping 至少一项须大于 0。";
        var disk = _store.Read();
        var previous = disk.Settings;
        if (settings.PinnedHostname != previous.PinnedHostname) return "固定节点已变化，请刷新设置。";
        bool disableAuto = previous.Mode == RunMode.Automatic && settings.Mode == RunMode.Manual;
        if (!disableAuto && settings.Mode != RunMode.Monitor && (!settings.Approval || !_capability.CanSwitch))
            return "启用优选需要确认真实节点切换，且 Mullvad 接口须通过兼容性检查。";
        if (_run is not null && settings.Mode != RunMode.Monitor && !disableAuto) return "请在当前任务完成后保存设置。";
        try
        {
            // Moving to manual disarms scheduling even while the version check is pending.
            // Retain only the authorization for the previously approved CLI version.
            var actual = settings with { Approval = disableAuto ? previous.Approval : settings.Mode != RunMode.Monitor && settings.Approval };
            _store.Update(s => s with
            {
                Settings = actual,
                ApprovedVersion = !actual.Approval ? "" : disableAuto ? disk.ApprovedVersion : _capability.Version,
                Logs = previous.Mode == actual.Mode ? s.Logs : s.Logs.Append(
                    new LogEntry(DateTimeOffset.Now, "设置", $"已保存工作模式，重启后使用{actual.Mode.DisplayName()}。")).TakeLast(300).ToArray()
            });
            _pendingSwitch = null;
            _pendingProbe = null;
            _pendingGlobal = null;
            if (actual.Mode == RunMode.Monitor || disableAuto) Cancel();
            _message = actual.Mode == RunMode.Monitor ? "安全监控已开启。" : "优选设置已保存。";
            Publish();
            return "";
        }
        catch (IOException) { return "无法安全保存配置，模式未修改。"; }
        catch (UnauthorizedAccessException) { return "无法写入配置目录，模式未修改。"; }
    }

    internal static bool ValidPreferences(Preferences s) => Enum.IsDefined(s.Mode) &&
        s.IntervalHours is >= 1 and <= 48 && s.ImprovementPercent is >= 5 and <= 200 &&
        s.CooldownMinutes is >= 15 and <= 720 && s.BudgetMiB is >= 128 and <= 8192 && s.MaxCandidates is >= 2 and <= 10 &&
        s.PinnedHostname is { Length: <= 64 } && s.PinnedHostname.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') &&
        s.DownloadWeight is >= 0 and <= 100 && s.StabilityWeight is >= 0 and <= 100 && s.UploadWeight is >= 0 and <= 100 &&
        s.PingWeight is >= 0 and <= 100 && s.DownloadWeight + s.PingWeight > 0 &&
        Math.Abs(s.DownloadWeight + s.StabilityWeight + s.UploadWeight + s.PingWeight - 100) < 0.01;

    public Task<string> RunNowAsync()
    {
        var request = PrepareGlobalProbe(out var reason);
        return request == null ? Task.FromResult(reason) : RunGlobalProbeAsync(request);
    }
    public Task<string> RestorePendingAsync() => RunAsync(automatic: false, anomaly: false, restoreOnly: true);

    public Task<string> VerifyPendingReadOnlyAsync() => VerifyPendingReadOnlyAsync(automatic: false);

    private async Task<string> VerifyPendingReadOnlyAsync(bool automatic)
    {
        Recovery journal;
        CancellationTokenSource check;
        lock (_gate)
        {
            var disk = _store.Read();
            if (_run is not null) return "已有任务在运行。";
            if (disk.Recovery is null) return "当前没有待核验的恢复记录。";
            if (automatic && (_cityBrowserOpen || disk.Settings.Mode != RunMode.Automatic || !Approved(disk))) return "自动优选已暂停。";
            journal = disk.Recovery;
            if (!_capability.CanSwitch || _capability.Version != journal.Version)
                return "当前 Mullvad 版本或设置与恢复核验要求不符。";
            _run = check = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            _checkingRecovery = true;
        }
        check.CancelAfter(TimeSpan.FromSeconds(45));
        _message = "正在通过当前隧道核验原位置、保护和出口…";
        Publish();
        try
        {
            var status = await _vpn.VerifyRestoredReadOnlyAsync(journal.Original, check.Token).ConfigureAwait(false);
            check.Token.ThrowIfCancellationRequested();
            await ConfirmCurrentTunnelAsync(status, check.Token).ConfigureAwait(false);
            check.Token.ThrowIfCancellationRequested();
            var success = $"已通过当前隧道核验原位置、保护和出口 {status.Hostname}，已清除待恢复标记。";
            _store.Update(s => s.Recovery != journal ? throw new InvalidOperationException() : s with
            {
                Recovery = null, Logs = s.Logs.Append(new LogEntry(DateTimeOffset.Now, "恢复", success)).TakeLast(300).ToArray()
            });
            _failedChecks = 0;
            _verifyAfter = default;
            _lastCheckError = null;
            return _message = success;
        }
        catch (Exception ex)
        {
            var reason = ex switch
            {
                RecoveryVerificationException => ex.Message,
                OperationCanceledException => "本次核验已取消或超时。",
                _ => $"只读恢复核验失败（{ex.GetType().Name}）。"
            };
            _failedChecks = Math.Min(4, _failedChecks + 1);
            _verifyAfter = DateTimeOffset.Now.AddMinutes(Math.Min(30, 5 << (_failedChecks - 1)));
            if (!automatic || reason != _lastCheckError) Log("恢复", reason + " 已保留恢复记录。");
            _lastCheckError = reason;
            return _message = reason + " 已保留恢复记录。";
        }
        finally
        {
            lock (_gate) { _checkingRecovery = false; _run = null; check.Dispose(); }
            Publish();
        }
    }

    public void Cancel() { lock (_gate) _run?.Cancel(); }

    private async Task<string> RunAsync(bool automatic, bool anomaly, bool restoreOnly = false,
        ProbeRequest? request = null, bool acceptRisk = false)
    {
        var city = request as CityProbeRequest;
        CancellationTokenSource run;
        DiskState disk;
        var now = DateTimeOffset.Now;
        lock (_gate)
        {
            disk = _store.Read();
            if (_run is not null) return "已有优选任务在运行。";
            if (automatic && _pendingGlobal != null) return "正在等待手动优选确认。";
            if (request != null)
            {
                var reason = ConsumeProbe(request, disk, acceptRisk);
                if (reason.Length > 0) return reason;
            }
            else if (_cityBrowserOpen) return "请先返回全球概览，再开始优选。";
            if (!Approved(disk) || (automatic && disk.Settings.Mode != RunMode.Automatic))
                return "当前模式未授权真实节点切换。";
            if (restoreOnly && disk.Recovery is null) return "当前没有待恢复的任务。";
            if (!restoreOnly && disk.Recovery is not null) return "请先核验上次恢复记录。";
            if (!restoreOnly && disk.Settings.PinnedHostname.Length != 0) return "已固定节点，请先解除固定。";
            // Only scheduled work is throttled, even if a user clicks Run in automatic mode.
            if (automatic && AutoCooldownUntil(disk) > now)
                return $"自动优选冷却至 {AutoCooldownUntil(disk):MM-dd HH:mm}。";
            if (!_status.Connected && disk.Recovery is null) return "请等待 Mullvad 连接正常后再运行。";
            if (request == null && !Quiet(now)) return "正在保护网络活动，稳定空闲后可运行。";
            _manualRisk = request?.Risk;
            _run = run = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            _bootEvaluationPending = false;
        }
        var id = Guid.NewGuid();
        TrafficBudget? budget = null;
        var context = request?.Network ?? _net.Context;
        string Finish(string message) { Log("任务", message); return _message = message; }
        try
        {
            _message = "正在检查兼容性、当前出口和流量预算…";
            Publish();
            var ct = run.Token;
            _capability = await _vpn.DetectAsync(ct).ConfigureAwait(false);
            if (!Approved(disk)) return Finish("当前 Mullvad 版本或保护配置未通过切换检查。");
            if (disk.Recovery is not null)
                return Finish((await RecoverAsync("上次任务的恢复记录").ConfigureAwait(false)).Message);

            var allowed = disk.Settings.BudgetMiB * MiB - WindowBytes(disk, now);
            var minimum = city == null ? 128 * MiB : city.MaximumMiB * MiB;
            if (allowed < minimum)
            {
                _retryAfter = NextBudget(disk, disk.Settings, now, minimum);
                return Finish(city != null ? "本轮城市快测预算不足。" : "流量预算不足以完成一轮可比较的深测，已延后。");
            }
            var original = await _vpn.CaptureAsync(ct).ConfigureAwait(false);
            if (request != null && (!MullvadCli.SameTunnel(request.Source, original.Original) || !original.Original.Connected ||
                context != _net.Context || request.Version != _capability.Version))
                return Finish("原连接或版本已变化，请重新确认。");
            if (original.Original.Hostname is not { Length: > 0 } host || !await _vpn.VerifyExitAsync(host, ct).ConfigureAwait(false))
                return Finish("当前出口核验失败。测速和切换已暂停。");
            var relays = await _vpn.RelaysAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (request != null && (context != _net.Context || !ActivityAllowed(_net) || !Approved(_store.Read()) ||
                _monitorNotice != null || !_status.Connected || !MullvadCli.SameTunnel(request.Source, _status)))
                return Finish("网络活动、授权或连接已变化，请重新确认本轮风险。");
            if (city != null)
            {
                _store.Update(s => s with { Traffic = s.Traffic.Append(new Spend(now, minimum, id)).ToArray() });
                budget = _activeBudget = new(minimum);
                return Finish(await MeasureCityAsync(city, original, relays, budget, ct).ConfigureAwait(false));
            }
            var baseline = relays.FirstOrDefault(x => x.Hostname == host);
            if (baseline is null) return Finish("当前节点缺少可验证的官方节点资料。");
            var observed = disk.Results.Where(r => r.Context == context && r.Relay.Hostname == host && r.Result.MinimalSucceeded)
                .Select(r => r.Result.Download.MeanMbps).TakeLast(5).DefaultIfEmpty(0).Max();
            var (options, deepCount, candidateBudget) = Plan(allowed, disk.Settings.MaxCandidates, observed);
            var candidates = Select(relays, disk.Results, context, host, candidateBudget, now, Weights(disk.Settings), disk.CandidateRetries);
            if (candidates.Count == 0) return Finish("当前约束下没有其他可用候选节点。");
            var reservation = (deepCount + 1) * options.DeepMaximumBytes + candidates.Count * options.QuickMaximumBytes;
            // Reserve before the first probe, so an unclean shutdown cannot reset the rolling budget.
            _store.Update(s => s with { Traffic = s.Traffic.Append(new Spend(now, reservation, id)).ToArray() });
            budget = _activeBudget = new(reservation);
            _message = "正在深测当前节点 " + host;
            Publish();
            var baseResult = await PerformAsync(baseline, true, budget, options, context, ct).ConfigureAwait(false);
            if (!baseResult.SuitableForSwitch) return Finish("当前节点的数据不足以作为公平的深测基线。");
            if (disk.Settings.PingWeight > 0 && !MeasurementScoring.HasPing(baseResult.Ping))
                return Finish("当前出口没有足够的 Ping 回应，已停止优选。可将 Ping 权重设为 0 后重试。");
            if (anomaly)
            {
                var recent = disk.Results.LastOrDefault(r => r.Context == context && r.Relay.Hostname == host &&
                    r.Result.SuitableForSwitch && now - r.Result.At < TimeSpan.FromDays(10));
                if (recent is null || MeasurementScoring.Score(baseResult, Weights(disk.Settings)) >=
                    MeasurementScoring.Score(recent.Result, Weights(disk.Settings)) * 0.75)
                    return Finish("基线复测未证实速度持续异常。");
            }

            _store.Update(s => s with { Recovery = new(original, original.Location, original.Location, _capability.Version) });
            var quick = new List<(Relay Relay, double Score)>();
            foreach (var candidate in candidates)
            {
                var attempt = await TryCandidateAsync(candidate, context, ct).ConfigureAwait(false);
                if (attempt.Stop is not null) return Finish(attempt.Stop);
                if (!attempt.Connected) continue;
                var test = await PerformAsync(candidate, false, budget, options, context, ct).ConfigureAwait(false);
                var score = MeasurementScoring.Score(test, Weights(disk.Settings));
                if (test.MinimalSucceeded && score > 0) quick.Add((candidate, score));
            }

            var finalists = new List<(Relay Relay, double Improvement)>();
            var measured = 0;
            var threshold = disk.Settings.ImprovementPercent / 100.0;
            foreach (var (candidate, _) in quick.OrderByDescending(x => x.Score))
            {
                if (measured == deepCount) break;
                var attempt = await TryCandidateAsync(candidate, context, ct).ConfigureAwait(false);
                if (attempt.Stop is not null) return Finish(attempt.Stop);
                if (!attempt.Connected) continue;
                measured++;
                var test = await PerformAsync(candidate, true, budget, options, context, ct).ConfigureAwait(false);
                var comparison = MeasurementScoring.Compare(baseResult, test, Weights(disk.Settings));
                if (comparison is not null && comparison.Improvement >= threshold)
                    finalists.Add((candidate, comparison.Improvement));
            }
            foreach (var (winner, improvement) in finalists.OrderByDescending(x => x.Improvement))
            {
                var attempt = await TryCandidateAsync(winner, context, ct).ConfigureAwait(false);
                if (attempt.Stop is not null) return Finish(attempt.Stop);
                if (!attempt.Connected) continue;
                ct.ThrowIfCancellationRequested();
                _store.Update(s => s with { Recovery = null, LastSwitch = DateTimeOffset.Now });
                Log("切换", $"{host} → {winner.Hostname}，同源深测综合得分提升 {improvement:P0}。");
                return Finish($"已验证出口 {winner.Hostname}，综合得分提升 {improvement:P0}。");
            }
            var reason = finalists.Count == 0 ? "没有可用候选节点达到提升阈值" : "符合阈值的节点均未通过最后连接核验";
            return Finish((await RecoverAsync(reason).ConfigureAwait(false)).Message);
        }
        catch (OperationCanceledException)
        { return Finish((await RecoverAsync("任务已取消").ConfigureAwait(false)).Message); }
        catch (ActivityDeferredException ex)
        { return Finish((await RecoverAsync("节点切换已延后。" + ex.Message).ConfigureAwait(false)).Message); }
        catch (Exception ex)
        {
            Log("异常", "优选停止（" + ex.GetType().Name + "）。");
            return Finish((await RecoverAsync("任务异常停止").ConfigureAwait(false)).Message);
        }
        finally
        {
            try
            {
                if (budget is not null)
                {
                    _measuredContext = context;
                    StoredCityProbe? completed = null;
                    if (city is not null && _cityRound is { Progress.Running: true } round)
                    {
                        completed = round with { Progress = round.Progress with { Running = false } };
                        _cityRound = completed;
                    }
                    _store.Update(s => s with
                    {
                        CityRounds = completed is null ? s.CityRounds : s.CityRounds.Where(p =>
                            p.Context != completed.Context || p.Progress.CountryCode != completed.Progress.CountryCode ||
                            p.Progress.CityCode != completed.Progress.CityCode).Append(completed).TakeLast(80).ToArray(),
                        LastRun = DateTimeOffset.Now,
                        PriorBytes = s.PriorBytes + s.Traffic.Where(t => t.At <= now.AddHours(-6)).Sum(t => t.Bytes),
                        Traffic = s.Traffic.Where(t => t.At > now.AddHours(-6))
                            .Select(t => t.Id == id ? t with { Bytes = budget.UsedBytes } : t).ToArray()
                    });
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { _message = "测速已结束，数据保存失败。流量预留记录将保留。"; }
            _activeBudget = null;
            lock (_gate) { _manualRisk = null; _run = null; run.Dispose(); }
            Publish();
        }
    }

    private async Task<MeasurementResult> PerformAsync(Relay relay, bool deep, TrafficBudget budget, ThroughputOptions options,
        string context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ActivityAllowed(_net) || _net.Context != context) throw new OperationCanceledException();
        _message = (deep ? "持续测速 " : "快速测速 ") + relay.Hostname;
        Publish();
        var result = await _measure(relay.Hostname, deep, budget, options, ct).ConfigureAwait(false);
        if (_store.Read().Settings.PingWeight > 0 && result.MinimalSucceeded)
        {
            ct.ThrowIfCancellationRequested();
            if (!ActivityAllowed(_net) || _net.Context != context) throw new OperationCanceledException();
            _message = $"通过当前隧道测量 Ping · {relay.Hostname}";
            Publish();
            var sample = _ping == null ? null : await _ping(relay.Hostname, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            result = result with { Ping = sample };
            if (!MeasurementScoring.HasPing(sample)) Log("测速", $"{relay.Hostname} 的 Ping 缺测，不参与本轮加权优选。");
        }
        _store.Update(s => s with { Results = s.Results.Append(new ResultRow(relay, context, DateTimeOffset.Now.Hour, result))
            .Where(r => r.Result.At >= DateTimeOffset.Now.AddDays(-120)).TakeLast(1200).ToArray() });
        if (!result.MinimalSucceeded) Log("异常", relay.Hostname + " 的测速未取得两个可靠来源。");
        if (result.Notes.Length > 0) Log("测速", relay.Hostname + " · " + string.Join("；", result.Notes.Take(5)));
        return result;
    }

    private async Task<(bool Connected, string? Stop)> TryCandidateAsync(Relay relay, string context, CancellationToken ct)
    {
        try
        {
            await MoveAsync(relay, context, ct).ConfigureAwait(false);
            return (true, null);
        }
        catch (CandidateConnectionException ex) when (!ct.IsCancellationRequested)
        {
            var now = DateTimeOffset.Now;
            var retry = new CandidateRetry(context, relay.Hostname, now.AddHours(6));
            _store.Update(s => s with
            {
                CandidateRetries = s.CandidateRetries.Where(entry => entry.RetryAt > now &&
                    (entry.Context != context || entry.Hostname != relay.Hostname)).Append(retry).TakeLast(256).ToArray()
            });
            Log("异常", $"候选 {relay.Hostname} 未通过连接核验。{ex.Message} 当前网络将在 {retry.RetryAt:MM-dd HH:mm} 后重试此节点。");
            var recovery = await RecoverAsync($"候选 {relay.Hostname} 连接失败", continueRound: true).ConfigureAwait(false);
            if (!recovery.Verified) return (false, recovery.Message);
            Log("跳过", $"已跳过候选 {relay.Hostname}。原位置、保护状态和出口已核验。");
            return (false, null);
        }
    }

    private async Task MoveAsync(Relay relay, string context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var disk = _store.Read();
        var journal = disk.Recovery ?? throw new InvalidOperationException();
        if (!Approved(disk) || context != _net.Context || !ActivityAllowed(_net)) throw new OperationCanceledException();
        if (!await _vpn.OwnsSelectorAsync(journal.Original, journal.Pending, ct).ConfigureAwait(false))
            throw new InvalidOperationException("Mullvad 已被外部修改。");
        var already = (await _vpn.StatusAsync(ct).ConfigureAwait(false)).Hostname == relay.Hostname;
        if (already && journal.Pending == relay.Hostname)
        {
            await _permit.ExecuteAsync(() => _vpn.SwitchAsync(relay, journal.Original, ct),
                _manualRisk ?? TransferRisk.None).ConfigureAwait(false);
            return;
        }

        var deadline = DateTimeOffset.Now.AddSeconds(28);
        while (!_manualRisk.HasValue && !Quiet(DateTimeOffset.Now))
        {
            if (_net.ProtectedActivity || _net.Context != context || DateTimeOffset.Now >= deadline) throw new OperationCanceledException();
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        if (!await _vpn.OwnsSelectorAsync(journal.Original, journal.Pending, ct).ConfigureAwait(false) ||
            !Approved(_store.Read()) || !ActivityAllowed(_net) || _net.Context != context) throw new OperationCanceledException();
        ct.ThrowIfCancellationRequested();
        _store.Update(s => s with { Recovery = journal with { Previous = journal.Pending, Pending = relay.Hostname } });
        _message = "正在连接并验证 " + relay.Hostname;
        Publish();
        await _permit.ExecuteAsync(() => _vpn.SwitchAsync(relay, journal.Original, ct),
            _manualRisk ?? TransferRisk.None).ConfigureAwait(false);
    }

    private async Task<(bool Verified, string Message)> RecoverAsync(string reason, bool continueRound = false)
    {
        var journal = _store.Read().Recovery;
        if (journal is null) return (!continueRound, reason + "。");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct = timeout.Token;
            if (_capability.Version != journal.Version)
                return (false, reason + "。Mullvad 版本已变化，已保留恢复记录。");
            bool protect = !ActivityAllowed(_net);
            if (protect && (await _vpn.StatusAsync(ct).ConfigureAwait(false)).Connected)
            {
                Log("恢复", "检测到受保护的网络活动，已保留恢复记录。");
                return (false, reason + "。当前出口仍连接，恢复已延后以保护网络活动。");
            }
            if (!await _vpn.OwnsSelectorAsync(journal.Original, journal.Pending, ct).ConfigureAwait(false) &&
                !await _vpn.OwnsSelectorAsync(journal.Original, journal.Previous, ct).ConfigureAwait(false) &&
                !await _vpn.OwnsSelectorAsync(journal.Original, journal.Original.Location, ct).ConfigureAwait(false))
            {
                Log("异常", "Mullvad 节点选择器或保护配置已改变，暂停恢复并保留记录。");
                return (false, reason + "。检测到外部设置变化，已保留恢复记录。");
            }
            var status = await _permit.ExecuteAsync(() => _vpn.RestoreAsync(journal.Original, ct),
                _manualRisk ?? TransferRisk.None).ConfigureAwait(false);
            await ConfirmCurrentTunnelAsync(status, ct).ConfigureAwait(false);
            _status = status;
            var location = journal.Original.Location;
            _store.Update(s => s with { Recovery = continueRound ? journal with { Previous = location, Pending = location } : null, LastSwitch =
                journal.Pending == journal.Original.Location ? s.LastSwitch : DateTimeOffset.Now });
            var message = reason + "。已核验原位置约束、隧道保护和出口 " + (status.Hostname ?? "未知") + "。";
            Log("恢复", message);
            return (true, message);
        }
        catch (Exception ex)
        {
            var detail = ex is RecoveryVerificationException ? ex.Message : "恢复核验失败（" + ex.GetType().Name + "）。";
            var problem = detail.TrimEnd('。', '.') + "。已保留恢复记录，已暂停自动优选。";
            Log("异常", problem);
            return (false, reason + "。" + problem);
        }
    }

    private async Task ConfirmCurrentTunnelAsync(VpnStatus verified, CancellationToken ct)
    {
        // The CLI already checked this negotiated tunnel against the verified policy and bound exit.
        var latest = await _vpn.StatusAsync(ct).ConfigureAwait(false);
        if (!verified.Connected || string.IsNullOrWhiteSpace(verified.Hostname) || !latest.Connected ||
            !MullvadCli.SameTunnel(verified, latest))
            throw new RecoveryVerificationException("读取核验结果时，Mullvad 连接或实际防护发生变化。");
    }

    private bool Approved(DiskState s) => s.Settings.Mode != RunMode.Monitor && s.Settings.Approval && _capability.CanSwitch &&
        s.ApprovedVersion == _capability.Version;

    private bool Quiet(DateTimeOffset now)
    {
        lock (_gate) return _net.Available && !_net.ProtectedActivity && _net.AnyMbps < 2 &&
            _quietSince != default && now - _quietSince >= _quietPeriod;
    }

    private bool SafeToStart(DateTimeOffset now)
    {
        var disk = _store.Read();
        return disk.Settings.PinnedHostname.Length == 0 && disk.Recovery is null && _status.Connected && Approved(disk) &&
            now >= _started + _startupGrace && now >= _retryAfter && now >= AutoCooldownUntil(disk) &&
            Quiet(now) && !View.Busy;
    }

    private string AutomationStatus(DiskState disk, DateTimeOffset now, DateTimeOffset? next)
    {
        if (disk.Settings.PinnedHostname.Length != 0 && disk.Recovery == null && _run == null)
            return $"已固定 {disk.Settings.PinnedHostname}，优选暂停。";
        if (disk.Settings.Mode == RunMode.Monitor)
            return disk.Recovery is null ? "安全监控中。自动优选已关闭。" : "安全监控中。可点击只读核验恢复记录。";
        if (!_capability.CanSwitch) return _capability.Message;
        if (!Approved(disk)) return "切换授权已失效。请在设置中确认当前 Mullvad 版本。";
        if (_run is not null) return _checkingRecovery ? "正在通过当前隧道只读核验恢复记录。" : "正在执行当前任务。";
        if (_cityBrowserOpen && disk.Settings.Mode == RunMode.Automatic) return "正在浏览城市，自动优选暂缓。";
        if (disk.Settings.Mode == RunMode.Manual)
            return disk.Recovery is null ? "手动模式，等待点击优选。" : "手动模式，等待核验恢复记录。";
        if (_monitorNotice is not null || !_status.Connected) return "等待 Mullvad 报告已连接。";
        if (disk.Recovery is not null && disk.Recovery.Version != _capability.Version)
            return "恢复记录对应其他 Mullvad 版本，自动优选已暂停。";
        if (disk.Recovery is not null && now < _verifyAfter)
            return $"上次恢复待核验。{_verifyAfter:HH:mm} 后可自动重试，亦可手动核验。";
        if (now < _started + _startupGrace) return "正在等待启动后的连接稳定。";
        if (disk.Recovery is null && now < AutoCooldownUntil(disk)) return $"自动优选冷却至 {AutoCooldownUntil(disk):MM-dd HH:mm}。";
        if (!_net.Available) return "等待可用的本地网络。";
        if (disk.Recovery is not null) return "自动优选等待核验。将先通过当前隧道核对恢复记录。";
        if (_net.ProtectedActivity) return _net.ActivityReason ?? "检测到受保护的活动，或无法确认网络空闲。";
        if (_net.AnyMbps >= 2) return "流量达到 2 Mbps，等待传输结束。";
        if (!Quiet(now)) return "正在确认网络持续空闲。";
        if (next > now) return $"下次计划评估 {next:MM-dd HH:mm}。";
        return "已到评估时间，等待开始。";
    }

    private void Publish()
    {
        lock (_gate) PublishLocked();
    }

    private void PublishLocked()
    {
        var disk = _store.Read();
        var budget = _activeBudget;
        var now = DateTimeOffset.Now;
        var relevant = disk.Results.Where(r => r.Context == _net.Context && r.Result.MinimalSucceeded).ToArray();
        var weights = Weights(disk.Settings);
        var rows = relevant.Where(r => r.Result.SuitableForSwitch).GroupBy(r => r.Relay.Hostname).Select(g => g.Last())
            .Select(r => new RankRow(r.Relay.Hostname, r.Relay.Provider, MeasurementScoring.Score(r.Result, weights),
                r.Result.Download.MeanMbps, r.Result.Download.P10Mbps, r.Result.Upload?.MeanMbps ?? 0, r.Result.At, r.Result.Ping))
            .OrderByDescending(r => r.Score).ToArray();
        var points = disk.Results.Where(r => r.Result.IsDeep && r.Result.MinimalSucceeded)
            .Select(r => new HistoryPoint(r.Relay.Hostname, r.Result.At, r.Result.Download.MeanMbps,
                r.Result.Download.P10Mbps, r.Result.Upload?.MeanMbps ?? 0)).ToArray();
        DateTimeOffset? next = null;
        if (_monitorNotice is null && disk.Settings.Mode == RunMode.Automatic && disk.Recovery is null &&
            disk.Settings.PinnedHostname.Length == 0 && Approved(disk))
            next = new[] { _bootEvaluationPending ? _started : (disk.LastRun ?? _started).AddHours(disk.LastRun.HasValue ? disk.Settings.IntervalHours : 0),
                AutoCooldownUntil(disk), _retryAfter, _started + _startupGrace }.Max();
        var message = _monitorNotice ?? _message ??
            (disk.Recovery is not null && _run is null ? "上次任务的恢复记录尚待核验，已暂停自动优选。" : null) ?? (_status.Connected
                ? (disk.Settings.Mode == RunMode.Monitor ? "安全监控已启用。" : _capability.Message)
                : _status.State == "unknown" ? "正在读取 Mullvad 状态…" : "正在等待 Mullvad 建立连接。");
        if (_monitorNotice is null && disk.Settings.Mode != RunMode.Monitor && !Approved(disk) && _run is null) message = _capability.Message;
        var recorded = WindowBytes(disk, now);
        var total = disk.PriorBytes + disk.Traffic.Sum(t => t.Bytes);
        if (budget is not null && disk.Traffic.LastOrDefault() is { } active)
        { recorded = Math.Max(0, recorded - active.Bytes + budget.UsedBytes); total = Math.Max(0, total - active.Bytes + budget.UsedBytes); }
        _view = new(disk.Settings with { Approval = Approved(disk) }, StateName(_status.State), _status.Hostname ?? "—", _capability.Version,
            _net.DownMbps, _net.UpMbps, disk.LastRun, next, total, recorded, _run is not null, _capability.CanSwitch,
            message, rows, points, disk.Logs.Reverse().ToArray())
            { RecoveryPending = disk.Recovery is not null, AutomationStatus = AutomationStatus(disk, now, next),
                Cities = _capability.Cities,
                CityProbe = _cityRound is { } probe && probe.Context == _net.Context ? probe.Progress :
                    disk.CityRounds.LastOrDefault(p => p.Context == _net.Context)?.Progress };
    }

    private static string StateName(string state) => state.ToLowerInvariant() switch
    {
        "connected" => "已连接", "connecting" => "正在连接", "disconnecting" => "正在断开",
        "disconnected" => "未连接", "error" => "连接受阻", _ => "状态未确认"
    };

    private void Log(string kind, string message)
    {
        try { _store.Log(kind, message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static DateTimeOffset AutoCooldownUntil(DiskState d) => d.LastSwitch?.AddMinutes(d.Settings.CooldownMinutes) ?? DateTimeOffset.MinValue;
    private static long WindowBytes(DiskState d, DateTimeOffset now) => d.Traffic.Where(t => t.At > now.AddHours(-6)).Sum(t => t.Bytes);
    private static DateTimeOffset NextBudget(DiskState d, Preferences settings, DateTimeOffset now, long minimum) =>
        d.Traffic.OrderBy(t => t.At).Select(t => t.At.AddHours(6)).FirstOrDefault(t =>
            t > now && settings.BudgetMiB * MiB - WindowBytes(d, t) >= minimum, now.AddHours(settings.IntervalHours));
    private static ScoreWeights Weights(Preferences s) => new(s.DownloadWeight, s.StabilityWeight, s.UploadWeight, s.PingWeight);

    internal static (ThroughputOptions Options, int DeepFinalists, int Candidates) Plan(long bytes, int candidates, double observedMbps)
    {
        var available = (int)(bytes / MiB);
        var quick = Math.Clamp(available / 48, 4, 12);
        candidates = Math.Clamp(candidates, 2, Math.Max(2, available / (quick * 10)));
        var finalists = available >= 1024 && observedMbps < 420 ? 2 : 1;
        var perNode = (available - 2 * quick * candidates) / (finalists + 1);
        var upload = Math.Clamp(perNode / 20, 2, 24);
        var twoModesPerSource = (perNode - upload) / 2;
        var single = Math.Min(512, twoModesPerSource * 2 / 5);
        var parallel = Math.Min(768, twoModesPerSource - single);
        return (new ThroughputOptions(quick, single, parallel, upload), finalists, candidates);
    }

    internal static IReadOnlyList<Relay> Select(IReadOnlyList<Relay> relays, IReadOnlyList<ResultRow> results,
        string context, string current, int limit, DateTimeOffset now, ScoreWeights weights, IReadOnlyList<CandidateRetry>? retries = null)
    {
        var picked = new List<Relay>();
        var deferred = (retries ?? Array.Empty<CandidateRetry>()).Where(r => r.Context == context && r.RetryAt > now)
            .Select(r => r.Hostname).ToHashSet();
        var pool = relays.Where(r => r.Hostname != current && !deferred.Contains(r.Hostname))
            .GroupBy(r => r.Hostname).Select(g => g.First()).ToList();
        var relevant = results.Where(r => r.Context == context && now - r.Result.At < TimeSpan.FromDays(45)).ToArray();
        var history = relevant.GroupBy(r => r.Relay.Hostname).ToDictionary(g => g.Key, g => g.Last());
        var succeeded = relevant.Where(r => r.Result.MinimalSucceeded).ToArray();
        var proven = succeeded.Select(r => r.Relay).Concat(relays.Where(r => r.Hostname == current)).ToArray();
        var cities = proven.Select(r => (r.CountryCode, r.CityCode)).ToHashSet();
        var countries = proven.Select(r => r.CountryCode).ToHashSet();
        var providers = succeeded.GroupBy(r => r.Relay.Provider)
            .ToDictionary(g => g.Key, g => g.Average(r => MeasurementScoring.Score(r.Result, weights)));
        double Prior(Relay r)
        {
            if (!history.TryGetValue(r.Hostname, out var h)) return providers.TryGetValue(r.Provider, out var p) ? p * 0.08 : 0;
            var hour = Math.Abs(now.Hour - h.Hour);
            return MeasurementScoring.Score(h.Result, weights) / (1 + Math.Max(0, (now - h.Result.At).TotalDays) / 7) *
                (Math.Min(hour, 24 - hour) <= 3 ? 1 : 0.8);
        }

        int Region(Relay r) => r.CityCode.Length > 0 && cities.Contains((r.CountryCode, r.CityCode)) ? 2 :
            r.CountryCode.Length > 0 && countries.Contains(r.CountryCode) ? 1 : 0;

        // Start with measured relays or a city that already works. Keep one slot for exploration.
        while (picked.Count < limit && pool.Count > 0)
        {
            var exploratory = limit > 1 && picked.Count == limit - 1 && pool.Any(r => !history.ContainsKey(r.Hostname));
            var options = exploratory ? pool.Where(r => !history.ContainsKey(r.Hostname)) : pool;
            var chosen = options.OrderByDescending(r => !exploratory && picked.Count == 0 &&
                        history.TryGetValue(r.Hostname, out var last) && last.Result.MinimalSucceeded)
                .ThenByDescending(r => exploratory ? -Region(r) : picked.Count == 0 ? Region(r) : 0)
                .ThenBy(r => picked.Count(x => x.CountryCode == r.CountryCode) * 3 +
                    picked.Count(x => x.CityCode == r.CityCode) * 2 + picked.Count(x => x.Provider == r.Provider) * 3)
                .ThenByDescending(Prior).ThenBy(_ => Random.Shared.Next()).First();
            picked.Add(chosen);
            pool.Remove(chosen);
        }
        return picked;
    }

    public void Dispose() { _stop.Cancel(); Cancel(); }
}
