using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TV.Models;
using TV.Services.Cloud;

namespace TV.Controls;

public sealed partial class CloudLoginPanel : UserControl
{
    public CloudLoginPanel() => InitializeComponent();
    public event EventHandler? CloseRequested;
    internal bool TryBind(CloudLoginCoordinator coordinator, CloudProviderKind provider, EventHandler<CloudProviderKind> succeeded)
    {
        if (!coordinator.TryAcquire(this, provider, succeeded)) return false;
        DataContext = coordinator;
        return true;
    }
    internal bool IsCurrent => DataContext is CloudLoginCoordinator coordinator && coordinator.Owns(this);
    internal void Start()
    {
        if (DataContext is CloudLoginCoordinator coordinator) _ = coordinator.StartAsync(this);
    }
    internal void Release()
    {
        if (DataContext is not CloudLoginCoordinator coordinator) return;
        DataContext = null;
        coordinator.Release(this);
    }
    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
    private void OnRefreshClick(object sender, RoutedEventArgs e) => Start();
}
