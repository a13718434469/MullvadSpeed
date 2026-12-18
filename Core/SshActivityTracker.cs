using System.Diagnostics;

namespace MullvadSpeed.Core;

internal sealed class SshActivityTracker
{
    private IReadOnlyDictionary<(int Pid, string Source), SshProcessSample>? _previous;
    private long _lastSample;

    internal string? Observe(IReadOnlyDictionary<(int Pid, string Source), SshProcessSample> counters,
        bool incomplete, long timestamp, bool commit = true)
    {
        string? reason = null;
        if (incomplete) reason = "无法确认 SSH 活动，正在等待有效读数。";
        else foreach (var (key, sample) in counters)
        {
            if (_previous is null || timestamp < _lastSample || timestamp - _lastSample > 12L * Stopwatch.Frequency ||
                !_previous.TryGetValue(key, out var old) || old.Created != sample.Created ||
                old.ReadBytes > sample.ReadBytes || old.WrittenBytes > sample.WrittenBytes || old.OtherBytes > sample.OtherBytes)
                reason ??= "正在确认 SSH 会话是否空闲。";
            else if (old != sample)
            {
                reason = "SSH 有收发或进程 I/O 活动，等待空闲。";
                break;
            }
        }
        if (commit)
        {
            _previous = incomplete ? null : counters;
            _lastSample = timestamp;
        }
        return reason;
    }
}
