using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace MullvadSpeed.Core;

public sealed record Relay(string Hostname, string Country, string City, string Provider, bool Owned)
{
    public string CountryCode { get; init; } = "";
    public string CityCode { get; init; } = "";
    internal (double Latitude, double Longitude)? Coordinates { get; init; }
}

public sealed record VpnStatus(string State, string? Hostname, string? Country, string? City,
    string? Protocol, string? TunnelInterface = null)
{
    public bool Connected => State == "connected";
    public bool QuantumResistant { get; init; }
    public bool Daita { get; init; }
    public bool Obfuscated { get; init; }
    public bool ObfuscationStatusKnown { get; init; } = true;
    public string? ObfuscationProfile { get; init; }
    public int? WireguardUdpPort { get; init; }
    internal IPAddress? ConfirmedExitIpv4 { get; init; }
}

public sealed record SwitchSnapshot(VpnStatus Original, string Location, string PolicyFingerprint, bool LockdownEnabled)
{
    // Null for older journals, whose existing fingerprint already covers the complete anti-censorship output.
    public string? AntiCensorshipMode { get; init; }
    public int? WireguardPort { get; init; }
}

public sealed record Compatibility(string Version, string CliPath, bool CanSwitch, string Message)
{
    public IReadOnlyList<RelayCity> Cities { get; init; } = Array.Empty<RelayCity>();
}

public sealed class CandidateConnectionException : InvalidOperationException
{
    public CandidateConnectionException(string message) : base(message) { }
}

public sealed class RecoveryVerificationException : InvalidOperationException
{
    public RecoveryVerificationException(string message) : base(message) { }
}

// Only these fixed diagnostics can cross the CLI boundary into the event log.
// Never persist command output, RPC paths, or an exception's arbitrary Message.
internal sealed class MullvadCommandException : IOException
{
    internal const int TimeoutSeconds = 7;
    internal bool TimedOut { get; }

    private MullvadCommandException(string description, bool timedOut = false) : base(description) => TimedOut = timedOut;

    internal static MullvadCommandException Timeout() => new($"本机 Mullvad CLI 响应超时（限时 {TimeoutSeconds} 秒）", true);
    internal static MullvadCommandException LaunchFailed() => new("无法启动本机 Mullvad CLI");
    internal static MullvadCommandException Oversized() => new("本机 Mullvad CLI 输出超出预期范围");
    internal static MullvadCommandException Untrusted() => new("未找到可离线验证 Mullvad VPN AB 签名的官方 CLI");

    internal static MullvadCommandException Exit(int code, string stderr)
    {
        bool Has(string text) => stderr.Contains(text, StringComparison.OrdinalIgnoreCase);
        bool timeout = Has("timed out") || Has("deadline has elapsed") || Has("deadline exceeded");
        var category = timeout ? "后台响应超时" :
            Has("access is denied") || Has("permission denied") ? "访问被拒绝" :
            Has("management interface") || Has("RPC") || Has("connect to daemon") ? "后台通信失败" : "命令失败";
        return new($"本机 Mullvad CLI {category}（退出码 {code}）", timeout);
    }
}

public interface IMullvad
{
    Task<VpnStatus> StatusAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<Relay>> RelaysAsync(CancellationToken cancellationToken);
    Task<SwitchSnapshot> CaptureAsync(CancellationToken cancellationToken);
    Task SwitchAsync(Relay relay, SwitchSnapshot snapshot, CancellationToken cancellationToken);
    Task<VpnStatus> RestoreAsync(SwitchSnapshot snapshot, CancellationToken cancellationToken);
    Task<VpnStatus> VerifyRestoredReadOnlyAsync(SwitchSnapshot snapshot, CancellationToken cancellationToken);
    Task<bool> OwnsSelectorAsync(SwitchSnapshot snapshot, string possibleHost, CancellationToken cancellationToken);
    Task<bool> VerifyExitAsync(string expectedHostname, CancellationToken cancellationToken);
    Task<Compatibility> DetectAsync(CancellationToken cancellationToken);
}

public sealed class MullvadCli : IMullvad
{
    // This release's location setter is known to reconnect automatically while secured.
    private const string ReviewedVersion = "2026.5";
    private static readonly Uri ExitCheck = new("https://ipv4.am.i.mullvad.net/json");
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(8);
    private static readonly Regex RelayHostname = new(@"\A[a-z]{2}-[a-z0-9]{3}-wg-[0-9]{3,4}\z", RegexOptions.CultureInvariant);
    private readonly Func<string, HttpMessageHandler> makeHandler;
    private readonly Func<bool> authorizeChanges;
    private readonly Func<string?>? checkActivity;
    private readonly SemaphoreSlim mutation = new(1, 1);
    private readonly object trustLock = new();
    private ExecutableStamp? trusted;
    private SwitchSnapshot? ownedSnapshot;
    private string? attemptedSelector;
    private string? previousSelector;
    private (SwitchSnapshot Snapshot, VpnStatus Status)? verifiedRestoration;

    public MullvadCli(Func<string, HttpMessageHandler> handler, Func<bool>? authorizeChanges = null, Func<string?>? checkActivity = null)
    {
        makeHandler = handler ?? throw new ArgumentNullException(nameof(handler));
        this.authorizeChanges = authorizeChanges ?? (() => false);
        this.checkActivity = checkActivity;
    }

