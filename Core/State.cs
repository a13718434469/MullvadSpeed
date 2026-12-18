using System.Text.Json;

namespace MullvadSpeed.Core;

public enum RunMode { Monitor, Manual, Automatic }

public static class RunModeNames
{
    public static string DisplayName(this RunMode mode) => mode switch
    {
        RunMode.Manual => "手动优选模式",
        RunMode.Automatic => "全自动优选模式",
        _ => "安全监控模式"
    };
}

public sealed record Preferences
{
    public RunMode Mode { get; init; } = RunMode.Monitor;
    public bool Approval { get; init; }
    public int IntervalHours { get; init; } = 6;
    public int ImprovementPercent { get; init; } = 20;
    public int CooldownMinutes { get; init; } = 90;
    public int BudgetMiB { get; init; } = 1536;
    public int MaxCandidates { get; init; } = 5;
    public double DownloadWeight { get; init; } = 75;
    public double StabilityWeight { get; init; } = 20;
    public double UploadWeight { get; init; } = 5;
    public double PingWeight { get; init; }
    public string PinnedHostname { get; init; } = "";
}

public sealed record RankRow(string Node, string Provider, double Score, double DownMbps, double P10Mbps,
    double UpMbps, DateTimeOffset At, PingSample? Ping = null);
public sealed record HistoryPoint(string Node, DateTimeOffset At, double DownMbps, double P10Mbps, double UpMbps);
public sealed record LogEntry(DateTimeOffset At, string Kind, string Message);
public sealed record RelayCity(string CountryCode, string CityCode, string Country, string City,
    double Latitude, double Longitude, int Count)
{
    public IReadOnlyList<Relay> Relays { get; init; } = Array.Empty<Relay>();
}
public sealed record RelayHistory(DateTimeOffset At, bool Deep, bool Valid, bool SameNetwork,
    double MeanMbps, double P10Mbps, double? UploadMbps, PingSample? Ping = null);
public sealed record Dashboard(Preferences Settings, string State, string Node, string Version, double DownMbps,
    double UpMbps, DateTimeOffset? LastRun, DateTimeOffset? NextRun, long TotalBytes, long WindowBytes,
    bool Busy, bool Compatible, string Message, IReadOnlyList<RankRow> Rankings, IReadOnlyList<HistoryPoint> History,
    IReadOnlyList<LogEntry> Logs)
{
    public bool RecoveryPending { get; init; }
    public string AutomationStatus { get; init; } = "";
    public IReadOnlyList<RelayCity> Cities { get; init; } = Array.Empty<RelayCity>();
    public CityProbeProgress? CityProbe { get; init; }
}

internal sealed record ResultRow(Relay Relay, string Context, int Hour, MeasurementResult Result);
internal sealed record CandidateRetry(string Context, string Hostname, DateTimeOffset RetryAt);
internal sealed record Spend(DateTimeOffset At, long Bytes, Guid Id);
internal sealed record Recovery(SwitchSnapshot Original, string Previous, string Pending, string Version);

internal sealed record DiskState
{
    public Preferences Settings { get; init; } = new();
    public string ApprovedVersion { get; init; } = "";
    public DateTimeOffset? LastRun { get; init; }
    public DateTimeOffset? LastSwitch { get; init; }
    public long PriorBytes { get; init; }
    public ResultRow[] Results { get; init; } = Array.Empty<ResultRow>();
    public StoredCityProbe[] CityRounds { get; init; } = Array.Empty<StoredCityProbe>();
    public CandidateRetry[] CandidateRetries { get; init; } = Array.Empty<CandidateRetry>();
    public Spend[] Traffic { get; init; } = Array.Empty<Spend>();
    public LogEntry[] Logs { get; init; } = Array.Empty<LogEntry>();
    public Recovery? Recovery { get; init; }
}

internal sealed class Store
{
    private readonly string _file;
    private readonly object _gate = new();
    private DiskState _data;
    private readonly bool _unreadable;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, MaxDepth = 24 };

    public Store(string path)
    {
        Directory.CreateDirectory(path);
        _file = Path.Combine(path, "state.json");
        try
        {
            _data = File.Exists(_file) ? JsonSerializer.Deserialize<DiskState>(File.ReadAllText(_file), Json)
                ?? throw new JsonException() : new();
            if (_data.Settings is null || _data.Results is null || _data.CandidateRetries is null || _data.Logs is null || _data.Traffic is null ||
                _data.CityRounds is null || _data.CityRounds.Any(r => r?.Progress?.Rows == null) ||
                !Engine.ValidPreferences(_data.Settings)) throw new JsonException();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _unreadable = true;
            _data = new() { Logs = new[] { new LogEntry(DateTimeOffset.Now, "异常", "数据文件无法读取，已锁定为安全监控。") } };
        }
    }

    public DiskState Read() { lock (_gate) return _data; }

    public void Update(Func<DiskState, DiskState> update)
    {
        lock (_gate)
        {
            if (_unreadable) throw new IOException("数据文件无法读取。");
            var next = update(_data);
            var temp = _file + ".new";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, next, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, _file, overwrite: true);
            _data = next;
        }
    }

    public void Log(string kind, string message)
    {
        var entry = new LogEntry(DateTimeOffset.Now, kind, message);
        Update(s => s with { Logs = s.Logs.Append(entry).TakeLast(300).ToArray() });
    }
}

public sealed class MutationPermit
{
    private readonly AsyncLocal<int> _scope = new();
    public bool Allowed => _scope.Value > 0;
    private readonly AsyncLocal<TransferRisk> _accepted = new();
    internal TransferRisk AcceptedRisk => Allowed ? _accepted.Value : TransferRisk.None;

    internal async Task ExecuteAsync(Func<Task> action, TransferRisk accepted = TransferRisk.None)
    {
        var previous = _accepted.Value;
        _accepted.Value = accepted;
        _scope.Value++;
        try { await action().ConfigureAwait(false); }
        finally { _scope.Value--; _accepted.Value = previous; }
    }

    internal async Task<T> ExecuteAsync<T>(Func<Task<T>> action, TransferRisk accepted = TransferRisk.None)
    {
        var previous = _accepted.Value;
        _accepted.Value = accepted;
        _scope.Value++;
        try { return await action().ConfigureAwait(false); }
        finally { _scope.Value--; _accepted.Value = previous; }
    }
}
