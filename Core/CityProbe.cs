namespace MullvadSpeed.Core;

public sealed record CityProbeRow(string Hostname, double? Mbps, string Status, PingSample? Ping = null, double? WeightedScore = null);
public sealed record CityProbeProgress(string CountryCode, string CityCode, DateTimeOffset At, int Total,
    bool Running, IReadOnlyList<CityProbeRow> Rows, double PingWeight = 0);
internal sealed record StoredCityProbe(string Context, CityProbeProgress Progress);

public sealed class CityProbeRequest : ProbeRequest
{
    internal CityProbeRequest(RelayCity city, Relay[] targets, VpnStatus source, NetworkSample sample, string version, int size)
        : base(source, sample, version, RunMode.Manual)
    {
        City = city;
        Targets = targets;
        Options = new(QuickMiBPerSource: size);
    }
    public RelayCity City { get; }
    public int Count => Targets.Length;
    public long MaximumMiB => Count * Options.QuickMaximumBytes / ThroughputOptions.MiB;
    internal Relay[] Targets { get; }
    internal ThroughputOptions Options { get; }
}

public sealed partial class Engine
{
    private CityProbeRequest? _pendingProbe;
    private volatile StoredCityProbe? _cityRound;

    public CityProbeProgress? GetCityProbe(RelayCity city)
    {
        var network = _net.Context;
        bool Matches(StoredCityProbe p) => p.Context == network &&
            p.Progress.CountryCode == city.CountryCode && p.Progress.CityCode == city.CityCode;
        if (_cityRound is { } active && Matches(active)) return active.Progress;
        return _store.Read().CityRounds.LastOrDefault(Matches)?.Progress;
    }

    public CityProbeRequest? PrepareCityProbe(RelayCity city, out string reason)
    {
        lock (_gate)
        {
            _pendingSwitch = null;
            _pendingProbe = null;
            var disk = _store.Read();
            var now = DateTimeOffset.Now;
            reason = ValidateCity(city, disk);
            if (reason.Length != 0) return null;
            var sample = _net;
            var network = sample.Context;
            var available = (disk.Settings.BudgetMiB * MiB - WindowBytes(disk, now)) / MiB;
            var held = disk.CandidateRetries.Where(x => x.Context == network && x.RetryAt > now)
                .Select(x => x.Hostname).ToHashSet();
            var recent = disk.Results.Where(x => x.Context == network && x.Result.MinimalSucceeded)
                .GroupBy(x => x.Relay.Hostname).ToDictionary(g => g.Key, g => g.Max(x => x.Result.At));
            var targets = city.Relays.Where(r => r.Hostname == _status.Hostname || !held.Contains(r.Hostname))
                .OrderByDescending(r => r.Hostname == _status.Hostname)
                .ThenBy(r => recent.GetValueOrDefault(r.Hostname)).ThenBy(r => r.Hostname, StringComparer.Ordinal)
                .Take((int)Math.Max(0, available / 8)).ToArray();
            if (targets.Length == 0)
            {
                reason = available < 8 ? "流量预算不足。双源快测至少需要 8 MiB。" : "此城市的候选节点均在连接失败后的等待期。";
                return null;
            }
            var size = (int)Math.Min(12, available / (2 * targets.Length));
            return _pendingProbe = new(city, targets, _status, sample, _capability.Version, size);
        }
    }

    private string ValidateCity(RelayCity city, DiskState disk)
    {
        if (!_cityBrowserOpen || _stop.IsCancellationRequested) return "请重新打开城市列表。";
        if (_run != null || disk.Recovery != null) return "请先完成当前任务或核验恢复记录。";
        if (disk.Settings.Mode != RunMode.Manual || !Approved(disk)) return "请先启用并授权手动优选。";
        if (disk.Settings.PinnedHostname.Length != 0) return "请先解除节点固定。";
        if (_monitorNotice != null || !_status.Connected || string.IsNullOrEmpty(_status.Hostname)) return "请等待隧道状态稳定。";
        if (!_net.CanConfirm) return _net.ActivityReason ?? "网络不可用或存在无法确认的受保护活动。";
        var current = _capability.Cities.FirstOrDefault(c => c.CountryCode == city.CountryCode && c.CityCode == city.CityCode);
        if (current == null || current.Relays.Count == 0 || !current.Relays.SequenceEqual(city.Relays) ||
            current.Relays.Any(r => r.CountryCode != city.CountryCode || r.CityCode != city.CityCode))
            return "城市清单已更新，请重新选择。";
        return "";
    }

