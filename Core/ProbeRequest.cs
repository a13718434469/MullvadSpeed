namespace MullvadSpeed.Core;

// A confirmation is for one foreground round. It cannot grant the scheduler an exception.
public abstract class ProbeRequest
{
    internal ProbeRequest(VpnStatus source, NetworkSample sample, string version, RunMode mode)
    {
        Source = source;
        Network = sample.Context;
        Version = version;
        Mode = mode;
        Risk = sample.CurrentRisk;
    }

    public string SourceNode => Source.Hostname!;
    public string ActivityWarning => Risk switch
    {
        TransferRisk.None => "",
        TransferRisk.Ssh => "检测到 SSH 会话，连接可能断开。",
        TransferRisk.Download => "检测到下载工具或较大流量，传输可能中断。",
        _ => "检测到 SSH 和下载或其他传输活动，这些连接可能同时中断。"
    };
    internal VpnStatus Source { get; }
    internal string Network { get; }
    internal string Version { get; }
    internal RunMode Mode { get; }
    internal TransferRisk Risk { get; }
    internal long Created { get; init; } = Environment.TickCount64;
}

public sealed class GlobalProbeRequest : ProbeRequest
{
    internal GlobalProbeRequest(VpnStatus source, NetworkSample sample, string version, Preferences settings, long available)
        : base(source, sample, version, settings.Mode)
    {
        CandidateLimit = settings.MaxCandidates;
        ImprovementPercent = settings.ImprovementPercent;
        AvailableMiB = available / ThroughputOptions.MiB;
    }
    public int CandidateLimit { get; }
    public int ImprovementPercent { get; }
    public long AvailableMiB { get; }
}

public sealed partial class Engine
{
    private volatile GlobalProbeRequest? _pendingGlobal;

    public GlobalProbeRequest? PrepareGlobalProbe(out string reason)
    {
        lock (_gate)
        {
            var disk = _store.Read();
            var available = disk.Settings.BudgetMiB * MiB - WindowBytes(disk, DateTimeOffset.Now);
            reason = _cityBrowserOpen ? "请先返回全球概览。" :
                _run != null || _stop.IsCancellationRequested ? "请等待当前任务完成。" :
                disk.Recovery != null ? "请先核验上次恢复记录。" :
                disk.Settings.PinnedHostname.Length != 0 ? "请先解除节点固定。" :
                !Approved(disk) ? "当前模式未授权真实节点切换。" :
                _monitorNotice != null || !_status.Connected || string.IsNullOrEmpty(_status.Hostname) ? "请等待隧道状态稳定。" :
                !_net.CanConfirm ? _net.ActivityReason ?? "网络不可用或存在无法确认的受保护活动。" :
                available < 128 * MiB ? "流量预算不足以完成一轮可比较的深测。" : "";
            if (reason.Length != 0) return null;
            return _pendingGlobal = new(_status, _net, _capability.Version, disk.Settings, available);
        }
    }

    public void CancelGlobalProbe(GlobalProbeRequest request)
    {
        lock (_gate) if (ReferenceEquals(_pendingGlobal, request)) _pendingGlobal = null;
    }

    public Task<string> RunGlobalProbeAsync(GlobalProbeRequest request, bool acceptRisk = false) =>
        RunAsync(false, false, request: request ?? throw new ArgumentNullException(nameof(request)), acceptRisk: acceptRisk);

    private string ConsumeProbe(ProbeRequest request, DiskState disk, bool acceptRisk)
    {
        if (request is CityProbeRequest city)
        {
            if (!ReferenceEquals(city, _pendingProbe)) return "本轮确认已失效。";
            _pendingProbe = null;
            var reason = ValidateCity(city.City, disk);
            if (reason.Length > 0) return reason;
        }
        else
        {
            if (!ReferenceEquals(request, _pendingGlobal)) return "本轮确认已失效。";
            _pendingGlobal = null;
            if (_cityBrowserOpen) return "请从全球概览重新确认。";
        }
        if (Environment.TickCount64 - request.Created > 90000 || request.Version != _capability.Version ||
            request.Mode != disk.Settings.Mode || request.Network != _net.Context || _monitorNotice != null ||
            !_status.Connected || !MullvadCli.SameTunnel(request.Source, _status))
            return "本轮确认已过期或连接发生变化，请重新确认。";
        if (request.Risk != TransferRisk.None && !acceptRisk) return "请先确认本轮测速的传输中断风险。";
        if (!_net.CoveredBy(request.Risk)) return "网络活动已变化，请重新确认本轮风险。";
        return "";
    }
}
