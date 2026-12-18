using System.Diagnostics;
using MullvadSpeed.Core;

internal static class SshActivityChecks
{
    internal static void Run()
    {
        var tracker = new SshActivityTracker();
        var ssh = (Pid: 41, Source: "process");
        var second = (Pid: 53, Source: "process");
        var counters = new Dictionary<(int Pid, string Source), SshProcessSample>();
        long timestamp = Stopwatch.Frequency;
        void Observe(bool expectedProtection, string scenario, bool incomplete = false, bool commit = true, int seconds = 3)
        {
            timestamp += seconds * Stopwatch.Frequency;
            var snapshot = new Dictionary<(int Pid, string Source), SshProcessSample>(counters);
            if ((tracker.Observe(snapshot, incomplete, timestamp, commit) is not null) != expectedProtection)
                throw new InvalidOperationException("SSH activity: " + scenario);
        }

        Observe(false, "no SSH sessions");
        counters[ssh] = new(1000, 250, 500, 10);
        Observe(true, "new connection needs a baseline");
        Observe(false, "persistent idle session");
        counters[ssh] = counters[ssh] with { ReadBytes = 251 };
        Observe(true, "received a small payload");
        counters[ssh] = counters[ssh] with { WrittenBytes = 501 };
        Observe(true, "transmitted a small payload");
        counters[ssh] = counters[ssh] with { OtherBytes = 11 };
        Observe(true, "device I/O activity");
        Observe(false, "no more transfer");
        Console.WriteLine("PASS idle SSH, individual read/write/control byte increments and end of transfer");

        counters[ssh] = counters[ssh] with { ReadBytes = 2 };
        Observe(true, "counter reset");
        Observe(false, "stable after counter reset");
        counters[ssh] = counters[ssh] with { Created = 1010 };
        Observe(true, "PID reused with identical counters");
        Observe(false, "replacement is idle");
        var tcp = (ssh.Pid, Source: "tcp");
        counters[tcp] = counters[ssh];
        counters.Remove(ssh);
        Observe(true, "changing source requires a new baseline");
        Observe(false, "new source is stable");
        Observe(true, "long sleep breaks continuity", seconds: 20);
        Observe(false, "stable after wake");
        Console.WriteLine("PASS SSH PID reuse, counter reset, source changes and delayed sampling");

        counters[second] = new(900, 0, 0);
        Observe(true, "second connection appears");
        Observe(false, "both sessions idle");
        counters[second] = counters[second] with { WrittenBytes = 120 };
        Observe(true, "one active connection protects every session", commit: false);
        Observe(true, "preview does not consume the activity");
        Observe(false, "committed transfer is now idle");
        Observe(true, "incomplete sample defers switching", incomplete: true);
        counters.Clear();
        Observe(false, "all connections closed");
        counters[second] = new(950, 0, 0);
        Observe(true, "returning connection begins a fresh observation");
        Console.WriteLine("PASS multiple SSH sessions, incomplete counters and pre-switch preview");
    }
}
