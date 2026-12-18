using System.Text.Json;
using MullvadSpeed.Core;

internal static class CandidateChecks
{
    internal static void CheckPersistedRetry(DiskState state, string failedHost)
    {
        var saved = state.CandidateRetries.Single();
        Check(saved.Hostname == failedHost && saved.Context == state.Results.Last().Context &&
            saved.RetryAt > DateTimeOffset.Now.AddHours(5), "failed relay persisted for its network");
    }

    internal static void CheckSelection(MeasurementResult result, DateTimeOffset now)
    {
        Relay Make(string host, string country, string city) =>
            new(host, country, city, "provider", true) { CountryCode = country, CityCode = city };
        var current = Make("xa-wst-wg-101", "xa", "wst");
        var nearby = Make("xa-wst-wg-102", "xa", "wst");
        var proven = Make("de-fra-wg-101", "de", "fra");
        var unexplored = Make("jp-tyo-wg-101", "jp", "tyo");
        var relays = new[] { current, nearby, proven, unexplored };
        var history = new[] { new ResultRow(proven, "wifi", now.Hour, result) };
        var retries = new[] { new CandidateRetry("wifi", proven.Hostname, now.AddHours(6)) };

        var selected = Engine.Select(relays, history, "wifi", current.Hostname, 2, now, new(), retries);
        Check(selected.SequenceEqual(new[] { nearby, unexplored }), "defer failed relay, favor known city, explore new country");
        Check(Engine.Select(relays, history, "wifi", current.Hostname, 2, now.AddHours(6), new(), retries)
            .SequenceEqual(new[] { proven, unexplored }), "expired retry restores measured relay priority");
        Check(Engine.Select(relays, history, "mobile", current.Hostname, 3, now, new(), retries).Contains(proven),
            "failure on wifi does not exclude relay on mobile");
        Check(JsonSerializer.Deserialize<DiskState>("{}")!.CandidateRetries.Length == 0, "pre-upgrade state accepts absent retry history");
        Console.WriteLine("PASS per-network candidate retry, region preference, global exploration and old state");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
