using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace MullvadSpeed.Core;

public sealed class BoundTransport
{
    private static readonly IPAddress Resolver = IPAddress.Parse("1.1.1.1");
    private readonly Func<CancellationToken, Task<VpnStatus>> _readStatus;

    public BoundTransport(Func<CancellationToken, Task<VpnStatus>> readStatus) => _readStatus = readStatus;

    public HttpMessageHandler Create(string expected)
    {
        var dnsHandler = NewHandler((context, ct) => context.DnsEndPoint is { Host: "cloudflare-dns.com", Port: 443 }
            ? DialAsync(expected, Resolver, ct)
            : throw new IOException("DNS 隧道目的地校验失败。"));
        var dns = new HttpMessageInvoker(dnsHandler);
        var web = NewHandler(async (context, ct) =>
        {
            var endpoint = context.DnsEndPoint;
            if (endpoint.Port != 443 || Uri.CheckHostName(endpoint.Host) != UriHostNameType.Dns)
                throw new IOException("只允许通过隧道连接 HTTPS 域名。");
            using var query = new HttpRequestMessage(HttpMethod.Get,
                $"https://cloudflare-dns.com/dns-query?name={Uri.EscapeDataString(endpoint.Host)}&type=A");
            query.Headers.Accept.ParseAdd("application/dns-json");
            using var reply = await dns.SendAsync(query, ct).ConfigureAwait(false);
            if (!reply.IsSuccessStatusCode) throw new IOException("隧道 DNS 查询失败。");
            using var body = await JsonDocument.ParseAsync(
                await reply.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
            if (!body.RootElement.TryGetProperty("Status", out var code) || code.GetInt32() != 0 ||
                !body.RootElement.TryGetProperty("Answer", out var answers))
                throw new IOException("隧道 DNS 没有返回 IPv4 地址。");
            foreach (var answer in answers.EnumerateArray())
            {
                if (answer.GetProperty("type").GetInt32() != 1 ||
                    !IPAddress.TryParse(answer.GetProperty("data").GetString(), out var address) || !IsPublic(address)) continue;
                try { return await DialAsync(expected, address, ct).ConfigureAwait(false); }
                catch (SocketException) when (!ct.IsCancellationRequested) { }
            }
            throw new IOException("无法通过 Mullvad 隧道建立 HTTPS 连接。");
        });
        return new OwnedHandler(web, dns);
    }

    private static SocketsHttpHandler NewHandler(Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect)
    {
        var tls = new SslClientAuthenticationOptions();
        // Build with the installed SDK and require the newer TLS chain API at runtime.
        var property = typeof(SslClientAuthenticationOptions).GetProperty("CertificateChainPolicy")
            ?? throw new InvalidOperationException("当前运行时无法禁止 TLS 证书链后台下载。");
        property.SetValue(tls, new X509ChainPolicy { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck });
        return new SocketsHttpHandler
        {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None, ConnectTimeout = TimeSpan.FromSeconds(7), MaxResponseDrainSize = 0,
            PooledConnectionLifetime = TimeSpan.FromSeconds(30), MaxConnectionsPerServer = 6, ConnectCallback = connect, SslOptions = tls
        };
    }

    internal static (int Index, IPAddress Source) ResolveTunnel(VpnStatus status, string expected)
    {
        if (!status.Connected || !string.Equals(status.Hostname, expected, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(status.TunnelInterface, "Mullvad", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Mullvad 隧道或出口已改变。");
        var nic = NetworkInterface.GetAllNetworkInterfaces().SingleOrDefault(n => n.Name == status.TunnelInterface &&
            n.OperationalStatus == OperationalStatus.Up && n.Description.StartsWith("Mullvad Tunnel", StringComparison.OrdinalIgnoreCase));
        var properties = nic?.GetIPProperties() ?? throw new IOException("Mullvad 隧道网卡不可用。");
        var index = properties.GetIPv4Properties()?.Index ?? throw new IOException("Mullvad 没有 IPv4 隧道索引。");
        var source = properties.UnicastAddresses.SingleOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork &&
            a.PrefixLength == 32 && a.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred)?.Address
            ?? throw new IOException("Mullvad 没有可用的 IPv4 隧道地址。");
        return (index, source);
    }

    private async ValueTask<Stream> DialAsync(string expected, IPAddress destination, CancellationToken ct)
    {
        var status = await _readStatus(ct).ConfigureAwait(false);
        var (index, source) = ResolveTunnel(status, expected);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            // Windows IP_UNICAST_IF is option 31 and takes an interface index in network byte order.
            socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, IPAddress.HostToNetworkOrder(index));
            socket.Bind(new IPEndPoint(source, 0));
            await socket.ConnectAsync(new IPEndPoint(destination, 443), ct).ConfigureAwait(false);
            if (socket.LocalEndPoint is not IPEndPoint local || !local.Address.Equals(source))
                throw new IOException("HTTPS 连接未使用 Mullvad 隧道源地址。");
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    private static bool IsPublic(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] is > 0 and < 224 and not (10 or 127) &&
            !(bytes[0] == 169 && bytes[1] == 254) && !(bytes[0] == 192 && bytes[1] == 168) &&
            !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) && !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127);
    }

