using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace MullvadSpeed.Core;

internal readonly record struct SshConnectionCounter(string ConnectionKey, ulong InBytes, ulong OutBytes);

internal static class SshTcpCounters
{
    // GetExtendedTcpTable returns OWNER_PID rows. The IPv4 lookup row is its
    // first 20 bytes. IPv6 lookup rows place the state before both endpoints.
    internal static bool TryRead(int family, IntPtr ownerPidRow, out SshConnectionCounter sample)
    {
        sample = default;
        if (ownerPidRow == IntPtr.Zero || family is not (2 or 23)) return false;
        var ipv6 = family == 23;
        var row = new byte[ipv6 ? 52 : 20];
        if (ipv6)
        {
            Marshal.Copy(ownerPidRow + 48, row, 0, 4);
            Marshal.Copy(ownerPidRow, row, 4, 48);
        }
        else Marshal.Copy(ownerPidRow, row, 0, row.Length);

        // Only the low word of each DWORD port is defined by Windows.
        Array.Clear(row, ipv6 ? 26 : 10, 2);
        Array.Clear(row, ipv6 ? 50 : 18, 2);
        const int data = 1; // TcpConnectionEstatsData
        byte enabled;
        DataStatistics stats;
        var error = ipv6
            ? GetPerTcp6ConnectionEStats(row, data, out enabled, 0, 1, IntPtr.Zero, 0, 0, out stats, 0, StatsSize)
            : GetPerTcpConnectionEStats(row, data, out enabled, 0, 1, IntPtr.Zero, 0, 0, out stats, 0, StatsSize);
        if (error != 0 || enabled != 1) return false;
        sample = new(Convert.ToHexString(SHA256.HashData(row)), stats.InBytes, stats.OutBytes);
        return true;
    }

    // Native TCP_ESTATS_DATA_ROD_v0 includes other fields through byte 95.
    private const int StatsSize = 96;
    [StructLayout(LayoutKind.Explicit, Size = StatsSize)]
    private struct DataStatistics
    {
        [FieldOffset(0)] public ulong OutBytes;
        [FieldOffset(16)] public ulong InBytes;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetPerTcpConnectionEStats([In] byte[] row, int type, out byte enabled,
        uint rwVersion, uint rwSize, IntPtr ros, uint rosVersion, uint rosSize, out DataStatistics rod,
        uint rodVersion, uint rodSize);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetPerTcp6ConnectionEStats([In] byte[] row, int type, out byte enabled,
        uint rwVersion, uint rwSize, IntPtr ros, uint rosVersion, uint rosSize, out DataStatistics rod,
        uint rodVersion, uint rodSize);
}
