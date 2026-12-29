using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using TV.Services;
using TV.Services.Http;
using TV.Services.Playback;
using TV.Services.Vod.Native;
using Windows.Storage.Streams;
using Windows.System;

namespace TV.Controls;

/// <summary>
/// Visible in-app verification dialog allowing the user to complete a site's image CAPTCHA
/// or interactive browser security check and persisting the resulting same-origin session cookies.
/// </summary>
public sealed class SiteVerificationDialog
{
    private readonly AppServices _services;
    private readonly SiteVerificationRequiredException _challenge;
    private readonly XamlRoot _xamlRoot;

    private static int _active;
    private ContentDialog? _dialog;

    public SiteVerificationDialog(AppServices services, SiteVerificationRequiredException challenge, XamlRoot xamlRoot)
    {
        _services = services;
        _challenge = challenge;
        _xamlRoot = xamlRoot;
    }

    public bool Verified { get; private set; }

    internal static bool IsImageCaptchaResponse(string html) => SiteVerification.IsImageChallenge(html);

    internal static Uri CookieCollectionUri(Uri target) => new(target.GetLeftPart(UriPartial.Authority) + "/");

    internal static string ParseUserAgentScriptResult(string? scriptResult, string? fallback)
    {
        if (!string.IsNullOrWhiteSpace(scriptResult) && scriptResult.Length <= 4096)
        {
            try
            {
                var userAgent = JsonSerializer.Deserialize<string>(scriptResult);
                if (SiteVerification.ValidUserAgent(userAgent)) return userAgent!.Trim();
            }
            catch (JsonException) { }
        }
        return SiteVerification.ValidUserAgent(fallback) ? fallback!.Trim() : string.Empty;
    }

    private static async Task<string> ReadBrowserUserAgentAsync(CoreWebView2 core) =>
        SiteVerification.ValidUserAgent(core.Settings.UserAgent) ? core.Settings.UserAgent :
            ParseUserAgentScriptResult(await core.ExecuteScriptAsync("navigator.userAgent"), null);

    public async Task<bool> ShowAsync(FrameworkElement owner, Func<bool> current)
    {
        if (_challenge.Kind == SiteVerificationKind.BilibiliLogin)
        {
            if (!BilibiliVodProvider.OfficialLogin(_challenge) || !owner.IsLoaded ||
                owner.XamlRoot != _xamlRoot || !current()) return false;
            using var login = new BilibiliLoginDialog(_services.BilibiliAccount, _xamlRoot);
            await login.ShowForOwnerAsync(owner, current);
            return Verified = owner.IsLoaded && owner.XamlRoot == _xamlRoot && current() && login.LoginConfirmed;
        }
        if (!SiteVerification.IsTarget(_challenge.TargetUri) ||
            _challenge.SiteKey == BilibiliVodProvider.LibraryKey && !BilibiliVodProvider.OfficialChallenge(_challenge) ||
            _challenge.Kind == SiteVerificationKind.SeedCatalog && !SeedhubVodProvider.IsBrowserOrigin(_challenge.TargetUri) ||
            Interlocked.CompareExchange(ref _active, 1, 0) != 0) return false;
        using var lifetime = new CancellationTokenSource();
        var bili = SiteVerification.IsBilibili(_challenge.TargetUri);
        var revision = bili ? _services.BilibiliAccount.AccountRevision : 0;
        var queue = owner.DispatcherQueue;
        var watch = queue.CreateTimer();
        watch.Interval = TimeSpan.FromMilliseconds(350);
        bool Active() => !lifetime.IsCancellationRequested && owner.IsLoaded && owner.XamlRoot == _xamlRoot &&
            (!bili || revision == _services.BilibiliAccount.AccountRevision) && current();

        void Stop()
        {
            watch.Stop();
            if (lifetime.IsCancellationRequested) return;
            lifetime.Cancel();
            _dialog?.Hide();
        }

        void OnUnload(object sender, RoutedEventArgs args) => Stop();

        void OnAccountChanged(object? sender, EventArgs args)
        {
            if (_services.BilibiliAccount.AccountRevision == revision) return;
            try { lifetime.Cancel(); } catch (ObjectDisposedException) { return; }
            queue.TryEnqueue(() => _dialog?.Hide());
        }

        try
        {
            owner.Unloaded += OnUnload;
            if (bili) _services.BilibiliAccount.SessionChanged += OnAccountChanged;
            if (!Active()) return false;
            watch.Tick += (_, _) => { if (!Active()) Stop(); };
            watch.Start();
            if (_challenge.Kind == SiteVerificationKind.BilibiliPermission)
            {
                if (_challenge.BilibiliPermission is not { } access ||
                    _challenge.TargetUri.AbsoluteUri != BilibiliAccountService.Site ||
                    !_services.Bilibili.CanDecide(access) || access.Site.Key != _challenge.SiteKey) return false;
                _dialog = DialogKit.Configure(new ContentDialog
                {
                    Title = "此站点如何播放 B 站视频？",
                    Content = new TextBlock
                    {
                        Text = access.OriginLabel + "\n\n使用本机账号时，流光影院只向 B 站官方接口提交登录信息，" +
                            "仓库不会收到账号凭据。选择仅在本次使用期间对该来源生效，可在画质菜单中更改。",
                        FlowDirection = FlowDirection.LeftToRight,
                        TextWrapping = TextWrapping.Wrap
                    },
                    PrimaryButtonText = "使用本机账号",
                    SecondaryButtonText = "仅游客播放",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                }, _xamlRoot, maxWidth: 520);
                _dialog.Opened += (sender, _) => { if (!Active()) sender.Hide(); };
                var decision = await DialogKit.ShowAsync(_dialog);
                return Verified = Active() && decision != ContentDialogResult.None &&
                    _services.Bilibili.Decide(access, decision == ContentDialogResult.Primary);
            }
            if (_challenge.Kind == SiteVerificationKind.ImageCaptcha && _challenge.ImageChallenge is { } image &&
                SiteVerification.CanUseForm(_challenge.TargetUri, image))
            {
                var result = await ShowImageCaptchaAsync(image, Active, lifetime.Token);
                if (result != ContentDialogResult.Secondary || !Active()) return Verified && Active();
            }
            await ShowBrowserChallengeAsync(Active, lifetime.Token);
            return Verified && Active();
        }
        finally
        {
            if (bili) _services.BilibiliAccount.SessionChanged -= OnAccountChanged;
            watch.Stop();
            owner.Unloaded -= OnUnload;
            _dialog = null;
            lifetime.Cancel();
            Interlocked.Exchange(ref _active, 0);
        }
    }

