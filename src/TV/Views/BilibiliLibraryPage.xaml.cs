using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;
using TV.Controls;
using TV.Models;
using TV.Services.Http;
using TV.Services.Vod.Native;
using TV.ViewModels;


namespace TV.Views;

public sealed partial class BilibiliLibraryPage : Page
{
    private readonly NavigationRailController _segments;
    private BilibiliLibraryViewModel? _active;

    public BilibiliLibraryPage()
    {
        InitializeComponent();
        _segments = NavigationMotion.AttachHorizontalList(SegmentList, SegmentTrackHost, SegmentGlidePill,
            HorizontalIndicatorMode.PillMatchWidth, SegmentScroller);
        MotionService.AttachTactile(RefreshButton, 1.04f, .94f, -1f);
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (DataContext is not BilibiliLibraryViewModel vm) return;
        SegmentList.SelectedIndex = SegmentIndex(vm.RequestedSection);
        _active = vm;
        _segments.Sync(animate: false);
        Activate(vm.RequestedSection);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _active?.Suspend();
        _active = null;
    }

    private static int SegmentIndex(int section) => section switch { 3 => 0, 4 => 4, _ => section + 1 };
    private static int Section(int index) => index switch { 0 => 3, 4 => 4, _ => index - 1 };
    internal void SelectSection(int section) => SegmentList.SelectedIndex = SegmentIndex(Math.Clamp(section, 0, 4));
    internal void Refresh() => Activate(Section(SegmentList.SelectedIndex), true);

