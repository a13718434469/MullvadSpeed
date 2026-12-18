using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MullvadSpeed.App;

internal static class MullvadFollower
{
    private const string ClientImage = "Mullvad VPN.exe";
    private const string AssistantImage = "MullvadSpeed.exe";
    private const int StartAttempts = 3;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    internal static int? Probe() =>
        TryGetContext(out var context) ? FindClient(context, new())?.Id : null;

    internal static void Run()
    {
        var assistant = Environment.ProcessPath;
        if (assistant is null || !Path.IsPathFullyQualified(assistant) ||
            !Path.GetFileName(assistant).Equals(AssistantImage, StringComparison.OrdinalIgnoreCase) ||
            !TryGetContext(out var context))
            return;

        using var user = WindowsIdentity.GetCurrent();
        if (user.User is null)
            return;
        using var singleton = new Mutex(true, $@"Local\MullvadSpeed.Follower.{user.User.Value}.{context.Session}", out var first);
        if (!first)
            return;

        var helpers = new HashSet<ProcessKey>();
        var attempts = new Dictionary<ProcessKey, int>();
        while (true)
        {
            var current = FindClient(context, helpers);
            // Keep the generation recorded even if the tray exits or is already open.
            if (current is { } client)
            {
                var used = attempts.GetValueOrDefault(client);
                if (used < StartAttempts)
                    attempts[client] = StartTray(assistant) ? StartAttempts : used + 1;
            }
            Thread.Sleep(PollInterval);
        }
    }

    private static bool StartTray(string assistant)
    {
        var start = new ProcessStartInfo(assistant)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(assistant)!
        };
        start.ArgumentList.Add("--tray");
        try
        {
            using var tray = Process.Start(start);
            return tray is not null;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException) { return false; }
    }

    private static bool TryGetContext(out ClientContext context)
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!Path.IsPathFullyQualified(programFiles) ||
            !ProcessIdToSessionId((uint)Environment.ProcessId, out var session) || session == 0)
        {
            context = default;
            return false;
        }
        context = new(Path.Combine(programFiles, "Mullvad VPN", ClientImage), session);
        return true;
    }

    private static ProcessKey? FindClient(ClientContext context, HashSet<ProcessKey> knownHelpers)
    {
        using var snapshot = CreateToolhelp32Snapshot(0x00000002, 0); // TH32CS_SNAPPROCESS
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (snapshot.IsInvalid || !Process32First(snapshot, ref entry))
            return null;

        var candidates = new Dictionary<int, Candidate>();
        do
        {
            if (!ClientImage.Equals(entry.Image, StringComparison.OrdinalIgnoreCase))
                continue;
            var key = ReadClient(entry.Id, context);
            if (key is { } client)
                candidates[client.Id] = new(client, (int)entry.ParentId);
        }
        while (Process32Next(snapshot, ref entry));

        var main = SelectMain(candidates, knownHelpers);
        return main is { } found && ReadClient((uint)found.Id, context) == found ? found : null;
    }

    internal static ProcessKey? SelectMain(IReadOnlyDictionary<int, Candidate> candidates, HashSet<ProcessKey> knownHelpers)
    {
        // Electron helpers share the official executable path. A helper remains excluded
        // if its verified parent exited between snapshots.
        knownHelpers.IntersectWith(candidates.Values.Select(x => x.Key));
        ProcessKey? main = null;
        foreach (var candidate in candidates.Values)
        {
            if (candidates.TryGetValue(candidate.ParentId, out var parent) && parent.Key.Created <= candidate.Key.Created)
                knownHelpers.Add(candidate.Key);
            if (!knownHelpers.Contains(candidate.Key) &&
                (main is null || candidate.Key.Created < main.Value.Created ||
                 candidate.Key.Created == main.Value.Created && candidate.Key.Id < main.Value.Id))
                main = candidate.Key;
        }
        return main;
    }

    private static ProcessKey? ReadClient(uint id, ClientContext context)
    {
        // The session and executable path are validated against the same open process.
        using var handle = OpenProcess(0x00101000, false, id); // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
        if (handle.IsInvalid || !ProcessIdToSessionId(id, out var session) || session != context.Session)
            return null;
        var path = new StringBuilder(1024);
        var capacity = (uint)path.Capacity;
        if (!QueryFullProcessImageName(handle, 0, path, ref capacity) ||
            !path.ToString().Equals(context.ImagePath, StringComparison.OrdinalIgnoreCase) ||
            !GetProcessTimes(handle, out var created, out _, out _, out _) ||
            WaitForSingleObject(handle, 0) != 0x00000102) // WAIT_TIMEOUT: process is still running
            return null;
        return new((int)id, created);
    }

    private readonly record struct ClientContext(string ImagePath, uint Session);
    internal readonly record struct ProcessKey(int Id, long Created);
    internal readonly record struct Candidate(ProcessKey Key, int ParentId);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        internal uint Size;
        internal uint Usage;
        internal uint Id;
        internal UIntPtr Heap;
        internal uint ModuleId;
        internal uint ThreadCount;
        internal uint ParentId;
        internal int BasePriority;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Image;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeFileHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeFileHandle process, uint flags, StringBuilder path, ref uint length);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeFileHandle process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle handle, uint timeout);
}
