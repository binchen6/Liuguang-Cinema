using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TV.Controls;
using TV.Services.Packs;
using TV.Services.Persistence;
using TV.Services.Playback;

namespace TV.Services.Maintenance;

public sealed record DiagnosticBundleResult(
    string OutputPath,
    int FileCount,
    long TotalBytes,
    int LogErrorLines,
    int LogWarningLines);

/// <summary>
/// Exports a self-contained, strictly redacted ZIP archive containing runtime environment info,
/// playback/audio/renderer telemetry, installed adapter pack &amp; repository overview, non-sensitive
/// preferences, and re-redacted diagnostic/crash logs for rapid root-cause triage.
/// Never includes credentials, cookies, API keys, tokens, or raw SQLite database files.
/// </summary>
public static class DiagnosticBundleService
{
    private const int MaxLogFileBytes = 4 * 1024 * 1024;
    private const int MaxRecentFindings = 80;

    private static readonly string[] SafeSettingKeys =
    [
        "playback.hardware",
        "playback.audioOutput",
        "playback.networkCache",
        "playback.liveCache",
        "playback.volume",
        "playback.defaultQuality",
        "playback.autoNext",
        "playback.resume",
        "playback.autoSwitchLine",
        "playback.skipEnabled",
        "playback.cloudAcceleration",
        "playback.cloudThreads",
        "playback.cloudChunkMb",
        PlaybackFeatures.AdaptiveQualityKey,
        PlaybackFeatures.NativeAdvancedColorKey,
        PlaybackFeatures.ColorRestorationKey,
        PlaybackFeatures.ClarityEnhancementKey,
        PlaybackFeatures.SmartPrefetchKey,
        HlsPlaylistCleaner.SettingKey,
        "network.dns",
        "search.concurrency",
        "source.autoRefresh",
        "ui.theme",
        "ui.animations",
        "ui.minimizeToTray",
        "ui.closeBehavior",
        "updates.autoCheck",
        "packs.lastAutoUpgradeVersion"
    ];