    private string DisplayOrigin => _challenge.TargetUri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);

    private async Task<ContentDialogResult> ShowImageCaptchaAsync(ImageCaptchaChallenge challenge,
        Func<bool> current, CancellationToken token)
    {
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(token);
        var lifetime = closed.Token;
        var page = _challenge.TargetUri;
        var cookies = new VerificationCookies(page);
        if (challenge.SeedSetCookies.Count > 0) cookies.Apply(page, challenge.SeedSetCookies);
        else cookies.Apply(page, challenge.SeedCookies.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        var width = DialogKit.ComputeResponsiveWidth(_xamlRoot, preferred: 380, min: 280, max: 420);
        var hint = new TextBlock
        {
            Text = $"{DisplayOrigin}\n请填写图中的字符。复核通过后，仅在本站复用验证会话。",
            Style = (Style)Application.Current.Resources["BodyText"],
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = width
        };
        var captchaImage = new Image
        {
            Height = 44,
            MaxWidth = Math.Max(120, width - 140),
            HorizontalAlignment = HorizontalAlignment.Left,
            Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform
        };
        var imageBorder = new Border
        {
            MinWidth = 128,
            Height = 52,
            Padding = new Thickness(8, 4, 8, 4),
            CornerRadius = new CornerRadius(8),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
            Child = captchaImage
        };
        var refreshBtn = new Button
        {
            Content = "换一张",
            Style = (Style)Application.Current.Resources["SecondaryButtonStyle"],
            VerticalAlignment = VerticalAlignment.Center
        };
        var imageRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children = { imageBorder, refreshBtn }
        };
        var codeBox = new TextBox
        {
            Header = "验证码",
            PlaceholderText = "请输入图中字符",
            MaxLength = 16,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var status = new TextBlock
        {
            Text = "正在加载验证码图片…",
            Style = (Style)Application.Current.Resources["MetaText"],
            TextWrapping = TextWrapping.Wrap
        };

        var panel = new StackPanel
        {
            Spacing = 12,
            Width = width,
            Children = { hint, imageRow, codeBox, status }
        };

        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = DialogKit.BuildHeader("图形验证码", "SECURITY · 站点验证"),
            Content = panel,
            PrimaryButtonText = "提交验证",
            IsPrimaryButtonEnabled = false,
            SecondaryButtonText = "改用网页",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.None
        }, _xamlRoot, maxWidth: 460);
        _dialog = dialog;

        var busy = false;
        bool Active() => !lifetime.IsCancellationRequested && current();
        Dictionary<string, string> Headers(Uri uri, string accept)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["User-Agent"] = challenge.UserAgent,
                ["Referer"] = challenge.RefererUri.AbsoluteUri,
                ["Accept"] = accept
            };
            var header = cookies.Header(uri);
            if (header.Length > 0) headers["Cookie"] = header;
            return headers;
        }

        async Task LoadImageAsync(string? reason)
        {
            codeBox.Text = string.Empty;
            captchaImage.Source = null;
            status.Text = "正在加载验证码图片…";
            var builder = new UriBuilder(challenge.CaptchaImageUri) { Fragment = "" };
            var query = builder.Query.TrimStart('?');
            builder.Query = $"{(query.Length == 0 ? "" : query + "&")}_={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
            var uri = builder.Uri;
            var exchange = await _services.LinkedHttp.SendVerificationAsync(page, uri,
                Headers(uri, "image/webp,image/apng,image/*"), null, 1024 * 1024, lifetime);
            if (!Active()) return;
            if ((int)exchange.StatusCode != 200 || exchange.HasCloudflareChallenge || exchange.Payload.Content.Length < 16 ||
                exchange.Payload.ContentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(exchange.Payload.Content.AsBuffer());
            stream.Seek(0);
            var bitmap = new BitmapImage { DecodePixelWidth = 320 };
            await bitmap.SetSourceAsync(stream);
            if (!Active()) return;
            cookies.Apply(uri, exchange.SetCookies);
            captchaImage.Source = bitmap;
            status.Text = reason ?? "请输入图中字符，无法辨认时可换一张。";
        }

        async Task SubmitAsync()
        {
            var code = codeBox.Text.Trim();
            if (code.Length == 0)
            {
                status.Text = "请先输入验证码。";
                return;
            }
            status.Text = "正在提交并复核原请求…";
            var fields = new List<KeyValuePair<string, string>>(challenge.HiddenFields) { new(challenge.CodeFieldName, code) };
            const string accept = "text/html,application/xhtml+xml,application/json;q=0.9,*/*;q=0.8";
            var headers = Headers(challenge.FormActionUri, accept);
            headers["Origin"] = DisplayOrigin;
            var post = await _services.LinkedHttp.SendVerificationAsync(page, challenge.FormActionUri, headers,
                fields, 3 * 1024 * 1024, lifetime);
            if (!Active()) return;
            cookies.Apply(challenge.FormActionUri, post.SetCookies);
            var html = SourceHttpClient.DecodeText(post.Payload.Content);
            if ((int)post.StatusCode >= 400 || IsImageCaptchaResponse(html) || NativeSiteToolkit.IsBrowserChallenge(post, html))
            {
                await LoadImageAsync("验证码不正确或已过期，请输入新图片中的字符。");
                return;
            }

            // Some forms return the requested listing directly. Do not immediately
            // repeat it and trigger a search cooldown. Length alone is not evidence.
            var direct = await HtmlVodProvider.ReturnedListingAsync(challenge, post, lifetime);
            if (!Active()) return;
            if (!direct)
            {
                var probe = await _services.LinkedHttp.SendVerificationAsync(page, page, Headers(page, accept), null,
                    3 * 1024 * 1024, lifetime);
                if (!Active()) return;
                cookies.Apply(page, probe.SetCookies);
                if (!NativeSiteToolkit.IsVerifiedResponse(page, probe))
                {
                    await LoadImageAsync("原请求仍需验证。请重试，或改用原站网页。");
                    return;
                }
            }
            var snapshot = cookies.Snapshot();
            if (!Active()) return;
            if (!await _services.SiteSessions.SaveVerifiedAsync(page, snapshot.Header, challenge.UserAgent, snapshot.Expires, lifetime))
            {
                status.Text = "原站未提供可复用的会话。请换一张重试，或改用原站网页。";
                return;
            }
            if (Active())
            {
                Verified = true;
                dialog.Hide();
            }
        }

        async Task RunAsync(bool submit)
        {
            if (busy || !Active() || submit && captchaImage.Source == null) return;
            busy = true;
            dialog.IsPrimaryButtonEnabled = refreshBtn.IsEnabled = codeBox.IsEnabled = false;
            try
            {
                if (submit) await SubmitAsync();
                else await LoadImageAsync(null);
            }
            catch (Exception)
            {
                if (!Active()) return;
                codeBox.Text = string.Empty;
                captchaImage.Source = null;
                status.Text = submit ? "未能完成复核。请换一张重试，或改用原站网页。" : "验证码加载失败。请重试，或改用原站网页。";
            }
            finally
            {
                busy = false;
                if (Active() && !Verified)
                {
                    refreshBtn.IsEnabled = true;
                    dialog.IsPrimaryButtonEnabled = codeBox.IsEnabled = captchaImage.Source != null;
                    if (codeBox.IsEnabled) codeBox.Focus(FocusState.Programmatic);
                }
            }
        }

        refreshBtn.Click += async (_, _) => await RunAsync(false);
        codeBox.KeyDown += async (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            await RunAsync(true);
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            await RunAsync(true);
        };
        dialog.Opened += async (_, _) =>
        {
            if (!Active()) dialog.Hide();
            else await RunAsync(false);
        };
        dialog.Closing += (_, _) => closed.Cancel();
        try { return await DialogKit.ShowAsync(dialog, CancellationToken.None); }
        finally
        {
            closed.Cancel();
            _dialog = null;
        }
    }

    internal static async Task<string[]> ReadSeedPathsAsync(CoreWebView2 core)
    {
        const string inspect = """
            (() => {
              if (document.readyState === 'loading' || document.querySelector(
                  '#challenge-form,#challenge-running,#cf-challenge-running,#challenge-stage,#cf-error-details')) return [];
              if (/Just a moment|Attention Required|请稍候|安全验证|正在验证/i.test(document.title)) return [];
              const links = new Set();
              for (const a of document.querySelectorAll("a[href*='/movies/']")) {
                if (a.origin === location.origin && /^\/movies\/[0-9]{1,16}\/?$/.test(a.pathname)) links.add(a.pathname);
                if (links.size >= 3) break;
              }
              return Array.from(links);
            })()
            """;
        var json = await core.ExecuteScriptAsync(inspect);
        if (string.IsNullOrEmpty(json) || json.Length > 512 || json[0] != '[') return [];
        return JsonSerializer.Deserialize<string[]>(json) ?? [];
    }

    internal static async Task<CoreWebView2> InitializeBrowserAsync(WebView2 view, CoreWebView2Environment environment,
        bool seed, CancellationToken lifetime)
    {
        if (lifetime.IsCancellationRequested)
        {
            try { view.Close(); } catch { }
            lifetime.ThrowIfCancellationRequested();
        }
        // Seed reads the actual catalogue later inside this profile. For other
        // sites, never inherit the media WebView's local storage or login state.
        if (seed) await view.EnsureCoreWebView2Async(environment);
        else
        {
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.ProfileName = "SiteVerification";
            options.IsInPrivateModeEnabled = true;
            await view.EnsureCoreWebView2Async(environment, options);
        }
        if (lifetime.IsCancellationRequested)
        {
            try { view.Close(); } catch { }
            lifetime.ThrowIfCancellationRequested();
        }
        var core = view.CoreWebView2;
        core.IsMuted = true;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsWebMessageEnabled = false;
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        if (!seed)
        {
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
        }
        core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        core.BasicAuthenticationRequested += (_, args) => args.Cancel = true;
        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.DownloadStarting += (_, args) => args.Cancel = true;
        core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
        core.AddWebResourceRequestedFilter("http*://*", CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, args) =>
        {
            if (lifetime.IsCancellationRequested || !Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri) ||
                !SiteVerification.IsTarget(uri))
                args.Response = environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
        };
        return core;
    }

    internal static async Task<VerificationCookies> ReadCookiesAsync(CoreWebView2 core, Uri target)
    {
        var jar = new VerificationCookies(target);
        var batch = await core.CookieManager.GetCookiesAsync(CookieCollectionUri(target).AbsoluteUri);
        foreach (var cookie in batch)
        {
            if (cookie.Path != "/") continue;
            var expires = SiteVerification.BrowserExpiry(cookie.IsSession, cookie.Expires);
            jar.Import(cookie.Name, cookie.Value, cookie.IsSecure, expires);
        }
        return jar;
    }

    private async Task ShowBrowserChallengeAsync(Func<bool> current, CancellationToken token)
    {
        var target = _challenge.TargetUri;
        var seed = _challenge.Kind == SiteVerificationKind.SeedCatalog;
        var officialSearch = target is { Scheme: "https", IdnHost: "search.bilibili.com", IsDefaultPort: true,
            AbsolutePath: "/", Query.Length: 0, Fragment.Length: 0 };
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(token);
        var lifetime = closed.Token;
        var width = DialogKit.ComputeResponsiveWidth(_xamlRoot, preferred: 560, min: 300, max: 600);
        var height = DialogKit.ComputeResponsiveHeight(_xamlRoot.Size.Height, preferred: 420, min: 200, max: 480);
        var hint = new TextBlock
        {
            Text = DisplayOrigin + "\n" + (officialSearch ?
                "请在 B 站官方页面完成验证，确认后仅复用验证信息并重试。扫码登录请使用账号入口。" :
                seed ? "请在原站完成验证。识别到影片目录后将自动返回。" :
                "请按原站提示完成验证。确认后仅在本站复用验证会话，请勿在此输入账号密码。"),
            Style = (Style)Application.Current.Resources["BodyText"],
            TextWrapping = TextWrapping.Wrap
        };
        var status = new TextBlock
        {
            Text = "正在加载原站页面…",
            Style = (Style)Application.Current.Resources["MetaText"],
            TextWrapping = TextWrapping.Wrap
        };
        var view = new WebView2 { Width = width, Height = height };
        var panel = new StackPanel { Spacing = 10, Width = width, Children = { hint, view, status } };
        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = DialogKit.BuildHeader("原站安全验证", "SECURITY · 原站验证"),
            Content = panel,
            PrimaryButtonText = "我已完成验证",
            IsPrimaryButtonEnabled = false,
            SecondaryButtonText = "重新加载",
            IsSecondaryButtonEnabled = false,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.None
        }, _xamlRoot, maxWidth: 640);
        _dialog = dialog;
        bool ready = false, busy = false;
        CancellationTokenSource? checking = null;
        bool Active() => !lifetime.IsCancellationRequested && current();
        bool Allowed(Uri uri) => seed
            ? SeedhubVodProvider.IsBrowserOrigin(uri) && NativeSiteToolkit.IsSameSiteOrUpgrade(target, uri)
            : SiteVerification.SameOrigin(target, uri);

        async Task<bool> ConfirmAsync(CoreWebView2 core, CancellationToken attempt)
        {
            var source = core.Source;
            if (!Uri.TryCreate(source, UriKind.Absolute, out var displayed) || !Allowed(displayed)) return false;
            bool StillHere() => !attempt.IsCancellationRequested && Active() && ready &&
                ReferenceEquals(view.CoreWebView2, core) && core.Source == source;
            if (seed)
            {
                var links = await ReadSeedPathsAsync(core);
                if (!StillHere()) return false;
                if (_services.NativeVod.SeedCatalog?.ConfirmBrowserCatalog(target, displayed, links) == true)
                    return true;
                status.Text = "等待原站显示影片目录…";
                return false;
            }

            var jar = await ReadCookiesAsync(core, target);
            if (!StillHere()) return false;
            var ua = await ReadBrowserUserAgentAsync(core);
            if (!StillHere()) return false;
            var cookie = jar.Header(target);
            if (cookie.Length == 0 || ua.Length == 0)
            {
                status.Text = "暂未获得可复用的验证信息，请按原站提示完成验证后重试。";
                return false;
            }

            // The page the user navigated to is never a fallback for a failed original request.
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["User-Agent"] = ua,
                ["Cookie"] = cookie,
                ["Referer"] = CookieCollectionUri(target).AbsoluteUri,
                ["Accept-Language"] = "zh-CN,zh;q=0.9,en;q=0.8",
                ["Accept"] = "text/html,application/xhtml+xml,application/json;q=0.9,*/*;q=0.8"
            };
            status.Text = "正在复核原站请求…";
            var exchange = await _services.LinkedHttp.SendVerificationAsync(target, target, headers, null,
                3 * 1024 * 1024, attempt);
            if (!StillHere()) return false;
            if (!NativeSiteToolkit.IsVerifiedResponse(target, exchange))
            {
                status.Text = "原请求仍未通过验证。请继续完成原站提示，或重新加载。";
                return false;
            }
            jar.Apply(target, exchange.SetCookies);
            var snapshot = jar.Snapshot();
            if (snapshot.Header.Length == 0)
            {
                status.Text = "验证会话已失效，请重新加载原站。";
                return false;
            }

            var origin = target;
            if (officialSearch)
            {
                // Ask WebView2 for the API's *own* root cookies. No search-only,
                // account, QR login or CSRF field may be forwarded to that service.
                origin = new Uri(BilibiliAccountService.Api);
                var api = await ReadCookiesAsync(core, origin);
                if (!StillHere()) return false;
                snapshot = api.Snapshot();
                if (!snapshot.Header.Split(';', StringSplitOptions.TrimEntries)
                        .Any(p => p.Split('=', 2)[0] is "buvid3" or "buvid4" or "bili_ticket"))
                {
                    status.Text = "尚未获得 B 站接口可用的验证信息，请在官方页面完成验证。";
                    return false;
                }
            }
            if (!StillHere()) return false;
            var saved = await _services.SiteSessions.SaveVerifiedAsync(origin, snapshot.Header, ua, snapshot.Expires, attempt);
            if (!StillHere()) return false;
            if (!saved) status.Text = "未能保存有效的验证信息，请重新加载。";
            return saved;
        }

        async Task CheckAsync()
        {
            if (!Active() || !ready || busy || Verified || view.CoreWebView2 is not { } core) return;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            checking = attempt;
            busy = true;
            dialog.IsPrimaryButtonEnabled = false;
            try
            {
                if (await ConfirmAsync(core, attempt.Token) && !attempt.IsCancellationRequested && Active())
                {
                    Verified = true;
                    dialog.Hide();
                }
            }
            catch (Exception)
            {
                if (Active() && !attempt.IsCancellationRequested)
                    status.Text = "未能完成复核，请检查网络并重试，或取消后稍后再试。";
            }
            finally
            {
                checking = null;
                busy = false;
                if (Active() && !Verified) dialog.IsPrimaryButtonEnabled = ready;
            }
        }

        dialog.Opened += async (_, _) =>
        {
            try
            {
                if (!Active()) { dialog.Hide(); return; }
                var environment = await WebViewRuntime.CreateEnvironmentAsync();
                if (!Active()) return;
                var core = await InitializeBrowserAsync(view, environment, seed, lifetime);
                if (!Active()) return;
                core.NavigationStarting += (_, args) =>
                {
                    if (!Active() || !Uri.TryCreate(args.Uri, UriKind.Absolute, out var next) || !Allowed(next))
                    {
                        args.Cancel = true;
                        if (Active()) status.Text = "已阻止离开原站。如无法继续，请取消并返回站点。";
                        return;
                    }
                    checking?.Cancel();
                    ready = dialog.IsPrimaryButtonEnabled = false;
                    status.Text = "正在加载原站页面…";
                };
                core.NavigationCompleted += (_, args) =>
                {
                    if (!Active() || Verified) return;
                    ready = args.IsSuccess && Uri.TryCreate(core.Source, UriKind.Absolute, out var uri) && Allowed(uri);
                    dialog.IsPrimaryButtonEnabled = ready && !busy;
                    status.Text = ready ? "请按页面提示完成验证。" : "原站页面未能加载。请重新加载，或取消后稍后再试。";
                };
                dialog.IsSecondaryButtonEnabled = true;
                core.Navigate(target.AbsoluteUri);
                if (seed)
                {
                    // Some sites replace the document without issuing another navigation.
                    // Poll only for public catalogue links, never interact with a challenge.
                    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(650));
                    while (await timer.WaitForNextTickAsync(lifetime) && Active() && !Verified) await CheckAsync();
                }
            }
            catch (Exception)
            {
                if (Active()) status.Text = "无法打开原站验证页。请确认网络和 WebView2 运行时可用。";
            }
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            await CheckAsync();
        };
        dialog.SecondaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            if (!Active()) return;
            checking?.Cancel();
            ready = dialog.IsPrimaryButtonEnabled = false;
            try { view.CoreWebView2?.Navigate(target.AbsoluteUri); }
            catch (Exception) { status.Text = "无法重新加载，请取消后重新验证。"; }
        };
        dialog.Closing += (_, _) => closed.Cancel();
        try { await DialogKit.ShowAsync(dialog, CancellationToken.None); }
        finally
        {
            closed.Cancel();
            _dialog = null;
            try { view.Close(); } catch { }
        }
    }
}
