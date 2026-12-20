using System.IO.Compression;
using System.Text;
using TV.Services.Http;

namespace TV.Services.Configuration;

/// <summary>One optional file-compression layer, bounded independently of HTTP compression.</summary>
internal static class SubscriptionText
{
    internal const int RepositoryLimit = 8 * 1024 * 1024;
    internal const int PlaylistLimit = 12 * 1024 * 1024;

    internal static byte[] Unpack(byte[] input, int limit)
    {
        if (input.Length > limit) throw new InvalidDataException("订阅文件超过容量限制。");
        if (input is not [0x1f, 0x8b, ..]) return input;
        using var stream = new MemoryStream(input, writable: false);
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while ((read = gzip.Read(buffer)) > 0)
        {
            if (output.Length + read > limit) throw new InvalidDataException("解压后的订阅文件超过容量限制。");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    internal static string Decode(byte[] bytes, string? characterSet = null)
    {
        if (bytes is [0xff, 0xfe, ..]) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes is [0xfe, 0xff, ..]) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes is [0xef, 0xbb, 0xbf, ..]) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        var charset = characterSet?.Trim('"', '\'').ToLowerInvariant();
        if (charset is "big5" or "gb18030" or "gb2312" or "gbk" or "cp936")
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(charset == "big5" ? "big5" : "GB18030").GetString(bytes);
        }
        return SourceHttpClient.DecodeText(bytes);
    }

    internal static string Playlist(byte[] bytes, string? characterSet = null) =>
        Decode(Unpack(bytes, PlaylistLimit), characterSet);
}
