using MullvadSpeed.Core;

internal static class RelayCityChecks
{
    internal static void Run()
    {
        static string Server(string name) => $"\t\t{name} (192.0.2.1) - hosted by Example (rented)\n";
        var list = "Australia (au)\n\tSydney (syd) @ -33.86148°N, 151.20548°W\n" +
            Server("au-syd-wg-001") + Server("au-syd-wg-002") + Server("au-syd-wg-002") +
            "Example (xa)\n\tExample West (wst) @ 34.05224°N, -118.24368°W\n" + Server("xa-wst-wg-903") +
            "USA (us)\n" +
            "\tNull Island (nul) @ 0, 0\n" + Server("us-nul-wg-001") +
            "\tMissing (mis) @ unknown\n" + Server("us-mis-wg-001") +
            "\tOutside (out) @ 91, 0\n" + Server("us-out-wg-001") +
            "\tInvalid (inv) @ 0, -181\n" + Server("us-inv-wg-001");
        var relays = MullvadCli.ParseRelays(list);
        var cities = MullvadCli.RelayCities(relays);
        if (cities.Count != 3 || cities[0] is not { CountryCode: "au", CityCode: "syd", Country: "Australia",
                City: "Sydney", Latitude: -33.86148, Longitude: 151.20548, Count: 2 } ||
            cities[1].Longitude != -118.24368 || cities[1].Latitude != 34.05224 ||
            cities[2].Latitude != 0 || cities[2].Longitude != 0 ||
            MullvadCli.RelayCities(relays.Where(r => r.Hostname != "au-syd-wg-002"))[0].Count != 1)
            throw new InvalidOperationException("Incorrect city positions or relay counts.");
        Console.WriteLine("PASS signed relay city coordinates, filtered counts and invalid location fallback");
        var first = relays.Single(r => r.Hostname == "au-syd-wg-001");
        var second = relays.Single(r => r.Hostname == "au-syd-wg-002") with { Provider = "Other" };
        var foreign = first with { CountryCode = "gb", Country = "UK", Hostname = "gb-syd-wg-001" };
        var grouped = MullvadCli.RelayCities(new[] { second, foreign, first, second });
        if (grouped.Count != 2 || grouped.Any(c => c.Count != c.Relays.Count) ||
            !grouped[0].Relays.SequenceEqual(new[] { first, second }) || grouped[1].Relays.Single() != foreign ||
            MullvadCli.RelayCities(new[] { second, first }.Where(r => r.Provider == "Example")).Single().Relays.Single() != first)
            throw new InvalidOperationException("The city must expose only its allowed relays, ordered and unique.");
        Console.WriteLine("PASS city relay membership, provider filtering, country isolation, order and deduplication");
    }
}
