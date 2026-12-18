using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace MullvadSpeed.Core;

public sealed class TrafficBudget
{
    private readonly object gate = new();
    private readonly Action<long>? onBytes;
    private readonly long limitBytes;
    private long used;
    private long reserved;

    public TrafficBudget(long limitBytes, Action<long>? onBytes = null)
    {
        this.limitBytes = Math.Max(0, limitBytes);
        this.onBytes = onBytes;
    }

    public long UsedBytes { get { lock (gate) return used; } }
    internal bool HasOutstandingTransfer { get { lock (gate) return reserved > 0; } }
    public long RemainingBytes { get { lock (gate) return limitBytes - used - reserved; } }

    internal int Reserve(int desired)
    {
        lock (gate)
        {
            int bytes = (int)Math.Min(desired, limitBytes - used - reserved);
            reserved += bytes;
            return bytes;
        }
    }

    internal void Return(int reservation, int consumed)
    {
        lock (gate)
        {
            reserved -= reservation;
            used += consumed;
        }

        if (consumed > 0)
            onBytes?.Invoke(consumed);
    }
}

public sealed record ThroughputOptions(
    int QuickMiBPerSource = 12,
    int SingleMiBPerSource = 64,
    int ParallelMiBPerSource = 96,
    int UploadMiB = 12,
    int QuickSeconds = 5,
    int DeepSeconds = 14,
    int ParallelConnections = 3)
{
    public const int MiB = 1024 * 1024;
    public long QuickMaximumBytes => 2L * QuickMiBPerSource * MiB;
    public long DeepMaximumBytes => (2L * (SingleMiBPerSource + ParallelMiBPerSource) + UploadMiB) * MiB;

    internal void Validate()
    {
        if (QuickMiBPerSource is < 1 or > 128 || SingleMiBPerSource is < 2 or > 512 ||
            ParallelMiBPerSource is < 2 or > 768 || UploadMiB is < 0 or > 128 ||
            QuickSeconds is < 1 or > 30 || DeepSeconds < QuickSeconds || DeepSeconds > 60 ||
            ParallelConnections is < 2 or > 6)
            throw new ArgumentOutOfRangeException(nameof(ThroughputOptions));
    }
}

public sealed record SpeedStats(double MeanMbps, double MedianMbps, double P10Mbps,
    double PeakMbps, double Variation, int Samples, double ActiveSeconds = 0)
{
    public static SpeedStats Empty { get; } = new(0, 0, 0, 0, 0, 0);
}

public sealed record SourceMeasurement(string Name, SpeedStats Single, SpeedStats Parallel,
    int FailedRequests, int TotalRequests, bool SingleUsable, bool ParallelUsable, long Bytes)
{
    public bool HasDeepEvidence => SingleUsable && ParallelUsable && Single.Samples >= 2 && Parallel.Samples >= 2 &&
        Single.ActiveSeconds + Parallel.ActiveSeconds >= 3;
}

public sealed record MeasurementResult(DateTimeOffset At, SpeedStats Download, SpeedStats Single,
    SpeedStats Parallel, SpeedStats? Upload, int FailedRequests, int TotalRequests, long Bytes,
    string[] Notes, SourceMeasurement[] Sources, bool IsDeep)
{
    public PingSample? Ping { get; init; }
    public bool MinimalSucceeded => Sources.Length >= 2 && Sources.All(source => source.SingleUsable);
    public bool SuitableForSwitch => IsDeep && MinimalSucceeded && Sources.All(source => source.HasDeepEvidence);
}

public sealed class MeasurementPathException : Exception
{
    public MeasurementPathException() : base("无法确认测速流量经过预期的 Mullvad 出口。检测已停止。") { }
}

public sealed class ThroughputMeasurer
{
    private const int MaximumRequestBytes = 24_000_000;
    private const int MinimumRequestBytes = 64 * 1024;
    private const int BufferBytes = 64 * 1024;

    private sealed record Source(string Name, string Url, long StaticSize = 0);
    private sealed record Phase(SpeedStats Stats, long Bytes, int Attempts, int Failed, bool Usable, string[] Notes);
    private sealed record Transfer(int Bytes, bool Success, string? Issue, bool RetryWithoutRange = false);

