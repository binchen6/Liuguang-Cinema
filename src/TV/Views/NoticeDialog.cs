using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TV.Controls;
using TV.Services;
using TV.Services.Persistence;

namespace TV.Views;

internal static class NoticeDialog
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    internal static ScrollViewer Contents(XamlRoot root,string title,string contents)
    {
        var body = new StackPanel { Spacing = 12, Padding = new Thickness(0,0,14,4) };
        foreach (var text in contents.ReplaceLineEndings("\n").Split("\n\n",StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (text.StartsWith("# ",StringComparison.Ordinal)) continue;
            var heading = text.StartsWith("## ",StringComparison.Ordinal);
            body.Children.Add(new TextBlock
            {
                Text = heading ? text[3..] : text, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap,
                Style = ThemeResources.TryGet<Style>(heading ? "SectionTitleText" : "BodyText"),
                Margin = new Thickness(0,heading ? 9 : 0,0,0)
            });
        }
        var scroller = new ScrollViewer
        {
            MaxHeight = Math.Clamp(root.Size.Height - 245,100,640),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body
        };
        AutomationProperties.SetName(scroller,title);
        return scroller;
    }

    // Count the foreground time of this dialog only. Declining never requires
    // waiting, including when the agreement has changed since the last choice.
    internal static async Task<ContentDialogResult> ReadAsync(Window owner,XamlRoot root,bool agreement)
    {
        var document = agreement ? LegalText.Agreement : LegalText.Disclaimer;
        var action = agreement ? "同意并继续" : "已阅读，继续";
        var body = Contents(root,document.Title,document.Contents);
        var dialog = new ContentDialog
        {
            Title = document.Title, Content = body, DefaultButton = ContentDialogButton.None,
            PrimaryButtonText = $"{action}（5 秒）", IsPrimaryButtonEnabled = false,
            SecondaryButtonText = agreement ? "不同意，离线使用" : "", IsSecondaryButtonEnabled = agreement
        };
        AutomationProperties.SetAutomationId(dialog,agreement ? "AgreementReading" : "DisclaimerReading");
        var timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(100);
        var clock = new Stopwatch();
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(owner);
        var opened = false;
        var closed = false;
        var remaining = 5;
        var pausedHint = false;
        bool Foreground() => !closed && opened && handle != 0 && GetForegroundWindow() == handle &&
            owner.AppWindow.IsVisible && owner.AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter
                { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };
        void Refresh(bool active)
        {
            if (closed || !opened) return;
            var running = active && Foreground();
            if (running) clock.Start();
            else clock.Stop();
            var next = Math.Max(0,5 - (int)clock.Elapsed.TotalSeconds);
            var paused = next > 0 && !running;
            if (remaining != next || pausedHint != paused)
            {
                remaining = next;
                pausedHint = paused;
                dialog.PrimaryButtonText = next == 0 ? action :
                    paused ? $"{action}（已暂停 · {next} 秒）" : $"{action}（{next} 秒）";
            }
            dialog.IsPrimaryButtonEnabled = next == 0 && clock.IsRunning;
        }
        void OnActivationChanged(object sender,WindowActivatedEventArgs args) =>
            Refresh(args.WindowActivationState != WindowActivationState.Deactivated);
        void OnWindowClosed(object sender,WindowEventArgs args)
        {
            closed = true;
            clock.Stop();
            timer.Stop();
            try { dialog.Hide(); }
            catch (Exception ex) { Diagnostics.Log("关闭阅读窗口 " + ex.GetType().Name); }
        }
        owner.Activated += OnActivationChanged;
        owner.Closed += OnWindowClosed;
        dialog.Opened += (_,_) =>
        {
            opened = true;
            if (!Foreground()) Diagnostics.Log($"阅读{document.Title}等待窗口激活");
            Refresh(true);
            timer.Start();
        };
        timer.Tick += (_,_) => Refresh(true);
        dialog.Closing += (_,args) =>
        {
            if (!closed && args.Result == ContentDialogResult.Primary &&
                (!Foreground() || !clock.IsRunning || clock.Elapsed < TimeSpan.FromSeconds(5))) args.Cancel = true;
        };
        try
        {
            var result = await DialogKit.ShowAsync(DialogKit.Configure(dialog,root,maxWidth:750));
            if (closed || !opened || result == ContentDialogResult.None) return ContentDialogResult.None;
            if (agreement && result == ContentDialogResult.Secondary)
            {
                Diagnostics.Log("用户选择不同意协议，保持离线");
                return result;
            }
            if (result != ContentDialogResult.Primary || clock.Elapsed < TimeSpan.FromSeconds(5)) return ContentDialogResult.None;
            Diagnostics.Log($"阅读{document.Title}已完成，耗时 {clock.ElapsedMilliseconds} ms");
            return result;
        }
        finally
        {
            timer.Stop();
            owner.Activated -= OnActivationChanged;
            owner.Closed -= OnWindowClosed;
        }
    }
}
