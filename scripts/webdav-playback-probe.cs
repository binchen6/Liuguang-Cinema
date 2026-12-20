using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LibVLCSharp.Shared;
using TV.Models;
using TV.Services.Cloud;
using TV.Services.Library;
using TV.Services.Persistence;
using TV.Services.Playback;

internal static class WebDavPlaybackProbe
{
    // Keep the regression assembly and profiles outside the product output. Load
    // TV.dll from verified bytes so the probe never locks or updates this binary.
    public static async Task<int> Main(string[] args)
    {
        var app = Path.GetFullPath(args[0]);
        var results = new Dictionary<string, object> { ["Mode"] = args[4], ["Round"] = int.Parse(args[5]),
            ["Build"] = args[2][..16], ["Passed"] = false, ["Stage"] = "bootstrap" };
        try
        {
            var dataRoot = Environment.GetEnvironmentVariable("TV_DATA_ROOT");
            if (string.IsNullOrEmpty(dataRoot) || Directory.Exists(dataRoot) ||
                Path.GetDirectoryName(dataRoot) != Path.GetDirectoryName(args[6]))
                throw new InvalidOperationException("Isolated profile required");
            var product = File.ReadAllBytes(Path.Combine(app, "TV.dll"));
            var sample = File.ReadAllBytes(args[1]);
            if (Convert.ToHexString(SHA256.HashData(product)) != args[2] ||
                Convert.ToHexString(SHA256.HashData(sample)) != args[3]) throw new InvalidDataException("Input changed");
            AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", app + Path.DirectorySeparatorChar);
            Environment.SetEnvironmentVariable("PATH", app + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
            AssemblyLoadContext.Default.Resolving += (context, name) =>
            {
                var path = Path.Combine(app, name.Name + ".dll");
                return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
            };
            AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) =>
            {
                var path = Path.Combine(app, name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name : name + ".dll");
                return File.Exists(path) ? NativeLibrary.Load(path) : IntPtr.Zero;
            };
            AssemblyLoadContext.Default.LoadFromStream(new MemoryStream(product));
            await Measurement.RunAsync(results, args[4], sample).WaitAsync(TimeSpan.FromSeconds(70));
            results["Passed"] = true;
        }
        catch (Exception error)
        {
            var cause = error.GetBaseException();
            results["Failure"] = cause.GetType().Name;
            if (cause is FileNotFoundException missing) results["Assembly"] = Path.GetFileName(missing.FileName ?? "");
            Console.Error.WriteLine($"{results["Stage"]}: {cause.GetType().Name}\n{cause.StackTrace}");
        }
        File.WriteAllText(args[6], JsonSerializer.Serialize(results));
        return (bool)results["Passed"] ? 0 : 1;
    }
}

