// WinUI QA only. Offline browser fixture, with no private sessions or live challenge interactions.
using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using TV.Controls;
using TV.Services.Vod.Native;

namespace TV;

public sealed partial class MainWindow
{
    private async Task CheckSeedVerificationAsync(string root)
    {
        void Write(object value) => File.AppendAllText(Path.Combine(root, "window.jsonl"),
            JsonSerializer.Serialize(value) + Environment.NewLine);
        var view = new WebView2 { Width = 520, Height = 400, IsHitTestVisible = false };
        Canvas.SetLeft(view, -4096);
        BackgroundBrowserHost.Children.Add(view);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(28));
        var act = "init";
        var exited = new TaskCompletionSource<CoreWebView2BrowserProcessExitKind>(TaskCreationOptions.RunContinuationsAsynchronously);
        CoreWebView2Environment? environment = null;
        var started = false;
        var distinct = 0;
        try
        {
            if (!WindowPlaybackAudio.ToMemory) throw new InvalidOperationException();
            var token = lifetime.Token;
            var folder = Path.Combine(root, "seed-test");
            Directory.CreateDirectory(folder);
            const string links = """<a href="/movies/9/">9</a><a href="/movies/7/">7</a>""";
            await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), "<!doctype html><meta charset=utf-8>" +
                """<title>SeedHub</title><body><div id="challenge-form">Challenge</div>""" + links + "</body>", token);
            environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, Path.Combine(root, "seed-browser"),
                new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--mute-audio" });
            environment.BrowserProcessExited += (_, args) => exited.TrySetResult(args.BrowserProcessExitKind);
            await view.EnsureCoreWebView2Async(environment);
            started = true;
            var browser = view.CoreWebView2;
            browser.IsMuted = true;
            browser.SetVirtualHostNameToFolderMapping("catalog.example", folder, CoreWebView2HostResourceAccessKind.DenyCors);
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.NavigationCompleted += (_, args) => { if (args.IsSuccess) loaded.TrySetResult(); };
            browser.Navigate("https://catalog.example/index.html");
            await loaded.Task.WaitAsync(token);
            act = "challenge";
            if ((await SiteVerificationDialog.ReadSeedPathsAsync(browser)).Length != 0) throw new InvalidDataException();
            act = "unrelated";
            await browser.ExecuteScriptAsync("""document.body.innerHTML = '<a href="/movies/9/">9</a><a href="https://elsewhere.example/movies/7/">7</a><a href="/movies/9/">9</a><a href="/categories/1/movies/">1</a>';""");
            var partial = await SiteVerificationDialog.ReadSeedPathsAsync(browser);
            if (partial.Length != 1 || partial[0] != "/movies/9/") throw new InvalidDataException();
            act = "dynamic";
            await browser.ExecuteScriptAsync("""document.body.insertAdjacentHTML("beforeend",'<a href="/movies/7/">7</a>');""");
            var complete = await SiteVerificationDialog.ReadSeedPathsAsync(browser);
            if (complete.Length != 2) throw new InvalidDataException();
            var provider = App.Services.NativeVod.SeedCatalog!;
            var official = new Uri("https://www.seedhub.cc/");
            if (provider.ConfirmBrowserCatalog(official, official, partial) ||
                provider.ConfirmBrowserCatalog(official, new Uri("https://seeduck.cc/"), complete) ||
                !provider.ConfirmBrowserCatalog(official, official, complete)) throw new InvalidDataException();
            act = "verification-profile";
            var secure = new WebView2 { Width = 520, Height = 400, IsHitTestVisible = false };
            Canvas.SetLeft(secure, -4096);
            BackgroundBrowserHost.Children.Add(secure);
            try
            {
                var origin = new Uri("https://catalog.example/");
                var normalJar = browser.CookieManager;
                normalJar.AddOrUpdateCookie(normalJar.CreateCookie("normal", "fixture", origin.Host, "/"));
                if ((await normalJar.GetCookiesAsync(origin.AbsoluteUri)).Count == 0) throw new InvalidDataException();
                var isolated = await SiteVerificationDialog.InitializeBrowserAsync(secure, environment, false, token);
                if (!isolated.Profile.IsInPrivateModeEnabled || isolated.Settings.AreHostObjectsAllowed ||
                    isolated.Settings.IsWebMessageEnabled || isolated.Settings.AreDevToolsEnabled ||
                    isolated.Settings.IsGeneralAutofillEnabled || isolated.Settings.IsPasswordAutosaveEnabled ||
                    (await SiteVerificationDialog.ReadCookiesAsync(isolated, origin)).Header(origin).Length != 0)
                    throw new InvalidDataException();
                act = "verification-scope";
                var privateJar = isolated.CookieManager;
                var rootCookie = privateJar.CreateCookie("root", "fixture", origin.Host, "/");
                rootCookie.IsSecure = true;
                rootCookie.Expires = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
                privateJar.AddOrUpdateCookie(rootCookie);
                privateJar.AddOrUpdateCookie(privateJar.CreateCookie("detail", "fixture", origin.Host, "/detail"));
                var scope = (await SiteVerificationDialog.ReadCookiesAsync(isolated, new Uri(origin, "/detail/video"))).Snapshot();
                if (scope.Header != "root=fixture" || scope.Expires is not { } expiry ||
                    expiry <= DateTimeOffset.UtcNow || expiry > DateTimeOffset.UtcNow.AddMinutes(5) ||
                    (await normalJar.GetCookiesAsync(origin.AbsoluteUri)).Any(c => c.Name == "root"))
                    throw new InvalidDataException();
            }
            finally { try { secure.Close(); } finally { BackgroundBrowserHost.Children.Remove(secure); } }
            distinct = complete.Length;
        }
        catch (Exception ex) { Write(new { act, error = ex.GetType().Name, ex.HResult }); }
        finally
        {
            try
            {
                act = "verification-browser-exit";
                try { view.Close(); } finally { BackgroundBrowserHost.Children.Remove(view); }
                if (started && await exited.Task.WaitAsync(TimeSpan.FromSeconds(12)) != CoreWebView2BrowserProcessExitKind.Normal)
                    Write(new { act, error = "BrowserProcessExitedAbnormally" });
                else if (distinct == 2)
                    Write(new { completed = true, blocked = true, distinct, crossOriginRejected = true,
                        privateVerification = true, cookieScope = true, browserReleased = true });
            }
            catch (Exception ex) { Write(new { act, error = ex.GetType().Name, ex.HResult }); }
            finally
            {
                GC.KeepAlive(environment);
                if (!_closing) await ShutdownAsync();
            }
        }
    }
}
