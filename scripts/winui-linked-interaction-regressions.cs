#if WINUI_PLAYBACK_QA
// The peer is a local test fixture, never an Android device. Exercise the real
// authenticated listener, catalog binding, dialog, controls and cancellation.
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using TV.Controls;
using TV.Models;
using TV.Services.Casting;
using TV.Services.Link;
using TV.Services.Persistence;
using TV.ViewModels;
using TV.Views;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace TV;

public sealed partial class MainWindow
{
    private sealed class InteractionPeer(string digest,CancellationToken token) : IDisposable
    {
        private readonly string _binding = LinkWire.RandomKey();
        private string _pin = "";
        private SslStream? _stream;
        private TcpClient? _socket;
        internal readonly string PrivateValue = "fixture-private-" + LinkWire.RandomKey();
        internal readonly string Submitted = "表单-" + LinkWire.RandomKey();
        internal readonly string FirstCode = "fixture-qr-" + LinkWire.RandomKey();
        internal readonly string SecondCode = "fixture-next-" + LinkWire.RandomKey();
        internal readonly string[] Handles = Enumerable.Range(0,19).Select(_ => "lgc-action:" + LinkWire.RandomKey()[..32]).ToArray();

        internal async Task ConnectAsync(string? invite,bool authorize,bool supportsEntry = true)
        {
            static string Field(string text,string key) => new Uri(text).Query[1..].Split('&')
                .Single(pair => pair.StartsWith(key + "=",StringComparison.Ordinal)).Split('=')[1];
            if (invite != null)
            {
                if (Field(invite,"host") != "127.0.0.1") throw new InvalidDataException();
                _pin = Field(invite,"pin");
            }
            var secret = invite == null ? _binding : Field(invite,"code");
            var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            SslStream? tls = null;
            try
            {
                await client.ConnectAsync(IPAddress.Loopback,LinkWire.Port,token);
                tls = new SslStream(client.GetStream(),false,(_,certificate,_,_) => certificate != null &&
                    certificate.GetCertHashString(HashAlgorithmName.SHA256).Equals(_pin,StringComparison.OrdinalIgnoreCase));
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "cinema" },token);
                var hello = await LinkWire.ReadAsync(tls,token);
                if (hello.String("kind") != "hello" || !hello.GetProperty("interaction").GetBoolean() ||
                    !hello.GetProperty("phoneEntry").GetBoolean()) throw new InvalidDataException();
                await LinkWire.WriteAsync(tls,new {
                    kind = "auth", version = 1, name = "WinUI fixture", key = _binding,
                    proof = LinkWire.Proof(secret,hello.String("nonce")), scopes = 0, phoneEntry = supportsEntry,
                    sites = new[] { new { hash = digest, search = false, playback = false, interaction = authorize } }
                },token);
                var ready = await LinkWire.ReadAsync(tls,token);
                if (ready.String("kind") != "ready" || ready.GetProperty("scopes").GetInt32() != 0) throw new InvalidDataException();
                // Replace only after authenticating, while the previous channel
                // and any open dialog still refer to their original session.
                _stream?.Dispose();
                _socket?.Dispose();
                _stream = tls;
                _socket = client;
            }
            catch { tls?.Dispose(); client.Dispose(); throw; }
        }

        private async Task<JsonElement> FrameAsync(string kind)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(14));
            var frame = await LinkWire.ReadAsync(_stream!,deadline.Token);
            var raw = frame.GetRawText();
            if (frame.String("kind") != kind || raw.Contains("example.invalid",StringComparison.Ordinal) ||
                raw.Contains("fixture-header",StringComparison.Ordinal) || raw.Contains(PrivateValue,StringComparison.Ordinal) ||
                raw.Contains(FirstCode,StringComparison.Ordinal) || raw.Contains(SecondCode,StringComparison.Ordinal) ||
                raw.Contains("lgc-action:",StringComparison.Ordinal)) throw new InvalidDataException();
            return frame;
        }

        internal async Task<long> QueryAsync(int handle,bool confirmed = false,bool form = false,bool phoneEntry = false)
        {
            var frame = await FrameAsync("query");
            if (frame.String("hash") != digest || frame.String("op") != (handle < 0 ? "home" : "action") ||
                frame.String("value") != (handle < 0 ? "" : Handles[handle][11..]) || frame.GetProperty("page").GetInt32() != 1 ||
                frame.TryGetProperty("phoneEntry",out var marker) != phoneEntry ||
                phoneEntry && marker.ValueKind != JsonValueKind.True ||
                frame.EnumerateObject().Any(pair => pair.Name is not ("kind" or "hash" or "op" or "value" or "id" or "page" or "filters" or "phoneEntry")))
                throw new InvalidDataException();
            if (handle >= 0)
            {
                var values = frame.GetProperty("filters");
                if (values.EnumerateObject().Count() != (form ? 3 : confirmed ? 1 : 0) ||
                    confirmed && values.String("_confirmed") != "1" ||
                    form && (values.String("f0") != Submitted || values.String("f1") != "v1"))
                    throw new InvalidDataException();
            }
            return frame.GetProperty("id").GetInt64();
        }

        internal Task ReplyAsync(long id,object data) =>
            LinkWire.WriteAsync(_stream!,new { kind = "result",id,hash = digest,data },token);

        internal Task RequirePhoneAsync(long id) =>
            LinkWire.WriteAsync(_stream!,new { kind = "result",id,hash = digest,error = "phone" },token);

        internal async Task HomeAsync()
        {
            var id = await QueryAsync(-1);
            await ReplyAsync(id,new { page = 1,pagecount = 1,list = new[] {
                new { vod_id = Handles[0],vod_tag = "action",vod_name = "打开仓库设置" },
                new { vod_id = "lgc-action:invalid",vod_tag = "action",vod_name = "无效操作" }
            } });
        }

        internal async Task CanceledAsync(long id)
        {
            if ((await FrameAsync("cancel")).GetProperty("id").GetInt64() != id) throw new InvalidDataException();
        }

        internal async Task IdleAsync()
        {
            // The serialized reply to this ping must be the next frame. An
            // implicit submission, duplicate click or stale handle fails here.
            await LinkWire.WriteAsync(_stream!,new { kind = "ping" },token);
            _ = await FrameAsync("pong");
        }

        internal IEnumerable<string> SensitiveStrings() =>
            [PrivateValue,Submitted,FirstCode,SecondCode,_binding,..Handles.Select(value => value[11..])];

        public void Dispose()
        {
            _stream?.Dispose();
            _socket?.Dispose();
        }
    }

    // Give the second valid QR a white margin on either side, so a retained
    // square image cannot pass a replacement check just by changing its title.
    private static async Task<string> LinkedQrImageAsync(string contents,CancellationToken token)
    {
        using var qr = QRCodeGenerator.GenerateQrCode(contents,QRCodeGenerator.ECCLevel.M);
        var side = qr.ModuleMatrix.Count;
        var width = (side + 16) * 4;
        var height = side * 4;
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels,(byte)255);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < height; x++)
        {
            if (!qr.ModuleMatrix[y / 4][x / 4]) continue;
            var offset = (y * width + x + 32) * 4;
            pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = 0;
        }
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId,stream).AsTask(token);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Straight,(uint)width,(uint)height,96,96,pixels);
        await encoder.FlushAsync().AsTask(token);
        stream.Seek(0);
        using var reader = new DataReader(stream);
        var bytes = new byte[checked((int)stream.Size)];
        if (await reader.LoadAsync((uint)bytes.Length).AsTask(token) != bytes.Length) throw new EndOfStreamException();
        reader.ReadBytes(bytes);
        return Convert.ToBase64String(bytes);
    }

    private async Task CheckLinkedInteractionAsync(string root,bool verifyExpiry)
    {
        var services = App.Services;
        var link = services.SiteLink;
        var db = services.Database;
        var output = Path.Combine(root,"window.jsonl");
        var run = Directory.GetParent(root);
        if (run == null || !run.Name.StartsWith("linked-ui-",StringComparison.Ordinal) ||
            !Guid.TryParseExact(run.Name["linked-ui-".Length..],"N",out _) ||
            !File.Exists(Path.Combine(run.FullName,".cinema-run")) || Path.GetFileName(root) != "profile" ||
            !NoticeConsent.AllowsNetwork() || link.Paired || link.Enabled ||
            File.Exists(Path.Combine(root,"site-link.bin")) || File.Exists(output)) return;

        using var coverage = new CancellationTokenSource(TimeSpan.FromSeconds(verifyExpiry ? 390 : 135));
        var token = coverage.Token;
        var phase = "startup";
        void Write(object row) => File.AppendAllText(output,JsonSerializer.Serialize(row) + Environment.NewLine);
        void Passed(string next)
        {
            Write(new { passed = phase });
            phase = next;
        }
        var failedAt = 0;
        void Require(bool success,[CallerLineNumber] int sourceLine = 0)
        {
            if (success) return;
            failedAt = sourceLine;
            throw new InvalidOperationException();
        }
        async Task Until(Func<bool> test,[CallerLineNumber] int sourceLine = 0)
        {
            var time = Stopwatch.StartNew();
            while (!test())
            {
                if (_closing || time.Elapsed > TimeSpan.FromSeconds(12))
                {
                    failedAt = sourceLine;
                    throw new TimeoutException();
                }
                await Task.Delay(45,token);
            }
        }
        static bool Visible(FrameworkElement element)
        {
            if (!element.IsLoaded || element.ActualWidth < 1 || element.ActualHeight < 1) return false;
            for (DependencyObject? current = element; current != null; current = VisualTreeHelper.GetParent(current))
                if (current is UIElement ui && (ui.Visibility != Visibility.Visible || ui.Opacity < .01)) return false;
            return true;
        }
        IEnumerable<T> Popup<T>() where T : FrameworkElement =>
            VisualTreeHelper.GetOpenPopupsForXamlRoot(ShellRoot.XamlRoot)
                .Where(p => p.IsOpen && p.Child != null)
                .SelectMany(p => LayoutElements(p.Child).Prepend(p.Child)).OfType<T>().Where(Visible);
        static string Label(Button button) => button.Content switch
        {
            string name => name,
            TextBlock note => note.Text,
            _ => AutomationProperties.GetName(button)
        };
        Button? ButtonFor(string label) => Popup<Button>().FirstOrDefault(button => Label(button) == label);
        bool Note(string text) => Popup<TextBlock>().Any(note => note.Text.Contains(text,StringComparison.Ordinal));
        async Task Press(Button button)
        {
            button.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            await Task.Delay(80,token);
            Require(Visible(button) && button.IsEnabled && button.IsHitTestVisible);
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button) ?? new ButtonAutomationPeer(button);
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
        }
        async Task Click(string label)
        {
            await Until(() => ButtonFor(label)?.IsEnabled == true);
            await Press(ButtonFor(label)!);
        }
        async Task Confirm(string label)
        {
            await Click(label);
            await Until(() => Note("确认执行「" + label + "」") && ButtonFor(label)?.IsEnabled == false);
            await Click("确认执行");
        }
        async Task CloseDialog()
        {
            await Click("完成");
            await Until(() => !DialogKit.HasActiveDialog && !Note("手机站点交互"));
        }
        Button? Card() => ContentFrame.Content is VodPage page
            ? LayoutElements(page).OfType<Button>().FirstOrDefault(button => Visible(button) &&
                button.DataContext is VodCardViewModel { Item.LinkedAction: true } &&
                AutomationProperties.GetName(button) == "打开仓库设置") : null;
        Image? Code() => Popup<Image>().SingleOrDefault(image => image.Width == 240 && image.Height == 240 &&
            image.Source is BitmapImage { PixelWidth: > 0, PixelHeight: > 0,UriSource: null });
        bool safeToClean = false;
        try
        {
            await db.InitializeAsync(token);
            Require((await services.Config.GetImportsAsync(token)).Count == 0 &&
                await db.GetSettingAsync("updates.autoCheck",token) == "false" &&
                await db.GetSettingAsync("source.autoRefresh",token) == "false");
            await Until(() => ContentFrame.Content is VodPage { IsLoaded: true } && !ViewModel.Vod.IsLoading);
            var site = new SourceSite
            {
                Key = "settings-fixture", Name = "站点设置验收", Type = 3, Api = "csp_Settings",
                RepositoryUrl = "https://example.invalid/linked-ui.json",
                Header = JsonSerializer.SerializeToElement(new Dictionary<string,string> { ["Authorization"] = "fixture-header" })
            };
            var repo = new ImportedRepository(site.RepositoryUrl,"WinUI 验收",new ConfigDocument { Sites = [site] });
            await db.SetSettingAsync("source.imports",JsonSerializer.Serialize(new[] { repo },JsonUtil.Options),token);
            await services.Config.InvalidateImportsCacheAsync(token);
            await Until(() => ViewModel.Vod.SelectedSite?.Key == site.Key && !ViewModel.Vod.IsLoading);
            var current = services.Config.FindSite(site.Key) ?? throw new InvalidDataException();
            Require(current.Tool == SourceTool.Settings && ReferenceEquals(ViewModel.Vod.SelectedSite,current));
            var hash = LinkIdentity.Digest(current);
            // A new profile suggests history. The peer below explicitly shares
            // nothing. Check the local selection and the actual grant separately.
            Require(LinkWire.IsKey(hash) && !link.Enabled && !link.Paired &&
                link.Scopes == LinkScope.History && link.ActiveScopes == LinkScope.None);
            using var peer = new InteractionPeer(hash,token);
            var ids = peer.Handles;
            var secondImage = await LinkedQrImageAsync(peer.SecondCode,token);
            Button? GuideButton() => ContentFrame.Content is VodPage page
                ? LayoutElements(page).OfType<Button>().FirstOrDefault(button => Visible(button) &&
                    Label(button) == "如何在手机继续") : null;
            bool PhoneSteps() => Note("仓库名称 · WinUI 验收") && Note("站点名称 · 站点设置验收") &&
                Note("首页顶部的站点名") && Note("按 F5") && Note("允许电脑交互") &&
                !Note(site.RepositoryUrl) && !Note(site.Api) && !Note("fixture-header");
            void CheckVisiblePrivacy()
            {
                var disallowed = new[] {peer.PrivateValue,peer.FirstCode,peer.SecondCode,secondImage[..80],"lgc-action:"};
                foreach (var node in Popup<FrameworkElement>())
                {
                    var text = node switch { TextBlock t => t.Text, TextBox t => t.Text, Button b => Label(b), _ => "" };
                    Require(!disallowed.Any(marker => text.Contains(marker,StringComparison.Ordinal) ||
                        (AutomationProperties.GetName(node) ?? "").Contains(marker,StringComparison.Ordinal)));
                }
            }
            async Task OpenCatalog()
            {
                await Until(() => Card() != null);
                await Press(Card()!);
                var id = await peer.QueryAsync(0);
                await peer.ReplyAsync(id,new { catalog = new {
                    @class = new[] { new { type_id = ids[1],type_name = "播放设置" } },
                    list = new[] {
                        new { vod_id = ids[2],vod_name = "账号资料",vod_tag = "action" },
                        new { vod_id = ids[3],vod_name = "扫码登录",vod_tag = "action" },
                        new { vod_id = "lgc-action:invalid",vod_name = "无效操作",vod_tag = "action" },
                        new { vod_id = ids[4],vod_name = "只读说明",vod_tag = "text" }
                    }
                } });
                await Until(() => Note("由已绑定手机执行") && ButtonFor("扫码登录") != null);
                Require(DialogKit.HasActiveDialog && ButtonFor("无效操作")?.IsEnabled == false &&
                    ButtonFor("只读说明") == null && Note("只读说明") && ButtonFor("返回上一层") == null &&
                    ViewModel.Vod.SelectedCard == null && ContentFrame.Content is VodPage);
                await peer.IdleAsync();
            }
            async Task<Image> OpenCode(int option,Stopwatch? sent = null)
            {
                await Click("扫码登录");
                var id = await peer.QueryAsync(3);
                sent?.Restart();
                await peer.ReplyAsync(id,new { interaction = new { title = "第一步扫码",qr = peer.FirstCode,
                    options = new[] { new { id = ids[option],name = "检查进度" } } } });
                await Until(() => Code() != null && ButtonFor("检查进度") != null);
                var image = Code()!;
                var source = (BitmapImage)image.Source;
                Require(source.PixelWidth == source.PixelHeight && image.ActualWidth >= 200 && image.ActualHeight >= 200);
                CheckVisiblePrivacy();
                return image;
            }

            Require(ViewModel.Vod.ShowSpecialSiteJumpPage && ViewModel.Vod.ShowPhoneSettingsGuide &&
                !ViewModel.Vod.SpecialSiteOriginLabel.Contains(site.Api,StringComparison.Ordinal) &&
                VodViewModel.GuideName(@"C:\private\catalog","fallback") == "fallback" &&
                VodViewModel.GuideName(site.RepositoryUrl,"fallback") == "fallback" &&
                VodViewModel.GuideName("站点\u202E名称","fallback") == "fallback");
            await Until(() => GuideButton() != null);
            await Press(GuideButton()!);
            await Until(PhoneSteps);
            await Click("知道了");
            await Until(() => !DialogKit.HasActiveDialog && !PhoneSteps());
            Require(!link.Enabled && !link.Paired && link.Scopes == LinkScope.History && link.ActiveScopes == LinkScope.None);
            Passed("tls");
            safeToClean = true;
            link.Configure(true,new CastInterface(IPAddress.Loopback,0,8,"WinUI fixture"));
            Require(link.Address == "127.0.0.1" && !link.Bluetooth && !link.Usb);
            await peer.ConnectAsync(link.NewPairing(),true);
            await Until(() => link.Connected && services.Vod.UsePhone(current));
            Require(link.Paired && !link.PairingValid && link.CurrentSession?.SupportsInteraction(hash) == true &&
                link.ActiveScopes == LinkScope.None);
            Passed("home");
            await peer.HomeAsync();
            await Until(() => !ViewModel.Vod.IsLoading && Card() != null);
            Require(!ViewModel.Vod.ShowPhoneSettingsGuide && GuideButton() == null);
            var old = ViewModel.Vod.Items.Single().Item;
            Require(old.LinkedAction && old.Id == ids[0] && old.LinkedSiteDigest == hash &&
                ReferenceEquals(old.LinkedCatalogSession,link.CurrentSession?.CatalogStamp));
            Passed("catalog");
            await OpenCatalog();

            Passed("private");
            await Click("账号资料");
            await peer.ReplyAsync(await peer.QueryAsync(2),new { interaction = new {
                title = "手机输入", phone = true,message = string.Join("\n",Enumerable.Repeat("设置说明",42)),fields = new[] {
                    new { id = "f0",name = "账号密钥",@private = true,value = peer.PrivateValue,tip = peer.PrivateValue }
                }, submit = ids[5],submitName = "禁止提交",
                options = new[] { new { id = ids[6],name = "可用菜单" } }
            } });
            await Until(() => Note("账号密钥 · 请在手机填写") && ButtonFor("可用菜单") != null);
            Require(Note("部分账号输入") && !Popup<TextBox>().Any() && !Popup<ComboBox>().Any() &&
                ButtonFor("禁止提交") == null && !Note("禁止提交"));
            await Click("如何在手机继续");
            await Until(PhoneSteps);
            Require(ButtonFor("可用菜单")?.IsEnabled == true && ButtonFor("禁止提交") == null);
            CheckVisiblePrivacy();
            await Click("收起手机操作指引");
            await Until(() => !PhoneSteps() && ButtonFor("如何在手机继续") != null);
            CheckVisiblePrivacy();
            await peer.IdleAsync();
            var bodyScroll = Popup<ScrollViewer>().Single(view => view.Content is StackPanel panel &&
                panel.Children.Count > 0 && panel.Children[0] is TextBlock status &&
                status.Text.StartsWith("由已绑定手机执行",StringComparison.Ordinal));
            await Confirm("可用菜单");
            var phoneOnly = await peer.QueryAsync(6,true);
            await Until(() => bodyScroll.VerticalOffset > 0);
            await peer.RequirePhoneAsync(phoneOnly);
            await Until(() => bodyScroll.VerticalOffset == 0 && Note("避免重复提交"));
            Require(ButtonFor("可用菜单")?.IsEnabled == false && ButtonFor("禁止提交") == null);
            await peer.IdleAsync();
            await Click("返回上一层");

            Passed("form");
            await Click("播放设置");
            await peer.ReplyAsync(await peer.QueryAsync(1),new { interaction = new {
                title = "本机操作",message = "请在客户端完成设置",phone = true
            } });
            await Until(() => ButtonFor("如何在手机继续") != null && Note("请在客户端完成设置"));
            Require(!Popup<TextBox>().Any() && !Popup<ComboBox>().Any() && ButtonFor("确认执行") == null &&
                ButtonFor("请求手机接力") == null);
            await peer.IdleAsync();
            await Click("返回上一层");
            async Task AskPhone(int handle)
            {
                await Click("播放设置");
                await peer.ReplyAsync(await peer.QueryAsync(1),new { interaction = new {
                    title = "本机操作",message = "请在客户端完成设置",phone = true,phoneEntry = ids[handle]
                } });
                await Until(() => Note("请在客户端完成设置") && ButtonFor("如何在手机继续") != null);
            }
            foreach (var handle in new[] { 16,17,18 })
            {
                await AskPhone(handle);
                await Click("请求手机接力");
                await Until(() => Note("确认请求手机接力"));
                await Click("取消");
                await peer.IdleAsync();
                await Click("请求手机接力");
                await Click("确认执行");
                var entryRequest = await peer.QueryAsync(handle,true,phoneEntry:true);
                await Until(() => Note("等待手机接手") && ButtonFor("取消等待") != null);
                if (handle == 18)
                {
                    await Click("取消等待");
                    await peer.CanceledAsync(entryRequest);
                    await peer.ReplyAsync(entryRequest,new { interaction = new { title = "迟到的接力回复",terminal = true } });
                    await Until(() => !DialogKit.HasActiveDialog);
                    await peer.IdleAsync();
                    Require(!Note("迟到的接力回复"));
                    await OpenCatalog();
                    continue;
                }
                var notice = handle == 16 ? "手机已接手，请在手机确认" : "手机已拒绝请求";
                await peer.ReplyAsync(entryRequest,new { interaction = new { title = "手机接力",message = notice,terminal = true } });
                await Until(() => Note(notice) && Note("手机接力回执") && ButtonFor("完成") != null);
                Require(ButtonFor("请求手机接力") == null && ButtonFor("确认执行") == null);
                await Click("返回上一层");
                await Until(() => ButtonFor("扫码登录") != null);
                await peer.IdleAsync();
            }
            await Click("播放设置");
            await peer.ReplyAsync(await peer.QueryAsync(1),new { interaction = new {
                title = "超限菜单",options = Enumerable.Range(0,67).Select(n => new { name = "操作" + n,id = ids[4] })
            } });
            await Until(() => Note("操作列表无法完整显示") && ButtonFor("如何在手机继续") != null);
            Require(ButtonFor("操作0") == null);
            await peer.IdleAsync();
            await Click("返回上一层");
            await Click("播放设置");
            await peer.ReplyAsync(await peer.QueryAsync(1),new { interaction = new {
                title = "旧选项",fields = new[] { new { id = "f0",name = "线路",value = peer.PrivateValue,
                    choices = new[] { new { name = "第一项",value = peer.PrivateValue } } } },
                submit = ids[7],submitName = "禁止提交",options = new[] { new { id = ids[4],name = "独立操作" } }
            } });
            await Until(() => Note("表单无法完整显示") && ButtonFor("如何在手机继续") != null);
            Require(!Popup<TextBox>().Any() && !Popup<ComboBox>().Any() && ButtonFor("禁止提交") == null &&
                ButtonFor("独立操作")?.IsEnabled == true);
            CheckVisiblePrivacy();
            await peer.IdleAsync();
            await Click("返回上一层");
            await Click("播放设置");
            await peer.ReplyAsync(await peer.QueryAsync(1),new { interaction = new {
                title = "播放偏好",fields = new object[] {
                    new { id = "f0",name = "备注",value = "初始",tip = "输入备注" },
                    new { id = "f1",name = "缓冲方式",value = "v0",choices = new[] {
                        new { name = "标准",value = "v0" },new { name = "多倍缓冲",value = "v1" }
                    } }
                }, submit = ids[7],submitName = "保存选择"
            } });
            await Until(() => Popup<TextBox>().Any() && Popup<ComboBox>().Any() && ButtonFor("保存选择") != null);
            Require(ButtonFor("如何在手机继续") == null);
            var input = Popup<TextBox>().Single(text => Equals(text.Header,"备注"));
            var combo = Popup<ComboBox>().Single();
            Require(input.Text == "初始" && input.PlaceholderText == "输入备注" &&
                !input.IsTextPredictionEnabled && !input.IsSpellCheckEnabled && combo.SelectedIndex == 0 &&
                Equals(combo.Header,"缓冲方式") && combo.Items.Count == 2);
            input.Text = new string('あ',2049);
            await Click("保存选择");
            await Until(() => Note("每项最多 2048 个字符"));
            Require(input.Text.Length == 2049 && ButtonFor("确认执行") == null);
            await peer.IdleAsync();
            input.Text = "50% 进度 %2553ESSDATA%253D" + peer.PrivateValue;
            await Click("保存选择");
            await Until(() => Note(LinkForm.SensitiveNotice));
            Require(ButtonFor("确认执行") == null);
            await peer.IdleAsync();
            input.Text = "初始";
            // WinUI can expose text editing through its text host without
            // returning IValueProvider from the in-process automation peer.
            // Edit the live selection and require a real TextChanged event.
            var edited = false;
            input.TextChanged += (_,_) => edited = input.Text == peer.Submitted;
            Require(input.IsEnabled && !input.IsReadOnly && input.Focus(FocusState.Programmatic));
            input.SelectAll();
            Require(input.SelectedText == "初始");
            input.SelectedText = peer.Submitted;
            await Until(() => edited && input.Text == peer.Submitted);
            Passed("dropdown");
            var selector = FrameworkElementAutomationPeer.CreatePeerForElement(combo) as ComboBoxAutomationPeer
                ?? new ComboBoxAutomationPeer(combo);
            selector.Expand();
            var choice = (ComboBoxItem)combo.Items[1];
            await Until(() => combo.IsDropDownOpen && Visible(choice));
            Require(Equals(choice.Content,"多倍缓冲"));
            var optionPeer = selector.GetChildren()?.OfType<ComboBoxItemDataAutomationPeer>()
                .FirstOrDefault(item => ReferenceEquals(item.Item,choice))
                ?? new ComboBoxItemDataAutomationPeer(choice,selector);
            optionPeer.Select();
            await Until(() => combo.SelectedIndex == 1);
            if (combo.IsDropDownOpen) selector.Collapse();
            await Until(() => !combo.IsDropDownOpen);

            Passed("cancel");
            await Click("保存选择");
            await Until(() => Note("确认执行「保存选择」") && ButtonFor("保存选择")?.IsEnabled == false);
            await peer.IdleAsync();
            await Click("取消");
            await Until(() => ButtonFor("保存选择")?.IsEnabled == true && ButtonFor("确认执行") == null);
            Require(input.Text == peer.Submitted && combo.SelectedIndex == 1);
            await peer.IdleAsync();
            await Click("保存选择");
            await Until(() => ButtonFor("确认执行") != null);
            combo.SelectedIndex = 0;
            await Click("确认执行");
            await Until(() => Note("确认期间内容已更改") && ButtonFor("保存选择")?.IsEnabled == true);
            await peer.IdleAsync();
            combo.SelectedIndex = 1;
            Passed("submit");
            await Confirm("保存选择");
            var submitted = await peer.QueryAsync(7,true,true);
            await peer.ReplyAsync(submitted,new { interaction = new { title = "已保存",terminal = true } });
            await Until(() => Note("已保存") && !Popup<TextBox>().Any() && !Popup<ComboBox>().Any());
            await Click("返回上一层");
            await Until(() => ButtonFor("保存选择")?.IsEnabled == false);
            await peer.IdleAsync();
            await Click("返回上一层");
            await Until(() => ButtonFor("扫码登录") != null);

            Passed("qr");
            var first = await OpenCode(8);
            await Confirm("检查进度");
            await peer.ReplyAsync(await peer.QueryAsync(8,true),new { interaction = new {
                title = "仍在等待",qr = peer.FirstCode,options = new[] { new { id = ids[9],name = "继续扫码" } }
            } });
            await Until(() => Note("仍在等待") && ButtonFor("继续扫码") != null && Code() != null);
            Require(Code()!.Source is BitmapImage same && same.PixelWidth == same.PixelHeight);
            CheckVisiblePrivacy();
            Passed("replace");
            await Confirm("继续扫码");
            await peer.ReplyAsync(await peer.QueryAsync(9,true),new { interaction = new {
                title = "第二步扫码",image = secondImage,nextScan = true,
                options = new[] { new { id = ids[10],name = "查看结果" } }
            } });
            await Until(() => Note("需要再次扫码") && Code() != null && ButtonFor("查看结果") != null);
            Require(Code()!.Source is BitmapImage next && next.PixelWidth > next.PixelHeight &&
                !first.IsLoaded && ButtonFor("继续扫码") == null);
            CheckVisiblePrivacy();
            Passed("terminal");
            await Confirm("查看结果");
            await peer.ReplyAsync(await peer.QueryAsync(10,true),new { interaction = new {
                title = "确认完成",terminal = true,qr = peer.FirstCode,image = secondImage,nextScan = true,
                fields = new[] { new { id = "f0",name = "旧字段",value = peer.PrivateValue } },
                options = new[] { new { id = ids[4],name = "旧操作" } },submit = ids[4],submitName = "旧提交"
            } });
            await Until(() => Note("确认完成"));
            Require(Code() == null && !Note("需要再次扫码") && !Popup<TextBox>().Any() &&
                ButtonFor("旧操作") == null && ButtonFor("旧提交") == null);
            CheckVisiblePrivacy();
            await Click("返回上一层");
            await Until(() => ButtonFor("扫码登录") != null);
            Require(Code() == null && ButtonFor("返回上一层") == null);
            await peer.IdleAsync();

            foreach (var step in new[] { 14,15 })
            {
                var oldCode = await OpenCode(step);
                await Confirm("检查进度");
                await peer.ReplyAsync(await peer.QueryAsync(step,true),new { interaction = new {
                    title = "下一步",nextScan = true,phone = step == 14,image = step == 15 ? "invalid!" : ""
                } });
                await Until(() => Note("请在手机完成再次扫码") && ButtonFor("如何在手机继续") != null);
                Require(!oldCode.IsLoaded && Code() == null && !Note("下方的新二维码"));
                CheckVisiblePrivacy();
                await Click("返回上一层");
                await Until(() => ButtonFor("扫码登录") != null);
                Require(Code() == null && ButtonFor("返回上一层") == null);
                await peer.IdleAsync();
            }

            Passed("close");
            var pendingImage = await OpenCode(11);
            var pendingBody = (StackPanel)pendingImage.Parent;
            await Confirm("检查进度");
            var pending = await peer.QueryAsync(11,true);
            await CloseDialog();
            await peer.CanceledAsync(pending);
            await peer.ReplyAsync(pending,new { interaction = new { title = "过期回复",qr = peer.FirstCode } });
            await peer.IdleAsync();
            Require(pendingBody.Children.Count == 0 && !pendingImage.IsLoaded && !Note("过期回复") && !DialogKit.HasActiveDialog);

            Passed("revoke");
            await OpenCatalog();
            var oldImage = await OpenCode(12);
            var oldBody = (StackPanel)oldImage.Parent;
            await peer.ConnectAsync(null,false);
            await peer.HomeAsync();
            await Until(() => Note("手机会话、站点或授权已变化") && !ViewModel.Vod.IsLoading);
            Require(link.CurrentSession?.SupportsInteraction(hash) == false && oldBody.Children.Count == 0 &&
                Code() == null && ButtonFor("返回上一层") == null && Card() == null && ViewModel.Vod.Items.Count == 0);
            await CloseDialog();
            await Until(() => ViewModel.Vod.ShowPhoneSettingsGuide && GuideButton() != null);
            await Press(GuideButton()!);
            await Until(PhoneSteps);
            await Click("知道了");
            await Until(() => !DialogKit.HasActiveDialog && !PhoneSteps());
            Require(link.CurrentSession?.SupportsInteraction(hash) == false);
            await peer.IdleAsync();

            Passed("reconnect");
            await peer.ConnectAsync(null,true,supportsEntry:false);
            await peer.HomeAsync();
            await Until(() => Card() != null && !ViewModel.Vod.IsLoading);
            Require(!ReferenceEquals(old.LinkedCatalogSession,link.CurrentSession?.CatalogStamp));
            var expired = LinkedSiteDialog.ShowAsync(ShellRoot.XamlRoot,old);
            await Until(() => Note("手机会话、站点或授权已变化"));
            Require(ButtonFor("扫码登录") == null && Code() == null);
            await peer.IdleAsync();
            await CloseDialog();
            await expired.WaitAsync(token);
            await OpenCatalog();
            await AskPhone(16);
            Require(ButtonFor("请求手机接力") == null);
            await peer.IdleAsync();
            await Click("返回上一层");
            var clock = new Stopwatch();
            var finalCode = await OpenCode(13,clock);
            if (verifyExpiry)
            {
                Passed("expiry");
                while (!Note("此菜单已过期"))
                {
                    Require(clock.Elapsed < TimeSpan.FromSeconds(258));
                    await Task.Delay(clock.Elapsed < TimeSpan.FromSeconds(235) ? 3000 : 100,token);
                    await peer.IdleAsync();
                }
                Require(clock.Elapsed >= TimeSpan.FromMinutes(4) && !finalCode.IsLoaded &&
                    Code() == null && ButtonFor("返回上一层") == null && ButtonFor("检查进度") == null);
                Write(new { expiryMs = clock.ElapsedMilliseconds });
            }
            await CloseDialog();
            await peer.IdleAsync();
            Require(!finalCode.IsLoaded);

            Passed("privacy");
            Require((await db.GetHistoryAsync(token)).Count == 0 && (await db.GetFavoritesAsync(token)).Count == 0 &&
                ViewModel.Vod.SelectedCard == null && ContentFrame.Content is VodPage);
            foreach (var name in new[] { "window.jsonl","diagnostic.log","site-link.bin","tv.db","tv.db-wal" })
            {
                var file = Path.Combine(root,name);
                if (!File.Exists(file)) continue;
                using var inputFile = new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite | FileShare.Delete);
                Require(inputFile.Length <= 32 * 1024 * 1024);
                var buffer = new byte[checked((int)inputFile.Length)];
                await inputFile.ReadExactlyAsync(buffer,token);
                foreach (var marker in peer.SensitiveStrings().Append(secondImage[..100]))
                    Require(buffer.AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker)) < 0 &&
                        buffer.AsSpan().IndexOf(Encoding.Unicode.GetBytes(marker)) < 0);
            }
            Passed("shutdown");
            Write(new { completed = true, transport = "loopback-tls", verifyExpiry });
        }
        catch (Exception ex)
        {
            var line = failedAt != 0 ? failedAt : new StackTrace(ex,true).GetFrames().FirstOrDefault(frame =>
                Path.GetFileName(frame.GetFileName()) == "winui-linked-interaction-regressions.cs")?.GetFileLineNumber() ?? 0;
            Write(new { failed = phase,error = ex.GetType().Name,line });
        }
        finally
        {
            if (safeToClean)
            {
                link.Configure(false,null);
                if (link.Paired) link.Forget();
            }
            if (!_closing) await ShutdownAsync();
        }
    }
}
#endif