    public void CancelCityProbe(CityProbeRequest request)
    {
        lock (_gate) if (ReferenceEquals(request, _pendingProbe)) _pendingProbe = null;
    }

    public Task<string> RunCityProbeAsync(CityProbeRequest request, bool acceptRisk = false) =>
        RunAsync(false, false, request: request ?? throw new ArgumentNullException(nameof(request)), acceptRisk: acceptRisk);

    private async Task<string> MeasureCityAsync(CityProbeRequest request, SwitchSnapshot original,
        IReadOnlyList<Relay> live, TrafficBudget budget, CancellationToken ct)
    {
        var city = request.City;
        var weights = Weights(_store.Read().Settings);
        var rows = new List<CityProbeRow>();
        var started = DateTimeOffset.Now;
        void Progress()
        {
            _cityRound = new(request.Network, new(city.CountryCode, city.CityCode, started, request.Count, true,
                rows.OrderByDescending(r => weights.Ping > 0 ? r.WeightedScore : r.Mbps)
                    .ThenBy(r => r.Hostname, StringComparer.Ordinal).ToArray(), weights.Ping));
            Publish();
        }
        Progress();
        foreach (var relay in request.Targets)
        {
            ct.ThrowIfCancellationRequested();
            if (_net.Context != request.Network || !ActivityAllowed(_net) || _monitorNotice != null ||
                !Approved(_store.Read()) || _capability.Version != request.Version)
                throw new OperationCanceledException();
            if (!live.Contains(relay) || relay.CountryCode != city.CountryCode || relay.CityCode != city.CityCode ||
                !_capability.Cities.Any(c => c.CountryCode == city.CountryCode && c.CityCode == city.CityCode &&
                    c.Relays.Contains(relay)))
            {
                rows.Add(new(relay.Hostname, null, "已下线"));
                Progress();
                continue;
            }
            // The original relay, if local, is always first. No selector write is needed to measure it.
            if (relay.Hostname != request.SourceNode)
            {
                if (_store.Read().Recovery == null)
                    _store.Update(s => s with { Recovery = new(original, original.Location, original.Location, request.Version) });
                var attempt = await TryCandidateAsync(relay, request.Network, ct).ConfigureAwait(false);
                if (!attempt.Connected)
                {
                    rows.Add(new(relay.Hostname, null, "连接失败"));
                    Progress();
                    if (attempt.Stop != null) return attempt.Stop;
                    continue;
                }
            }
            ct.ThrowIfCancellationRequested();
            var sample = await PerformAsync(relay, false, budget, request.Options, request.Network, ct).ConfigureAwait(false);
            var speed = sample.Download.MeanMbps;
            var ok = sample.MinimalSucceeded && double.IsFinite(speed) && speed > 0;
            double? score = ok && weights.Ping > 0 && MeasurementScoring.HasPing(sample.Ping)
                ? MeasurementScoring.Score(sample, weights) : null;
            rows.Add(new(relay.Hostname, ok ? speed : null, ok ? "有效" : "无效", sample.Ping, score));
            Progress();
        }
        ct.ThrowIfCancellationRequested();
        int valid = rows.Count(r => weights.Ping > 0 ? r.WeightedScore.HasValue : r.Mbps.HasValue);
        var summary = $"城市快测结束，{valid}/{request.Count} 个有效结果，未自动选用节点";
        if (_store.Read().Recovery == null) return summary + "。";
        _message = "正在恢复原位置并核验保护与出口…";
        Publish();
        return (await RecoverAsync(summary).ConfigureAwait(false)).Message;
    }
}
