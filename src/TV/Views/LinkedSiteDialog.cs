using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QRCoder;
using TV.Controls;
using TV.Models;
using TV.Services;
using TV.Services.Imaging;
using TV.Services.Link;
using TV.ViewModels;

namespace TV.Views;

internal static class LinkedSiteDialog
{
    private static string Text(JsonElement row, string name, int limit = 4096) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name,out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { } text && text.Length <= limit ? text : "";

    private static bool Flag(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name,out var value) && value.ValueKind == JsonValueKind.True;

    private static IEnumerable<JsonElement> Rows(JsonElement row, string name, int limit) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name,out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Take(limit).Where(item => item.ValueKind == JsonValueKind.Object) : [];

    private static bool Valid(string handle) => handle.StartsWith("lgc-action:",StringComparison.Ordinal) &&
        LinkEpisode.ValidHandle(handle["lgc-action:".Length..]);

    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private static StackPanel PhoneSteps(SourceSite site)
    {
        var repository = App.Services.Config.Repositories.FirstOrDefault(repo =>
            repo.Document.Sites.Any(candidate => ReferenceEquals(candidate,site)));
        return new StackPanel { Spacing = 8, Children =
        {
            Note("仓库名称 · " + VodViewModel.GuideName(repository?.Name,"当前仓库")),
            Note("站点名称 · " + VodViewModel.GuideName(site.Name,"当前站点")),
            Note("1. 在手机打开流光影院，点首页顶部的站点名。搜索站点，核对仓库后进入同一菜单。"),
            Note("2. 如有原生窗口，请按手机提示操作。密码和凭证只在手机填写。已提交的操作请先检查结果，避免重复提交。"),
            Note("3. 回到电脑的点播首页，按 F5 重新加载本站。"),
            Note("若要在电脑使用共享菜单，请先绑定手机并共享本站目录。在手机「片源管理」展开仓库，按需为本站开启「允许电脑交互」。没有该选项时请在手机操作。")
        } };
    }

    internal static async Task ShowPhoneGuideAsync(XamlRoot root,SourceSite site)
    {
        if (DialogKit.HasActiveDialog) return;
        try
        {
            await DialogKit.ShowAsync(DialogKit.Configure(new ContentDialog
            {
                Title = "如何在手机继续", CloseButtonText = "知道了",
                Content = new ScrollViewer
                {
                    MaxHeight = DialogKit.ComputeResponsiveHeight(root.Size.Height,450), Content = PhoneSteps(site)
                }
            },root));
        }
        catch (Exception ex) { Diagnostics.Log($"手机操作指引显示失败，{ex.GetType().Name}"); }
    }

    internal static async Task ShowAsync(XamlRoot root, VodItem item)
    {
        if (!item.LinkedAction || DialogKit.HasActiveDialog) return;
        try { await OpenAsync(root,item); }
        catch (Exception ex) { Diagnostics.Log($"手机站点交互显示失败，{ex.GetType().Name}"); }
    }