    private static readonly string[] LogCandidates =
    [
        "diagnostic.log",
        "diagnostic.log.1",
        "last-error.log",
        "update-install.log",
        "update-error.log"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string SuggestedFileName() => $"liuguang-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip";

    public static async Task<DiagnosticBundleResult> ExportAsync(
        AppServices services,
        string destinationZipPath,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationZipPath);

        Diagnostics.Flush();

        var fullOutput = Path.GetFullPath(destinationZipPath);
        if (Path.GetDirectoryName(fullOutput) is { Length: > 0 } dir)
            Directory.CreateDirectory(dir);

        var tempZip = fullOutput + $".tmp-{Guid.NewGuid():N}";
        var fileCount = 0;
        var errorLines = 0;
        var warningLines = 0;
        var recentFindings = new List<string>(MaxRecentFindings);

        try
        {
            var appVersion = ReadDisplayVersion();
            var safeSettings = await ReadSafeSettingsAsync(services.Database, token).ConfigureAwait(false);
            var playerSnapshot = services.HasPlayer ? services.Player.CaptureDiagnosticsSnapshot() : null;
            var installedPacks = ReadInstalledPacksSafe(services);
            var repositories = ReadRepositoriesSafe(services);

            var logPayloads = new List<(string EntryName, string Content)>();
            foreach (var fileName in LogCandidates)
            {
                token.ThrowIfCancellationRequested();
                var path = Path.Combine(AppPaths.Root, fileName);
                if (!File.Exists(path)) continue;
                var raw = ReadTailTextSafe(path, MaxLogFileBytes);
                if (raw is null) continue;
                var redacted = RedactMultiline(raw);
                logPayloads.Add(($"logs/{fileName}", redacted));
                if (fileName == "diagnostic.log")
                    AnalyzeLogLines(redacted, recentFindings, out errorLines, out warningLines);
            }

            var diagnosticsModel = new
            {
                exportedAt = DateTimeOffset.Now.ToString("O"),
                app = new
                {
                    name = "流光影院 (Liuguang Cinema)",
                    version = appVersion,
                    processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
                    framework = RuntimeInformation.FrameworkDescription,
                    baseDirectory = RedactUserProfilePath(AppContext.BaseDirectory),
                    dataRoot = RedactUserProfilePath(AppPaths.Root),
                    playerOnly = services.PlayerOnly
                },
                system = new
                {
                    osDescription = RuntimeInformation.OSDescription,
                    osArchitecture = RuntimeInformation.OSArchitecture.ToString(),
                    cpuCores = Environment.ProcessorCount,
                    workingSetMb = Math.Round(Environment.WorkingSet / (1024d * 1024d), 1),
                    gcHeapMb = Math.Round(GC.GetTotalMemory(false) / (1024d * 1024d), 1),
                    uptimeSeconds = Math.Round(Environment.TickCount64 / 1000d, 1),
                    gpuAdapter = EnhancedVideoRenderer.LastDetectedGpuAdapter,
                    rendererTelemetry = EnhancedVideoRenderer.LastTelemetrySummary
                },
                playback = playerSnapshot,
                settings = safeSettings,
                adapterPacks = installedPacks,
                repositories,
                logSummary = new
                {
                    includedLogs = logPayloads.Select(item => item.EntryName).ToArray(),
                    errorLines,
                    warningLines,
                    recentFindings
                }
            };

            var summaryText = BuildSummaryText(appVersion, playerSnapshot, safeSettings, installedPacks, repositories,
                logPayloads.Select(item => item.EntryName).ToArray(), errorLines, warningLines, recentFindings);
            var jsonText = JsonSerializer.Serialize(diagnosticsModel, JsonOptions);

            using (var archive = ZipFile.Open(tempZip, ZipArchiveMode.Create, Encoding.UTF8))
            {
                WriteUtf8Entry(archive, "summary.txt", summaryText);
                fileCount++;
                WriteUtf8Entry(archive, "diagnostics.json", jsonText);
                fileCount++;
                foreach (var (entryName, content) in logPayloads)
                {
                    WriteUtf8Entry(archive, entryName, content);
                    fileCount++;
                }
            }

            File.Move(tempZip, fullOutput, overwrite: true);
            var totalBytes = new FileInfo(fullOutput).Length;
            Diagnostics.Log($"已导出诊断包: files={fileCount}, size={totalBytes}B, errors={errorLines}, warnings={warningLines}");
            return new DiagnosticBundleResult(fullOutput, fileCount, totalBytes, errorLines, warningLines);
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    private static async Task<Dictionary<string, string>> ReadSafeSettingsAsync(DatabaseService database, CancellationToken token)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await database.InitializeAsync(token).ConfigureAwait(false);
            foreach (var key in SafeSettingKeys)
            {
                if (await database.GetSettingAsync(key, token).ConfigureAwait(false) is { } value)
                    result[key] = Diagnostics.Redact(value);
            }
        }
        catch (Exception ex)
        {
            result["_error"] = ex.GetType().Name;
        }
        return result;
    }

    private static object[] ReadInstalledPacksSafe(AppServices services)
    {
        try
        {
            var packs = services.HasRepoPacks ? services.RepoPacks.InstalledPacks : [];
            if (packs.Count == 0 && Directory.Exists(AppPaths.RepoPacks))
            {
                var fallback = new List<object>();
                foreach (var dir in Directory.GetDirectories(AppPaths.RepoPacks))
                {
                    var manifestPath = Path.Combine(dir, "manifest.json");
                    var installPath = Path.Combine(dir, ".installation.json");
                    fallback.Add(new
                    {
                        directory = Path.GetFileName(dir),
                        hasManifest = File.Exists(manifestPath),
                        hasInstallStamp = File.Exists(installPath)
                    });
                }
                return fallback.ToArray();
            }
            return packs.Select(p => (object)new
            {
                id = p.Definition.Id,
                name = p.Definition.Name,
                version = p.Definition.Version,
                origin = p.Origin.ToString(),
                isLegacyUnstamped = p.IsLegacyUnstamped,
                ruleCount = p.Definition.Sites.Count
            }).ToArray();
        }
        catch (Exception ex)
        {
            return [new { error = ex.GetType().Name }];
        }
    }

