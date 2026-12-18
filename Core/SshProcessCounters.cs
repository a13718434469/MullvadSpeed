using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MullvadSpeed.Core;

internal readonly record struct SshProcessSample(long Created, ulong ReadBytes, ulong WrittenBytes, ulong OtherBytes = 0);

internal static class SshProcessCounters
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    // Windows includes file, pipe and device I/O in these process totals.
    internal static bool TryRead(int processId, out SshProcessSample sample)
    {
        sample = default;
        if (processId <= 0) return false;
        using var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle.IsInvalid ||
            !GetProcessTimes(handle, out var created, out _, out _, out _) ||
            !GetProcessIoCounters(handle, out var counters))
            return false;

        sample = new(created, counters.ReadTransferCount, counters.WriteTransferCount, counters.OtherTransferCount);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit,
        int processId);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited,
        out long kernel, out long user);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(SafeProcessHandle process, out IoCounters counters);
}