internal static class Measurement
{
    internal static async Task RunAsync(Dictionary<string, object> r, string mode, byte[] sample)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = budget.Token;
        var acceleration = mode != "sequential";
        var preset = CloudReadAhead.Preset(mode == "aggressive" ? 2 : 1);
        r["Connections"] = acceleration ? preset.Connections : 1;
        r["BlockKiB"] = acceleration ? WebDavRanges.BlockSize(preset.Connections, preset.ChunkMiB * 1024 * 1024) / 1024 : 0;
        r["Stage"] = "database";
        using var db = new DatabaseService();
        await db.SetSettingsAsync([("playback.cloudAcceleration", acceleration ? "true" : "false"),
            ("playback.cloudThreads", preset.Connections.ToString()), ("playback.cloudChunkMb", preset.ChunkMiB.ToString()),
            (PlaybackFeatures.SmartPrefetchKey, "true")], token);
        await using var source = new PacedDav(sample);
        using var cloud = new CloudDriveService(db);
        using var library = new MediaServerService(db, cloud: cloud);
        var config = new MediaServerConfig { Id = "fixture", Name = "测试", Kind = MediaServerKind.WebDav,
            Address = source.BaseUrl, Username = PacedDav.User };
        r["Stage"] = "connection";
        if (!(await library.TestConnectionAsync(config, "", token)).Ok) throw new IOException();
        r["Stage"] = "directory";
        var item = (await library.BrowseAsync(config, cancellationToken: token)).Items.Single();
        if (item.IsFolder || item.SizeBytes != sample.Length || source.Probes != 1 || source.Lists != 1)
            throw new InvalidDataException();
        r["Propfind"] = source.Probes + source.Lists;
        r["Stage"] = "decoder";
        var pcm = new PlaybackStabilityRegressions.PcmMeter { Tone = null };
        using var player = pcm.CreatePlayer(memory: true);
        player.HardwareDecoding = false;
        PlaybackStabilityRegressions.ConfigureHeadlessVideo(player);
        r["NetworkCacheMs"] = player.NetworkCachingMs;
        int timestamps = 0;
        player.LibVLC.Log += (_, log) =>
        {
            if (log.Message.Contains("Timestamp conversion failed", StringComparison.OrdinalIgnoreCase) ||
                log.Message.Contains("Could not convert timestamp", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref timestamps);
        };

        r["Stage"] = "proxy";
        var timer = Stopwatch.StartNew();
        var request = await library.CreatePlaybackRequestAsync(config, item, token);
        if (!new Uri(request.Url).IsLoopback || request.Url.StartsWith(source.BaseUrl, StringComparison.Ordinal))
            throw new InvalidDataException();
        r["ProxySetupMs"] = timer.ElapsedMilliseconds;
        try
        {
            r["Stage"] = "open";
            await player.PlayAsync(request, token);
            using var media = player.MediaPlayer.Media ?? throw new InvalidDataException();
            async Task<PlayerSnapshot> Poll()
            {
                await Task.Delay(24, token);
                var p = await player.ReadSnapshotAsync(token);
                if (p.State is VLCState.Error or VLCState.Ended) throw new IOException();
                return p;
            }
            r["Stage"] = "av";
            long progress = 0;
            while (true)
            {
                var p = await Poll();
                var stats = media.Statistics;
                if (stats.DisplayedPictures > 0) r.TryAdd("FirstPictureMs", timer.ElapsedMilliseconds);
                if (pcm.HasSignal) r.TryAdd("FirstPcmMs", timer.ElapsedMilliseconds);
                progress = player.MediaPlayer.Time;
                if (stats.DisplayedPictures > 0 && stats.DecodedVideo > 0 && stats.DecodedAudio > 0 &&
                    pcm.HasSignal && progress > 0 && p.State == VLCState.Playing && Math.Abs(p.LengthMs - 115000) < 500) break;
                if (timer.ElapsedMilliseconds > 20000) throw new TimeoutException();
            }
            r["AvClockReadyMs"] = timer.ElapsedMilliseconds;

            r["Stage"] = "continuous";
            var start = media.Statistics;
            var startPcm = pcm.Frames;
            long first = progress, previous = progress, maxGap = 0, changedAt = 0;
            int stalls = 0, rebuffers = 0;
            bool stalled = false, buffering = false;
            var continuous = Stopwatch.StartNew();
            double peakAhead = 0;
            long nextPoll = 0;
            while (continuous.ElapsedMilliseconds < 6200)
            {
                var p = await Poll();
                var now = continuous.ElapsedMilliseconds;
                var time = player.MediaPlayer.Time;
                var gap = now - changedAt;
                maxGap = Math.Max(maxGap, gap);
                if (gap >= 850 && !stalled) { stalls++; stalled = true; }
                if (time > previous + 40) { changedAt = now; previous = time; stalled = false; }
                if (!buffering && p.State == VLCState.Buffering) rebuffers++;
                buffering = p.State == VLCState.Buffering;
                if (now >= nextPoll)
                {
                    peakAhead = Math.Max(peakAhead, cloud.GetPlaybackTelemetry(request.Url, p.LengthMs).BufferedSeconds);
                    nextPoll = now + 500;
                }
            }
            var end = media.Statistics;
            r["ContinuousMs"] = continuous.ElapsedMilliseconds;
            r["AdvancedMs"] = previous - first;
            r["MaxClockGapMs"] = maxGap;
            r["Stalls"] = stalls;
            r["Rebuffers"] = rebuffers;
            r["Displayed"] = end.DisplayedPictures - start.DisplayedPictures;
            r["PcmFrames"] = pcm.Frames - startPcm;
            r["DroppedVideo"] = end.LostPictures - start.LostPictures;
            r["DroppedAudio"] = end.LostAudioBuffers - start.LostAudioBuffers;
            var beforeSeek = source.Capture();
            r["SourceBytesBeforeSeek"] = beforeSeek.Bytes;
            r["ContiguousBeforeSeek"] = beforeSeek.Prefix;
            r["GetsBeforeSeek"] = beforeSeek.Gets;
            r["PeakBeforeSeek"] = beforeSeek.Peak;
            r["BodyPeakBeforeSeek"] = beforeSeek.BodyPeak;
            r["BufferedSeconds"] = Math.Round(cloud.GetPlaybackTelemetry(request.Url, 115000).BufferedSeconds, 1);
            r["PeakBufferedSeconds"] = Math.Round(peakAhead, 1);

            async Task SeekAsync(string label, long target)
            {
                r["Stage"] = label;
                Console.WriteLine($"Seeking {label}");
                var clock = Stopwatch.StartNew();
                var generation = player.Seek(target);
                long landed = 0, pcmAt = 0;
                int displayedAt = 0;
                while (clock.ElapsedMilliseconds < 13000)
                {
                    var p = await Poll();
                    var nativeTime = player.MediaPlayer.Time;
                    if (p.PositionPending || p.SeekGeneration != generation || p.State != VLCState.Playing ||
                        nativeTime < target - 350 || nativeTime >= target + 3500) continue;
                    var pictures = media.Statistics.DisplayedPictures;
                    if (landed == 0)
                    {
                        landed = nativeTime;
                        pcmAt = pcm.Frames;
                        displayedAt = pictures;
                        r[label + "LandingMs"] = clock.ElapsedMilliseconds;
                    }
                    if (nativeTime > landed + 150 && pcm.Frames > pcmAt && pictures > displayedAt)
                    {
                        r[label + "ResumeMs"] = clock.ElapsedMilliseconds;
                        return;
                    }
                }
                throw new TimeoutException();
            }
            await SeekAsync("Forward", 97000);
            await Task.Delay(1200, token);
            r["AfterForwardMs"] = player.MediaPlayer.Time;
            await SeekAsync("Backward", 13000);
            await Task.Delay(1200, token);
            r["AfterSeekMs"] = player.MediaPlayer.Time;
            var total = media.Statistics;
            r["DecodedVideo"] = total.DecodedVideo;
            r["DecodedAudio"] = total.DecodedAudio;
            r["TimestampErrors"] = timestamps;
        }
        finally
        {
            Console.WriteLine("Stopping player");
            try { await player.StopAsync().WaitAsync(TimeSpan.FromSeconds(6)); }
            finally { cloud.ReleaseMedia(request.Url); }
            r["Unauthorized"] = source.Unauthorized;
            r["Head"] = source.Head;
            r["Gets"] = source.Gets;
            r["Peak"] = source.Peak;
            r["BodyPeak"] = source.BodyPeak;
            r["Bounded"] = source.Bounded;
        }

        r["Stage"] = "release";
        var release = Stopwatch.StartNew();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false });
        using var retry = new HttpRequestMessage(HttpMethod.Get, request.Url);
        retry.Headers.Range = new(0, 0);
        using var response = await client.SendAsync(retry, HttpCompletionOption.ResponseHeadersRead, token);
        while (source.Active != 0 && release.ElapsedMilliseconds < 4000) await Task.Delay(25, token);
        r["ReleaseMs"] = release.ElapsedMilliseconds;
        r["ReleasedCode"] = (int)response.StatusCode;
        r["Active"] = source.Active;
        r["Errors"] = source.Errors;
        r["SourceBytes"] = source.Bytes;
        if (response.StatusCode != HttpStatusCode.NotFound || source.Active != 0 || (int)r["Gets"] != source.Gets)
            throw new InvalidOperationException();
        r["Stage"] = "checks";
        if (source.Unauthorized != 0 || source.Errors != 0 || source.Gets < 1 || timestamps != 0 ||
            (long)r["AdvancedMs"] < 5200 || (int)r["Displayed"] < 115 || (long)r["PcmFrames"] < 240000 ||
            (long)r["AfterForwardMs"] < 97700 || (long)r["AfterSeekMs"] < 13700 ||
            (int)r["Stalls"] != 0 || (int)r["Rebuffers"] != 0 ||
            (acceleration ? (int)r["BodyPeakBeforeSeek"] <= 1 || source.Bounded < 2 : source.Bounded != 0))
            throw new InvalidDataException();
        r["Stage"] = "complete";
    }
}