    public async Task<Compatibility> DetectAsync(CancellationToken cancellationToken)
    {
        var path = "";
        var version = "未知";
        try
        {
            path = TrustedExecutable().Path;
            var versionText = await ReadAsync(cancellationToken, "--version");
            var match = Regex.Match(versionText, @"\Amullvad-cli ([0-9]{4}\.[0-9]+(?:-[a-z0-9.]+)?)\s*\z");
            if (!match.Success)
                return new(version, path, false, "无法识别 Mullvad CLI 版本。");
            version = match.Groups[1].Value;

            var statusHelp = await ReadAsync(cancellationToken, "status", "--help");
            if (!statusHelp.Contains("--json", StringComparison.Ordinal))
                return new(version, path, false, "此 Mullvad CLI 没有受支持的 JSON 状态接口。");
            _ = await StatusAsync(cancellationToken);
            if (version != ReviewedVersion)
                return new(version, path, false, "此版本仅启用只读监控，切换接口待审核。");

            var daemon = await ReadAsync(cancellationToken, "version");
            if (Field(daemon, "Current version") != version || Field(daemon, "Is supported") != "true")
                return new(version, path, false, "Mullvad 后台版本与已审核 CLI 不一致或已停止支持。");
            var locationHelp = await ReadAsync(cancellationToken, "relay", "set", "location", "--help");
            if (!locationHelp.Contains("<COUNTRY> [CITY] [HOSTNAME] | <HOSTNAME>", StringComparison.Ordinal))
                return new(version, path, false, "Mullvad 位置选择参数发生变化。");

            _ = await ReadPolicyAsync(cancellationToken);
            var relays = await RelaysAsync(cancellationToken);
            if (relays.Count == 0)
                return new(version, path, false, "Mullvad 暂未提供可用中继节点。");
            return new(version, path, true, "Mullvad 状态、活动节点及位置切换接口通过兼容性检查。")
                { Cities = RelayCities(relays) };
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or JsonException)
        {
            return new(version, path, false, "Mullvad 只读兼容性检查未通过。" + e.Message);
        }
    }

    public async Task<VpnStatus> StatusAsync(CancellationToken cancellationToken)
        => ParseStatus(await ReadAsync(cancellationToken, "status", "--json"));

    public async Task<IReadOnlyList<Relay>> RelaysAsync(CancellationToken cancellationToken)
    {
        var list = ReadAsync(cancellationToken, "relay", "list");
        var constraints = ReadAsync(cancellationToken, "relay", "get");
        await Task.WhenAll(list, constraints);
        var filters = ParseFilters(constraints.Result);
        return ParseRelays(list.Result).Where(filters.Allows).ToArray();
    }

    public async Task<SwitchSnapshot> CaptureAsync(CancellationToken cancellationToken)
    {
        await mutation.WaitAsync(cancellationToken);
        try
        {
            var before = await StatusAsync(cancellationToken);
            var policy = await ReadPolicyAsync(cancellationToken);
            var after = await StatusAsync(cancellationToken);
            if (!RunningRelay(before) || !RunningRelay(after) || !SameTunnel(before, after) ||
                !MatchesSelector(policy.Location, after.Hostname!))
                throw new InvalidOperationException("当前连接或位置选择尚未稳定，无法记录可恢复状态。");
            if (ProtectionProblem(after, after, policy.AntiCensorshipMode, policy.WireguardPort) is { } problem)
                throw new InvalidOperationException(problem);

            verifiedRestoration = null;
            return new(after, policy.Location, policy.Fingerprint, policy.LockdownEnabled)
            {
                AntiCensorshipMode = policy.AntiCensorshipMode,
                WireguardPort = policy.WireguardPort
            };
        }
        finally
        {
            mutation.Release();
        }
    }

    public async Task SwitchAsync(Relay relay, SwitchSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (!RelayHostname.IsMatch(relay.Hostname))
            throw new InvalidOperationException("候选节点名称无效。");

        await mutation.WaitAsync(cancellationToken);
        try
        {
            await EnsureMutableAsync(cancellationToken);
            var policy = await ReadPolicyAsync(cancellationToken);
            if (policy.Fingerprint != snapshot.PolicyFingerprint || !OwnsLocation(snapshot, policy.Location))
                throw new InvalidOperationException("Mullvad 设置已改变，本次切换停止。");
            var expected = ApplyVerifiedPolicy(snapshot, policy);
            if (!policy.Filters.Allows(relay) || !(await RelaysAsync(cancellationToken)).Any(x => x == relay))
                throw new InvalidOperationException("候选节点已离线或超出既有 Mullvad 供应商、所有权限制。");
            var status = await StatusAsync(cancellationToken);
            if (!RunningRelay(status) || !MatchesSelector(policy.Location, status.Hostname!) ||
                (policy.Location == snapshot.Location && !CanStartFromOriginal(snapshot, status, verifiedRestoration)))
                throw new InvalidOperationException("Mullvad 连接已由其他操作改变或尚未稳定。");

            var target = SelectorFor(relay.Hostname);
            if (policy.Location != target)
            {
                var latest = await ReadPolicyAsync(cancellationToken);
                if (latest.Location != policy.Location || latest.Fingerprint != policy.Fingerprint)
                    throw new InvalidOperationException("Mullvad 设置已改变，本次切换停止。");
                ownedSnapshot = snapshot;
                previousSelector = policy.Location;
                attemptedSelector = target;
                verifiedRestoration = null;
                await SetLocationAsync(target, cancellationToken);
            }

            try
            {
                var connected = await WaitForConnectionAsync(target, expected, false, cancellationToken);
                await VerifySettledAsync(connected, target, expected, false, cancellationToken);
            }
            catch (CandidateConnectionException)
            {
                // Only failures on our unchanged candidate selector are eligible to be skipped.
                await VerifyPolicyAsync(target, snapshot.PolicyFingerprint, false, cancellationToken);
                throw;
            }
        }
        finally
        {
            mutation.Release();
        }
    }