    private static object ReadRepositoriesSafe(AppServices services)
    {
        try
        {
            if (!services.HasConfig)
                return new { loaded = false };
            var active = services.Config.ActiveRepository;
            var current = services.Config.Current;
            return new
            {
                loaded = true,
                activeId = services.Config.ActiveRepositoryId,
                activeName = active?.Name ?? string.Empty,
                activeUrl = Diagnostics.Redact(services.Config.ActiveUrl ?? string.Empty),
                activeSiteCount = current?.Sites.Count ?? 0,
                importedCount = services.Config.Repositories.Count,
                repositories = services.Config.Repositories.Select(r => new
                {
                    id = r.Id,
                    name = r.Name,
                    url = Diagnostics.Redact(r.Url ?? string.Empty),
                    isActive = string.Equals(r.Id, services.Config.ActiveRepositoryId, StringComparison.OrdinalIgnoreCase)
                }).ToArray()
            };
        }
        catch (Exception ex)
        {
            return new { loaded = false, error = ex.GetType().Name };
        }
    }

    private static string? ReadTailTextSafe(string path, int maxBytes)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            var truncated = false;
            if (length > maxBytes)
            {
                stream.Seek(length - maxBytes, SeekOrigin.Begin);
                truncated = true;
            }
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            if (truncated) reader.ReadLine(); // drop partial first UTF-8 line
            var body = reader.ReadToEnd();
            return truncated
                ? $"[diagnostic-bundle] truncated to last {maxBytes / (1024 * 1024)} MB of {length} bytes\n" + body
                : body;
        }
        catch
        {
            return null;
        }
    }

    internal static string RedactMultiline(string content)
    {
        if (string.IsNullOrEmpty(content)) return string.Empty;
        var sb = new StringBuilder(content.Length);
        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            sb.AppendLine(RedactUserProfilePath(Diagnostics.Redact(line)));
        }
        return sb.ToString();
    }

    private static string RedactUserProfilePath(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
            value = value.Replace(userProfile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        return value;
    }

    private static void AnalyzeLogLines(string redactedLog, List<string> recentFindings, out int errorLines, out int warningLines)
    {
        errorLines = 0;
        warningLines = 0;
        var queue = new Queue<string>(MaxRecentFindings);
        using var reader = new StringReader(redactedLog);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var isKnownBenignNative =
                line.Contains("option quiet does not exist", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("ES_OUT_SET_(GROUP_)PCR  is called too late", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Failed to set on top", StringComparison.OrdinalIgnoreCase);
            var isError = !isKnownBenignNative && (
                          line.Contains("LibVLC Error", StringComparison.Ordinal) ||
                          line.Contains("Exception", StringComparison.Ordinal) ||
                          line.Contains("失败", StringComparison.Ordinal) ||
                          line.Contains("崩溃", StringComparison.Ordinal));
            var isAudioOrFrameWarn = isKnownBenignNative ||
                                     line.Contains("LibVLC Warning", StringComparison.Ordinal) ||
                                     line.Contains("音频管线状态", StringComparison.Ordinal) ||
                                     line.Contains("暂停恢复", StringComparison.Ordinal) ||
                                     line.Contains("硬件解码器不可用", StringComparison.Ordinal) ||
                                     line.Contains("音轨静默丢失", StringComparison.Ordinal);
            if (isError) errorLines++;
            if (isAudioOrFrameWarn) warningLines++;
            if (isError || isAudioOrFrameWarn)
            {
                if (queue.Count >= MaxRecentFindings) queue.Dequeue();
                queue.Enqueue(line);
            }
        }
        recentFindings.AddRange(queue);
    }

    private static string BuildSummaryText(
        string appVersion,
        PlayerDiagnosticsSnapshot? player,
        Dictionary<string, string> settings,
        object[] installedPacks,
        object repositories,
        string[] includedLogs,
        int errorLines,
        int warningLines,
        List<string> recentFindings)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine("============================================================");
        sb.AppendLine("流光影院 (Liuguang Cinema) 诊断摘要");
        sb.AppendLine("============================================================");
        sb.AppendLine(CultureInfo.InvariantCulture, $"导出时间: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"应用版本: {appVersion}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"操作系统: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"运行环境: {RuntimeInformation.FrameworkDescription} · CPU {Environment.ProcessorCount} 线程 · 内存 {Environment.WorkingSet / (1024d * 1024d):0.0} MB");
        if (!string.IsNullOrWhiteSpace(EnhancedVideoRenderer.LastDetectedGpuAdapter))
            sb.AppendLine(CultureInfo.InvariantCulture, $"GPU 适配器: {EnhancedVideoRenderer.LastDetectedGpuAdapter}");
        if (!string.IsNullOrWhiteSpace(EnhancedVideoRenderer.LastTelemetrySummary))
            sb.AppendLine(CultureInfo.InvariantCulture, $"最近渲染状态: {EnhancedVideoRenderer.LastTelemetrySummary}");
        sb.AppendLine();

        sb.AppendLine("[播放与音频管线]");
        if (player is null)
        {
            sb.AppendLine("本次启动尚未初始化播放器核心。");
        }
        else
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"状态: {player.State} (generation={player.Generation}) · 音频后端={player.AudioBackend} · 硬解={player.HardwareDecoding} (硬解不可用={player.HardwareDecoderUnavailable}) · 自研回调渲染={player.CustomVideoCallbacks}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"音视频轨道: audioTrack={player.AudioTrack} (共 {player.AudioTrackCount} 轨) · 音量={player.Volume}% · 倍速={player.Rate:0.##}x · 分辨率={player.VideoWidth}x{player.VideoHeight} ({player.RawFrameRate:0.##} fps)");
            if (!string.IsNullOrWhiteSpace(player.MediaInfo))
                sb.AppendLine(CultureInfo.InvariantCulture, $"媒体参数: {player.MediaInfo}");
            if (!string.IsNullOrWhiteSpace(player.AudioInfo))
                sb.AppendLine(CultureInfo.InvariantCulture, $"音频参数: {player.AudioInfo}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"音频异常计数: 迟到丢包={player.AudioLateDrops}, 输出重置={player.AudioOutputFlushes}, 补静音={player.AudioSilenceInserts}, 漂移校正={player.AudioDriftCorrections}, 设备断开={player.AudioDeviceDisconnects}, 音轨重绑={player.AudioTrackRebinds}, 暂停恢复={player.PauseResumeCount}, 恢复时钟偏移={player.PostPauseAudioAnomalies}");
        }
        sb.AppendLine();

        sb.AppendLine("[关键偏好设置 (已排除全部敏感凭据)]");
        foreach (var kv in settings.OrderBy(item => item.Key, StringComparer.Ordinal))
            sb.AppendLine(CultureInfo.InvariantCulture, $"  {kv.Key} = {kv.Value}");
        sb.AppendLine();

        sb.AppendLine(CultureInfo.InvariantCulture, $"[已安装适配包 ({installedPacks.Length})]");
        sb.AppendLine(JsonSerializer.Serialize(installedPacks, JsonOptions));
        sb.AppendLine();

        sb.AppendLine("[片源仓库概览 (URL 已脱敏)]");
        sb.AppendLine(JsonSerializer.Serialize(repositories, JsonOptions));
        sb.AppendLine();

        sb.AppendLine(CultureInfo.InvariantCulture, $"[日志统计] 包含文件: {string.Join(", ", includedLogs)} | 错误行: {errorLines} | 告警/音视频事件行: {warningLines}");
        if (recentFindings.Count > 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"[最近 {recentFindings.Count} 条关键告警/错误]");
            foreach (var line in recentFindings) sb.AppendLine("  " + line);
        }
        return sb.ToString();
    }

    private static string ReadDisplayVersion()
    {
        var assembly = typeof(DiagnosticBundleService).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0];
        if (!string.IsNullOrWhiteSpace(info)) return info;
        var version = assembly.GetName().Version;
        return version is null ? "unknown" : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    private static void WriteUtf8Entry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
