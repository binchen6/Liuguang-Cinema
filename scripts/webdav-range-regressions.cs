using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TV.Models;
using TV.Services.Cloud;
using TV.Services.Library;
using TV.Services.Persistence;
using TV.Services.Playback;

internal static class WebDavRangeRegressions
{
    private const int MiB = 1024 * 1024;
    private const int Start = 40_113;
    private const string Tag = "\"fixture-v1\"";

    internal static async Task RunAsync(DatabaseService database, Action<bool, string> check)
    {
        CheckVersion(check);
        check(CloudReadAhead.Profile(3, 2) == 1 && CloudReadAhead.Preset(1) == (3, 2) &&
            CloudReadAhead.Profile(6, 8) == CloudReadAhead.Custom &&
            Enumerable.Range(0, 3).All(i => CloudReadAhead.Profile(CloudReadAhead.Preset(i).Connections, CloudReadAhead.Preset(i).ChunkMiB) == i),
            "Conservative, stable and aggressive read-ahead settings preserve a custom pair after upgrade");
        check(CloudReadAhead.MaxConnections == 12 && CloudReadAhead.MaxChunkMiB == 16 &&
            Enumerable.Range(1, 12).All(n => WebDavRanges.BlockSize(n, 16 * MiB) * n <= 16 * MiB &&
                CloudReadAhead.BlockSize(n, 16 * MiB) * n <= 32 * MiB),
            "WebDAV and cloud read-ahead preserve a bounded window even at maximum parallelism");
        var keys = new[] { "playback.cloudAcceleration", "playback.cloudThreads", "playback.cloudChunkMb", PlaybackFeatures.SmartPrefetchKey };
        var saved = new Dictionary<string, string?>();
        foreach (var key in keys) saved[key] = await database.GetSettingAsync(key);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = timeout.Token;
        await using var edge = new RangeSource();
        await using var source = new RangeSource(edge.BaseUrl);
        using var cloud = new CloudDriveService(database);
        using var library = new MediaServerService(database, cloud: cloud);
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false });
        var config = new MediaServerConfig { Id = "fixture", Name = "测试", Kind = MediaServerKind.WebDav,
            Address = source.BaseUrl, Username = "fixture" };
        Task Configure(bool accelerate = true, int threads = 2, bool smart = true) =>
            database.SetSettingsAsync([(keys[0], accelerate ? "true" : "false"), (keys[1], threads.ToString()),
                (keys[2], "1"), (keys[3], smart ? "true" : "false")], token);
        async Task<string> Open(string name)
        {
            var request = await library.CreatePlaybackRequestAsync(config, new MediaServerItem {
                ServerId = config.Id, ServerKind = config.Kind, PathOrUrl = source.BaseUrl + name + ".mp4",
                SubtitleUrls = ["https://unrelated.example.invalid/sub.srt"] }, token);
            if (!new Uri(request.Url).IsLoopback || request.Url.StartsWith(source.BaseUrl, StringComparison.Ordinal)
                || request.Subtitles.Count != 0) throw new InvalidOperationException("WebDAV proxy or subtitle scope");
            return request.Url;
        }
        async Task<HttpResponseMessage> Get(string url, long from, long to)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new(from, to);
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        }
        async Task<bool> Read(string url, int from, int to)
        {
            using var response = await Get(url, from, to);
            var bytes = await response.Content.ReadAsByteArrayAsync(token);
            return response.StatusCode == HttpStatusCode.PartialContent && bytes.AsSpan().SequenceEqual(source.Body.AsSpan(from, to - from + 1));
        }
        try
        {
            await Configure();
            var url = await Open("range");
            using (var response = await Get(url, Start, 2 * MiB - 1))
            {
                var bytes = new byte[2 * MiB - Start];
                await using var input = await response.Content.ReadAsStreamAsync(token);
                try
                {
                    using var ready = CancellationTokenSource.CreateLinkedTokenSource(token);
                    ready.CancelAfter(TimeSpan.FromSeconds(6));
                    await input.ReadExactlyAsync(bytes.AsMemory(0, 128), ready.Token);
                    check(bytes.AsSpan(0, 128).SequenceEqual(source.Body.AsSpan(Start, 128)) &&
                        response.Content.Headers.ContentRange?.From == Start,
                        "WebDAV returns the requested bytes before a delayed block suffix is available");
                }
                finally { source.AllowSuffix.TrySetResult(true); }
                await input.ReadExactlyAsync(bytes.AsMemory(128), token);
                check(bytes.AsSpan().SequenceEqual(source.Body.AsSpan(Start, bytes.Length)),
                    "WebDAV joins an unaligned prefix, suffix and following block byte-for-byte");
            }
            var reads = source.For("range");
            check(reads.Length == 3 && reads[0].From == Start && reads[0].To == Start + WebDavRanges.ProbeSize - 1 &&
                reads.All(r => r.Authorized) && reads.Skip(1).All(r => r.Conditional) &&
                reads.Any(r => r.From == Start + WebDavRanges.ProbeSize && r.To == MiB - 1) &&
                reads.Any(r => r.From == MiB && r.To == 2 * MiB - 1),
                "WebDAV honors the 1 MiB preference, validates continuations and never downloads an unused block prefix");
            const int later = 3 * MiB + 87_654, earlier = 3 * MiB + 8_000;
            check(await Read(url, later, later + 1023) && await Read(url, earlier, earlier + 511) &&
                source.For("range").Any(r => r.From == later) && source.For("range").Any(r => r.From == earlier),
                "A backward seek inside a partial WebDAV block refetches missing bytes without exposing skipped offsets");
            cloud.ReleaseMedia(url);
            foreach (var mode in new[] { "off", "one", "smartOff", "anonymous" })
            {
                await Configure(mode != "off", mode == "one" ? 1 : 3, mode != "smartOff");
                config.Username = mode == "anonymous" ? "" : "fixture";
                url = await Open(mode);
                check(await Read(url, 17, 100_000) && source.For(mode) is [{ From: 17, To: 100_000, Conditional: false } single] &&
                    single.Authorized == (mode != "anonymous"), "WebDAV preserves the original request for " + mode);
                cloud.ReleaseMedia(url);
            }
            config.Username = "fixture";
            await Configure();
            url = await Open("whole");
            using (var whole = await Get(url, 0, 99_999))
                check(whole.StatusCode == HttpStatusCode.OK && (await whole.Content.ReadAsByteArrayAsync(token)).Length == source.Body.Length &&
                    source.For("whole").Length == 1, "A WebDAV server ignoring Range is streamed once without a second GET");
            cloud.ReleaseMedia(url);
            url = await Open("forbidden");
            using (var denied = await Get(url, 0, 99_999))
                check(denied.StatusCode == HttpStatusCode.Forbidden && source.For("forbidden").Length == 1,
                    "A WebDAV permission failure is returned once without a second authenticated request");
            cloud.ReleaseMedia(url);
            url = await Open("unversioned");
            check(await Read(url, 0, 99_999) && await Read(url, 220_123, 370_123) &&
                source.For("unversioned") is [{ To: WebDavRanges.ProbeSize - 1 }, { To: 99_999 }, { From: 220_123, To: 370_123 }],
                "An unversioned WebDAV file stays on the original ranges after one negotiation");
            cloud.ReleaseMedia(url);
            url = await Open("changed");
            var refused = false;
            try
            {
                using var changed = await Get(url, 0, 99_999);
                await changed.Content.ReadAsByteArrayAsync(token);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException) { refused = true; }
            check(refused && source.For("changed").Any(r => r.Conditional),
                "A replacement file with a different ETag never joins the original WebDAV stream");
            cloud.ReleaseMedia(url);
            url = await Open("redirect");
            check(await Read(url, 0, MiB - 1) && source.For("redirect") is [{ Authorized: true }] &&
                edge.For("edge").Length == 2 && edge.For("edge").All(r => !r.Authorized),
                "A WebDAV redirect to a different port strips authorization for the probe and all subsequent ranges");
            cloud.ReleaseMedia(url);
            url = await Open("rotating");
            check(await Read(url, 0, MiB - 1) && source.For("rotating").Any(r => r.Conditional && r.Authorized) &&
                edge.For("later") is [{ Authorized: false, Conditional: false }],
                "A redirected continuation verifies the new entity without sharing the origin's ETag or authorization");
            cloud.ReleaseMedia(url);
            var rejected = false;
            try { await library.CreatePlaybackRequestAsync(config,
                new MediaServerItem { ServerId = config.Id, ServerKind = config.Kind,
                    PathOrUrl = "https://unrelated.example.invalid/media.mp4" }, token); }
            catch (InvalidDataException) { rejected = true; }
            check(rejected, "A mismatched WebDAV item cannot receive the server's credentials");
            rejected = false;
            try { await library.CreatePlaybackRequestAsync(config,
                new MediaServerItem { ServerId = "another", ServerKind = config.Kind,
                    PathOrUrl = source.BaseUrl + "range.mp4" }, token); }
            catch (InvalidDataException) { rejected = true; }
            check(rejected, "Two WebDAV accounts sharing an origin cannot reuse the other server's item");
            rejected = false;
            try { MediaServerService.BuildWebDavUri("https://fixture@dav.example.invalid/", ""); }
            catch (InvalidDataException) { rejected = true; }
            check(rejected, "Embedded WebDAV credentials cannot enter a directory URL");
            var pending = await library.CreatePlaybackRequestAsync(config, new MediaServerItem {
                ServerId = config.Id, ServerKind = config.Kind, PathOrUrl = source.BaseUrl + "abandoned.mp4",
                SubtitleUrls = [source.BaseUrl + "abandoned.srt"] }, token);
            library.ReleasePendingPlayback(pending);
            using (var abandonedVideo = await client.GetAsync(pending.Url, token))
            using (var abandonedSub = await client.GetAsync(pending.Subtitles.Single(), token))
                check(abandonedVideo.StatusCode == HttpStatusCode.NotFound && abandonedSub.StatusCode == HttpStatusCode.NotFound &&
                    source.For("abandoned").Length == 0,
                    "A cancelled WebDAV opener releases video and subtitle aliases before contacting the source");
            using var ranges = new WebDavRanges();
            using var first = await ranges.BeginAsync();
            var waiting = ranges.BeginAsync();
            var blocked = !waiting.IsCompleted;
            ranges.Dispose();
            var cancelled = false;
            try { using var obsolete = await waiting.WaitAsync(token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { cancelled = true; }
            check(first != null && blocked && cancelled, "Releasing a WebDAV session cancels a concurrent pending opener");
        }
        finally
        {
            source.AllowSuffix.TrySetResult(true);
            foreach (var (key, value) in saved)
            {
                if (value != null) await database.SetSettingAsync(key, value);
                else await database.DeleteSettingAsync(key);
            }
        }
    }

    private static void CheckVersion(Action<bool, string> check)
    {
        var block = new CloudBlockCache.ProgressiveBlock(0, 10, firstOffset: 6);
        block.Append([1, 2, 3, 4]);
        check(!block.TryShare(2, 2, out _) && !block.TryShareAvailable(1, 10, out _) &&
            block.TryShare(6, 4, out var tail) && tail.Span.SequenceEqual(new byte[] { 1, 2, 3, 4 }),
            "Preview sharing never treats the absent WebDAV block prefix as resident data");
        using var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([0]) };
        response.Headers.Date = DateTimeOffset.FromUnixTimeSeconds(180);
        response.Content.Headers.LastModified = DateTimeOffset.FromUnixTimeSeconds(150);
        var tooRecent = WebDavRanges.Version.Read(response);
        response.Content.Headers.LastModified = DateTimeOffset.FromUnixTimeSeconds(100);
        var stable = WebDavRanges.Version.Read(response);
        response.Headers.ETag = new EntityTagHeaderValue(Tag, isWeak: true);
        check(tooRecent == null && stable?.Condition.Date == response.Content.Headers.LastModified &&
            WebDavRanges.Version.Read(response) == null && WebDavRanges.BlockSize(6, 8 * MiB) <= 16 * MiB / 6,
            "WebDAV rejects weak validators, accepts stable modification time and caps parallel block memory");
    }

    private sealed record Visit(string Name, long From, long To, bool Authorized, bool Conditional);

    private sealed class RangeSource : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentQueue<Visit> _visits = new();
        private readonly List<Task> _clients = [];
        private readonly Task _accept;
        internal string BaseUrl { get; }
        private readonly string? _redirect;
        internal readonly byte[] Body = new byte[4 * MiB];
        internal readonly TaskCompletionSource<bool> AllowSuffix = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal RangeSource(string? redirect = null)
        {
            _redirect = redirect;
            for (int i = 0; i < Body.Length; i++) Body[i] = (byte)(i * 17 + (i >> 10));
            _listener.Start();
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
            _accept = AcceptAsync();
        }

        internal Visit[] For(string name) => _visits.Where(v => v.Name == name).ToArray();

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                    _clients.Add(ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
            }
            catch (Exception ex) when (_stop.IsCancellationRequested && ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            try
            {
                var token = _stop.Token;
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                var line = await reader.ReadLineAsync(token);
                if (line == null) return;
                var name = Path.GetFileNameWithoutExtension(line.Split(' ')[1]);
                var from = 0L;
                var to = Body.LongLength - 1;
                var authorized = false;
                var conditional = false;
                while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
                {
                    if (header.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                    {
                        var range = RangeHeaderValue.Parse(header[6..].Trim()).Ranges.Single();
                        from = range.From ?? 0;
                        to = Math.Min(to, range.To ?? to);
                    }
                    else if (header.StartsWith("Authorization: Basic ", StringComparison.OrdinalIgnoreCase)) authorized = true;
                    else if (header.Equals("If-Range: " + Tag, StringComparison.OrdinalIgnoreCase)) conditional = true;
                }
                _visits.Enqueue(new(name, from, to, authorized, conditional));
                if (_redirect != null && (name == "redirect" || name == "rotating" && conditional))
                {
                    var destination = _redirect + (name == "redirect" ? "edge.mp4" : "later.mp4");
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 302 Found\r\nLocation: {destination}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), token);
                    return;
                }
                if (name == "range" && from == Start + WebDavRanges.ProbeSize) await AllowSuffix.Task.WaitAsync(token);
                var status = name switch { "forbidden" => "403 Forbidden", "whole" => "200 OK", _ => "206 Partial Content" };
                if (name == "whole") { from = 0; to = Body.LongLength - 1; }
                var count = name == "forbidden" ? 0 : (int)(to - from + 1);
                var head = $"HTTP/1.1 {status}\r\nContent-Type: video/mp4\r\nContent-Length: {count}\r\nConnection: close\r\n";
                if (status.StartsWith("206", StringComparison.Ordinal))
                {
                    head += $"Content-Range: bytes {from}-{to}/{Body.LongLength}\r\n";
                    if (name != "unversioned") head += "ETag: " + (name == "changed" && conditional ? "\"fixture-v2\"" : Tag) + "\r\n";
                }
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head + "\r\n"), token);
                await stream.WriteAsync(Body.AsMemory((int)from, count), token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            await _accept;
            await Task.WhenAll(_clients);
            _stop.Dispose();
        }
    }
}
