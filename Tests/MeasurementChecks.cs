using System.Net;
using System.Net.Http.Headers;
using MullvadSpeed.Core;

internal static class MeasurementChecks
{
    public static async Task RunAsync()
    {
        var options = new ThroughputOptions(1, 2, 6, 1, 2, 4, 3);
        int reservationsReported = 0;
        int verifications = 0;
        var budget = new TrafficBudget(options.DeepMaximumBytes, _ => Interlocked.Increment(ref reservationsReported));
        var measurer = new ThroughputMeasurer(() => new Fixture(),
            _ => Task.FromResult(Interlocked.Increment(ref verifications) > 0), options);

        MeasurementResult deep = await measurer.MeasureAsync(true, budget, default);
        Pass(deep.MinimalSucceeded && deep.SuitableForSwitch && deep.Sources.Length == 2,
            "Two-source deep test and evidence from single and parallel downloads");
        Pass(deep.FailedRequests == 0 && deep.TotalRequests == 9 && reservationsReported == 9 && verifications == 7,
            "Phase path checks and committed-transfer callbacks");
        Pass(deep.Bytes == options.DeepMaximumBytes && budget.UsedBytes == deep.Bytes && budget.RemainingBytes == 0,
            "Exact application payload accounting across parallel downloads and upload");
        Pass(deep.Download.PeakMbps >= deep.Download.MedianMbps && deep.Download.P10Mbps > 0 && deep.Upload?.MedianMbps > 0,
            "Throughput statistics and acknowledged upload");

        MeasurementResult baseline = deep with { Upload = null };
        Pass(MeasurementScoring.Compare(baseline, baseline)?.Improvement == 0, "Identical speeds have zero improvement");
        MeasurementResult faster = baseline with
        {
            Sources = baseline.Sources.Select(source => source with
                { Single = Scale(source.Single, 1.3), Parallel = Scale(source.Parallel, 1.3) }).ToArray()
        };
        Pass(MeasurementScoring.Compare(baseline, faster)?.Improvement is > 0.299 and < 0.301,
            "Matched source comparison reflects stable 30% speed improvement");
        MeasurementResult oneSource = baseline with { Sources = baseline.Sources.Take(1).ToArray() };
        Pass(MeasurementScoring.Compare(baseline, oneSource) is null, "A single valid source cannot authorize switching");

        var tooFast = new ThroughputMeasurer(() => new Fixture(FixtureBehavior.Instant), _ => Task.FromResult(true), options);
        MeasurementResult shortDeep = await tooFast.MeasureAsync(true, new TrafficBudget(options.DeepMaximumBytes), default);
        Pass(shortDeep.MinimalSucceeded && !shortDeep.SuitableForSwitch && shortDeep.Notes.Any(note => note.Contains("过短")),
            "A byte-capped fast test with short evidence cannot authorize switching");

        var broken = new ThroughputMeasurer(() => new Fixture(FixtureBehavior.CachedAndRateLimited),
            _ => Task.FromResult(true), options);
        MeasurementResult degraded = await broken.MeasureAsync(false, new TrafficBudget(options.QuickMaximumBytes), default);
        Pass(!degraded.MinimalSucceeded && degraded.FailedRequests == 2 && degraded.Bytes == 0 &&
            degraded.Notes.Any(note => note.Contains("HTTP 429")) && degraded.Notes.Any(note => note.Contains("缓存")),
            "Cached and rate-limited responses are rejected without reading payloads");

        var ignoresRange = new ThroughputMeasurer(() => new Fixture(FixtureBehavior.IgnoreRange),
            _ => Task.FromResult(true), options);
        MeasurementResult rangeFallback = await ignoresRange.MeasureAsync(false, new TrafficBudget(options.QuickMaximumBytes), default);
        Pass(rangeFallback.MinimalSucceeded && rangeFallback.Bytes == options.QuickMaximumBytes &&
            rangeFallback.Notes.Any(note => note.Contains("小文件")), "A source ignoring byte ranges uses bounded smaller files");

        MeasurementResult insufficient = await measurer.MeasureAsync(false, new TrafficBudget(64), default);
        Pass(insufficient.TotalRequests == 0 && insufficient.Bytes == 0 && insufficient.Notes.Length == 2,
            "An insufficient budget prevents issuing payload requests");

        bool handlerCreated = false;
        var blocked = new ThroughputMeasurer(() => { handlerCreated = true; return new Fixture(); },
            _ => Task.FromResult(false), options);
        try
        {
            await blocked.MeasureAsync(false, new TrafficBudget(options.QuickMaximumBytes), default);
            throw new InvalidOperationException("An unverified path was accepted.");
        }
        catch (MeasurementPathException)
        {
            Pass(!handlerCreated, "A path verification failure stops before creating the HTTP handler");
        }

        var cancelledBudget = new TrafficBudget(options.QuickMaximumBytes);
        using var cancellation = new CancellationTokenSource();
        var cancelling = new ThroughputMeasurer(() => new Fixture(cancelAfterFirstRead: cancellation),
            _ => Task.FromResult(true), options);
        try
        {
            await cancelling.MeasureAsync(false, cancelledBudget, cancellation.Token);
            throw new InvalidOperationException("Measurement ignored cancellation.");
        }
        catch (OperationCanceledException)
        {
            Pass(cancelledBudget.UsedBytes > 0 && cancelledBudget.RemainingBytes + cancelledBudget.UsedBytes == options.QuickMaximumBytes,
                "Cancellation preserves byte accounting after a partial response");
        }
    }