    private static async Task OpenAsync(XamlRoot root, VodItem item)
    {
        var link = App.Services.SiteLink;
        var site = LinkSync.SiteFor(App.Services,item);
        var siteName = VodViewModel.GuideName(site?.Name,"当前站点");
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var body = new StackPanel { Spacing = 10 };
        var consumed = new HashSet<string>(StringComparer.Ordinal);
        var scroll = new ScrollViewer { MaxHeight = DialogKit.ComputeResponsiveHeight(root.Size.Height,600,190,690) };
        scroll.Content = new StackPanel { Spacing = 10, Children =
        {
            status, new TextBlock { Text = "操作由手机上的仓库提供。请核对扫码对象，在手机填写密码和凭证。", TextWrapping = TextWrapping.Wrap },
            body
        } };
        var back = new Button { Content = "返回上一层", Visibility = Visibility.Collapsed };
        var history = new List<JsonElement>();
        var inputs = new Dictionary<string,Func<string>>(StringComparer.Ordinal);
        using var lifetime = new CancellationTokenSource();
        var session = link.CurrentSession;
        var cancel = lifetime.Token;
        var busy = false;
        var closed = false;
        var expiry = body.DispatcherQueue.CreateTimer();
        expiry.Interval = TimeSpan.FromMinutes(4);
        expiry.IsRepeating = false;
        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = DialogKit.BuildHeader("手机站点交互",siteName), CloseButtonText = "完成",
            Content = new StackPanel { Spacing = 8, Children = { back,scroll } }
        },root);

        bool Current() => !closed && !cancel.IsCancellationRequested && session != null &&
            ReferenceEquals(item.LinkedCatalogSession,session.CatalogStamp) && link.CurrentSession == session &&
            site != null && ReferenceEquals(site,LinkSync.SiteFor(App.Services,item)) &&
            session.SupportsInteraction(item.LinkedSiteDigest ?? "");

        void Expire()
        {
            if (closed || cancel.IsCancellationRequested) return;
            expiry.Stop();
            lifetime.Cancel();
            history.Clear();
            inputs.Clear();
            body.Children.Clear();
            back.Visibility = Visibility.Collapsed;
            status.Text = "手机会话、站点或授权已变化，请刷新后重新打开。";
        }

        void ShowProblem(string message)
        {
            if (closed || cancel.IsCancellationRequested) return;
            status.Text = message;
            scroll.ChangeView(null,0,null,true);
        }

        async Task SendAsync(string handle, IReadOnlyDictionary<string,string>? fields = null, bool confirm = false, bool phoneEntry = false)
        {
            if (busy || closed || cancel.IsCancellationRequested) return;
            if (!Current() || site == null || session == null || !Valid(handle)) { Expire(); return; }
            if (confirm && !consumed.Add(handle))
            { ShowProblem("这个操作已提交，请刷新菜单查看结果。"); return; }
            busy = true;
            back.IsEnabled = false;
            body.IsHitTestVisible = false;
            status.Text = phoneEntry
                ? "等待手机接手。请在两分钟内打开手机「站点解析深度联动」，点「查看本站操作」或拒绝请求。取消等待不会撤回手机已接手的操作。"
                : "正在读取手机站点…";
            if (phoneEntry)
            {
                scroll.ChangeView(null,0,null,true);
                dialog.CloseButtonText = "取消等待";
                expiry.Stop();
                expiry.Start();
            }
            try
            {
                var values = fields?.ToDictionary(pair => pair.Key,pair => pair.Value,StringComparer.Ordinal) ?? [];
                if (confirm) values["_confirmed"] = "1";
                var data = await link.InteractAsync(site,handle,values,session.CatalogStamp,cancel,phoneEntry);
                cancel.ThrowIfCancellationRequested();
                if (!Current()) { Expire(); return; }
                if (data.ValueKind != JsonValueKind.Object) throw LinkSession.Unavailable("手机返回了无效的交互内容。");
                // Do not leave a prior challenge in the Back stack. A new
                // response can replace the code, retain it, or terminate it.
                if (history.Count > 0 && history[^1].TryGetProperty("interaction",out var old) &&
                    (Text(old,"qr").Length > 0 || Text(old,"image",400_000).Length > 0 ||
                     Flag(old,"nextScan") && !Flag(old,"terminal") || phoneEntry))
                    history.RemoveAt(history.Count-1);
                history.Add(data.Clone());
                expiry.Stop();
                expiry.Start();
                while (history.Count > 16 || history.Count > 1 && history.Sum(row => row.GetRawText().Length) > 2 * 1024 * 1024)
                    history.RemoveAt(0);
                await RenderAsync(data);
                if (Current()) status.Text = (phoneEntry ? "手机接力回执 · " : "由已绑定手机执行 · ") + siteName;
            }
            catch (OperationCanceledException) { ShowProblem("操作已取消或手机已断开。"); }
            catch (Exception ex) { ShowProblem(ex is TV.Services.Vod.SiteUnavailableException ? ex.Message : "站点交互未完成，请在手机检查后重试。"); }
            finally
            {
                busy = false;
                if (!closed)
                {
                    if (phoneEntry) dialog.CloseButtonText = "完成";
                    body.IsHitTestVisible = true;
                    back.IsEnabled = true;
                }
            }
        }

        FrameworkElement Action(string name, string handle, bool confirm = false, Func<IReadOnlyDictionary<string,string>>? fields = null,
            bool phoneEntry = false)
        {
            var button = new Button
            {
                Content = Note(name), HorizontalAlignment = HorizontalAlignment.Stretch,
                Style = (Style)Application.Current.Resources["SecondaryButtonStyle"]
            };
            if (!Valid(handle) || consumed.Contains(handle) || string.IsNullOrWhiteSpace(name))
            {
                button.IsEnabled = false;
                return button;
            }
            if (!confirm)
            {
                button.Click += async (_,_) => await SendAsync(handle);
                return button;
            }
            var yes = new Button { Content = "确认执行" };
            var no = new Button { Content = "取消" };
            var review = new StackPanel
            {
                Spacing = 6, Visibility = Visibility.Collapsed,
                Children =
                {
                    Note(phoneEntry
                        ? "确认请求手机接力？只在手机显示本次入口。打开手机「站点解析深度联动」查看，是否执行由你在手机确认。"
                        : $"确认执行「{name}」？仓库可能修改设置或账号状态。"),
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { yes,no } }
                }
            };
            IReadOnlyDictionary<string,string>? reviewed = null;
            bool ReadFields(out IReadOnlyDictionary<string,string>? values)
            {
                values = null;
                if (fields == null) return true;
                try { values = fields(); }
                catch (InvalidDataException) { ShowProblem("请选择完整的表单选项。内容未发送。"); return false; }
                if (values.Values.Any(value => value.Length > LinkForm.Limit || value.Any(char.IsControl)))
                {
                    ShowProblem("每项最多 2048 个字符，请检查长度和换行。内容未发送。");
                    return false;
                }
                if (!values.Values.Any(LinkForm.Sensitive)) return true;
                ShowProblem(LinkForm.SensitiveNotice);
                return false;
            }
            button.Click += (_,_) =>
            {
                if (busy || closed) return;
                if (!Current()) { Expire(); return; }
                if (!ReadFields(out var snapshot)) return;
                reviewed = snapshot;
                review.Visibility = Visibility.Visible;
                button.IsEnabled = false;
                no.Focus(FocusState.Programmatic);
            };
            no.Click += (_,_) => { reviewed = null; review.Visibility = Visibility.Collapsed; button.IsEnabled = true; };
            yes.Click += async (_,_) =>
            {
                if (busy || closed) return;
                try
                {
                    review.Visibility = Visibility.Collapsed;
                    if (!Current()) { Expire(); return; }
                    if (!ReadFields(out var values)) return;
                    var original = reviewed;
                    if (values != null && (original == null || original.Count != values.Count ||
                        values.Any(pair => !original.TryGetValue(pair.Key,out var prior) || prior != pair.Value)))
                    {
                        ShowProblem("确认期间内容已更改，请核对后重新提交。内容未发送。");
                        return;
                    }
                    await SendAsync(handle,values,true,phoneEntry);
                }
                catch (Exception) { ShowProblem("请核对表单字段与选项后再提交。"); }
                finally { reviewed = null; if (!closed) button.IsEnabled = !consumed.Contains(handle); }
            };
            return new StackPanel { Spacing = 6, Children = { button,review } };
        }

        async Task RenderAsync(JsonElement data)
        {
            body.Children.Clear();
            inputs.Clear();
            var hasGuide = false;
            void OfferGuide()
            {
                if (hasGuide || site == null || !Current()) return;
                hasGuide = true;
                var steps = PhoneSteps(site);
                steps.Visibility = Visibility.Collapsed;
                var button = new Button { Content = "如何在手机继续" };
                button.Click += (_,_) =>
                {
                    if (busy) return;
                    if (!Current()) { Expire(); return; }
                    var expand = steps.Visibility == Visibility.Collapsed;
                    steps.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
                    button.Content = expand ? "收起手机操作指引" : "如何在手机继续";
                };
                body.Children.Insert(0,new StackPanel { Spacing = 8, Children = { button,steps } });
            }
            scroll.ChangeView(null,0,null,true);
            back.Visibility = history.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (data.TryGetProperty("catalog",out var catalog) && catalog.ValueKind == JsonValueKind.Object)
            {
                foreach (var category in Rows(catalog,"class",256))
                {
                    var handle = Text(category,"type_id");
                    if (handle.StartsWith("lgc-action:",StringComparison.Ordinal))
                        body.Children.Add(Action(Text(category,"type_name",256),handle));
                }
                foreach (var card in Rows(catalog,"list",512))
                {
                    var name = Text(card,"vod_name",512);
                    var handle = Text(card,"vod_id");
                    if (Text(card,"vod_tag") == "action" && handle.StartsWith("lgc-action:",StringComparison.Ordinal))
                        body.Children.Add(Action(name,handle));
                    else if (name.Length > 0) body.Children.Add(Note(name));
                }
                if (body.Children.Count == 0)
                {
                    body.Children.Add(Note("本站当前目录为空。"));
                    if (site?.Tool == SourceTool.Settings) OfferGuide();
                }
                return;
            }
            if (!data.TryGetProperty("interaction",out var view) || view.ValueKind != JsonValueKind.Object)
                throw LinkSession.Unavailable("手机没有返回可识别的菜单或表单。");
            body.Children.Add(Note(Text(view,"title",256)));
            var message = Text(view,"message");
            if (message.Length > 0) body.Children.Add(Note(message));
            if (Flag(view,"phone") || Rows(view,"fields",16).Any(field => Flag(field,"private")))
            {
                OfferGuide();
                body.Children.Add(Note("部分账号输入、扫码或原生窗口需在手机完成。已开放的菜单仍可使用。"));
            }
            // Older peers may echo redeemed codes and commands on a receipt.
            if (Flag(view,"terminal")) return;
            if (view.TryGetProperty("options",out var options) &&
                (options.ValueKind != JsonValueKind.Array || options.GetArrayLength() > 66))
            {
                OfferGuide();
                body.Children.Add(Note("操作列表无法完整显示，请在手机核对。"));
                return;
            }
            var nextScan = Flag(view,"nextScan");
            var encoded = Text(view,"image",400_000);
            var qr = Text(view,"qr");
            var handoff = Text(view,"phoneEntry",64);
            if (Flag(view,"phone") && Valid(handoff) && session?.SupportsPhoneEntry(item.LinkedSiteDigest ?? "") == true &&
                !nextScan && qr.Length == 0 && encoded.Length == 0 && Text(view,"submit").Length == 0 &&
                (!view.TryGetProperty("fields",out var form) || form.ValueKind == JsonValueKind.Array && form.GetArrayLength() == 0) &&
                (!view.TryGetProperty("options",out var menu) || menu.ValueKind == JsonValueKind.Array && menu.GetArrayLength() == 0))
            {
                body.Children.Add(Action("请求手机接力",handoff,true,phoneEntry:true));
                body.Children.Add(Note("手机接手后还需在本站确认。请在手机查看结果，电脑不会读取原生窗口内容。"));
            }
            if (encoded.Length > 0 || qr.Length > 0)
            {
                var image = new Image { Width = 240, Height = 240 };
                try
                {
                    byte[] bytes;
                    if (encoded.Length > 0)
                    {
                        bytes = Convert.FromBase64String(encoded);
                        if (bytes.Length > 256 * 1024) throw new InvalidDataException();
                    }
                    else
                    {
                        using var code = QRCodeGenerator.GenerateQrCode(qr,QRCodeGenerator.ECCLevel.M);
                        using var graphic = new PngByteQRCode(code);
                        bytes = graphic.GetGraphic(6);
                    }
                    if (bytes.Length > 512 * 1024) throw new InvalidDataException();
                    var source = await BitmapImages.FromBytesAsync(bytes,siteImage:true,cancel);
                    if (!Current()) return;
                    image.Source = source;
                    if (nextScan) body.Children.Add(Note("需要再次扫码，请使用下方的新二维码。"));
                    body.Children.Add(image);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    if (!Current()) return;
                    OfferGuide();
                    body.Children.Add(Note(nextScan ? "新二维码无法显示，请在手机完成再次扫码。" : "图片无法显示，请在手机查看扫码内容。"));
                }
            }
            else if (nextScan)
            {
                OfferGuide();
                body.Children.Add(Note("新二维码未发送到电脑，请在手机完成再次扫码。"));
            }
            var complete = LinkForm.TryRead(view,out var fields,out var privateLabel);
            if (!complete)
            {
                OfferGuide();
                body.Children.Add(Note(privateLabel.Length == 0
                    ? "表单无法完整显示或包含私密内容，请在手机核对并填写。" : privateLabel + " · 请在手机填写"));
            }
            else foreach (var field in fields)
            {
                if (field.Choices.Length > 0)
                {
                    var select = new ComboBox { Header = field.Label, HorizontalAlignment = HorizontalAlignment.Stretch };
                    foreach (var label in field.Choices)
                    {
                        var choice = new ComboBoxItem { Content = label };
                        ToolTipService.SetToolTip(choice,Note(label));
                        select.Items.Add(choice);
                    }
                    select.SelectedIndex = field.Selected;
                    body.Children.Add(select);
                    inputs[field.Id] = () => select.SelectedIndex < 0 ? throw new InvalidDataException()
                        : "v" + select.SelectedIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                else
                {
                    // Let the user correct an oversized paste. MaxLength would
                    // silently submit just the first 2048 characters.
                    var input = new TextBox { Header = field.Label, Text = field.Value, PlaceholderText = field.Tip,
                        TextWrapping = TextWrapping.Wrap, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
                    body.Children.Add(input);
                    inputs[field.Id] = () => input.Text;
                }
            }
            foreach (var option in Rows(view,"options",66))
            {
                var handle = Text(option,"id");
                if (handle.Length > 0) body.Children.Add(Action(Text(option,"name",256),handle,true));
            }
            var submit = Text(view,"submit");
            if (complete && submit.Length > 0) body.Children.Add(Action(Text(view,"submitName",120),submit,true,
                () => inputs.ToDictionary(pair => pair.Key,pair => pair.Value(),StringComparer.Ordinal)));
        }

        back.Click += async (_,_) =>
        {
            if (busy || history.Count < 2 || !Current()) return;
            busy = true;
            back.IsEnabled = false;
            try
            {
                history.RemoveAt(history.Count-1);
                await RenderAsync(history[^1]);
                if (Current()) status.Text = "已返回上一级菜单，已提交的操作不可重复执行。";
            }
            catch (Exception) { if (!closed) Expire(); }
            finally { busy = false; if (!closed) back.IsEnabled = true; }
        };
        var dispatcher = body.DispatcherQueue;
        void Changed()
        {
            if (link.CurrentSession != session) dispatcher.TryEnqueue(Expire);
        }
        void ConfigChanged(object? sender, EventArgs args) => Changed();
        void TimedOut(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
            if (closed || cancel.IsCancellationRequested) return;
            Expire();
            status.Text = "此菜单已过期，请重新打开。";
        }
        expiry.Tick += TimedOut;
        link.Changed += Changed;
        App.Services.Config.Changed += ConfigChanged;
        dialog.Opened += async (_,_) => await SendAsync(item.Id);
        dialog.Closing += (_,_) => { closed = true; lifetime.Cancel(); };
        try { await DialogKit.ShowAsync(dialog); }
        finally
        {
            closed = true;
            expiry.Stop();
            expiry.Tick -= TimedOut;
            link.Changed -= Changed;
            App.Services.Config.Changed -= ConfigChanged;
            lifetime.Cancel();
            history.Clear();
            inputs.Clear();
            body.Children.Clear();
        }
    }
}