    public async Task<bool> OwnsSelectorAsync(SwitchSnapshot snapshot, string possibleHost,
        CancellationToken cancellationToken)
    {
        var selector = possibleHost == snapshot.Location ? snapshot.Location :
            RelayHostname.IsMatch(possibleHost) ? SelectorFor(possibleHost) : null;
        if (selector is null)
            return false;
        await mutation.WaitAsync(cancellationToken);
        try
        {
            var policy = await ReadPolicyAsync(cancellationToken);
            if (policy.Location != selector || policy.Fingerprint != snapshot.PolicyFingerprint)
                return false;
            ownedSnapshot = snapshot;
            attemptedSelector = selector;
            previousSelector = null;
            return true;
        }
        finally
        {
            mutation.Release();
        }
    }

    public async Task<VpnStatus> RestoreAsync(SwitchSnapshot snapshot, CancellationToken cancellationToken)
    {
        await mutation.WaitAsync(cancellationToken);
        try
        {
            await EnsureMutableAsync(cancellationToken);
            verifiedRestoration = null;
            _ = LocationArguments(snapshot.Location);
            var policy = await ReadPolicyAsync(cancellationToken);
            if (policy.Fingerprint != snapshot.PolicyFingerprint || !OwnsLocation(snapshot, policy.Location))
                throw new RecoveryVerificationException("Mullvad 位置选择或保护设置发生变化，请在官方客户端确认连接。");
            var expected = ApplyVerifiedPolicy(snapshot, policy);

            if (policy.Location != snapshot.Location)
                await SetLocationAsync(snapshot.Location, cancellationToken, restoring: true);

            var connected = await VerifyRestoredTunnelAsync(expected, cancellationToken);
            verifiedRestoration = (snapshot, connected);
            ownedSnapshot = null;
            previousSelector = null;
            attemptedSelector = null;
            return connected;
        }
        finally
        {
            mutation.Release();
        }
    }

    public async Task<VpnStatus> VerifyRestoredReadOnlyAsync(SwitchSnapshot snapshot, CancellationToken cancellationToken)
    {
        await mutation.WaitAsync(cancellationToken);
        try
        {
            await EnsureReviewedVersionAsync(cancellationToken);
            var policy = await VerifyPolicyAsync(snapshot.Location, snapshot.PolicyFingerprint, true, cancellationToken);
            return await VerifyRestoredTunnelAsync(ApplyVerifiedPolicy(snapshot, policy), cancellationToken);
        }
        finally
        {
            mutation.Release();
        }
    }

    private async Task<VpnStatus> VerifyRestoredTunnelAsync(SwitchSnapshot snapshot, CancellationToken cancellationToken)
    {
        // A restored city/country selector can legitimately choose another matching relay.
        var connected = await WaitForConnectionAsync(snapshot.Location, snapshot, true, cancellationToken);
        return await VerifySettledAsync(connected, snapshot.Location, snapshot, true, cancellationToken);
    }

    public async Task<bool> VerifyExitAsync(string expectedHostname, CancellationToken cancellationToken)
    {
        if (!RelayHostname.IsMatch(expectedHostname))
            return false;
        try
        {
            return await VerifyExitCoreAsync(expectedHostname, null, cancellationToken);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or JsonException)
        {
            return false;
        }
    }

    private async Task<bool> VerifyExitCoreAsync(string expectedHostname, Action<VpnStatus>? validate,
        CancellationToken cancellationToken)
    {
        var before = await StatusAsync(cancellationToken);
        validate?.Invoke(before);
        if (!RunningRelay(before) || before.Hostname != expectedHostname)
            return false;
        _ = ParseSplitTunnel(await ReadAsync(cancellationToken, "split-tunnel", "get"));

        using var document = await FetchExitDocumentAsync(expectedHostname, cancellationToken);
        var after = await StatusAsync(cancellationToken);
        validate?.Invoke(after);
        return document is not null && RunningRelay(after) && SameTunnel(before, after) &&
            VerifyExitDocument(document.RootElement, expectedHostname, after.ConfirmedExitIpv4);
    }

