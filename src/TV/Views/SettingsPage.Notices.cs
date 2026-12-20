using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TV.Controls;
using TV.Services;
using TV.Services.Persistence;

namespace TV.Views;

public sealed partial class SettingsPage
{
    private bool _noticeOpen;

    private async void OnReadNotice(object sender, RoutedEventArgs args)
    {
        if (_noticeOpen || XamlRoot is not { } root || sender is not Button { Tag: string key, Content: string title } ||
            key is not ("Agreement" or "Disclaimer" or "License")) return;

        _noticeOpen = true;
        try
        {
            var contents = key switch
            {
                "Disclaimer" => LegalText.Disclaimer.Contents,
                "Agreement" => LegalText.Agreement.Contents,
                _ => LegalText.Resource("License") + "\n\n" + LegalText.Resource("ThirdParty")
            };
            var dialog = new ContentDialog
            {
                Title = title, Content = NoticeDialog.Contents(root,title,contents),
                CloseButtonText = "关闭", DefaultButton = ContentDialogButton.Close
            };
            await DialogKit.ShowAsync(DialogKit.Configure(dialog, root, ActualTheme, 750));
        }
        catch (Exception ex)
        {
            Diagnostics.Log("读取授权说明失败 " + ex.GetType().Name);
            if (IsLoaded) ViewModel.StatusMessage = "无法打开" + title;
        }
        finally { _noticeOpen = false; }
    }

    private async void OnOpenFontLicense(object sender, RoutedEventArgs args)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", "MiSans-license.pdf");
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            if (await Windows.System.Launcher.LaunchFileAsync(file)) return;
        }
        catch (Exception ex) { Diagnostics.Log("字体授权文件打开失败 " + ex.GetType().Name); }
        if (IsLoaded) ViewModel.StatusMessage = "请用 PDF 阅读器打开安装目录下的 Assets\\Fonts\\MiSans-license.pdf";
    }
}
