using Microsoft.UI.Xaml;
using TV.Services;
using TV.Services.Persistence;

namespace TV;

public sealed partial class App : Application
{
    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            TryFlushPlaybackHistoryOnExit();
            Diagnostics.Log(args.ExceptionObject?.ToString() ?? "Unknown unhandled exception");
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => TryFlushPlaybackHistoryOnExit();
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Diagnostics.Log($"未观察的后台任务异常: {args.Exception?.GetBaseException().GetType().Name} {args.Exception?.GetBaseException().Message}");
            args.SetObserved();
        };
    }

    public static AppServices Services { get; private set; } = null!;
    public static bool PlayerOnly { get; internal set; }
    public static string? StartupVideoPath { get; internal set; }
    public static IReadOnlyList<string> StartupVideoPaths { get; internal set; } = [];
    internal static MainWindow Window { get; private set; } = null!;
    internal static MainWindow PlaybackWindow => Window.PlaybackWindow;
    private static Views.OfflineWindow? _offline;

    internal static void OpenLocal(string path) => OpenLocal([path]);

    internal static void OpenLocal(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        StartupVideoPath = paths[0];
        StartupVideoPaths = paths;
        if (_offline != null) _offline.Restore(paths);
        else Window?.OpenLocal(paths);
    }

    internal static void RestoreActiveWindow()
    {
        if (_offline != null) _offline.Restore();
        else Window?.RestoreWindow();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (NoticeConsent.AllowsNetwork()) StartApprovedApp();
        else
        {
            _offline = new Views.OfflineWindow(StartupVideoPaths,ContinueAfterReading);
            _offline.Activate();
        }
    }

    private static void ContinueAfterReading(bool fromSettings)
    {
        if (_offline is not { } gate || !NoticeConsent.AllowsNetwork()) return;
        if (fromSettings)
        {
            StartupVideoPath = null;
            StartupVideoPaths = [];
        }
        PlayerOnly = StartupVideoPaths.Count != 0;
        try { StartApprovedApp(); }
        catch (Exception ex)
        {
            Diagnostics.Log($"完整模式启动失败 {ex.GetType().Name}: {ex.Message}");
            try { Services?.Dispose(); }
            finally { Current.Exit(); }
        }
        finally
        {
            _offline = null;
            gate.Close();
        }
    }

    private static void StartApprovedApp()
    {
        Services = new AppServices(PlayerOnly);
        if (!PlayerOnly) _ = Task.Run(() => Services.SiteLink.Resume());
        Diagnostics.Log("Application launch" + (PlayerOnly ? " (direct local player)" : string.Empty));
        _ = Task.Run(async () =>
        {
            try { await Services.Database.InitializeAsync().ConfigureAwait(false); }
            catch (Exception ex) { Diagnostics.Log($"启动数据库读取失败: {ex.Message}"); }
        });
        Window = new MainWindow();
        Window.Activate();
        Diagnostics.Log("Window activated");
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        TryFlushPlaybackHistoryOnExit();
        try
        {
            var path = Path.Combine(AppPaths.Root, "last-error.log");
            if (!TV.Services.Library.OfflineMedia.LocalPath(path,allowMissing:true)) return;
            Directory.CreateDirectory(AppPaths.Root);
            File.AppendAllText(path, $"[{DateTimeOffset.Now:O}] {Diagnostics.Redact(e.Exception?.ToString() ?? e.Message)}\n");
        }
        catch { }
    }

    private static void TryFlushPlaybackHistoryOnExit()
    {
        try { Window?.ViewModel.Player.FlushHistoryOnExit(); }
        catch { }
    }
}
