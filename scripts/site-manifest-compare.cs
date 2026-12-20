using System;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TV.Models;
using TV.Services.Configuration;

// Opt-in, one input per run. Only numeric positions and field masks are
// returned by the isolated Android test. No persistent per-field fingerprints.
internal static class SiteManifestCompare
{
    // One comparison per process. Never print an exception message or ADB payload.
    internal static string Stage { get; private set; } = "import";
    private const string Guest = "cn.liuguang.cinema.sitelinkqa.debug";
    private const int Limit = 4096;
    private static readonly string[] Fields = ["source","key","type","api","jar","playUrl","ext","header"];
    private static readonly string[] Methods = ["exact","source-key","key-api","source-api","ordinal","unpaired"];

    private static void Prepare(byte[] payload, byte[] address, (string Source, SourceSite Site)[] rows)
    {
        // Invoke the production overload (including push shortcuts), without
        // exposing a new public API or copying JSON canonicalization rules.
        var digest = typeof(SourceConfigService).Assembly.GetType("TV.Services.Link.LinkIdentity",true)!
            .GetMethod("Digest", BindingFlags.NonPublic | BindingFlags.Static, null,
                [typeof(SourceSite),typeof(string)], null)!.CreateDelegate<Func<SourceSite,string,string>>();
        BinaryPrimitives.WriteInt32BigEndian(payload,0x4c474d31);
        RandomNumberGenerator.Fill(payload.AsSpan(4,32));
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(36),address.Length);
        address.CopyTo(payload,40);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(40+address.Length),rows.Length);
        var index = 44 + address.Length;
        foreach (var (source,site) in rows)
        {
            string[] values = [
                digest(site,source), digest(new(),source), digest(new() { Key=site.Key },""),
                digest(new() { Type=site.Type },""), digest(new() { Api=site.Api },""),
                digest(new() { Jar=site.EffectiveJar },""), digest(new() { PlayUrl=site.PlayUrl },""),
                digest(new() { Ext=site.Ext },""), digest(new() { Header=site.Header },"")
            ];
            for (var i=0;i<values.Length;i++)
            {
                if (values[i].Length != 64) throw new InvalidDataException();
                var input = Encoding.ASCII.GetBytes(i.ToString(CultureInfo.InvariantCulture)+":"+values[i]);
                HMACSHA256.HashData(payload.AsSpan(4,32),input).AsSpan(0,16).CopyTo(payload.AsSpan(index));
                index += 16;
            }
        }
    }

    public static async Task<object> RunAsync(string adb, string serial, string address, IEnumerable<ImportedRepository> imports, string dns)
    {
        Stage = "device";
        if (!Regex.IsMatch(serial,@"\Aemulator-55(?:80|82|84|86)\z") || !Path.IsPathFullyQualified(adb) ||
            !Path.GetFileName(adb).Equals("adb.exe",StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        async Task<string> InvokeAsync(string command, byte[]? input = null, int seconds = 20)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            var info = new ProcessStartInfo(adb) { UseShellExecute=false, CreateNoWindow=true,
                RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true };
            foreach (var arg in new[] { "-s",serial,"shell","-T",command }) info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new InvalidOperationException();
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var errors = process.StandardError.ReadToEndAsync(timeout.Token);
                if (input != null) await process.StandardInput.BaseStream.WriteAsync(input,timeout.Token);
                process.StandardInput.Close();
                await process.WaitForExitAsync(timeout.Token);
                if (process.ExitCode != 0 || (await errors).Length != 0) throw new InvalidOperationException();
                return await output;
            }
            finally { if (!process.HasExited) process.Kill(entireProcessTree:true); }
        }

        if ((await InvokeAsync("getprop ro.kernel.qemu")).Trim() != "1") throw new InvalidOperationException();
        var nonce = Guid.NewGuid().ToString("N");
        var file = "cache/qa-manifest-"+nonce+".bin";
        var rows = imports.SelectMany(entry => entry.Document.Sites.Select(site => (entry.Url.Trim(),site))).ToArray();
        var origin = new UTF8Encoding(false,true).GetBytes(address);
        if (origin.Length is < 1 or > 16384 || rows.Length > Limit) throw new InvalidDataException();
        Stage = "cache";
        await InvokeAsync($"run-as {Guest} sh -c 'mkdir -p cache && test ! -e {file}'");
        var packet = new byte[44+origin.Length+rows.Length*(1+Fields.Length)*16];
        try
        {
            try
            {
                Stage = "fingerprint";
                Prepare(packet,origin,rows);
                Stage = "transfer";
                // Windows console stdin can terminate at a binary 0x1a. Keep
                // the one-shot data in a zeroable ASCII buffer until run-as.
                var encoded = new byte[Base64.GetMaxEncodedToUtf8Length(packet.Length)];
                try
                {
                    if (Base64.EncodeToUtf8(packet,encoded,out var consumed,out var written) != System.Buffers.OperationStatus.Done ||
                        consumed != packet.Length || written != encoded.Length) throw new InvalidDataException();
                    await InvokeAsync($"run-as {Guest} sh -c 'umask 077; set -C; base64 -d > {file} && test $(wc -c < {file}) -eq {packet.Length}'",encoded);
                }
                finally { CryptographicOperations.ZeroMemory(encoded); }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(packet);
                CryptographicOperations.ZeroMemory(origin);
            }
            Stage = "inspect";
            if (dns is not ("system" or "ali" or "dnspod")) throw new ArgumentException(nameof(dns));
            var result = await InvokeAsync("am instrument -w -r -e inspectSources 1 -e dns "+dns+" -e compareManifest "+nonce+
                " -e class cn.liuguang.cinema.DirectoryInventoryDeviceTest#inspect "+Guest+
                ".test/androidx.test.runner.AndroidJUnitRunner",seconds:200);
            Stage = "instrumentation";
            return Validate(result,rows);
        }
        finally
        {
            await InvokeAsync($"run-as {Guest} sh -c 'rm -f {file} && test ! -e {file}'");
        }
    }

    private static int Shape(string raw)
    {
        var value = raw.Split(';',2)[0];
        var absolute = Uri.TryCreate(value,UriKind.Absolute,out var uri) && uri.Scheme is "http" or "https";
        var authority = absolute ? uri!.Authority : "";
        var path = absolute ? value[(value.IndexOf("://",StringComparison.Ordinal)+3)..].Split('?', '#')[0] : value;
        var flags = string.IsNullOrWhiteSpace(raw) ? 1 : 0;
        if (absolute) flags |= 2;
        if (authority.Contains("xn--",StringComparison.Ordinal)) flags |= 4;
        if (authority.Any(c => c > 127)) flags |= 8;
        if (absolute ? !path.Contains('/') : path.Length == 0) flags |= 16;
        if (value.Contains('%')) flags |= 32;
        if (value.Contains('?')) flags |= 64;
        if (raw.Contains(';')) flags |= 128;
        if (value.Any(char.IsWhiteSpace)) flags |= 256;
        if (path[(path.IndexOf('/')+1)..].Any(c => c > 127)) flags |= 512;
        if (value.StartsWith('/') || value.StartsWith('.')) flags |= 1024;
        if (value.StartsWith("csp_",StringComparison.OrdinalIgnoreCase)) flags |= 2048;
        if (Regex.IsMatch(value,"(?i)%(?:2[de]|3[0-9]|[46][1-f]|[57][0-9a]|5f|7e)")) flags |= 4096;
        if (absolute && value != uri!.AbsoluteUri) flags |= 8192;
        if (absolute && !uri!.IsDefaultPort) flags |= 16384;
        if (value.Contains('{') || value.Contains('}')) flags |= 32768;
        return flags;
    }

    private static object Validate(string text, (string Source, SourceSite Site)[] rows)
    {
        int windows = rows.Length;
        if (text.Length > 1_048_576) throw new InvalidDataException();
        var lines = text.Split('\n',StringSplitOptions.TrimEntries);
        var failure = Regex.Match(text,@"Manifest comparison failed (missing|short|io|timeout|argument|state|source|failed) ([0-9]{1,4})");
        if (failure.Success) Stage = "android-" + failure.Groups[1].Value + "-" + failure.Groups[2].Value;
        else if (lines.Any(s => s.StartsWith("FAILURES",StringComparison.Ordinal))) Stage = "assertion";
        else if (lines.Any(s => s.Contains("INSTRUMENTATION_CODE: 0",StringComparison.Ordinal))) Stage = "process";
        if (!lines.Contains("OK (1 test)") || !lines.Contains("INSTRUMENTATION_CODE: -1") ||
            lines.Any(s => s.StartsWith("FAILURES",StringComparison.Ordinal))) throw new InvalidDataException();
        Stage = "receipt";
        var data = lines.Where(s => s.StartsWith("QA LGM1 ",StringComparison.Ordinal)).Select(s => s[8..]).ToArray();
        if (data.Length < 2) throw new InvalidDataException();
        var header = Regex.Match(data[0],@"\Acounts (\d{1,4}) (\d{1,4}) (\d{1,3})\z");
        if (!header.Success) throw new InvalidDataException();
        int Number(string raw) => int.Parse(raw,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture);
        var android = Number(header.Groups[1].Value);
        var unread = Number(header.Groups[3].Value);
        if (android > Limit || Number(header.Groups[2].Value) != windows || unread > 120) throw new InvalidDataException();
        Stage = "rows";
        var aSeen = new HashSet<int>();
        var wSeen = new HashSet<int>();
        var changes = new List<object>();
        var mismatch = Fields.ToDictionary(field=>field,_=>0);
        var through = Fields.ToDictionary(field=>field,_=>0);
        int exact = 0, moved = 0, pairs = 0, count = 0;
        foreach (var line in data.Skip(1).SkipLast(1))
        {
            if (!line.StartsWith("rows ",StringComparison.Ordinal) || line.Length > 1024) throw new InvalidDataException();
            foreach (var value in line[5..].Split(';'))
            {
                if (!Regex.IsMatch(value,@"\A(?:-1|[0-9]{1,4}),(?:-1|[0-9]{1,4}),[0-9]{1,3},[0-5](?:,[0-9]{1,5})?\z"))
                    throw new InvalidDataException();
                var row = value.Split(',').Select(Number).ToArray();
                int a=row[0], w=row[1], mask=row[2], method=row[3];
                if (a >= android || w >= windows || a >= 0 && !aSeen.Add(a) || w >= 0 && !wSeen.Add(w) ||
                    mask >= 256 || (method == 5) != (a < 0 ^ w < 0) || a < 0 && w < 0 ||
                    (method is 0 or 5) != (mask == 0) || method == 4 && a != w ||
                    method == 1 && (mask&3) != 0 || method == 2 && (mask&10) != 0 || method == 3 && (mask&9) != 0)
                    throw new InvalidDataException();
                count++;
                var fields = new List<string>();
                if (method == 5) fields.Add("missing");
                else
                {
                    pairs++;
                    if (method == 0) exact++;
                    if (w != a) { moved++; fields.Add("order"); }
                    for (var i=0;i<Fields.Length;i++)
                    {
                        if ((mask & (1<<i)) != 0) { fields.Add(Fields[i]); mismatch[Fields[i]]++; }
                        if ((mask & ((2<<i)-1)) == 0) through[Fields[i]]++;
                    }
                }
                if (row.Length == 5 && row[4] > ushort.MaxValue) throw new InvalidDataException();
                if (fields.Count != 0)
                {
                    var form = w < 0 ? 0 : (mask & 8) != 0 ? Shape(rows[w].Site.Api) :
                        (mask & 16) != 0 ? Shape(rows[w].Site.EffectiveJar) : 0;
                    changes.Add(new { Android=a,Windows=w,Comparison=Methods[method],Fields=fields,
                        AndroidShape=row.Length == 5 ? row[4] : 0,WindowsShape=form });
                }
            }
        }
        if (aSeen.Count != android || wSeen.Count != windows || data[^1] != "complete "+count.ToString(CultureInfo.InvariantCulture))
            throw new InvalidDataException();
        var unordered = exact == windows && exact == android;
        return new { Android=android,Windows=windows,AndroidUnread=unread,Ordered=unordered && moved==0,
            Sorted=unordered,Exact=exact,Paired=pairs,Moved=moved,Mismatch=mismatch,EqualThrough=through,Differences=changes };
    }
}