    private static readonly Source[] Sources =
    {
        new("Cloudflare", "https://speed.cloudflare.com/__down"),
        new("OVHcloud Roubaix", "https://lil1-rbx.speedtest.network.ovh.net/files/100Mb.dat", 100L * ThroughputOptions.MiB)
    };

    private readonly Func<HttpMessageHandler> handlerFactory;
    private readonly Func<CancellationToken, Task<bool>> verifyPath;
    private readonly ThroughputOptions options;

    public ThroughputMeasurer(Func<HttpMessageHandler> handlerFactory,
        Func<CancellationToken, Task<bool>> verifyPath, ThroughputOptions? options = null)
    {
        this.handlerFactory = handlerFactory ?? throw new ArgumentNullException(nameof(handlerFactory));
        this.verifyPath = verifyPath ?? throw new ArgumentNullException(nameof(verifyPath));
        this.options = options ?? new ThroughputOptions();
        this.options.Validate();
    }

    public async Task<MeasurementResult> MeasureAsync(bool deep, TrafficBudget budget, CancellationToken cancellationToken)
    {
        await RequirePathAsync(cancellationToken).ConfigureAwait(false);
        using var client = new HttpClient(handlerFactory()) { Timeout = Timeout.InfiniteTimeSpan };
        var notes = new List<string>();
        var sourceResults = new List<SourceMeasurement>();
        int seconds = deep ? options.DeepSeconds : options.QuickSeconds;
        int singleMiB = deep ? options.SingleMiBPerSource : options.QuickMiBPerSource;
        int attempts = 0;
        int failed = 0;
        long bytes = 0;

        foreach (Source source in Sources)
        {
            Phase single = await RunDownloadAsync(client, source, singleMiB * ThroughputOptions.MiB,
                seconds, 1, budget, cancellationToken).ConfigureAwait(false);
            Phase? parallel = deep ? await RunDownloadAsync(client, source,
                options.ParallelMiBPerSource * ThroughputOptions.MiB, seconds, options.ParallelConnections,
                budget, cancellationToken).ConfigureAwait(false) : null;

            int sourceAttempts = single.Attempts + (parallel?.Attempts ?? 0);
            int sourceFailures = single.Failed + (parallel?.Failed ?? 0);
            long sourceBytes = single.Bytes + (parallel?.Bytes ?? 0);
            attempts += sourceAttempts;
            failed += sourceFailures;
            bytes += sourceBytes;
            notes.AddRange(single.Notes.Select(note => $"{source.Name} 单连接：{note}"));
            if (parallel is not null)
            {
                notes.AddRange(parallel.Notes.Select(note => $"{source.Name} 多连接：{note}"));
                if (single.Usable && parallel.Usable &&
                    (single.Stats.Samples < 2 || parallel.Stats.Samples < 2 ||
                     single.Stats.ActiveSeconds + parallel.Stats.ActiveSeconds < 3))
                    notes.Add($"{source.Name} 的传输观测时间过短，仅供参考。");
            }

            sourceResults.Add(new SourceMeasurement(source.Name, single.Stats, parallel?.Stats ?? SpeedStats.Empty,
                sourceFailures, sourceAttempts, single.Usable, parallel?.Usable ?? false, sourceBytes));
        }

        SpeedStats? upload = null;
        if (deep && options.UploadMiB > 0)
        {
            Phase phase = await RunUploadAsync(client, options.UploadMiB * ThroughputOptions.MiB, seconds,
                budget, cancellationToken).ConfigureAwait(false);
            upload = phase.Usable ? phase.Stats : null;
            attempts += phase.Attempts;
            failed += phase.Failed;
            bytes += phase.Bytes;
            notes.AddRange(phase.Notes.Select(note => $"Cloudflare 上传：{note}"));
        }

        await RequirePathAsync(cancellationToken).ConfigureAwait(false);
        AddBottleneckNote(sourceResults, notes);
        SpeedStats singleStats = Average(sourceResults.Where(source => source.SingleUsable).Select(source => source.Single));
        SpeedStats parallelStats = Average(sourceResults.Where(source => source.ParallelUsable).Select(source => source.Parallel));
        SpeedStats download = deep && parallelStats.Samples > 0 ? Combine(singleStats, parallelStats, 0.6) : singleStats;
        return new MeasurementResult(DateTimeOffset.Now, download, singleStats, parallelStats, upload, failed,
            attempts, bytes, notes.Distinct().ToArray(), sourceResults.ToArray(), deep);
    }

