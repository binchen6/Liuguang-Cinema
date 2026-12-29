using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;
using TV.Controls;
using TV.Models;
using TV.ViewModels;

namespace TV.Views;

public sealed partial class CloudDrivePage : Page
{
    private ContentDialog? _loginDialog;
    private CloudDriveViewModel? _observed;
    private readonly NavigationRailController _accountNav;
    private int _lastAccountIndex = -1;
    private double _pendingOffsetX;
    private bool _hasPendingTransition;

    public CloudDrivePage()
    {
        InitializeComponent();
        _accountNav = NavigationMotion.AttachVerticalList(AccountStrip, AccountTrackHost, AccountGlideBar);
    }
    private CloudDriveViewModel ViewModel => (CloudDriveViewModel)DataContext;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_observed is not null) _observed.PropertyChanged -= OnViewModelPropertyChanged;
        _observed = ViewModel;
        _observed.PropertyChanged += OnViewModelPropertyChanged;
        var vm = _observed;
        try { await vm.InitializeAsync(); }
        catch (Exception ex) { if (IsLoaded && ReferenceEquals(vm, _observed)) vm.StatusMessage = ex.Message; }
        if (IsLoaded && ReferenceEquals(_observed, vm))
        {
            _lastAccountIndex = DestinationIndex(vm);
            _accountNav.Sync(animate: false);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnViewModelPropertyChanged;
            _observed.Suspend();
            _observed = null;
        }
        if (_loginDialog is not null)
        {
            (_loginDialog.Content as CloudLoginPanel)?.Release();
            _loginDialog.Hide();
            _loginDialog = null;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CloudDriveViewModel.Destination) && _observed is { } vm)
        {
            _loginDialog?.Hide();
            var next = DestinationIndex(vm);
            _hasPendingTransition = false;
            if (_lastAccountIndex >= 0 && next >= 0 && next != _lastAccountIndex)
            {
                var offset = next > _lastAccountIndex ? 10 : -10;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!IsLoaded || _lastAccountIndex != next) return;
                    MotionService.SlideAcross(DriveHost, offset);
                });
            }
            _lastAccountIndex = next;
            _accountNav.Sync(animate: true, bringIntoView: true);
        }
        else if (e.PropertyName == nameof(CloudDriveViewModel.IsLoading) && _observed is { IsLoading: false } && _hasPendingTransition)
        {
            _hasPendingTransition = false;
            MotionService.SlideAcross(EntriesHost, _pendingOffsetX);
        }
    }

    private void OnGoUpVisualClick(object sender, RoutedEventArgs e)
    {
        _pendingOffsetX = -18;
        _hasPendingTransition = true;
    }

    private void OnBreadcrumbVisualClick(object sender, RoutedEventArgs e)
    {
        _pendingOffsetX = -14;
        _hasPendingTransition = true;
    }

    private void OnEntryClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CloudDriveItem { IsFolder: true })
        {
            _pendingOffsetX = 18;
            _hasPendingTransition = true;
        }
        ViewModel.OpenEntryCommand.Execute(e.ClickedItem as CloudDriveItem);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML event handler requires instance binding")]
    private void OnAccountContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs e)
    {
        if (!e.InRecycleQueue && e.Item is CloudDestination account)
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(e.ItemContainer, account.Title);
    }

    private void OnSearchKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || sender is TV.Controls.SearchTextBox { IsComposing: true }) return;
        ViewModel.SearchCommand.Execute(null);
        e.Handled = true;
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        CloudRoot.Padding = DesktopSpacing.Body(width, e.NewSize.Height);
        CloudRoot.ColumnSpacing = width < 900 ? 12 : 20;
        AccountColumn.Width = new GridLength(Math.Clamp(width * .184, 164, 288));
        SearchBox.Width = Math.Clamp(width * .2, 146, 320);
    }

    private static int DestinationIndex(CloudDriveViewModel vm)
    {
        for (var i = 0; i < vm.Destinations.Count; i++)
            if (ReferenceEquals(vm.Destinations[i], vm.Destination)) return i;
        return -1;
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        try { await ViewModel.RefreshCurrentAsync(); }
        catch (Exception ex) { if (_observed is { } vm) vm.StatusMessage = ex.Message; }
    }

    private void OnCloudLoginClick(object sender, RoutedEventArgs e) => _ = ShowCloudLoginAsync();

    private async Task ShowCloudLoginAsync()
    {
        if (_loginDialog is not null || ViewModel.RequiredLoginProvider is not { } provider || XamlRoot is null) return;
        var vm = ViewModel;
        var panel = new CloudLoginPanel();
        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = $"{CloudAccountInfo.DisplayName(provider)}登录",
            Content = panel,
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Close
        }, XamlRoot, ActualTheme, maxWidth: 420);
        if (!panel.TryBind(App.Services.CloudLogin, provider, OnCloudLoginSucceeded))
        {
            vm.StatusMessage = "请先完成或关闭已打开的网盘登录窗口。";
            return;
        }
        _loginDialog = dialog;
        panel.CloseRequested += (_, _) => dialog.Hide();
        dialog.Opened += (_, _) =>
        {
            if (IsLoaded && ReferenceEquals(dialog, _loginDialog) && ReferenceEquals(vm, _observed) &&
                vm.Destination?.Provider == provider && vm.RequiredLoginProvider == provider && panel.IsCurrent)
                panel.Start();
            else dialog.Hide();
        };
        dialog.Closing += (_, _) => panel.Release();
        try { await DialogKit.ShowAsync(dialog); }
        catch (Exception)
        {
            if (IsLoaded && ReferenceEquals(vm, _observed)) vm.StatusMessage = "登录面板无法打开，请重试。";
        }
        finally
        {
            panel.Release();
            if (ReferenceEquals(_loginDialog, dialog)) _loginDialog = null;
        }
    }

    private async void OnCloudLoginSucceeded(object? sender, CloudProviderKind provider)
    {
        // Saving the account can clear the old listing and its prompt before the QR poll returns.
        if (!IsLoaded || _loginDialog is not { Content: CloudLoginPanel { IsCurrent: true } panel } dialog ||
            !ReferenceEquals(sender, panel) || _observed is not { } vm || vm.Destination?.Provider != provider) return;
        dialog.Hide();
        vm.RequiredLoginProvider = null;
        try { await vm.RefreshAccountsAsync(); }
        catch (Exception)
        {
            if (IsLoaded && ReferenceEquals(vm, _observed)) vm.StatusMessage = "网盘账号刷新失败，请重试。";
        }
    }
}
