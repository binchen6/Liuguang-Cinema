using Microsoft.Data.Sqlite;
using TV.Models;
using TV.Services.Persistence;

namespace TV.Services.Library;

// Offline playback never supplies a file name or a URI to a media resolver.
// Check the volume and every parent before touching a file or cloud placeholder.
internal static class OfflineMedia
{
    private const FileAttributes RemoteOrIndirect = FileAttributes.ReparsePoint | FileAttributes.Offline |
        FileAttributes.Device | (FileAttributes)0x00400000 | (FileAttributes)0x00040000;

    internal static bool LocalPath(string path,bool allowMissing = false)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || path.Length < 4 || !char.IsAsciiLetter(path[0]) ||
                path[1] != ':' || path.AsSpan(2).Contains(':')) return false;
            var full = Path.GetFullPath(path);
            if (Path.GetPathRoot(full) is not { Length: 3 } root ||
                new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram))
                return false;
            var current = root;
            foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar,StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current,part);
                FileAttributes attributes;
                try { attributes = File.GetAttributes(current); }
                catch (Exception ex) when (allowMissing && ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
                if ((attributes & RemoteOrIndirect) != 0) return false;
                if (current == full) return (attributes & FileAttributes.Directory) == 0;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return false;
    }

    internal static bool Supported(string path) =>
        LocalMediaService.IsSupportedMedia(path) && !Path.GetExtension(path).Equals(".iso",StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<string> Arguments(IEnumerable<string> args)
    {
        var paths = new List<string>();
        foreach (var arg in args.Take(256))
        {
            try
            {
                var candidate = arg.Trim().Trim('"');
                if (candidate.Length == 0) continue;
                if (Uri.TryCreate(candidate,UriKind.Absolute,out var uri))
                {
                    if (!uri.IsFile || uri.IsUnc || uri.Host.Length != 0) continue;
                    candidate = uri.LocalPath;
                }
                var path = Path.GetFullPath(candidate);
                if (Supported(path) && LocalPath(path)) paths.Add(path);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { }
        }
        return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static string? MediaType(ReadOnlySpan<byte> data,string path)
    {
        if (!Supported(path) || data.Length < 12) return null;
        if (data.Slice(4,4).SequenceEqual("ftyp"u8) || data.Slice(4,4).SequenceEqual("moov"u8) ||
            data.Slice(4,4).SequenceEqual("mdat"u8))
            return AudioMedia.IsAudio(path) ? "audio/mp4" : "video/mp4";
        if (data.StartsWith(new byte[] { 0x1a,0x45,0xdf,0xa3 }))
            return Path.GetExtension(path).Equals(".webm",StringComparison.OrdinalIgnoreCase) ? "video/webm" : "video/x-matroska";
        if (data.StartsWith("RIFF"u8) && data.Slice(8,4).SequenceEqual("AVI "u8)) return "video/avi";
        if (data.StartsWith(new byte[] { 0x30,0x26,0xb2,0x75,0x8e,0x66,0xcf,0x11 }))
            return AudioMedia.IsAudio(path) ? "audio/x-ms-wma" : "video/x-ms-wmv";
        if (data.StartsWith(new byte[] { 0,0,1,0xba })) return "video/mpeg";
        if (data.Length > 388 && (data[0] == 0x47 && data[188] == 0x47 && data[376] == 0x47 ||
                data[4] == 0x47 && data[196] == 0x47 && data[388] == 0x47)) return "video/mp2t";
        if (data.StartsWith("OggS"u8)) return AudioMedia.IsAudio(path) ? "audio/ogg" : "video/ogg";
        return AudioMedia.ProbeSignature(data);
    }

    internal static (FileStream Stream,string ContentType) Open(string path)
    {
        if (!Supported(path) || !LocalPath(path)) throw new InvalidDataException("请选择已保存在本机的音视频文件。");
        var stream = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        try
        {
            var prefix = new byte[(int)Math.Min(stream.Length,256 * 1024)];
            stream.ReadExactly(prefix);
            var type = MediaType(prefix,path) ?? throw new InvalidDataException("离线模式仅支持可识别的本地音视频，不打开播放列表或链接。");
            stream.Position = 0;
            return (stream,type);
        }
        catch { stream.Dispose(); throw; }
    }

    internal sealed record Entry(string Path,string Title);

    // Only existing paths and display titles. Avoid normal startup, migrations,
    // folder watchers, metadata providers, logins and remote artwork.
    internal static List<Entry> Library()
    {
        if (!LocalPath(AppPaths.Database) || !LocalPath(AppPaths.Database + "-wal",allowMissing:true) ||
            !LocalPath(AppPaths.Database + "-shm",allowMissing:true) ||
            !LocalPath(AppPaths.Database + "-journal",allowMissing:true)) return [];
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = AppPaths.Database, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        db.Open();
        var entries = new List<Entry>();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in new[] { "downloads","local_files" })
        {
            using var command = db.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$table";
            command.Parameters.AddWithValue("$table",table);
            if (command.ExecuteScalar() is null) continue;
            command.CommandText = table == "downloads"
                ? "SELECT path,title,episode FROM downloads ORDER BY added DESC LIMIT 2000"
                : "SELECT path,title,'' FROM local_files ORDER BY modified DESC LIMIT 2000";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var path = reader.GetString(0);
                if (!known.Add(path) || !Supported(path) || !LocalPath(path)) continue;
                var title = string.Join(" · ",new[] {reader.GetString(1),reader.GetString(2)}.Where(text => text.Length != 0));
                entries.Add(new(path,title.Length != 0 ? title : Path.GetFileName(path)));
            }
        }
        return entries;
    }
}