    private static void Pass(bool result, string label)
    {
        if (!result) throw new InvalidOperationException(label);
        Console.WriteLine($"PASS {label}");
    }

    private static SpeedStats Scale(SpeedStats stats, double ratio) => stats with
    {
        MeanMbps = stats.MeanMbps * ratio,
        MedianMbps = stats.MedianMbps * ratio,
        P10Mbps = stats.P10Mbps * ratio
    };

    private enum FixtureBehavior { Slow, Instant, CachedAndRateLimited, IgnoreRange }

    private sealed class Fixture : HttpMessageHandler
    {
        private readonly FixtureBehavior behavior;
        private readonly CancellationTokenSource? cancelAfterFirstRead;

        public Fixture(FixtureBehavior behavior = FixtureBehavior.Slow, CancellationTokenSource? cancelAfterFirstRead = null)
        {
            this.behavior = behavior;
            this.cancelAfterFirstRead = cancelAfterFirstRead;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri ?? throw new InvalidOperationException("Missing fixture URI.");
            bool cloud = uri.Host == "speed.cloudflare.com";
            if (request.Method == HttpMethod.Post)
            {
                await request.Content!.CopyToAsync(Stream.Null, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (behavior == FixtureBehavior.CachedAndRateLimited && cloud)
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests);

            RangeItemHeaderValue? range = request.Headers.Range?.Ranges.Single();
            if (behavior == FixtureBehavior.IgnoreRange && range is not null)
            {
                var ignored = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Array.Empty<byte>()) };
                ignored.Content.Headers.ContentLength = 100 * ThroughputOptions.MiB;
                return ignored;
            }

            int length = cloud ? int.Parse(uri.Query.Split('&')[0].Split('=')[1]) : range is null
                ? int.Parse(Path.GetFileName(uri.AbsolutePath).Split('M')[0]) * ThroughputOptions.MiB
                : (int)(range.To!.Value - range.From!.Value) + 1;
            int delay = behavior == FixtureBehavior.Slow ? 60 : 0;
            var response = new HttpResponseMessage(range is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(new FixtureStream(length, delay, cancelAfterFirstRead))
            };
            response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/octet-stream");
            if (range is not null)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(range.From!.Value, range.To!.Value,
                    100 * ThroughputOptions.MiB);
            if (behavior == FixtureBehavior.CachedAndRateLimited) response.Headers.Age = TimeSpan.FromSeconds(1);
            return response;
        }
    }

    private sealed class FixtureStream : MemoryStream
    {
        private readonly int delay;
        private readonly CancellationTokenSource? cancelAfterFirstRead;

        public FixtureStream(int length, int delay, CancellationTokenSource? cancelAfterFirstRead) : base(new byte[length])
        {
            this.delay = delay;
            this.cancelAfterFirstRead = cancelAfterFirstRead;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (delay != 0) await Task.Delay(delay, cancellationToken);
            int read = await base.ReadAsync(buffer, cancellationToken);
            cancelAfterFirstRead?.Cancel();
            return read;
        }
    }
}