    private async Task<JsonDocument?> FetchExitDocumentAsync(string expectedHostname, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ExitTimeout);
        try
        {
            using var client = new HttpClient(makeHandler(expectedHostname)) { Timeout = Timeout.InfiniteTimeSpan };
            using var request = new HttpRequestMessage(HttpMethod.Get, ExitCheck)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            const int maxBody = 8192;
            if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != ExitCheck ||
                response.Content.Headers.ContentLength is > maxBody)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var bytes = new byte[maxBody + 1];
            var length = 0;
            while (length < bytes.Length)
            {
                var count = await stream.ReadAsync(bytes.AsMemory(length), deadline.Token);
                if (count == 0)
                    break;
                length += count;
            }
            if (length == 0 || length > maxBody)
                return null;
            return JsonDocument.Parse(bytes.AsMemory(0, length));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException)
        {
            return null;
        }
    }

    internal static bool VerifyExitDocument(JsonElement payload, string expectedHostname, IPAddress? daemonIpv4)
    {
        if (Get(payload, "mullvad_exit_ip").ValueKind != JsonValueKind.True ||
            !IPAddress.TryParse(GetString(payload, "ip"), out var ip) ||
            ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;

        var name = GetString(payload, "mullvad_exit_ip_hostname")?.TrimEnd('.').ToLowerInvariant();
        const string relaySuffix = ".relays.mullvad.net";
        if (name?.EndsWith(relaySuffix, StringComparison.Ordinal) == true)
            name = name[..^relaySuffix.Length];
        if (name is not null && RelayHostname.IsMatch(name))
            return name == expectedHostname && (daemonIpv4 is null || ip.Equals(daemonIpv4));

        // Mullvad's published daemon schema guarantees the IP and Mullvad flag, not the optional hostname.
        // The caller already checked that daemon status before and after this HTTPS request names the expected relay.
        return daemonIpv4 is not null && ip.Equals(daemonIpv4);
    }

    public static VpnStatus ParseStatus(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var state = GetString(root, "state");
        if (state is not ("connected" or "connecting" or "disconnected" or "disconnecting" or "error"))
            throw new InvalidOperationException("Mullvad 返回了未知连接状态。");
        var details = Get(root, "details");
        var location = Get(details, "location");
        var endpoint = Get(details, "endpoint");
        var hostname = GetString(location, "hostname");
        var transport = GetString(endpoint, "protocol");
        var tunnel = GetString(endpoint, "tunnel_interface");
        var obfuscation = Get(endpoint, "obfuscation");
        var profile = ReadObfuscationProfile(obfuscation);
        var entry = Get(endpoint, "entry_endpoint");
        var firstHop = entry.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? endpoint : entry;
        var hasExit = Get(location, "mullvad_exit_ip").ValueKind == JsonValueKind.True;
        var ip = hasExit && IPAddress.TryParse(GetString(location, "ipv4"), out var parsed) ? parsed : null;
        return new(state, hostname, GetString(location, "country"), GetString(location, "city"),
            hostname is not null && RelayHostname.IsMatch(hostname) ? "WireGuard" : transport, tunnel)
        {
            ConfirmedExitIpv4 = ip,
            QuantumResistant = Get(endpoint, "quantum_resistant").ValueKind == JsonValueKind.True,
            Daita = Get(endpoint, "daita").ValueKind == JsonValueKind.True,
            Obfuscated = obfuscation.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined),
            ObfuscationStatusKnown = obfuscation.ValueKind == JsonValueKind.Null || profile is not null,
            ObfuscationProfile = profile,
            WireguardUdpPort = EndpointPort(firstHop, udpOnly: true)
        };
    }

    private static int? EndpointPort(JsonElement endpoint, bool udpOnly = false)
    {
        var protocol = GetString(endpoint, "protocol");
        if (protocol != "udp" && (udpOnly || protocol != "tcp")) return null;
        var address = GetString(endpoint, "address");
        return address is not null && IPEndPoint.TryParse(address, out var parsed) && parsed.Port > 0 ? parsed.Port : null;
    }

    private static bool KnownObfuscation(string? method) => method is "Shadowsocks" or "udp2tcp" or "Quic" or "Lwo";

    private static string? ReadObfuscationProfile(JsonElement info)
    {
        if (info.ValueKind != JsonValueKind.Object || info.EnumerateObject().Count() != 1) return null;
        static string? Method(JsonElement item)
        {
            var name = GetString(item, "obfuscation_type");
            return KnownObfuscation(name) && EndpointPort(Get(item, "endpoint")) is not null ? name : null;
        }
        if (info.TryGetProperty("Single", out var single)) return Method(single);
        var mux = Get(info, "Multiplexer");
        var direct = Get(mux, "direct");
        var items = Get(mux, "obfuscators");
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0 ||
            (direct.ValueKind != JsonValueKind.Null && EndpointPort(direct, udpOnly: true) is null)) return null;
        var methods = new List<string>();
        foreach (var item in items.EnumerateArray())
        {
            if (Method(item) is not { } name) return null;
            methods.Add(name);
        }
        // A mux advertises several available paths. Keep their shape without asserting a winning path.
        methods.Sort(StringComparer.Ordinal);
        if (direct.ValueKind != JsonValueKind.Null) methods.Insert(0, "direct");
        return "Multiplexer:" + string.Join("+", methods);
    }

    internal static bool KnownNegotiatedProfile(string? profile)
    {
        if (KnownObfuscation(profile)) return true;
        const string prefix = "Multiplexer:";
        if (profile is null || !profile.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var methods = profile[prefix.Length..].Split('+');
        var offset = methods[0] == "direct" ? 1 : 0;
        return methods.Length > offset && methods.Skip(offset).All(KnownObfuscation);
    }

    internal static IReadOnlyList<RelayCity> RelayCities(IEnumerable<Relay> relays) =>
        relays.Where(r => r.Coordinates.HasValue).GroupBy(r => (r.CountryCode, r.CityCode))
            .Select(g =>
            {
                var servers = g.DistinctBy(r => r.Hostname, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(r => r.Hostname, StringComparer.Ordinal).ToArray();
                var city = servers[0];
                var point = city.Coordinates!.Value;
                return new RelayCity(city.CountryCode, city.CityCode, city.Country, city.City,
                    point.Latitude, point.Longitude, servers.Length) { Relays = servers };
            }).ToArray();

    private static (double Latitude, double Longitude)? ParseCoordinates(string text)
    {
        // CLI 2026.5 prints fixed °N and °W suffixes even in Sydney. The numbers are signed.
        var pair = Regex.Match(text, @"\A([+-]?[0-9]+(?:\.[0-9]+)?)(?:°N)?,\s*([+-]?[0-9]+(?:\.[0-9]+)?)(?:°W)?\z");
        if (!pair.Success ||
            !double.TryParse(pair.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var latitude) ||
            !double.TryParse(pair.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var longitude) ||
            Math.Abs(latitude) > 90 || Math.Abs(longitude) > 180) return null;
        return (latitude, longitude);
    }

    public static IReadOnlyList<Relay> ParseRelays(string source)
    {
        var relays = new List<Relay>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        string country = "", countryCode = "", city = "", cityCode = "";
        (double Latitude, double Longitude)? coordinates = null;
        foreach (var line in Lines(source))
        {
            var match = Regex.Match(line, @"\A([^\t]+) \(([a-z]{2})\)\z");
            if (match.Success)
            {
                country = match.Groups[1].Value;
                countryCode = match.Groups[2].Value;
                city = cityCode = "";
                coordinates = null;
                continue;
            }

            match = Regex.Match(line, @"\A\t([^\t]+) \(([a-z0-9]{3})\) @ (.+)\z");
            if (match.Success)
            {
                city = match.Groups[1].Value;
                cityCode = match.Groups[2].Value;
                coordinates = ParseCoordinates(match.Groups[3].Value);
                continue;
            }

            match = Regex.Match(line, @"\A\t\t([a-z0-9-]+) \([^)]+\) - hosted by (.+) \((Mullvad-owned|rented)\)\z");
            var host = match.Groups[1].Value;
            if (country.Length > 0 && city.Length > 0 && match.Success && RelayHostname.IsMatch(host) &&
                host.StartsWith($"{countryCode}-{cityCode}-", StringComparison.Ordinal) && names.Add(host))
            {
                relays.Add(new(host, country, city, match.Groups[2].Value, match.Groups[3].Value == "Mullvad-owned")
                { CountryCode = countryCode, CityCode = cityCode, Coordinates = coordinates });
            }
        }
        return relays.AsReadOnly();
    }

    private async Task EnsureMutableAsync(CancellationToken cancellationToken)
    {
        EnsureAuthorized();
        await EnsureReviewedVersionAsync(cancellationToken);
    }

    private async Task EnsureReviewedVersionAsync(CancellationToken cancellationToken)
    {
        var cli = await ReadAsync(cancellationToken, "--version");
        var version = await ReadAsync(cancellationToken, "version");
        if (cli.Trim() != "mullvad-cli " + ReviewedVersion || Field(version, "Current version") != ReviewedVersion ||
            Field(version, "Is supported") != "true")
            throw new InvalidOperationException("Mullvad CLI 或后台版本与已审核版本不符。");
    }

    private void EnsureAuthorized()
    {
        if (!authorizeChanges())
            throw new InvalidOperationException("当前未授权 Mullvad 切换。");
    }

    private bool SnapshotOwned(SwitchSnapshot snapshot) => snapshot.Equals(ownedSnapshot);

    private bool OwnsLocation(SwitchSnapshot snapshot, string location)
        => location == snapshot.Location || SnapshotOwned(snapshot) &&
            (location == attemptedSelector || location == previousSelector);

    private static bool RunningRelay(VpnStatus status) => status.Connected && status.Hostname is not null &&
        RelayHostname.IsMatch(status.Hostname) && !string.IsNullOrWhiteSpace(status.TunnelInterface);

    internal static bool SameTunnel(VpnStatus left, VpnStatus right) => left.Hostname == right.Hostname &&
        left.TunnelInterface == right.TunnelInterface && left.QuantumResistant == right.QuantumResistant &&
        left.Daita == right.Daita && left.Obfuscated == right.Obfuscated &&
        left.ObfuscationStatusKnown == right.ObfuscationStatusKnown &&
        left.ObfuscationProfile == right.ObfuscationProfile && left.WireguardUdpPort == right.WireguardUdpPort;

    internal static bool CanStartFromOriginal(SwitchSnapshot snapshot, VpnStatus status,
        (SwitchSnapshot Snapshot, VpnStatus Status)? restoration) => RunningRelay(status) &&
        (SameTunnel(snapshot.Original, status) ||
         restoration is { } verified && verified.Snapshot.Equals(snapshot) && SameTunnel(verified.Status, status));

    private static InvalidOperationException ConnectionFailure(string message, bool restoring) => restoring
        ? new RecoveryVerificationException(message) : new CandidateConnectionException(message);

    internal static string ResolveAntiCensorshipMode(SwitchSnapshot snapshot, string fingerprint, string mode)
    {
        // Even old snapshots hash the complete anti-censorship settings output.
        if (string.IsNullOrEmpty(fingerprint) || fingerprint.Length != 64 ||
            !fingerprint.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F') ||
            fingerprint != snapshot.PolicyFingerprint)
            throw new RecoveryVerificationException("原保护设置与当前设置的摘要不匹配。");
        if (mode is not ("auto" or "off" or "shadowsocks" or "udp2tcp" or "quic" or "lwo" or "wireguard-port") ||
            (snapshot.AntiCensorshipMode is { } saved && saved != mode))
            throw new RecoveryVerificationException("无法确认原混淆设置与当前配置一致。");
        return mode;
    }

    private static SwitchSnapshot ApplyVerifiedPolicy(SwitchSnapshot snapshot, RelayPolicy policy)
    {
        var mode = ResolveAntiCensorshipMode(snapshot, policy.Fingerprint, policy.AntiCensorshipMode);
        if (snapshot.AntiCensorshipMode is not null && snapshot.WireguardPort != policy.WireguardPort)
            throw new RecoveryVerificationException("原 WireGuard 端口设置与当前配置不一致。");
        return snapshot with { AntiCensorshipMode = mode, WireguardPort = policy.WireguardPort };
    }

    internal static string? ProtectionProblem(VpnStatus baseline, VpnStatus current, string? mode, int? wireguardPort = null)
    {
        if (baseline.QuantumResistant && !current.QuantumResistant)
            return "当前隧道未启用原连接的量子防护。";
        if (baseline.Daita && !current.Daita)
            return "当前隧道未启用原连接的 DAITA 防护。";
        if (!current.ObfuscationStatusKnown || current.Obfuscated && !KnownNegotiatedProfile(current.ObfuscationProfile))
            return "Mullvad 状态无法确认当前隧道实际使用的混淆方式。";
        if (mode == "auto") return null;
        if (mode == "off") return current.Obfuscated ? "混淆设置为关闭，但当前隧道报告已启用混淆。" : null;
        if (mode == "wireguard-port") return WireguardPortProblem(current, wireguardPort);
        var required = mode switch { "shadowsocks" => "Shadowsocks", "udp2tcp" => "udp2tcp", "quic" => "Quic", "lwo" => "Lwo", _ => null };
        if (required is null) return "无法识别原混淆设置，已暂停核验。";
        return current.Obfuscated && current.ObfuscationProfile == required
            ? null : $"当前隧道未使用原设置指定的 {required}。";
    }

    private static string? WireguardPortProblem(VpnStatus current, int? required)
    {
        if (current.Obfuscated || current.WireguardUdpPort is null or < 1 or > 65535)
            return "当前隧道未确认使用指定的 WireGuard UDP 端口模式。";
        return required.HasValue && current.WireguardUdpPort != required
            ? "实际连接的 WireGuard UDP 端口与设置不一致。" : null;
    }

    private async Task<VpnStatus> WaitForConnectionAsync(string selector, SwitchSnapshot snapshot, bool restoring,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        VpnStatus? lastMatch = null;
        var previousState = "";
        try
        {
            while (true)
            {
                var connected = await StatusAsync(deadline.Token);
                if (RunningRelay(connected) && MatchesSelector(selector, connected.Hostname!))
                {
                    if (ProtectionProblem(snapshot.Original, connected, snapshot.AntiCensorshipMode, snapshot.WireguardPort) is { } problem)
                        throw ConnectionFailure(problem, restoring);
                    if (lastMatch is not null && SameTunnel(connected, lastMatch))
                        return connected;
                    lastMatch = connected;
                }
                else
                    lastMatch = null;
                if ((connected.State is "disconnected" or "error") && connected.State == previousState)
                    throw ConnectionFailure("Mullvad 未能建立指定连接。", restoring);
                previousState = connected.State;
                await Task.Delay(750, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw ConnectionFailure("等待 Mullvad 建立连接超时。", restoring);
        }
    }

    private async Task<VpnStatus> VerifySettledAsync(VpnStatus status, string selector, SwitchSnapshot snapshot, bool restoring,
        CancellationToken cancellationToken)
    {
        var expected = status.Hostname!;
        void RequireProtection(VpnStatus observed)
        {
            if (!RunningRelay(observed) || observed.Hostname != expected || observed.TunnelInterface != status.TunnelInterface)
                throw ConnectionFailure("验证期间 Mullvad 隧道或出口发生变化。", restoring);
            if (ProtectionProblem(snapshot.Original, observed, snapshot.AntiCensorshipMode, snapshot.WireguardPort) is { } problem)
                throw ConnectionFailure(problem, restoring);
            if (!SameTunnel(status, observed))
                throw ConnectionFailure("验证期间 Mullvad 隧道的保护状态发生变化。", restoring);
        }

        await VerifyPolicyAsync(selector, snapshot.PolicyFingerprint, restoring, cancellationToken);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (attempt != 0)
                await Task.Delay(400, cancellationToken);
            var verified = await VerifyExitCoreAsync(expected, RequireProtection, cancellationToken);
            await VerifyPolicyAsync(selector, snapshot.PolicyFingerprint, restoring, cancellationToken);
            var latest = await StatusAsync(cancellationToken);
            RequireProtection(latest);
            if (verified)
                return latest;
        }
        throw ConnectionFailure("Mullvad 实际出口验证未通过。", restoring);
    }

    private async Task<RelayPolicy> VerifyPolicyAsync(string selector, string fingerprint, bool restoring, CancellationToken cancellationToken)
    {
        var policy = await ReadPolicyAsync(cancellationToken);
        if (policy.Location != selector || policy.Fingerprint != fingerprint)
        {
            var message = policy.Location != selector ? "Mullvad 当前的位置设置与记录不一致。" : "Mullvad 的安全设置或中继约束已改变。";
            throw restoring ? new RecoveryVerificationException(message) : new InvalidOperationException(message);
        }
        return policy;
    }

    private async Task SetLocationAsync(string selector, CancellationToken cancellationToken, bool restoring = false)
    {
        var args = LocationArguments(selector);
        EnsureAuthorized();
        if (checkActivity?.Invoke() is { } reason)
        {
            if (!restoring) throw new ActivityDeferredException(reason);
            if ((await StatusAsync(cancellationToken)).State != "disconnected")
                throw new RecoveryVerificationException(reason);
        }
        await RunCliAsync(cancellationToken, new[] { "relay", "set", "location" }.Concat(args).ToArray());
    }

    private static string SelectorFor(string hostname) => $"city {hostname.Substring(3, 3)}, {hostname[..2]}, hostname {hostname}";

    internal static string[] LocationArguments(string selector)
    {
        if (selector == "any")
            return new[] { "any" };
        var match = Regex.Match(selector, @"\Acountry ([a-z]{2})\z");
        if (match.Success)
            return new[] { match.Groups[1].Value };
        match = Regex.Match(selector, @"\Acity ([a-z0-9]{3}), ([a-z]{2})(?:, hostname ([a-z0-9-]+))?\z");
        if (!match.Success)
            throw new InvalidOperationException("此 Mullvad 位置选择类型无法通过已审核 CLI 恢复。");
        var country = match.Groups[2].Value;
        var city = match.Groups[1].Value;
        var host = match.Groups[3].Value;
        if (host.Length == 0)
            return new[] { country, city };
        if (!RelayHostname.IsMatch(host) || !host.StartsWith($"{country}-{city}-", StringComparison.Ordinal))
            throw new InvalidOperationException("Mullvad 返回的位置与节点名称不一致。");
        return new[] { country, city, host };
    }

    private static bool MatchesSelector(string selector, string hostname)
    {
        var args = LocationArguments(selector);
        return args.Length switch
        {
            1 => args[0] == "any" || hostname.StartsWith(args[0] + "-", StringComparison.Ordinal),
            2 => hostname.StartsWith($"{args[0]}-{args[1]}-", StringComparison.Ordinal),
            3 => args[2] == hostname,
            _ => false
        };
    }

    private sealed record SelectionFilters(string Providers, string Ownership)
    {
        internal bool Allows(Relay relay) =>
            (Providers == "any" || Providers[12..].Split(", ").Contains(relay.Provider, StringComparer.Ordinal)) &&
            (Ownership == "any" || (Ownership == "Mullvad-owned servers") == relay.Owned);
    }

    private sealed record RelayPolicy(string Location, string Fingerprint, bool LockdownEnabled, SelectionFilters Filters,
        string AntiCensorshipMode, int? WireguardPort);

    private static string? UniqueField(string output, string label)
    {
        var fields = Lines(output).Select(line => line.Split(':', 2))
            .Where(parts => parts.Length == 2 && parts[0].Trim() == label)
            .Select(parts => parts[1].Trim()).Take(2).ToArray();
        return fields.Length == 1 ? fields[0] : null;
    }

    internal static string ParseAntiCensorshipMode(string output)
    {
        var mode = UniqueField(output, "mode");
        if (mode is "auto" or "off" or "udp2tcp" or "shadowsocks" or "quic" or "lwo") return mode;
        if (mode == "wireguard port") return "wireguard-port";
        throw new InvalidOperationException("无法识别 Mullvad 当前设置的混淆模式。");
    }

    internal static int? ParseWireguardPort(string output)
    {
        var value = UniqueField(output, "wireguard-port settings");
        if (value == "any port") return null;
        if (value is not null && Regex.IsMatch(value, @"\Aport [1-9][0-9]{0,4}\z", RegexOptions.CultureInvariant) &&
            ushort.TryParse(value.AsSpan(5), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var port)) return port;
        throw new InvalidOperationException("无法识别 Mullvad 设置的 WireGuard 端口。");
    }

    private static SelectionFilters ParseFilters(string constraints)
    {
        var providers = Field(constraints, "Provider(s)");
        var ownership = Field(constraints, "Ownership");
        if (providers is null || (providers != "any" && !providers.StartsWith("provider(s) ", StringComparison.Ordinal)) ||
            ownership is not ("any" or "Mullvad-owned servers" or "rented servers"))
            throw new InvalidOperationException("无法安全识别 Mullvad 当前的节点选择约束。");
        return new(providers, ownership);
    }

    private async Task<RelayPolicy> ReadPolicyAsync(CancellationToken cancellationToken)
    {
        var constraintsTask = ReadAsync(cancellationToken, "relay", "get");
        var lockdownTask = ReadAsync(cancellationToken, "lockdown-mode", "get");
        var splitTask = ReadAsync(cancellationToken, "split-tunnel", "get");
        var antiCensorshipTask = ReadAsync(cancellationToken, "anti-censorship", "get");
        var tunnelTask = ReadAsync(cancellationToken, "tunnel", "get");
        var dnsTask = ReadAsync(cancellationToken, "dns", "get");
        var overridesTask = ReadAsync(cancellationToken, "relay", "override", "get");
        await Task.WhenAll(constraintsTask, lockdownTask, splitTask, antiCensorshipTask, tunnelTask, dnsTask, overridesTask);

        var constraints = constraintsTask.Result;
        var location = Field(constraints, "Location");
        if (location is null || !constraints.StartsWith("Generic constraints", StringComparison.Ordinal))
            throw new InvalidOperationException("当前使用自定义中继或未知约束格式。");
        _ = LocationArguments(location);
        var filters = ParseFilters(constraints);
        if (Field(constraints, "Multihop state") is not ("enabled" or "disabled") ||
            Field(constraints, "IP protocol") is null)
            throw new InvalidOperationException("无法安全识别 Mullvad 当前的节点选择约束。");

        var lockdown = Field(lockdownTask.Result, "Block traffic when the VPN is disconnected");
        if (lockdown is not ("on" or "off"))
            throw new InvalidOperationException("无法确认 Mullvad Lockdown 状态。");
        var mode = ParseAntiCensorshipMode(antiCensorshipTask.Result);
        var wireguardPort = mode == "wireguard-port" ? ParseWireguardPort(antiCensorshipTask.Result) : null;
        if (string.IsNullOrWhiteSpace(tunnelTask.Result) ||
            Field(dnsTask.Result, "Custom DNS") is not ("no" or "yes"))
            throw new InvalidOperationException("无法确认 Mullvad 隧道及 DNS 选项格式。");

        if (!string.IsNullOrWhiteSpace(overridesTask.Result))
            throw new InvalidOperationException("当前配置了中继地址覆盖，无法安全评估其他节点。");

        var providerSet = filters.Providers == "any" ? "any" : Canonical(filters.Providers[12..].Split(", "));
        var nonLocationConstraints = Lines(constraints).Where(x =>
            !x.TrimStart().StartsWith("Location:", StringComparison.Ordinal) &&
            !x.TrimStart().StartsWith("Provider(s):", StringComparison.Ordinal));
        var policy = JsonSerializer.Serialize(new[]
        {
            Canonical(nonLocationConstraints), providerSet, lockdown, ParseSplitTunnel(splitTask.Result),
            Canonical(Lines(antiCensorshipTask.Result)), Field(tunnelTask.Result, "MTU"),
            Field(tunnelTask.Result, "Quantum resistance"), Field(tunnelTask.Result, "DAITA"),
            Field(tunnelTask.Result, "Rotation interval"), Field(tunnelTask.Result, "Allowed IPs"),
            Field(tunnelTask.Result, "IPv6"), string.Join('\n', Lines(dnsTask.Result).Select(x => x.Trim()))
        });
        return new(location, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(policy))), lockdown == "on", filters, mode, wireguardPort);
    }

    private static string ParseSplitTunnel(string source)
    {
        var split = Field(source, "Split tunneling state");
        if (split is not ("on" or "off"))
            throw new InvalidOperationException("无法确认 Mullvad 分流选项，网络请求已停止。");
        var rows = Lines(source).ToArray();
        var excludedStart = Array.FindIndex(rows, x => x.Trim() == "Excluded applications:");
        if (split == "on" && excludedStart < 0 && rows.Length > 1)
            throw new InvalidOperationException("无法识别 Mullvad 分流排除项，网络请求已停止。");
        var exclusions = excludedStart < 0 ? Array.Empty<string>() : rows.Skip(excludedStart + 1).ToArray();
        var appPath = Environment.ProcessPath;
        if (split == "on" && (appPath is null || exclusions.Any(x =>
                Path.GetFileName(x.Trim().Trim('"')).Equals(Path.GetFileName(appPath), StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("优选助手在 Mullvad 分流排除项内，网络请求已停止。");
        return split + "\n" + Canonical(exclusions);
    }

    private static string Canonical(IEnumerable<string> lines)
        => string.Join('\n', lines.Select(x => x.Trim()).OrderBy(x => x, StringComparer.Ordinal));

    private static IEnumerable<string> Lines(string value)
        => value.Split('\n').Select(x => x.TrimEnd('\r')).Where(x => !string.IsNullOrWhiteSpace(x));

    private static string? Field(string source, string label)
    {
        foreach (var line in Lines(source))
        {
            var separator = line.IndexOf(':');
            if (separator >= 0 && line[..separator].Trim() == label)
                return line[(separator + 1)..].Trim();
        }
        return null;
    }

    private static JsonElement Get(JsonElement element, string key)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    private static string? GetString(JsonElement element, string key)
    {
        var value = Get(element, key);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private Task<string> ReadAsync(CancellationToken cancellationToken, params string[] args)
        => RunCliAsync(cancellationToken, args);

    private async Task<string> RunCliAsync(CancellationToken cancellationToken, string[] args)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var exe = TrustedExecutable();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(MullvadCommandException.TimeoutSeconds));
        var start = new ProcessStartInfo(exe.Path)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(exe.Path)!
        };
        start.Environment.Remove("MULLVAD_RPC_SOCKET_PATH");
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw MullvadCommandException.LaunchFailed();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(stdout, stderr).WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill();
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            cancellationToken.ThrowIfCancellationRequested();
            throw MullvadCommandException.Timeout();
        }

        if (process.ExitCode != 0)
            throw MullvadCommandException.Exit(process.ExitCode, stderr.Result);
        if (stdout.Result.Length > 2_000_000)
            throw MullvadCommandException.Oversized();
        return stdout.Result;
    }

    private sealed record ExecutableStamp(string Path, long Length, DateTime Modified);

    private ExecutableStamp TrustedExecutable()
    {
        if (!OperatingSystem.IsWindows())
            throw new InvalidOperationException("此程序仅支持 Windows 版 Mullvad。");
        lock (trustLock)
        {
            if (trusted is not null)
            {
                var last = new FileInfo(trusted.Path);
                if (last.Exists && last.Length == trusted.Length && last.LastWriteTimeUtc == trusted.Modified)
                    return trusted;
                trusted = null;
            }

            foreach (var path in InstalledExecutables().Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var file = new FileInfo(path);
                if (file.Exists && HasMullvadSignature(file.FullName))
                {
                    trusted = new(file.FullName, file.Length, file.LastWriteTimeUtc);
                    return trusted;
                }
            }
            throw MullvadCommandException.Untrusted();
        }
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<string> InstalledExecutables()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\MullvadVPN");
        if (key?.GetValue("ImagePath") is string imagePath)
        {
            var match = Regex.Match(imagePath, @"\A\s*""?([^""\r\n]+?\\mullvad-daemon\.exe)(?:""|\s|\z)", RegexOptions.IgnoreCase);
            if (match.Success && Path.IsPathFullyQualified(match.Groups[1].Value))
                yield return Path.Combine(Path.GetDirectoryName(match.Groups[1].Value)!, "mullvad.exe");
        }

        var directory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(directory) && Path.IsPathFullyQualified(directory))
            yield return Path.Combine(directory, "Mullvad VPN", "resources", "mullvad.exe");
    }

    private static bool HasMullvadSignature(string path)
    {
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = path };
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        try
        {
            Marshal.StructureToPtr(file, pointer, false);
            var trust = new TrustData
            {
                Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = 2, UnionChoice = 1, File = pointer,
                Flags = 0x1000 | 0x10 // Cache-only verification and no revocation network lookup.
            };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
            if (WinVerifyTrust(new IntPtr(-1), ref action, ref trust) != 0)
                return false;
            using var signature = X509Certificate.CreateFromSignedFile(path);
            using var certificate = new X509Certificate2(signature);
            return certificate.GetNameInfo(X509NameType.SimpleName, false) == "Mullvad VPN AB";
        }
        catch (CryptographicException)
        {
            return false;
        }
        finally
        {
            Marshal.DestroyStructure<TrustFile>(pointer);
            Marshal.FreeHGlobal(pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile
    {
        internal uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] internal string Path;
        internal IntPtr FileHandle;
        internal IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        internal uint Size;
        internal IntPtr PolicyCallbackData;
        internal IntPtr ClientData;
        internal uint UiChoice;
        internal uint RevocationChecks;
        internal uint UnionChoice;
        internal IntPtr File;
        internal uint StateAction;
        internal IntPtr StateData;
        internal IntPtr UrlReference;
        internal uint Flags;
        internal uint UiContext;
        internal IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int WinVerifyTrust(IntPtr owner, ref Guid action, ref TrustData trust);
}