    private async Task RequirePathAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!await verifyPath(cancellationToken).ConfigureAwait(false))
            throw new MeasurementPathException();
    }

    private async Task<Phase> RunDownloadAsync(HttpClient client, Source source, int phaseBytes, int seconds,
        int lanes, TrafficBudget budget, CancellationToken cancellationToken)
    {
        if (budget.RemainingBytes < phaseBytes)
            return new Phase(SpeedStats.Empty, 0, 0, 0, false, new[] { "剩余流量预算不足以完成标准测试。" });

        await RequirePathAsync(cancellationToken).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        var timeline = new TransferTimeline();
        Task<List<Transfer>>[] workers = Enumerable.Range(0, lanes).Select(lane =>
            DownloadLaneAsync(client, source, phaseBytes / lanes + (lane < phaseBytes % lanes ? 1 : 0),
                budget, timeline, deadline.Token, cancellationToken)).ToArray();
        Transfer[] transfers = (await Task.WhenAll(workers).ConfigureAwait(false)).SelectMany(result => result).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        SpeedStats stats = timeline.Finish();
        return Summarize(transfers, stats);
    }

    private static Phase Summarize(Transfer[] transfers, SpeedStats stats)
    {
        int failed = transfers.Count(transfer => !transfer.Success);
        bool usable = stats.Samples > 0 && transfers.Any(transfer => transfer is { Success: true, Bytes: >= MinimumRequestBytes });
        return new Phase(stats, transfers.Sum(transfer => (long)transfer.Bytes), transfers.Length, failed, usable,
            transfers.Where(transfer => transfer.Issue is not null).Select(transfer => transfer.Issue!).Distinct().ToArray());
    }

    private static async Task<List<Transfer>> DownloadLaneAsync(HttpClient client, Source source, int laneBytes,
        TrafficBudget budget, TransferTimeline timeline, CancellationToken deadline, CancellationToken cancellationToken)
    {
        var transfers = new List<Transfer>();
        var buffer = new byte[BufferBytes];
        int remaining = laneBytes;
        bool useRange = source.StaticSize > 0;
        while (remaining >= MinimumRequestBytes && !deadline.IsCancellationRequested && transfers.Count < 40)
        {
            int requested = Math.Min(MaximumRequestBytes, remaining);
            if (source.StaticSize > 0 && !useRange)
            {
                if (remaining < ThroughputOptions.MiB) break;
                requested = (remaining >= 10 * ThroughputOptions.MiB ? 10 : 1) * ThroughputOptions.MiB;
            }
            int reserved = budget.Reserve(requested);
            if (reserved < requested)
            {
                budget.Return(reserved, 0);
                transfers.Add(new Transfer(0, false, "测速流量预算已用完。"));
                break;
            }

            Transfer transfer = await DownloadAsync(client, source, useRange, reserved, budget, timeline, buffer,
                deadline, cancellationToken).ConfigureAwait(false);
            transfers.Add(transfer);
            if (transfer.RetryWithoutRange)
            {
                useRange = false;
                continue;
            }
            remaining -= transfer.Bytes;
            if (!transfer.Success || transfer.Bytes < reserved)
                break;
        }

        return transfers;
    }

    private static async Task<Transfer> DownloadAsync(HttpClient client, Source source, bool useRange, int reserved,
        TrafficBudget budget, TransferTimeline timeline, byte[] buffer, CancellationToken deadline,
        CancellationToken cancellationToken)
    {
        int consumed = 0;
        long lastProgress = 0;
        try
        {
            string nonce = Guid.NewGuid().ToString("N");
            long start = useRange ? RandomNumberGenerator.GetInt32((int)(source.StaticSize - reserved + 1)) : 0;
            string query = source.StaticSize == 0 ? $"bytes={reserved.ToString(CultureInfo.InvariantCulture)}&" : "";
            string url = source.Url;
            if (source.StaticSize > 0 && !useRange)
            {
                int size = reserved / ThroughputOptions.MiB;
                url = new Uri(new Uri(url), $"{size.ToString(CultureInfo.InvariantCulture)}Mb.dat").AbsoluteUri;
            }
            using HttpRequestMessage request = Request(HttpMethod.Get, $"{url}?{query}ms_nonce={nonce}");
            if (useRange)
                request.Headers.Range = new RangeHeaderValue(start, start + reserved - 1);

            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                deadline).ConfigureAwait(false);
            string? issue = ValidateResponseHeaders(response);
            if (issue is not null)
                return new Transfer(0, false, issue);
            if (useRange && response.StatusCode == HttpStatusCode.OK &&
                response.Content.Headers.ContentLength == source.StaticSize)
                return new Transfer(0, true, "测速源未采用字节范围，改用已公布大小的小文件。", RetryWithoutRange: true);

            if (source.StaticSize > 0 && !useRange && response.Content.Headers.ContentLength != reserved)
                return new Transfer(0, false, "静态文件大小与公开规格不符，已丢弃。");

            issue = ValidateResponseLength(response, useRange ? source.StaticSize : 0, start, reserved);
            if (issue is not null)
                return new Transfer(0, false, issue);

            await using Stream body = await response.Content.ReadAsStreamAsync(deadline).ConfigureAwait(false);
            while (consumed < reserved)
            {
                int count = await body.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, reserved - consumed)),
                    deadline).ConfigureAwait(false);
                if (count == 0)
                    return new Transfer(consumed, false, "响应体提前结束。");
                consumed += count;
                timeline.Add(count);
                lastProgress = Stopwatch.GetTimestamp();
            }

            return new Transfer(consumed, true, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (lastProgress == 0)
                return new Transfer(consumed, false, "在测试时限内未收到下载数据。");
            if (SecondsBetween(lastProgress, Stopwatch.GetTimestamp()) >= 2.5)
                return new Transfer(consumed, false, "下载在测试时限结束前停止传输数据。");
            return new Transfer(consumed, true, null);
        }
        catch (HttpRequestException)
        {
            return new Transfer(consumed, false, "HTTPS 连接失败。");
        }
        catch (IOException)
        {
            return new Transfer(consumed, false, "HTTPS 传输中断。");
        }
        finally
        {
            budget.Return(reserved, consumed);
        }
    }

    private async Task<Phase> RunUploadAsync(HttpClient client, int limit, int seconds, TrafficBudget budget,
        CancellationToken cancellationToken)
    {
        if (budget.RemainingBytes < limit)
            return new Phase(SpeedStats.Empty, 0, 0, 0, false, new[] { "剩余流量预算不足以完成标准测试。" });

        await RequirePathAsync(cancellationToken).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        var transfers = new List<Transfer>();
        var rates = new List<double>();
        double time = 0;
        for (int remaining = limit; remaining > 0 && !deadline.IsCancellationRequested;)
        {
            int reserved = budget.Reserve(Math.Min(4 * ThroughputOptions.MiB, remaining));
            if (reserved == 0)
                break;

            using var content = new UploadContent(reserved);
            try
            {
                using HttpRequestMessage request = Request(HttpMethod.Post,
                    $"https://speed.cloudflare.com/__up?ms_nonce={Guid.NewGuid():N}");
                request.Content = content;
                using HttpResponseMessage response = await client.SendAsync(request,
                    HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                double elapsed = content.ElapsedSeconds;
                string? issue = StatusIssue(response);
                if (issue is not null || content.WrittenBytes != reserved || elapsed <= 0)
                {
                    transfers.Add(new Transfer(content.WrittenBytes, false, issue ?? "上传未获测速服务确认。"));
                    break;
                }

                time += elapsed;
                rates.Add(ToMbps(reserved, elapsed));
                transfers.Add(new Transfer(reserved, true, null));
                remaining -= reserved;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                transfers.Add(new Transfer(content.WrittenBytes, false, "在测试时限内未收到上传确认。"));
                break;
            }
            catch (HttpRequestException)
            {
                transfers.Add(new Transfer(content.WrittenBytes, false, "HTTPS 上传连接失败。"));
                break;
            }
            catch (IOException)
            {
                transfers.Add(new Transfer(content.WrittenBytes, false, "HTTPS 上传中断。"));
                break;
            }
            finally
            {
                budget.Return(reserved, content.WrittenBytes);
            }
        }

        long confirmed = transfers.Where(transfer => transfer.Success).Sum(transfer => (long)transfer.Bytes);
        return Summarize(transfers.ToArray(), Describe(rates, confirmed, time));
    }

    private static HttpRequestMessage Request(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        request.Headers.Pragma.ParseAdd("no-cache");
        request.Headers.AcceptEncoding.ParseAdd("identity");
        return request;
    }

    private static string? StatusIssue(HttpResponseMessage response)
    {
        int status = (int)response.StatusCode;
        if (status == 429 || response.Headers.RetryAfter is not null)
            return $"测速源限流或要求稍后重试（HTTP {status}）。";
        return response.IsSuccessStatusCode ? null : $"测速源返回 HTTP {status}。";
    }

    private static string? ValidateResponseHeaders(HttpResponseMessage response)
    {
        string? issue = StatusIssue(response);
        if (issue is not null)
            return issue;

        if (response.Headers.Age > TimeSpan.Zero ||
            HasHeaderToken(response.Headers, "CF-Cache-Status", "HIT", "STALE", "UPDATING", "REVALIDATED") ||
            HasHeaderToken(response.Headers, "X-Cache", "HIT"))
            return "检测到缓存响应，已丢弃。";

        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if ((mediaType?.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ?? false) ||
            (mediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) ?? false) ||
            (mediaType?.Contains("xml", StringComparison.OrdinalIgnoreCase) ?? false) ||
            response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            return "收到文本、重定向页面或压缩响应，已丢弃。";

        return null;
    }

    private static string? ValidateResponseLength(HttpResponseMessage response, long rangedFileSize, long start, int reserved)
    {
        if (response.Content.Headers.ContentLength is long count && count != reserved)
            return "响应长度与请求不符，已丢弃。";

        if (rangedFileSize == 0)
            return response.StatusCode == HttpStatusCode.OK ? null : "测速源未返回预期的下载响应。";

        ContentRangeHeaderValue? range = response.Content.Headers.ContentRange;
        return response.StatusCode == HttpStatusCode.PartialContent && range is not null &&
               range.Unit == "bytes" && range.From == start && range.To == start + reserved - 1 && range.Length == rangedFileSize
            ? null : "测速源未返回预期的字节范围，已丢弃。";
    }

    private static bool HasHeaderToken(HttpResponseHeaders headers, string name, params string[] tokens) =>
        headers.TryGetValues(name, out IEnumerable<string>? values) && values.Any(value =>
            value.Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Any(part =>
                tokens.Contains(part, StringComparer.OrdinalIgnoreCase)));

    private static void AddBottleneckNote(List<SourceMeasurement> sources, List<string> notes)
    {
        if (!sources.All(source => source.SingleUsable)) return;
        SourceMeasurement[] ranked = sources.OrderBy(source => source.Single.MedianMbps).ToArray();
        if (ranked[0].Single.Samples >= 4 && ranked[0].Single.Variation < 0.12 &&
            ranked[^1].Single.MedianMbps > 1.8 * ranked[0].Single.MedianMbps)
        {
            notes.Add($"{ranked[0].Name} 的持续速率明显低于另一测速源，结果可能受测速源或互联线路限制。");
        }
    }

    internal static SpeedStats Describe(IReadOnlyCollection<double> rates, long bytes, double seconds)
    {
        if (seconds <= 0 || rates.Count == 0)
            return SpeedStats.Empty;
        double[] sorted = rates.OrderBy(rate => rate).ToArray();
        double mean = sorted.Average();
        double deviation = Math.Sqrt(sorted.Average(rate => Math.Pow(rate - mean, 2)));
        return new SpeedStats(ToMbps(bytes, seconds), Percentile(sorted, 0.5), Percentile(sorted, 0.1),
            sorted[^1], mean > 0 ? deviation / mean : 0, sorted.Length, seconds);
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        double index = (sorted.Length - 1) * percentile;
        int lower = (int)index;
        int upper = (int)Math.Ceiling(index);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (index - lower);
    }

    private static double ToMbps(long bytes, double seconds) => bytes * 8d / seconds / 1_000_000;

    private static double SecondsBetween(long first, long last) => (last - first) / (double)Stopwatch.Frequency;

    internal static SpeedStats Average(IEnumerable<SpeedStats> source)
    {
        SpeedStats[] data = source.ToArray();
        return data.Length == 0 ? SpeedStats.Empty : new SpeedStats(data.Average(stats => stats.MeanMbps),
            data.Average(stats => stats.MedianMbps), data.Average(stats => stats.P10Mbps), data.Max(stats => stats.PeakMbps),
            data.Average(stats => stats.Variation), data.Sum(stats => stats.Samples), data.Sum(stats => stats.ActiveSeconds));
    }

    internal static SpeedStats Combine(SpeedStats first, SpeedStats second, double singleWeight) => new(
        Blend(first.MeanMbps, second.MeanMbps, singleWeight), Blend(first.MedianMbps, second.MedianMbps, singleWeight),
        Blend(first.P10Mbps, second.P10Mbps, singleWeight), Math.Max(first.PeakMbps, second.PeakMbps),
        Blend(first.Variation, second.Variation, singleWeight), first.Samples + second.Samples,
        first.ActiveSeconds + second.ActiveSeconds);

    private static double Blend(double first, double second, double firstWeight) =>
        first * firstWeight + second * (1 - firstWeight);

    private sealed class TransferTimeline
    {
        private const double WindowSeconds = 0.5;
        private readonly object gate = new();
        private readonly List<long> bins = new();
        private long started;
        private long bytes;

        internal void Add(int count)
        {
            lock (gate)
            {
                long now = Stopwatch.GetTimestamp();
                if (started == 0) started = now;
                int bin = (int)(SecondsBetween(started, now) / WindowSeconds);
                while (bins.Count <= bin) bins.Add(0);
                bins[bin] += count;
                bytes += count;
            }
        }

        internal SpeedStats Finish()
        {
            if (started == 0) return SpeedStats.Empty;
            double duration = Math.Max(0.001, SecondsBetween(started, Stopwatch.GetTimestamp()));
            int complete = (int)(duration / WindowSeconds);
            var rates = new List<double>();
            for (int bin = 0; bin < complete; bin++)
                rates.Add(ToMbps(bin < bins.Count ? bins[bin] : 0, WindowSeconds));

            double fraction = duration - complete * WindowSeconds;
            if (fraction >= WindowSeconds / 2)
                rates.Add(ToMbps(complete < bins.Count ? bins[complete] : 0, fraction));
            if (rates.Count == 0)
                rates.Add(ToMbps(bytes, duration));
            return Describe(rates, bytes, duration);
        }
    }

    private sealed class UploadContent : HttpContent
    {
        private readonly int length;
        private long began;

        internal UploadContent(int length)
        {
            this.length = length;
            Headers.ContentLength = length;
            Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }

        internal int WrittenBytes { get; private set; }
        internal double ElapsedSeconds => began == 0 ? 0 : SecondsBetween(began, Stopwatch.GetTimestamp());

        protected override bool TryComputeLength(out long length)
        {
            length = this.length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context,
            CancellationToken cancellationToken)
        {
            if (began != 0)
                throw new IOException("Duplicate upload transmission was blocked.");

            byte[] data = RandomNumberGenerator.GetBytes(BufferBytes);
            began = Stopwatch.GetTimestamp();
            while (WrittenBytes < length)
            {
                int count = Math.Min(data.Length, length - WrittenBytes);
                await stream.WriteAsync(data.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                WrittenBytes += count;
            }
        }
    }
}

public sealed record ScoreWeights(double Download = 75, double Stability = 20, double Upload = 5, double Ping = 0);

public sealed record ScoreComparison(double BaselineScore, double CandidateScore, double Improvement);

public static class MeasurementScoring
{
    public static double Score(MeasurementResult result, ScoreWeights? weights = null)
    {
        if (!result.MinimalSucceeded) return 0;
        var w = weights ?? new ScoreWeights();
        // Quick tests cannot measure upload. Shortlist on Ping alone for this mix,
        // but require comparable upload data in the final deep comparison.
        if (!result.IsDeep && result.Upload is null && w.Download == 0 && w.Stability == 0 &&
            w.Upload > 0 && w.Ping > 0)
            w = new ScoreWeights(0, 0, 0, 100);
        return WithLatency(CombineScore(result.Download, result.Upload, result.FailedRequests, result.TotalRequests, w),
            result.Ping, w);
    }

    // Keep the original throughput score at zero Ping weight. When combining units,
    // use bounded curves with half-scale points at 100 Mb/s and 50 ms.
    internal static bool HasPing(PingSample? sample) =>
        sample is { MedianMs: >= 0, Received: >= 2 } && sample.Received <= sample.Sent &&
        double.IsFinite(sample.MedianMs.Value);

    private static double WithLatency(double speed, PingSample? sample, ScoreWeights w)
    {
        if (w.Ping <= 0) return speed;
        if (!HasPing(sample)) return 0;
        var ms = sample!.MedianMs!.Value;
        if (w.Ping >= 100) return 1000 / Math.Max(1, ms);
        if (speed <= 0 || !double.IsFinite(speed)) return 0;
        var latency = 50 / (50 + ms) * sample.Received / sample.Sent;
        return (100 - w.Ping) * speed / (100 + speed) + w.Ping * latency;
    }

    public static ScoreComparison? Compare(MeasurementResult baseline, MeasurementResult candidate,
        ScoreWeights? weights = null)
    {
        if (!baseline.SuitableForSwitch || !candidate.SuitableForSwitch) return null;
        var pairs = (from original in baseline.Sources
                     join next in candidate.Sources on original.Name equals next.Name
                     select (original, next)).ToArray();
        if (pairs.Length < 2) return null;

        ScoreWeights scoringWeights = weights ?? new ScoreWeights();
        if (scoringWeights.Ping > 0 && (!HasPing(baseline.Ping) || !HasPing(candidate.Ping))) return null;
        bool includeUpload = baseline.Upload is not null && candidate.Upload is not null;
        if (!includeUpload && scoringWeights.Download == 0 && scoringWeights.Stability == 0 &&
            scoringWeights.Upload > 0) return null;
        double baselineScore = ForMatchingSources(pairs.Select(pair => pair.original),
            includeUpload ? baseline.Upload : null, scoringWeights);
        double candidateScore = ForMatchingSources(pairs.Select(pair => pair.next),
            includeUpload ? candidate.Upload : null, scoringWeights);
        baselineScore = WithLatency(baselineScore, baseline.Ping, scoringWeights);
        candidateScore = WithLatency(candidateScore, candidate.Ping, scoringWeights);
        return baselineScore > 0 ? new ScoreComparison(baselineScore, candidateScore, candidateScore / baselineScore - 1) : null;
    }

    private static double ForMatchingSources(IEnumerable<SourceMeasurement> sources, SpeedStats? upload, ScoreWeights weights)
    {
        SourceMeasurement[] matching = sources.ToArray();
        double[] scores = matching.Select(source => CombineScore(
            ThroughputMeasurer.Combine(source.Single, source.Parallel, 0.6), upload,
            source.FailedRequests, source.TotalRequests, weights)).ToArray();
        return scores.Any(score => score <= 0) ? 0 : Math.Exp(scores.Average(Math.Log));
    }

    private static double CombineScore(SpeedStats download, SpeedStats? upload, int failures, int attempts, ScoreWeights weights)
    {
        double uploadWeight = upload is null ? 0 : Math.Max(0, weights.Upload);
        double downloadWeight = Math.Max(0, weights.Download);
        double stabilityWeight = Math.Max(0, weights.Stability);
        double weightTotal = downloadWeight + stabilityWeight + uploadWeight;
        if (!double.IsFinite(weightTotal) || weightTotal <= 0 || download.MedianMbps <= 0) return 0;

        double representative = 0.6 * download.MedianMbps + 0.4 * download.P10Mbps;
        double reliability = 1 - Math.Clamp((double)failures / Math.Max(1, attempts), 0, 1);
        double tail = Math.Clamp(download.P10Mbps / download.MedianMbps, 0, 1);
        double stability = (0.55 * tail + 0.45 / (1 + download.Variation)) * reliability;
        double uploadValue = upload is null ? 0 : Math.Min(upload.MedianMbps, representative * 2);
        return (representative * downloadWeight * Math.Sqrt(reliability) + representative * stability * stabilityWeight
            + uploadValue * uploadWeight * Math.Sqrt(reliability)) / weightTotal;
    }
}