    private sealed class OwnedHandler : DelegatingHandler
    {
        private readonly IDisposable _other;
        public OwnedHandler(HttpMessageHandler handler, IDisposable other) : base(handler) => _other = other;
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) _other.Dispose();
        }
    }
}

[Flags]
internal enum TransferRisk { None = 0, Ssh = 1, Download = 2 }

internal readonly record struct ActivityCheck(string? Reason, TransferRisk Transfers = TransferRisk.None)
{
    internal string? BlockReason(TransferRisk accepted) =>
        Transfers != TransferRisk.None && (Transfers & ~accepted) == 0 ? null : Reason;
}

public sealed record NetworkSample(string Context, bool Available, double DownMbps, double UpMbps,
    double AnyMbps, bool ProtectedActivity, int Established)
{
    public string? ActivityReason { get; init; }
    internal TransferRisk Transfers { get; init; }
    internal bool IncludesProbe { get; init; }
    internal TransferRisk CurrentRisk => Transfers | (AnyMbps >= 2 ? TransferRisk.Download : TransferRisk.None);
    internal bool CanConfirm => Available && double.IsFinite(AnyMbps) &&
        (!ProtectedActivity || Transfers != TransferRisk.None);
    internal bool CoveredBy(TransferRisk accepted, bool probing = false) =>
        CanConfirm && ((probing && IncludesProbe ? Transfers : CurrentRisk) & ~accepted) == 0;
}

public sealed class LocalNetwork
{
    private const string ActivityUnknown = "暂时无法读取网络活动状态";
    private sealed record ProtectedGroup(string Reason, string[] Names, TransferRisk Risk = TransferRisk.None);
    private static readonly ProtectedGroup[] ProtectedGroups =
    {
        new("检测到远程桌面连接", new[] { "mstsc", "msrdc" }),
        new("远程控制软件有已建立的连接", new[] { "remoting_host", "teamviewer", "anydesk", "rustdesk", "todesk",
            "sunlogin", "moonlight", "parsec", "nomachine", "guacd" }),
        new("下载或文件工具有已建立的连接", new[] { "xunlei", "thunder", "qbittorrent", "aria2c", "transmission",
            "idm", "baidunetdisk", "winfsp" }, TransferRisk.Download),
        new("会议或协作软件有已建立的连接", new[] { "wxwork", "voov", "wemeet", "zoom", "ms-teams" })
    };
    private readonly Dictionary<string, (long Down, long Up)> _counters = new();
    private readonly object _activityLock = new();
    private readonly SshActivityTracker _ssh = new();
    private ActivityCheck _lastActivity;
    private long _last;

