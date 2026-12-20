using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TV.Models;
using TV.Views;

namespace TV.Controls;

/// <summary>One overlay for one vertical list. A template scroll viewer is never shared between tabs.</summary>
public sealed partial class FeedTopButton : Button
{
    private FrameworkElement? _target;
    private ScrollViewer? _scroll;
    private long? _visibilityToken;
    private bool _visible;

    public static readonly DependencyProperty TargetProperty = DependencyProperty.Register(
        nameof(Target), typeof(FrameworkElement), typeof(FeedTopButton), new PropertyMetadata(null, OnTargetChanged));

    public FrameworkElement? Target
    {
        get => (FrameworkElement?)GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    private static void OnTargetChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var button = (FeedTopButton)sender;
        button.Detach();
        button._target = args.NewValue as FrameworkElement;
        if (button.IsLoaded) button.Attach();
    }

    public FeedTopButton()
    {
        Style = (Style)Application.Current.Resources["GlassFabButtonStyle"];
        Content = new LineIcon { PathData = (string)Application.Current.Resources["IconArrowUp"], IconSize = 18 };
        Visibility = Visibility.Collapsed;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Bottom;
        Margin = new Thickness(0, 0, 20, 18);
        Canvas.SetZIndex(this, 30);
        AutomationProperties.SetName(this, "回到顶部");
        ToolTipService.SetToolTip(this, "回到顶部");
        MotionService.AttachTactile(this, 1.06f, .93f, -2f);
        Click += (_, _) => _scroll?.ChangeView(null, 0, null, disableAnimation: !MotionService.CanAnimate);
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
    }

    private void Attach()
    {
        if (_target is null || _visibilityToken.HasValue) return;
        _target.Loaded += OnTargetLoaded;
        _target.SizeChanged += OnTargetSize;
        _visibilityToken = _target.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => EnsureScroll());
        EnsureScroll();
    }

    private void Detach()
    {
        if (_target is not null && _visibilityToken is { } token)
        {
            _target.UnregisterPropertyChangedCallback(VisibilityProperty, token);
            _target.Loaded -= OnTargetLoaded;
            _target.SizeChanged -= OnTargetSize;
        }
        _visibilityToken = null;
        if (_scroll is not null) _scroll.ViewChanged -= OnScroll;
        _scroll = null;
        _visible = false;
        Visibility = Visibility.Collapsed;
    }

    private void OnTargetLoaded(object sender, RoutedEventArgs args) => EnsureScroll();
    private void OnTargetSize(object sender, SizeChangedEventArgs args) => EnsureScroll();
    private void OnScroll(object? sender, ScrollViewerViewChangedEventArgs args) => UpdateVisibility();

    private void EnsureScroll()
    {
        var scroll = _target as ScrollViewer ?? VisualTreeHelpers.FindDescendant<ScrollViewer>(_target);
        if (!ReferenceEquals(_scroll, scroll))
        {
            if (_scroll is not null) _scroll.ViewChanged -= OnScroll;
            _scroll = scroll;
            if (_scroll is not null) _scroll.ViewChanged += OnScroll;
        }
        UpdateVisibility();
    }

    private void UpdateVisibility()
    {
        var show = _target?.Visibility == Visibility.Visible && _scroll is { } scroll &&
            PageWindow.ShowTop(scroll.ViewportHeight, scroll.ExtentHeight, scroll.VerticalOffset);
        if (_visible == show) return;
        _visible = show;
        MotionService.SetFloatingVisible(this, show, offsetY: 16, hiddenScale: .84f);
    }
}