    private void OnSegmentSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_active is not { } vm || SegmentList.SelectedIndex is not (>= 0 and <= 4)) return;
        _segments.Sync(animate: true, bringIntoView: true);
        MotionService.SlideAcross(BiliGrid, SegmentList.SelectedIndex > SegmentIndex(vm.RequestedSection) ? 9 : -9);
        Activate(Section(SegmentList.SelectedIndex));
    }

    private async void Activate(int section, bool force = false)
    {
        if (_active is not { } vm || section < 0) return;
        try
        {
            var loading = vm.ActivateAsync(section, force);
            UpdateBiliGrid();
            await loading;
            if (_active == vm && vm.RequestedSection == section) UpdateBiliGrid();
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (_active == vm && vm.RequestedSection == section) vm.Notice = "暂时无法加载，请刷新重试。"; }
    }

    private async void OnOfficialVerification(object sender, RoutedEventArgs args)
    {
        if (_active is not { VerificationRequest: { } challenge } vm || XamlRoot is not { } root ||
            sender is not Button button || !BilibiliVodProvider.OfficialChallenge(challenge)) return;
        var revision = App.Services.BilibiliAccount.AccountRevision;
        button.IsEnabled = false;
        try
        {
            var dialog = new SiteVerificationDialog(App.Services, challenge, root);
            if (await dialog.ShowAsync(this, () => _active == vm && ReferenceEquals(vm.VerificationRequest, challenge) &&
                    App.Services.BilibiliAccount.AccountRevision == revision) && IsLoaded && _active == vm)
                await vm.RetryVerifiedAsync(challenge, revision);
        }
        catch (Exception) { if (_active == vm && vm.VerificationRequest == challenge) vm.Notice = "暂时无法完成 B 站验证。"; }
        finally { button.IsEnabled = true; }
    }

    private async void OnSyncPreferences(object sender, RoutedEventArgs args)
    {
        if (XamlRoot is not { } root || sender is not Button button || _active is not { } vm) return;
        button.IsEnabled = false;
        using var loading = new CancellationTokenSource();
        try
        {
            var account = App.Services.BilibiliAccount;
            var options = account.SyncOptions();
            BilibiliIdentity? identity = null;
            SiteVerificationRequiredException? pending = null;
            var token = loading.Token;
            bool Current() => !token.IsCancellationRequested && IsLoaded && XamlRoot == root && _active == vm &&
                options.Revision == account.AccountRevision;
            var privacy = new CheckBox { Content = "B 站隐私模式", IsChecked = options.Private };
            var history = new CheckBox { Content = "将新播放进度写回 B 站", IsChecked = options.Progress, IsEnabled = false };
            var favorite = new CheckBox { Content = "将本机新增收藏加入 B 站收藏夹", IsChecked = options.Folder > 0, IsEnabled = false };
            var folder = new AnchoredChoice { Header = "收藏夹", PlaceholderText = "选择收藏夹", IsEnabled = false,
                HorizontalAlignment = HorizontalAlignment.Stretch };
            var info = new TextBlock { TextWrapping = TextWrapping.Wrap, Style = Application.Current.Resources["MetaText"] as Style };
            var verify = new Button { Content = "完成安全验证", Visibility = Visibility.Collapsed };
            var panel = new StackPanel { Spacing = 10, Children =
            {
                privacy,
                new TextBlock { Text = "登录后，媒体库可显示账号收藏和观看历史。开启隐私模式会隐藏这些内容、停止记录本机 B 站播放，并撤销下方写回授权。",
                    TextWrapping = TextWrapping.Wrap, Style = Application.Current.Resources["MetaText"] as Style },
                history, favorite, folder, info, verify,
                new TextBlock { Text = "写回仅适用于此后在哔哩哔哩页打开的普通视频。不会补传旧记录、上传仓库内容或删除站内数据。",
                    TextWrapping = TextWrapping.Wrap, Style = Application.Current.Resources["MetaText"] as Style }
            } };
            var dialog = DialogKit.Configure(new ContentDialog
            {
                Title = "媒体库同步和隐私", PrimaryButtonText = "保存", CloseButtonText = "取消",
                Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 440 }
            }, root, ActualTheme, maxWidth: 480);
            bool foldersReady = false;
            bool verifyRequested = false;
            verify.Click += (_, _) =>
            {
                if (pending == null || !Current()) return;
                verifyRequested = true;
                dialog.Hide();
            };
            void Stop()
            {
                if (!token.IsCancellationRequested) loading.Cancel();
                if (dialog.IsLoaded) dialog.Hide();
            }
            void OnUnload(object source, RoutedEventArgs e) => Stop();
            void OnChanged(object? source, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
            {
                if (!token.IsCancellationRequested && !Current()) Stop();
            });
            dialog.Opened += (_, _) => { if (!Current()) Stop(); };
            void Update()
            {
                var allow = privacy.IsChecked != true && identity != null;
                history.IsEnabled = allow;
                favorite.IsEnabled = allow && foldersReady;
                folder.IsEnabled = favorite.IsEnabled && favorite.IsChecked == true;
                dialog.IsPrimaryButtonEnabled = !folder.IsEnabled || folder.SelectedItem is BilibiliFolder;
            }
            privacy.Checked += (_, _) => Update();
            privacy.Unchecked += (_, _) => Update();
            favorite.Checked += (_, _) => Update();
            favorite.Unchecked += (_, _) => Update();
            folder.RegisterPropertyChangedCallback(AnchoredChoice.SelectedItemProperty, (_, _) => Update());
            async Task ReadAccountAsync()
            {
                if (options.Private) { info.Text = "关闭隐私模式并保存后，可重新授权写回。"; return; }
                if (!options.CanWrite) { info.Text = "当前登录只支持读取。写回需要扫码登录并由 B 站签发完整凭据。"; return; }
                pending = null;
                verify.Visibility = Visibility.Collapsed;
                info.Text = "正在确认当前账号…";
                try
                {
                    var user = await account.IdentifyAsync(token);
                    if (!Current()) return;
                    if (user == null || user.Revision != options.Revision) { info.Text = "请重新扫码登录。"; return; }
                    identity = user;
                    var folders = await account.GetFoldersAsync(user, token);
                    if (!Current()) return;
                    folder.ItemsSource = folders;
                    folder.SelectedItem = folders.FirstOrDefault(item => item.Id == options.Folder);
                    foldersReady = folders.Count > 0;
                    info.Text = foldersReady ? "当前账号 · " + user.Name : "当前账号没有可选收藏夹。";
                }
                catch (Exception) when (token.IsCancellationRequested) { return; }
                catch (SiteVerificationRequiredException challenge) when (BilibiliVodProvider.OfficialChallenge(challenge))
                {
                    if (!Current()) return;
                    identity = null;
                    pending = challenge;
                    verify.Visibility = Visibility.Visible;
                    info.Text = "B 站要求安全验证。完成后会重新读取账号与收藏夹，写回设置仍需手动保存。";
                }
                catch (Exception) { info.Text = "无法确认账号或收藏夹，可开启隐私模式撤销写回。"; }
                Update();
            }
            Unloaded += OnUnload;
            account.SessionChanged += OnChanged;
            try
            {
                _ = ReadAccountAsync();
                while (Current())
                {
                    verifyRequested = false;
                    var decision = await DialogKit.ShowAsync(dialog);
                    if (!Current()) return;
                    if (!verifyRequested || pending == null)
                    {
                        if (decision != ContentDialogResult.Primary) return;
                        break;
                    }
                    // Release the settings dialog first. Only a user click opens
                    // the official browser, and verification never saves changes.
                    var verification = new SiteVerificationDialog(App.Services, pending, root);
                    if (await verification.ShowAsync(this, Current) && Current()) _ = ReadAccountAsync();
                }
                if (!Current()) return;
            }
            finally
            {
                Unloaded -= OnUnload;
                account.SessionChanged -= OnChanged;
            }
            loading.Cancel();
            var hidden = privacy.IsChecked == true;
            var target = folder.IsEnabled && folder.SelectedItem is BilibiliFolder selected ? selected.Id : 0;
            if (!hidden && !foldersReady && favorite.IsChecked == true) target = options.Folder;
            var send = !hidden && history.IsChecked == true;
            if (options.Private == hidden && options.Folder == target && options.Progress == send) return;
            await account.ConfigureSyncAsync(options, identity, hidden, target, send, CancellationToken.None);
        }
        catch (Exception error)
        {
            Services.Diagnostics.Log("B 站同步设置保存失败 " + error.GetType().Name);
            if (_active == vm) vm.Notice = "未能保存同步设置，请检查账号并重试。";
        }
        finally { loading.Cancel(); button.IsEnabled = true; }
    }

    private async void OnPlaybackPreferences(object sender,RoutedEventArgs e)
    {
        if (XamlRoot is not { } root) return;
        try
        {
            var db=App.Services.Database;
            var videos=BilibiliPlayback.Qualities;
            var sounds=BilibiliPlayback.Audio;
            var videoIndex=Math.Max(0,Array.IndexOf(videos,db.TryGetCachedSetting("bili.quality")));
            var audioIndex=Math.Max(0,Array.IndexOf(sounds,db.TryGetCachedSetting("bili.audio")));
            var video=new AnchoredChoice { Header="首选画质",HorizontalAlignment=HorizontalAlignment.Stretch,
                Options=string.Join('|',videos.Select(BilibiliVodProvider.VideoLabel)),SelectedIndex=videoIndex };
            var audio=new AnchoredChoice { Header="首选音质",HorizontalAlignment=HorizontalAlignment.Stretch,
                Options=string.Join('|',sounds.Select(BilibiliPlayback.Label)),SelectedIndex=audioIndex };
            var content=new StackPanel { Spacing=14,Children={ video,audio,
                new TextBlock { Text="下次播放时生效。可用档位以当前账号和片源为准，首选档缺失时自动选择可用档位。",
                    Style=Application.Current.Resources["MetaText"] as Style,TextWrapping=TextWrapping.Wrap } } };
            var dialog=DialogKit.Configure(new ContentDialog
            {
                Title="哔哩哔哩播放偏好",PrimaryButtonText="保存",CloseButtonText="取消",Content=content
            },root,ActualTheme,maxWidth:440);
            if (await DialogKit.ShowAsync(dialog)!=ContentDialogResult.Primary) return;
            var edits=new List<(string,string)>();
            if (video.SelectedIndex!=videoIndex && (uint)video.SelectedIndex<videos.Length) edits.Add(("bili.quality",videos[video.SelectedIndex]));
            if (audio.SelectedIndex!=audioIndex && (uint)audio.SelectedIndex<sounds.Length) edits.Add(("bili.audio",sounds[audio.SelectedIndex]));
            if (edits.Count!=0) await db.SetSettingsAsync(edits,CancellationToken.None);
        }
        catch (Exception error) { Services.Diagnostics.Log("哔哩哔哩播放偏好保存失败 "+error.GetType().Name); }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs args) => Refresh();

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var width = args.NewSize.Width;
        var compact = width < 1170 * AppTypography.Scale;
        var small = width < 820 * AppTypography.Scale;
        PageTitle.Visibility = width < 540 * AppTypography.Scale ? Visibility.Collapsed : Visibility.Visible;
        RootLayout.Padding = DesktopSpacing.Body(width, args.NewSize.Height);
        Header.RowSpacing = compact ? 12 : 0;
        Header.ColumnSpacing = small ? 8 : 16;
        AccountLabel.MaxWidth = small ? 106 : 188;
        Grid.SetRow(SegmentTrack, compact ? 1 : 0);
        Grid.SetColumn(SegmentTrack, compact ? 0 : 1);
        Grid.SetColumnSpan(SegmentTrack, compact ? 4 : 1);
        Grid.SetRow(BiliSearchGroup, small ? 1 : 0);
        Grid.SetColumn(BiliSearchGroup, small ? 0 : 1);
        Grid.SetColumnSpan(BiliSearchGroup, small ? 2 : 1);
        BiliSearchGroup.Margin = new Thickness(0, small ? 10 : 0, 0, 0);
        BiliQuery.Width = small ? double.NaN : width < 960 ? 186 : 268;
        _segments?.Sync(animate: false);
    }

    private void OnBiliGridLoaded(object sender, RoutedEventArgs e) => UpdateBiliGrid();
    private void OnBiliGridSizeChanged(object sender, SizeChangedEventArgs e) => UpdateBiliGrid();

    private void UpdateBiliGrid()
    {
        if (BiliGrid.ItemsPanelRoot is not ItemsWrapGrid panel || BiliGrid.ActualWidth < 32 || _active is not { } vm) return;
        var layout = CoverLayout.Measure(BiliGrid.ActualWidth, vm.IsFavorites, 0, XamlRoot?.RasterizationScale ?? 1);
        var height = layout.CellHeight + Math.Ceiling(47 * Math.Max(0, AppTypography.Scale - 1));
        if (double.IsNaN(panel.ItemWidth) || Math.Abs(panel.ItemWidth - layout.CellWidth) > .01) panel.ItemWidth = layout.CellWidth;
        if (double.IsNaN(panel.ItemHeight) || Math.Abs(panel.ItemHeight - height) > .01) panel.ItemHeight = height;
    }

    private void OnBiliSearchKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || BiliQuery.IsComposing) return;
        _active?.SearchCommand.Execute(null);
        e.Handled = true;
    }

    private void OnBiliClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is VodCardViewModel card) _active?.Open(card);
    }

    private async void OnBiliLogin(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || !IsLoaded || sender is not Button button) return;
        button.IsEnabled = false;
        try
        {
            var owner = _active;
            using var dialog = new BilibiliLoginDialog(App.Services.BilibiliAccount, XamlRoot);
            await dialog.ShowForOwnerAsync(this, () => owner != null && ReferenceEquals(owner, _active));
        }
        catch (Exception) { if (_active is { } vm) vm.Notice = "暂时无法打开 B 站登录"; }
        finally { button.IsEnabled = true; }
    }

}