    public NetworkSample Sample()
    {
        var now = Stopwatch.GetTimestamp();
        var seconds = _last == 0 ? 0 : (now - _last) / (double)Stopwatch.Frequency;
        _last = now;
        var paths = new List<string>();
        double down = 0, up = 0, peak = 0;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            try
            {
                var tunnel = nic.Description.StartsWith("Mullvad Tunnel", StringComparison.OrdinalIgnoreCase);
                var properties = nic.GetIPProperties();
                var gateways = properties.GatewayAddresses.Select(g => g.Address).Where(a =>
                    !a.Equals(IPAddress.Any) && !a.Equals(IPAddress.IPv6Any)).OrderBy(a => a.ToString()).ToArray();
                if (!tunnel && gateways.Length > 0)
                {
                    var locals = properties.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                        .Select(a => a.Address + "/" + a.PrefixLength).OrderBy(a => a, StringComparer.Ordinal);
                    paths.Add(nic.Id + ":" + properties.DnsSuffix + ":" + string.Join(",", gateways.Select(a => a.ToString())) +
                        ":" + string.Join(",", locals));
                }
                var stats = nic.GetIPStatistics();
                if (seconds > 0 && _counters.TryGetValue(nic.Id, out var last))
                {
                    var rx = Math.Max(0, stats.BytesReceived - last.Down) * 8 / seconds / 1_000_000;
                    var tx = Math.Max(0, stats.BytesSent - last.Up) * 8 / seconds / 1_000_000;
                    if (tunnel) { down = rx; up = tx; }
                    peak = Math.Max(peak, rx + tx);
                }
                _counters[nic.Id] = (stats.BytesReceived, stats.BytesSent);
            }
            catch (NetworkInformationException) { }
        }
        paths.Sort(StringComparer.Ordinal);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", paths))))[..24];
        var activity = ReadActivity(commit: true);
        return new(key, paths.Count > 0, down, up, peak, activity.Check.Reason is not null, activity.Count)
            { ActivityReason = activity.Check.Reason, Transfers = activity.Check.Transfers };
    }

    public string? CheckBeforeLocationChange() => CheckBeforeLocationChange(null);

    public string? CheckBeforeLocationChange(MutationPermit? permit)
    {
        lock (_activityLock)
        {
            var current = ReadActivityLocked(commit: false).Check;
            var accepted = permit?.AcceptedRisk ?? TransferRisk.None;
            return current.BlockReason(accepted) ?? _lastActivity.BlockReason(accepted);
        }
    }

    private (ActivityCheck Check, int Count) ReadActivity(bool commit)
    {
        lock (_activityLock)
        {
            var current = ReadActivityLocked(commit);
            if (commit) _lastActivity = current.Check;
            return current;
        }
    }

    internal static ActivityCheck ClassifyActivity(bool measured, bool remoteSession, IEnumerable<int> groups, string? sshReason)
    {
        if (!measured) return new(ActivityUnknown);
        if (remoteSession) return new("正在使用远程桌面会话");
        var flags = sshReason == null ? TransferRisk.None : TransferRisk.Ssh;
        string? reason = sshReason;
        foreach (var index in groups)
        {
            // An open but idle SSH session still deserves a warning on a manual switch.
            // Only a non-null activity reason delays the automatic scheduler.
            if (index == -1) { flags |= TransferRisk.Ssh; continue; }
            if (index < 0 || index >= ProtectedGroups.Length) continue;
            var group = ProtectedGroups[index];
            // Hard blocks must not be hidden by a simultaneously active download.
            if (group.Risk == TransferRisk.None) return new(group.Reason);
            flags |= group.Risk;
            reason = group.Reason;
        }
        return new(reason, flags);
    }

    private (ActivityCheck Check, int Count) ReadActivityLocked(bool commit)
    {
        var groups = new Dictionary<int, int>();
        var sshSockets = new Dictionary<int, List<SshConnectionCounter?>>();
        var counters = new Dictionary<(int Pid, string Source), SshProcessSample>();
        try
        {
            void Visit(int family, int pid, IntPtr row)
            {
                if (!groups.TryGetValue(pid, out var index))
                {
                    index = ClassifyProcess(pid);
                    groups[pid] = index;
                }
                if (index >= 0) return;
                if (!sshSockets.TryGetValue(pid, out var sockets)) sshSockets.Add(pid, sockets = new());
                sockets.Add(SshTcpCounters.TryRead(family, row, out var sample) ? sample : null);
            }
            var measured = ReadTcp(2, 24, 0, 20, Visit) & ReadTcp(23, 56, 48, 52, Visit);
            bool incomplete = !measured;
            foreach (var (pid, sockets) in sshSockets)
            {
                // Choose one complete source per process, including forwarded connections.
                if (sockets.TrueForAll(s => s.HasValue))
                {
                    foreach (var socket in sockets)
                    {
                        var s = socket.GetValueOrDefault();
                        counters[(pid, s.ConnectionKey)] = new(0, s.InBytes, s.OutBytes);
                    }
                }
                else if (SshProcessCounters.TryRead(pid, out var io)) counters[(pid, "process/" + sockets.Count)] = io;
                else incomplete = true;
            }
            var sshReason = _ssh.Observe(counters, incomplete, Stopwatch.GetTimestamp(), commit);
            return (ClassifyActivity(measured, GetSystemMetrics(0x1000) != 0, groups.Values, sshReason), groups.Count);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _ssh.Observe(counters, true, Stopwatch.GetTimestamp(), commit);
            return (new ActivityCheck(ActivityUnknown), groups.Count);
        }
    }

    private static int ClassifyProcess(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var name = process.ProcessName;
            if (name.Contains("ssh", StringComparison.OrdinalIgnoreCase)) return -1;
            for (int i = 0; i < ProtectedGroups.Length; i++)
                if (ProtectedGroups[i].Names.Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase))) return i;
        }
        catch (ArgumentException) { } // Process exited after the TCP table snapshot.
        catch (InvalidOperationException) { }
        return ProtectedGroups.Length;
    }

    private static bool ReadTcp(int family, int width, int stateOffset, int pidOffset, Action<int, int, IntPtr> visit)
    {
        var bytes = 0;
        if (GetExtendedTcpTable(IntPtr.Zero, ref bytes, false, family, 4, 0) != 122 || bytes < 4 || bytes > 4_000_000) return false;
        var buffer = Marshal.AllocHGlobal(bytes);
        try
        {
            if (GetExtendedTcpTable(buffer, ref bytes, false, family, 4, 0) != 0) return false;
            var rows = Math.Min(Marshal.ReadInt32(buffer), (bytes - 4) / width);
            for (var i = 0; i < rows; i++)
            {
                var offset = 4 + i * width;
                if (Marshal.ReadInt32(buffer, offset + stateOffset) == 5)
                    visit(family, Marshal.ReadInt32(buffer, offset + pidOffset), buffer + offset);
            }
            return true;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sorted, int ipVersion, int tableClass, int reserved);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
