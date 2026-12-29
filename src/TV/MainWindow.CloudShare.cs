using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TV.Controls;
using TV.Models;
using TV.Services;
using TV.Services.Cloud;

namespace TV;

public sealed partial class MainWindow
{
    internal static async Task<int> RequestCloudShareAsync(DispatcherQueue? dispatcher, CloudSharePrompt prompt, CancellationToken token)
    {
        if (dispatcher is null) return -1;
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = token.Register(() => completion.TrySetCanceled(token));
        if (!dispatcher.TryEnqueue(async () =>
        {
            try
            {
                if (token.IsCancellationRequested || App.Window is null || DialogKit.HasActiveDialog)
                    completion.TrySetResult(-1);
                else
                    completion.TrySetResult(await App.PlaybackWindow.ShowCloudShareAsync(prompt, token));
            }
            catch (Exception ex)
            {
                Diagnostics.Log($"网盘操作窗口不可用 ({ex.GetType().Name})");
                completion.TrySetResult(-1);
            }
        })) return -1;
        return await completion.Task.ConfigureAwait(false);
    }

    private async Task<int> ShowCloudShareAsync(CloudSharePrompt prompt, CancellationToken token)
    {
        if (_closing || ContentFrame.XamlRoot is not { } root || token.IsCancellationRequested) return -1;
        var provider = CloudAccountInfo.DisplayName(prompt.Provider);
        ContentDialog dialog;
        var selected = prompt.Transfer ? 0 : -1;
        CheckBox? rememberAutoCheck = null;
        if (prompt.Transfer)
        {
            var message = $"{prompt.Labels.Single()}\n\n将保存到当前{provider}账号的“流光影院”文件夹。文件夹不存在时会创建。副本占用网盘空间，播放结束后仍会保留。";
            if (prompt.PreviousUncertain)
                message += "\n\n上次提交的结果未确认，请先在网盘中查看。再次提交可能产生重复文件。";
            if (!prompt.PreviousUncertain)
            {
                var body = new StackPanel { Spacing = 12 };
                body.Children.Add(new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 22
                });
                rememberAutoCheck = new CheckBox
                {
                    Content = "以后自动允许转存并轻提示（不再每次弹窗，可在设置 → 网盘中关闭）",
                    IsChecked = false
                };
                body.Children.Add(rememberAutoCheck);
                dialog = DialogKit.Configure(new ContentDialog
                {
                    Title = "转存后继续",
                    Content = body,
                    PrimaryButtonText = "确认转存",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                }, root, ShellRoot.ActualTheme, maxWidth: 480, destructivePrimary: true);
            }
            else
            {
                dialog = DialogKit.CreateConfirm(root, "转存后继续", message,
                    "已核对，重新转存", theme: ShellRoot.ActualTheme);
            }
        }
        else
        {
            var visible = Enumerable.Range(0, prompt.Labels.Count).ToArray();
            var list = new ListView
            {
                ItemsSource = prompt.Labels,
                SelectionMode = ListViewSelectionMode.Single,
                SelectedIndex = -1,
                MaxHeight = Math.Clamp(root.Size.Height - 365, 112, 350)
            };
            AutomationProperties.SetName(list, "分享中的媒体文件");
            var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxLines = 4, TextTrimming = TextTrimming.CharacterEllipsis };
            var filter = new TextBox { PlaceholderText = "查找文件名或目录", MaxLength = 128 };
            AutomationProperties.SetName(filter, "查找分享文件");
            var panel = new StackPanel { Spacing = 8 };
            if (visible.Length > 12) panel.Children.Add(filter);
            panel.Children.Add(list);
            panel.Children.Add(summary);
            dialog = DialogKit.CreatePrompt(root, "选择分享文件", panel, $"{provider} · 共 {prompt.Labels.Count} 个文件",
                "使用所选文件", theme: ShellRoot.ActualTheme, primaryEnabled: false);
            void Refresh()
            {
                selected = (uint)list.SelectedIndex < (uint)visible.Length ? visible[list.SelectedIndex] : -1;
                dialog.IsPrimaryButtonEnabled = selected >= 0;
                summary.Text = selected >= 0 ? prompt.Labels[selected] : visible.Length == 0 ? "没有匹配的文件" : "请选择要播放的文件";
                ToolTipService.SetToolTip(summary, summary.Text);
            }
            list.SelectionChanged += (_, _) => Refresh();
            filter.TextChanged += (_, _) =>
            {
                var text = filter.Text.Trim();
                list.SelectedIndex = -1;
                visible = Enumerable.Range(0, prompt.Labels.Count)
                    .Where(i => prompt.Labels[i].Contains(text, StringComparison.CurrentCultureIgnoreCase)).ToArray();
                list.ItemsSource = visible.Select(i => prompt.Labels[i]).ToArray();
                Refresh();
            };
            Refresh();
        }
        dialog.DefaultButton = ContentDialogButton.Close;
        if (token.IsCancellationRequested || await DialogKit.ShowAsync(dialog, token) != ContentDialogResult.Primary ||
            token.IsCancellationRequested || _closing) return -1;
        if (prompt.Transfer && rememberAutoCheck?.IsChecked == true)
        {
            await App.Services.Database.SetSettingAsync(CloudShareActions.AutoTransferSettingKey, "true", token);
            if (App.Window.ViewModel.TryGetSettings() is { } settings) settings.CloudAutoTransfer = true;
        }
        return selected;
    }
}