// Same synthetic file, initial delay and per-request pacing as Android/qa/fixture-server.mjs.
// The ephemeral loopback origin serves only this in-memory object, never a path from a request.
internal sealed class PacedDav : IAsyncDisposable
{
    internal const string User = "fixture";
    private readonly string _auth = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes(User + ":"));
    private readonly byte[] _body;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentBag<Task> _connections = new();
    private readonly Task _accept;
    private readonly object _counts = new();
    private readonly Dictionary<long, long> _written = new();
    private int _bodies;
    internal readonly string BaseUrl;
    internal int Probes, Lists, Gets, Bounded, Head, Unauthorized, Peak, BodyPeak, Errors;
    internal volatile int Active;
    internal long Bytes;

    // Coverage observed by the origin. It can include OS socket buffers and
    // discarded requests. It is never reported as the player's playable reserve.
    internal (long Bytes, long Prefix, int Gets, int Peak, int BodyPeak) Capture()
    {
        lock (_counts)
        {
            long prefix = 0;
            foreach (var (start, end) in _written.OrderBy(pair => pair.Key))
            {
                if (start > prefix) break;
                prefix = Math.Max(prefix, end);
            }
            return (Bytes, prefix, Gets, Peak, BodyPeak);
        }
    }

    public PacedDav(byte[] body)
    {
        _body = body;
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        if (port is >= 41791 and <= 41793) { _listener.Stop(); throw new InvalidOperationException(); }
        BaseUrl = $"http://127.0.0.1:{port}/dav/";
        _accept = AcceptAsync(_lifetime.Token);
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(token);
                _connections.Add(ServeAsync(client, token));
            }
        }
        catch (Exception e) when (token.IsCancellationRequested &&
            e is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken token)
    {
        using var owned = client;
        try
        {
            client.NoDelay = true;
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
            var fields = (await reader.ReadLineAsync(token))?.Split(' ');
            if (fields?.Length != 3) return;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
            {
                var at = line.IndexOf(':');
                if (at <= 0 || headers.Count >= 64 || line.Length > 8192) return;
                headers[line[..at]] = line[(at + 1)..].Trim();
            }
            if (int.TryParse(headers.GetValueOrDefault("Content-Length"), out var count) && count > 0)
            {
                if (count > 8192 || await reader.ReadBlockAsync(new char[count], token) != count) return;
            }
            async Task Header(string code, int size, string extra = "") =>
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {code}\r\nConnection: close\r\nContent-Length: {size}\r\n{extra}\r\n"), token);
            if (headers.GetValueOrDefault("Authorization") != _auth)
            {
                Interlocked.Increment(ref Unauthorized);
                await Header("401 Unauthorized", 0);
                return;
            }
            if (fields[0] == "PROPFIND" && fields[1] is "/dav/" or "/dav")
            {
                var depth = headers.GetValueOrDefault("Depth");
                if (depth == "0") Interlocked.Increment(ref Probes);
                else if (depth == "1") Interlocked.Increment(ref Lists);
                else { await Header("400 Bad Request", 0); return; }
                var entry = depth == "0" ? "" : $"""
                    <d:response><d:href>/dav/cinema.mp4</d:href><d:propstat><d:prop>
                    <d:displayname>cinema.mp4</d:displayname><d:getcontentlength>{_body.Length}</d:getcontentlength>
                    <d:getcontenttype>video/mp4</d:getcontenttype></d:prop>
                    <d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
                    """;
                var xml = Encoding.UTF8.GetBytes($"""
                    <d:multistatus xmlns:d="DAV:"><d:response><d:href>/dav/</d:href><d:propstat><d:prop>
                    <d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status>
                    </d:propstat></d:response>{entry}</d:multistatus>
                    """);
                await Header("207 Multi-Status", xml.Length, "Content-Type: application/xml; charset=utf-8\r\n");
                await stream.WriteAsync(xml, token);
                return;
            }
            if (fields[1] != "/dav/cinema.mp4" || fields[0] is not ("HEAD" or "GET"))
            {
                await Header("404 Not Found", 0);
                return;
            }
            string etag = $"\"cinema-qa-{_body.Length}\"";
            long from = 0, to = _body.Length - 1;
            bool range = headers.TryGetValue("Range", out var raw) && headers.GetValueOrDefault("If-Range", etag) == etag;
            if (range)
            {
                if (!RangeHeaderValue.TryParse(raw, out var parsed) || parsed.Unit != "bytes" || parsed.Ranges.Count != 1 ||
                    parsed.Ranges.Single() is not { From: long begin } part || begin > to)
                {
                    await Header("416 Range Not Satisfiable", 0);
                    return;
                }
                from = begin;
                if (part.To is long end) { to = Math.Min(end, to); Interlocked.Increment(ref Bounded); }
            }
            var isHead = fields[0] == "HEAD";
            bool body = false;
            if (isHead) Interlocked.Increment(ref Head);
            else lock (_counts) { Gets++; Peak = Math.Max(Peak, ++Active); }
            try
            {
                await Task.Delay(70, token);
                var cr = range ? $"Content-Range: bytes {from}-{to}/{_body.Length}\r\n" : "";
                await Header(range ? "206 Partial Content" : "200 OK", (int)(to - from + 1),
                    $"Content-Type: video/mp4\r\nAccept-Ranges: bytes\r\nETag: {etag}\r\nCache-Control: no-store\r\n{cr}");
                if (isHead) return;
                for (int offset = (int)from; offset <= to; offset += 32768)
                {
                    await Task.Delay(42, token);
                    if (client.Client.Poll(0, SelectMode.SelectRead) && client.Client.Available == 0) return;
                    var size = Math.Min(32768, (int)to - offset + 1);
                    await stream.WriteAsync(_body.AsMemory(offset, size), token);
                    lock (_counts)
                    {
                        Bytes += size;
                        if (!body) { body = true; BodyPeak = Math.Max(BodyPeak, ++_bodies); }
                        _written[from] = Math.Max(_written.GetValueOrDefault(from), offset + size);
                    }
                }
            }
            finally
            {
                lock (_counts)
                {
                    if (body) _bodies--;
                    if (!isHead) Active--;
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException || token.IsCancellationRequested) { }
        catch (Exception) { Interlocked.Increment(ref Errors); }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        _listener.Stop();
        await _accept;
        await Task.WhenAll(_connections).WaitAsync(TimeSpan.FromSeconds(3));
        _lifetime.Dispose();
    }
}
