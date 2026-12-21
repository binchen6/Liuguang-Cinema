using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TV.Controls;
using TV.Models;
using TV.Services;
using TV.Services.Link;
using TV.ViewModels;

namespace TV.Views;

/// <summary>Open a child without changing the underlying recommendation,
/// search or selected category. Return a selection only after closing the dialog.</summary>
internal static class LinkedFolderDialog
{
    internal static async Task<VodCardViewModel?> ChooseAsync(XamlRoot root, VodCardViewModel card)
    {
        if (!card.Item.LinkedFolder) return card;
        if (DialogKit.HasActiveDialog || card.SourceSite is not { } site) return null;
        try
        {
            var picked = await BrowseAsync(root,card.Item,site);
            return picked != null && App.Services.Vod.CurrentItem(site,picked) &&
                ReferenceEquals(site,LinkSync.SiteFor(App.Services,picked))
                ? new VodCardViewModel(picked,App.Services) { SourceRevision = App.Services.Vod.CatalogRevision(site) }
                : null;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"手机目录显示失败，{ex.GetType().Name}");
            return null;
        }
    }

    private static async Task<VodItem?> BrowseAsync(XamlRoot root, VodItem initial, SourceSite site)
    {
        var services = App.Services;
        var link = services.SiteLink;
        var session = link.CurrentSession;
        var revision = services.Vod.CatalogRevision(site);
        var history = new Stack<LinkedFolderPages>();
        var current = new LinkedFolderPages(initial);
        using var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var back = new Button { Content = "返回上一级", Visibility = Visibility.Collapsed };
        var retry = new Button { Content = "重试", Visibility = Visibility.Collapsed };
        var list = new ListView { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true,
            Height = DialogKit.ComputeResponsiveHeight(root.Size.Height,440,160,560) };
        var scrollHost = new Grid { Children = { list, new FeedTopButton { Target = list } } };
        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = DialogKit.BuildHeader(initial.Name,"手机目录 · " + initial.SiteName),
            Content = new StackPanel { Spacing = 8, Children = { back,scrollHost,status,retry } },
            CloseButtonText = "关闭"
        },root);
        var dispatcher = list.DispatcherQueue;
        ScrollViewer? scroll = null;
        VodItem? selected = null;
        bool busy = false, failed = false;
        CancellationTokenSource? folderRequest = null;

        bool Current() => !token.IsCancellationRequested && session != null &&
            ReferenceEquals(session,link.CurrentSession) && session.SupportsBrowseCards(initial.LinkedSiteDigest ?? "") &&
            ReferenceEquals(site,LinkSync.SiteFor(services,initial)) && services.Vod.CurrentItem(site,initial) &&
            revision == services.Vod.CatalogRevision(site);
        void Expire()
        {
            if (token.IsCancellationRequested) return;
            lifetime.Cancel();
            list.Items.Clear();
            history.Clear();
            back.Visibility = retry.Visibility = Visibility.Collapsed;
            status.Text = "站点、授权或连接已变化，请重新打开手机目录。";
        }
        void Changed() => dispatcher.TryEnqueue(() => { if (!Current()) Expire(); });
        void ConfigChanged(object? sender, EventArgs args) => Changed();

        void Add(VodItem item)
        {
            var kind = item.LinkedFolder ? "目录" : item.LinkedAction ? "菜单" : item.LinkedTitle ? "片名" : "作品";
            var row = new TextBlock { Text = kind + "   " + item.Name, Tag = item, TextWrapping = TextWrapping.Wrap,
                MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0,6,0,6) };
            ToolTipService.SetToolTip(row,item.Name);
            list.Items.Add(row);
        }

        void Preload()
        {
            if (!busy && !failed && current.Next != 0 && !token.IsCancellationRequested &&
                scroll is { } view && PageWindow.NeedsPage(view.ViewportHeight,view.ExtentHeight,view.VerticalOffset))
                _ = ReadAsync();
        }
        void Scrolled(object? sender, ScrollViewerViewChangedEventArgs args) => Preload();
        void Measure()
        {
            if (token.IsCancellationRequested) return;
            if (scroll == null && VisualTreeHelpers.FindDescendant<ScrollViewer>(list) is { } viewer)
            {
                scroll = viewer;
                viewer.ViewChanged += Scrolled;
            }
            Preload();
        }
        async Task ReadAsync()
        {
            if (busy || current.Next == 0 || token.IsCancellationRequested) return;
            if (!Current()) { Expire(); return; }
            var owner = current;
            var page = owner.Next;
            folderRequest?.Cancel();
            folderRequest?.Dispose();
            var activeRequest = CancellationTokenSource.CreateLinkedTokenSource(token);
            folderRequest = activeRequest;
            var requestToken = activeRequest.Token;
            busy = true;
            failed = false;
            retry.Visibility = Visibility.Collapsed;
            status.Text = "正在读取手机目录…";
            try
            {
                var key = owner.Folder.Id[LinkCatalog.Folder.Length..];
                var response = await link.ReadAsync(site,"folder",key,page,null,requestToken,owner.Folder);
                if (!Current()) { Expire(); return; }
                if (!ReferenceEquals(owner,current)) return;
                foreach (var row in owner.Append(response,page)) Add(row);
                status.Text = owner.Rows.Count == 0 ? "此目录暂无可用条目。" : $"已显示 {owner.Rows.Count} 项";
            }
            catch (OperationCanceledException) when (requestToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!Current()) { Expire(); return; }
                if (!ReferenceEquals(owner,current)) return;
                failed = true;
                status.Text = ex is Services.Vod.SiteUnavailableException notice ? notice.Cause : "无法读取手机目录，请重试。";
                retry.Visibility = Visibility.Visible;
            }
            finally
            {
                if (ReferenceEquals(folderRequest,activeRequest))
                {
                    folderRequest = null;
                    busy = false;
                }
                activeRequest.Dispose();
                if (!token.IsCancellationRequested)
                {
                    if (!ReferenceEquals(owner,current) && current.Next == 1) _ = ReadAsync();
                    else dispatcher.TryEnqueue(DispatcherQueuePriority.Low,Measure);
                }
            }
        }
        void Display(LinkedFolderPages next)
        {
            folderRequest?.Cancel();
            folderRequest?.Dispose();
            folderRequest = null;
            busy = false;
            current = next;
            failed = false;
            list.Items.Clear();
            foreach (var row in next.Rows) Add(row);
            back.Visibility = history.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            retry.Visibility = Visibility.Collapsed;
            dialog.Title = DialogKit.BuildHeader(next.Folder.Name,"手机目录 · " + initial.SiteName);
            status.Text = next.Next == 1 ? "正在读取手机目录…" :
                next.Rows.Count == 0 ? "此目录暂无可用条目。" : $"已显示 {next.Rows.Count} 项";
            if (next.Next == 1) _ = ReadAsync();
            dispatcher.TryEnqueue(DispatcherQueuePriority.Low,() =>
            {
                if (!token.IsCancellationRequested && ReferenceEquals(current,next))
                    scroll?.ChangeView(null,next.Offset,null,true);
            });
        }
        list.ItemClick += (_,args) =>
        {
            if (args.ClickedItem is not TextBlock { Tag: VodItem item }) return;
            if (!Current()) { Expire(); return; }
            if (item.LinkedFolder)
            {
                if (history.Count >= 31) { status.Text = "目录层级过多，请返回上一级。"; return; }
                current.Offset = scroll?.VerticalOffset ?? 0;
                history.Push(current);
                Display(new LinkedFolderPages(item));
                return;
            }
            selected = item;
            dialog.Hide();
        };
        retry.Click += (_,_) => _ = ReadAsync();
        back.Click += (_,_) => { if (history.TryPop(out var prior)) Display(prior); };
        dialog.Opened += (_,_) => { Measure(); _ = ReadAsync(); };
        dialog.Closing += (_,_) => lifetime.Cancel();
        link.Changed += Changed;
        services.Config.Changed += ConfigChanged;
        try { await DialogKit.ShowAsync(dialog); }
        finally
        {
            lifetime.Cancel();
            folderRequest?.Dispose();
            folderRequest = null;
            link.Changed -= Changed;
            services.Config.Changed -= ConfigChanged;
            if (scroll != null) scroll.ViewChanged -= Scrolled;
        }
        return selected;
    }
}
