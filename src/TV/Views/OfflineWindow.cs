using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TV.Controls;
using TV.Services;
using TV.Services.Library;
using TV.Services.Persistence;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace TV.Views;

// A separate shell owns the lifetime of local streams. Nothing here constructs
// AppServices, registers a tray icon, starts a listener or loads a repository.
internal sealed partial class OfflineWindow : Window, IDisposable
{
    private readonly Grid _root = new() { RowSpacing = 16, Padding = new Thickness(24) };
    private readonly Grid _stage = new();
    private readonly TextBlock _title = new() { Text = "流光影院", TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _welcome = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 430, FontSize = 18
    };
    private readonly Button _open = new() { Content = "打开本地文件" };
    private readonly Button _library = new() { Content = "下载与本地媒体" };
    private readonly Button _settings = new() { Content = "设置 · 协议与联网" };
    private readonly Action<bool> _continue;
    private MediaPlayerElement? _surface;
    private MediaPlayer? _player;
    private MediaSource? _source;
    private IRandomAccessStream? _stream;
    private IReadOnlyList<string> _pending;
    private IReadOnlyList<string> _queue = [];
    private int _index;
    private bool _busy, _closed, _entered;

    internal OfflineWindow(IReadOnlyList<string> paths,Action<bool> onAccepted)
    {
        _pending = paths;
        _continue = onAccepted;
        Title = "流光影院 · 协议阅读";
        try { AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory,"Assets","App.ico")); }
        catch (Exception ex) { Diagnostics.Log("本地窗口图标不可用 " + ex.GetType().Name); }
        _root.Background = ThemeResources.ResolveThemeBrush(_root,"SolidBackgroundFillColorBaseBrush");
        _stage.Background = ThemeResources.ResolveThemeBrush(_root,"CardBackgroundFillColorDefaultBrush");
        _stage.CornerRadius = new CornerRadius(12);
        _title.Style = ThemeResources.TryGet<Style>("SectionTitleText");
        _status.Style = ThemeResources.TryGet<Style>("BodyText");
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1,GridUnitType.Star) });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _stage.Children.Add(_welcome);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Visibility = Visibility.Collapsed };
        foreach (var button in new[] { _open,_library,_settings })
        {
            button.Style = ThemeResources.TryGet<Style>(button == _open ? "PrimaryButtonStyle" : "SecondaryButtonStyle");
            actions.Children.Add(button);
        }
        _root.SizeChanged += (_,args) => actions.Orientation = args.NewSize.Width < 600 ? Orientation.Vertical : Orientation.Horizontal;
        AutomationProperties.SetAutomationId(_settings,"OfflineSettings");
        AutomationProperties.SetAutomationId(_open,"OfflineOpen");
        AutomationProperties.SetAutomationId(_library,"OfflineLibrary");
        _root.Children.Add(_title);
        Grid.SetRow(_stage,1);
        _root.Children.Add(_stage);
        Grid.SetRow(actions,2);
        _root.Children.Add(actions);
        Grid.SetRow(_status,3);
        _root.Children.Add(_status);
        _open.Click += async (_,_) => await ChooseFileAsync();
        _library.Click += async (_,_) => await ChooseLibraryAsync();
        _settings.Click += async (_,_) => await ReviewAsync(true);
        _root.Loaded += async (_,_) =>
        {
            if (_entered || _closed) return;
            _entered = true;
            await ReviewAsync(false);
            if (!_closed) actions.Visibility = Visibility.Visible;
        };
        Closed += (_,_) => Dispose();
        Content = _root;
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        ReleaseMedia();
    }

    internal void Restore(IReadOnlyList<string>? paths = null)
    {
        if (_closed) return;
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter
            { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        Activate();
        if (paths is not { Count: > 0 }) return;
        _pending = paths;
        StartPending();
    }

    private void StartPending()
    {
        if (_closed || !_entered || _busy || _pending.Count == 0) return;
        _queue = _pending;
        _pending = [];
        _index = 0;
        Play(_queue[0]);
    }

    private async Task ReviewAsync(bool fromSettings)
    {
        if (_busy || _closed) return;
        _busy = true;
        var status = "联网功能已关闭。需要启用时，请在设置中重新阅读并同意用户协议。";
        try
        {
            _player?.Pause();
            var choice = NoticeConsent.Read();
            if (fromSettings || choice.Current == NoticeStep.Disclaimer)
            {
                var read = await NoticeDialog.ReadAsync(this,_root.XamlRoot,false);
                if (_closed || read != ContentDialogResult.Primary) return;
                choice = choice.AcknowledgeDisclaimer();
                // On a settings review the previous agreement can still be valid.
                // Publish both changes together only when a choice is made.
                if (!fromSettings) choice.Save();
            }
            if (fromSettings || choice.Current == NoticeStep.Agreement)
            {
                var read = await NoticeDialog.ReadAsync(this,_root.XamlRoot,true);
                if (_closed || read == ContentDialogResult.None) return;
                choice = choice with { AgreementHash = LegalText.Agreement.Hash, Accepted = read == ContentDialogResult.Primary };
                choice.Save();
            }
            if (!_closed && choice.Current == NoticeStep.Online && NoticeConsent.AllowsNetwork())
            {
                ReleaseMedia();
                _continue(fromSettings);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("打开或保存阅读记录失败 " + ex.GetType().Name);
            status = "未能读取协议或保存选择。已保持离线，请检查安装文件和数据目录权限后在设置中重试。";
        }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                Title = "流光影院 · 离线模式";
                if (_player == null) _title.Text = "离线模式";
                _welcome.Text = "打开本机音视频文件，或从已下载的内容中选择。";
                _status.Text = status;
                Diagnostics.Log("Offline window ready");
                StartPending();
            }
        }
    }

    private async Task ChooseFileAsync()
    {
        if (_busy || _closed) return;
        _busy = true;
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(AppWindow.Id);
            foreach (var ext in LocalMediaService.Extensions.Where(ext => OfflineMedia.Supported("media" + ext)))
                picker.FileTypeFilter.Add(ext);
            var files = await picker.PickMultipleFilesAsync();
            if (files is { Count: > 0 }) _pending = files.Select(file => file.Path).ToArray();
        }
        catch (Exception) { if (!_closed) _status.Text = "无法打开文件选择器，请从资源管理器打开本地文件。"; }
        finally { _busy = false; StartPending(); }
    }

    private async Task ChooseLibraryAsync()
    {
        if (_busy || _closed) return;
        _busy = true;
        try
        {
            _status.Text = "正在读取本地文件记录…";
            var entries = await Task.Run(OfflineMedia.Library);
            if (_closed) return;
            if (entries.Count == 0)
            {
                _status.Text = "暂无可用的下载或本地媒体记录。可以直接打开本机文件。";
                return;
            }
            var list = new ListView
            {
                ItemsSource = entries.Select(entry => entry.Title).ToArray(),
                MaxHeight = Math.Clamp(_root.ActualHeight - 225,110,460), SelectionMode = ListViewSelectionMode.Single
            };
            AutomationProperties.SetAutomationId(list,"OfflineMediaList");
            AutomationProperties.SetName(list,"本地文件");
            var dialog = new ContentDialog
            {
                Title = "下载与本地媒体", Content = list, CloseButtonText = "取消",
                PrimaryButtonText = "播放", IsPrimaryButtonEnabled = false
            };
            list.SelectionChanged += (_,_) => dialog.IsPrimaryButtonEnabled = list.SelectedIndex >= 0;
            _status.Text = $"已找到 {entries.Count} 个本地文件";
            if (await DialogKit.ShowAsync(DialogKit.Configure(dialog,_root.XamlRoot,maxWidth:660)) == ContentDialogResult.Primary &&
                list.SelectedIndex >= 0 && list.SelectedIndex < entries.Count) _pending = [entries[list.SelectedIndex].Path];
        }
        catch (Exception) { if (!_closed) _status.Text = "无法读取本地记录。可以直接打开已下载的文件。"; }
        finally { _busy = false; StartPending(); }
    }

    private void Play(string path)
    {
        ReleaseMedia();
        try
        {
            var (file,type) = OfflineMedia.Open(path);
            try { _stream = file.AsRandomAccessStream(); }
            catch { file.Dispose(); throw; }
            _source = MediaSource.CreateFromStream(_stream,type);
            _surface ??= new MediaPlayerElement { AreTransportControlsEnabled = true };
            if (_surface.Parent == null) _stage.Children.Add(_surface);
            _surface.Visibility = Visibility.Visible;
            _welcome.Visibility = Visibility.Collapsed;
            var player = _player = new MediaPlayer();
            _surface.SetMediaPlayer(player);
            _title.Text = Path.GetFileName(path);
            _status.Text = "正在打开本地文件…";
            var queue = DispatcherQueue;
            player.MediaOpened += (_,_) => queue.TryEnqueue(() =>
            {
                if (!_closed && _player == player) _status.Text = "离线播放 · 使用 Windows 本机解码器";
            });
            player.MediaFailed += (_,_) => queue.TryEnqueue(() =>
            {
                if (_closed || _player != player) return;
                ReleaseMedia();
                _status.Text = "Windows 无法解码这个文件，请选择其他本地文件。";
            });
            player.MediaEnded += (_,_) => queue.TryEnqueue(() =>
            {
                if (!_closed && !_busy && _player == player && _index + 1 < _queue.Count) Play(_queue[++_index]);
            });
            var reported = 0;
            player.PlaybackSession.PositionChanged += (session,_) =>
            {
                if (Volatile.Read(ref reported) != 0) return;
                queue.TryEnqueue(() =>
                {
                    if (_closed || _player != player || session.Position.TotalMilliseconds < 200 ||
                        session.PlaybackState != MediaPlaybackState.Playing || Interlocked.Exchange(ref reported,1) != 0) return;
                    Diagnostics.Log($"Offline playback advancing {session.NaturalVideoWidth}x{session.NaturalVideoHeight}");
                });
            };
            player.Source = _source;
            player.Play();
        }
        catch (Exception ex)
        {
            ReleaseMedia();
            Diagnostics.Log("Offline playback rejected " + ex.GetType().Name);
            _status.Text = ex is InvalidDataException ? ex.Message : "无法播放该文件，请确认文件保存在本机且 Windows 支持其格式。";
        }
    }

    private void ReleaseMedia()
    {
        var player = _player;
        _player = null;
        try
        {
            if (_surface != null)
            {
                _surface.SetMediaPlayer(null);
                _surface.Visibility = Visibility.Collapsed;
                _welcome.Visibility = Visibility.Visible;
            }
            if (player != null) player.Source = null;
        }
        catch (Exception ex) { Diagnostics.Log("停止本地播放 " + ex.GetType().Name); }
        Release(player);
        Release(_source);
        _source = null;
        Release(_stream);
        _stream = null;

        static void Release(IDisposable? resource)
        {
            try { resource?.Dispose(); }
            catch (Exception ex) { Diagnostics.Log("释放本地媒体 " + ex.GetType().Name); }
        }
    }
}
