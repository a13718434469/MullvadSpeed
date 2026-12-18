using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace MullvadSpeed.Core;

public sealed record PingSample(double? MedianMs, int Sent, int Received)
{
    internal static PingSample Summarize(IReadOnlyList<double?> samples)
    {
        var replies = samples.OfType<double>().Where(ms => double.IsFinite(ms) && ms >= 0).OrderBy(ms => ms).ToArray();
        // A single reply is not a reliable latency estimate. Preserve loss counts separately.
        if (replies.Length < 2) return new(null, samples.Count, replies.Length);
        var lo = replies[(replies.Length - 1) / 2];
        var hi = replies[replies.Length / 2];
        return new(lo + (hi - lo) / 2, samples.Count, replies.Length);
    }
}

// Called only in an authorized measurement after the CLI has verified the actual exit.
// This measures the tunnel path to a common destination, not the relay's public endpoint.
public sealed class TunnelPing
{
    private const uint Destination = 0x01010101; // 1.1.1.1, IPv4 in network byte order
    private const uint TimeoutMs = 1000;
    private static readonly PingSample Unavailable = new(null, 0, 0);
    private readonly Func<CancellationToken, Task<VpnStatus>> _readStatus;

    public TunnelPing(Func<CancellationToken, Task<VpnStatus>> readStatus) =>
        _readStatus = readStatus ?? throw new ArgumentNullException(nameof(readStatus));

    public async Task<PingSample> MeasureAsync(string expectedHostname, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(expectedHostname)) return Unavailable;
        try
        {
            var before = await _readStatus(token).ConfigureAwait(false);
            RequireSameTunnel(expectedHostname, before, before);
            var path = BoundTransport.ResolveTunnel(before, expectedHostname);
            var results = new double?[3];
            for (int i = 0; i < results.Length; i++)
            {
                if (i != 0) await Task.Delay(100, token).ConfigureAwait(false);
                var current = i == 0 ? before : await _readStatus(token).ConfigureAwait(false);
                RequireSameTunnel(expectedHostname, before, current);
                // Wait for the bounded synchronous call to return even on cancellation:
                // no worker may continue sending probes after a restore has begun.
                results[i] = await Task.Run(() => Echo(current, expectedHostname, path, token), token)
                    .ConfigureAwait(false);
            }
            var after = await _readStatus(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            RequireSameTunnel(expectedHostname, before, after);
            RequireRoute(after, expectedHostname, path);
            return PingSample.Summarize(results);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or
            NotSupportedException or DllNotFoundException or EntryPointNotFoundException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            // No route, API or address: never fall back to an unbound Ping or DNS lookup.
            return Unavailable;
        }
    }

    internal static void RequireSameTunnel(string expected, VpnStatus before, VpnStatus current)
    {
        if (!before.Connected || !current.Connected || current.Hostname != expected ||
            current.Protocol != "WireGuard" || current.TunnelInterface != "Mullvad" ||
            !MullvadCli.SameTunnel(before, current) || !Equals(before.ConfirmedExitIpv4, current.ConfirmedExitIpv4) ||
            MullvadCli.ProtectionProblem(before, current, "auto") != null)
            throw new MeasurementPathException();
    }

    private static uint RequireRoute(VpnStatus status, string expected, (int Index, IPAddress Source) path)
    {
        var current = BoundTransport.ResolveTunnel(status, expected);
        if (current.Index != path.Index || !current.Source.Equals(path.Source))
            throw new MeasurementPathException();
        var source = BitConverter.ToUInt32(path.Source.GetAddressBytes(), 0);
        if (path.Index <= 0 || source == 0 || IPAddress.IsLoopback(path.Source) ||
            GetBestInterface(Destination, out var best) != 0 || best != path.Index ||
            GetBestRoute(Destination, source, out var route) != 0 || route.Index != best || route.Type is not (3 or 4))
            throw new IOException("ICMP 路由无法确认。");
        return source;
    }

    private static double? Echo(VpnStatus status, string expected, (int Index, IPAddress Source) path,
        CancellationToken token)
    {
        var handle = IcmpCreateFile();
        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) throw new Win32Exception();
        try
        {
            var request = RandomNumberGenerator.GetBytes(16);
            var reply = new byte[128]; // echo header, payload, ICMP error and IO_STATUS_BLOCK
            var source = RequireRoute(status, expected, path);
            token.ThrowIfCancellationRequested();
            var count = IcmpSendEcho2Ex(handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, source, Destination,
                request, (ushort)request.Length, IntPtr.Zero, reply, (uint)reply.Length, TimeoutMs);
            int error = Marshal.GetLastPInvokeError();
            token.ThrowIfCancellationRequested();
            RequireRoute(status, expected, path);
            if (count == 0)
            {
                if (error == 11010) return null; // IP_REQ_TIMED_OUT
                throw new Win32Exception(error);
            }
            // ICMP_ECHO_REPLY and ICMP_ECHO_REPLY32 share this fixed prefix.
            if (BitConverter.ToUInt32(reply, 0) != Destination || BitConverter.ToUInt32(reply, 4) != 0 ||
                BitConverter.ToUInt16(reply, 12) != request.Length) return null;
            return BitConverter.ToUInt32(reply, 8);
        }
        finally { IcmpCloseHandle(handle); }
    }

    // MIB_IPFORWARDROW has fourteen 32-bit fields, including two unions of DWORDs.
    [StructLayout(LayoutKind.Explicit, Size = 56)]
    private struct Route
    {
        [FieldOffset(16)] public uint Index;
        [FieldOffset(20)] public uint Type;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetBestInterface(uint destination, out uint index);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetBestRoute(uint destination, uint source, out Route route);

    [DllImport("iphlpapi.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr IcmpCreateFile();

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool IcmpCloseHandle(IntPtr handle);

    [DllImport("iphlpapi.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint IcmpSendEcho2Ex(IntPtr handle, IntPtr evt, IntPtr apc, IntPtr context,
        uint source, uint destination, byte[] request, ushort requestSize, IntPtr options,
        [Out] byte[] reply, uint replySize, uint timeout);
}
