using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using TV.Services;
using TV.Views;
using Windows.UI;

namespace TV.Controls;

public sealed partial class LiquidBackdrop : UserControl
{
    private static readonly Dictionary<(bool Light, bool Summer, bool HighContrast), WriteableBitmap> StaticGlowCache = new();
    private readonly PointerEventHandler _moved;
    private readonly PointerEventHandler _exited;
    private FrameworkElement? _host;
    private SpriteVisual? _pool;
    private CompositionRadialGradientBrush? _incident;
    private Vector2 _last;
    private bool _tracking;
    private bool _unavailable;

    public LiquidBackdrop()
    {
        _moved = OnPointerMove;
        _exited = OnPointerLeave;
        InitializeComponent();
        ActualThemeChanged += (_, _) => { UpdateStaticGlow(); RefreshLighting(); };
        IncidentLayer.SizeChanged += (_, _) => SizeLight();
        Unloaded += OnUnloaded;
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => RefreshLighting());
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_host is not null || VisualTreeHelper.GetParent(this) is not FrameworkElement host) return;
        _host = host;
        host.AddHandler(PointerMovedEvent, _moved, true);
        host.AddHandler(PointerEnteredEvent, _moved, true);
        host.AddHandler(PointerExitedEvent, _exited, true);
        MotionService.Changed += OnMotion;
        UpdateStaticGlow();
        RefreshLighting();
    }

    private void UpdateStaticGlow()
    {
        try
        {
            var key = (ActualTheme == ElementTheme.Light, ThemeResources.IsSummer, ThemeResources.IsHighContrast);
            if (!StaticGlowCache.TryGetValue(key, out var bitmap))
            {
                bitmap = BakeStaticGlow(key.Item1);
                StaticGlowCache[key] = bitmap;
            }
            if (StaticGlowImage.Source != bitmap) StaticGlowImage.Source = bitmap;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            StaticGlowImage.Source = null;
            Diagnostics.Log($"静态背景柔光烘焙跳过，回退主题画布: {ex.Message}");
        }
    }

    private const int GlowMapSize = 256;

    private WriteableBitmap BakeStaticGlow(bool light)
    {
        const int size = GlowMapSize;
        var pixels = new float[size * size * 4]; // premultiplied linear accumulation in sRGB space
        var srgbByte = new byte[size * size * 4];

        void BlendLayer(Func<float, float, Color> sampler)
        {
            for (var y = 0; y < size; y++)
            {
                var v = (y + 0.5f) / size;
                for (var x = 0; x < size; x++)
                {
                    var u = (x + 0.5f) / size;
                    var c = sampler(u, v);
                    if (c.A == 0) continue;
                    var sa = c.A / 255f;
                    var inv = 1f - sa;
                    var i = (y * size + x) * 4;
                    pixels[i] = c.R / 255f * sa + pixels[i] * inv;
                    pixels[i + 1] = c.G / 255f * sa + pixels[i + 1] * inv;
                    pixels[i + 2] = c.B / 255f * sa + pixels[i + 2] * inv;
                    pixels[i + 3] = sa + pixels[i + 3] * inv;
                }
            }
        }

        BlendLayer((u, v) => SampleLinear(
            new Vector2(0f, 0f), new Vector2(0.88f, 1f),
            [(0f, ResolveColor("SolarCanvasKeyColor")), (0.42f, ResolveColor("SolarCanvasMidColor")), (0.86f, Color.FromArgb(0, 0, 0, 0))],
            u, v));
        foreach (var key in new[] { "BackdropGlowPrimaryBrush", "BackdropGlowSecondaryBrush", "BackdropGlowAccentBrush" })
        {
            var brush = ThemeResources.ResolveThemeBrush(this, key);
            if (brush is RadialGradientBrush radial)
            {
                BlendLayer((u, v) => SampleRadial(radial, u, v));
            }
            else if (brush is SolidColorBrush solid && solid.Color.A > 0)
            {
                BlendLayer((_, _) => solid.Color);
            }
        }

        // Write premultiplied BGRA directly (WriteableBitmap pixel contract).
        WritePremultipliedBgra(pixels, srgbByte);

        var bitmap = new WriteableBitmap(size, size);
        using (var stream = bitmap.PixelBuffer.AsStream())
            stream.Write(srgbByte, 0, srgbByte.Length);
        bitmap.Invalidate();
        return bitmap;
    }

    internal static void WritePremultipliedBgra(float[] pixels, byte[] srgbByte)
    {
        // Input is R,G,B,A floats; WriteableBitmap expects premultiplied B,G,R,A bytes.
        for (var i = 0; i < pixels.Length; i += 4)
        {
            srgbByte[i] = (byte)Math.Clamp(MathF.Round(pixels[i + 2] * 255f), 0f, 255f);
            srgbByte[i + 1] = (byte)Math.Clamp(MathF.Round(pixels[i + 1] * 255f), 0f, 255f);
            srgbByte[i + 2] = (byte)Math.Clamp(MathF.Round(pixels[i] * 255f), 0f, 255f);
            srgbByte[i + 3] = (byte)Math.Clamp(MathF.Round(Math.Clamp(pixels[i + 3], 0f, 1f) * 255f), 0f, 255f);
        }
    }

    private Color ResolveColor(string key)
    {
        var themeKey = ThemeResources.IsHighContrast
            ? "HighContrast"
            : ActualTheme == ElementTheme.Light ? "Light" : "Default";
        foreach (var dict in Application.Current.Resources.MergedDictionaries.Reverse())
        {
            if (dict.ThemeDictionaries.TryGetValue(themeKey, out var themed) &&
                themed is ResourceDictionary rd && rd.TryGetValue(key, out var raw))
            {
                if (raw is Color color) return color;
                if (raw is SolidColorBrush scb) return scb.Color;
            }
        }
        return Application.Current.Resources.TryGetValue(key, out var fallback) && fallback is Color c
            ? c
            : Color.FromArgb(0, 0, 0, 0);
    }

    private static Color SampleLinear(Vector2 start, Vector2 end, (float Offset, Color Color)[] stops, float u, float v)
    {
        var d = end - start;
        var denom = Vector2.Dot(d, d);
        var t = denom <= 1e-6f ? 0f : Math.Clamp(Vector2.Dot(new Vector2(u, v) - start, d) / denom, 0f, 1f);
        for (var i = 0; i < stops.Length - 1; i++)
        {
            var (o0, c0) = stops[i];
            var (o1, c1) = stops[i + 1];
            if (t > o1) continue;
            var span = MathF.Max(1e-5f, o1 - o0);
            var k = Math.Clamp((t - o0) / span, 0f, 1f);
            return Color.FromArgb(
                (byte)Math.Clamp((int)MathF.Round(c0.A + (c1.A - c0.A) * k), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(c0.R + (c1.R - c0.R) * k), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(c0.G + (c1.G - c0.G) * k), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(c0.B + (c1.B - c0.B) * k), 0, 255));
        }
        return stops[^1].Color;
    }

    private static Color SampleRadial(RadialGradientBrush brush, float u, float v)
    {
        var stops = brush.GradientStops
            .OrderBy(s => s.Offset)
            .Select(s => (Offset: (float)s.Offset, s.Color))
            .ToArray();
        if (stops.Length == 0) return Color.FromArgb(0, 0, 0, 0);
        var rx = Math.Max(0.001f, (float)brush.RadiusX);
        var ry = Math.Max(0.001f, (float)brush.RadiusY);
        var o = brush.GradientOrigin;
        var c = brush.Center;
        var ox = (float)o.X;
        var oy = (float)o.Y;
        // Solve ray from gradient origin through P in ellipse-normalized space to find 0..1 parameter.
        var qx = (u - ox) / rx;
        var qy = (v - oy) / ry;
        var ex = ((float)c.X - ox) / rx;
        var ey = ((float)c.Y - oy) / ry;
        var q2 = qx * qx + qy * qy;
        float t;
        if (q2 < 1e-8f) t = 0f;
        else
        {
            var a = q2;
            var b = -2f * (qx * ex + qy * ey);
            var cc = ex * ex + ey * ey - 1f;
            var disc = Math.Max(0f, b * b - 4f * a * cc);
            var tHit = (-b + MathF.Sqrt(disc)) / (2f * a);
            t = tHit > 1e-6f ? 1f / tHit : 1f;
        }
        t = Math.Clamp(t, 0f, 1f);
        for (var i = 0; i < stops.Length - 1; i++)
        {
            var (o0, c0) = stops[i];
            var (o1, c1) = stops[i + 1];
            if (t > o1) continue;
            var span = MathF.Max(1e-5f, o1 - o0);
            var k = Math.Clamp((t - o0) / span, 0f, 1f);
            return Color.FromArgb(
                (byte)Math.Clamp((int)MathF.Round(c0.A + (c1.A - c0.A) * k), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(c0.R + (c1.R - c0.R) * k), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(c0.G + (c1.G - c0.G) * k), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(c0.B + (c1.B - c0.B) * k), 0, 255));
        }
        return stops[^1].Color;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_host is not { } host) return;
        host.RemoveHandler(PointerMovedEvent, _moved);
        host.RemoveHandler(PointerEnteredEvent, _moved);
        host.RemoveHandler(PointerExitedEvent, _exited);
        MotionService.Changed -= OnMotion;
        _host = null;
        ReleaseLayer();
    }

    private void OnMotion(object? sender, EventArgs args) => RefreshLighting();

    private void ReleaseLayer()
    {
        if (_pool != null) ElementCompositionPreview.SetElementChildVisual(IncidentLayer, null);
        _pool?.Dispose();
        _incident?.Dispose();
        _pool = null;
        _incident = null;
        _tracking = false;
    }

    private void RefreshLighting()
    {
        if (_host is null) return;
        var contrast = ThemeResources.IsHighContrast;
        AmbientLayer.Visibility = contrast ? Visibility.Collapsed : Visibility.Visible;
        if (_unavailable || contrast || Visibility != Visibility.Visible || !MotionService.CanAnimate)
        {
            ReleaseLayer();
            return;
        }
        try
        {
            var compositor = ElementCompositionPreview.GetElementVisual(IncidentLayer).Compositor;
            if (_pool == null)
            {
                var brush = _incident = compositor.CreateRadialGradientBrush();
                brush.MappingMode = CompositionMappingMode.Absolute;
                SizeLight();
                _pool = compositor.CreateSpriteVisual();
                _pool.Opacity = 0f;
                _pool.RelativeSizeAdjustment = Vector2.One;
                _pool.Brush = brush;
                ElementCompositionPreview.SetElementChildVisual(IncidentLayer, _pool);
            }

            var light = ActualTheme == ElementTheme.Light;
            var summer = ThemeResources.IsSummer;
            var core = light
                ? (summer ? Color.FromArgb(118, 255, 255, 255) : Color.FromArgb(128, 255, 250, 232))
                : (summer ? Color.FromArgb(36, 139, 190, 255) : Color.FromArgb(32, 165, 200, 255));
            var scatter = light
                ? (summer ? Color.FromArgb(26, 123, 206, 255) : Color.FromArgb(27, 255, 224, 177))
                : (summer ? Color.FromArgb(17, 62, 206, 197) : Color.FromArgb(12, 117, 154, 225));
            var stops = _incident!.ColorStops;
            stops.Clear();
            stops.Add(compositor.CreateColorGradientStop(0f, core));
            stops.Add(compositor.CreateColorGradientStop(.46f, scatter));
            stops.Add(compositor.CreateColorGradientStop(1f, Color.FromArgb(0, scatter.R, scatter.G, scatter.B)));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or NotSupportedException)
        {
            _unavailable = true;
            ReleaseLayer();
            Diagnostics.Log($"环境光回退到静态背景 {ex.HResult:X8}");
        }
    }

    private void SizeLight()
    {
        if (_incident is not { } brush) return;
        var size = Math.Min(IncidentLayer.ActualWidth, IncidentLayer.ActualHeight);
        var radius = Math.Clamp((float)size * .52f, 180f, 620f);
        brush.EllipseRadius = new Vector2(radius * 1.12f, radius);
    }

    // Both the event and the composition brush use local DIPs, even across monitors.
    // Track the final sample exactly. Only intensity is eased, never the pointer position.
    private void OnPointerMove(object sender, PointerRoutedEventArgs e)
    {
        if (_incident is null || IncidentLayer.ActualWidth <= 1 || IncidentLayer.ActualHeight <= 1) return;
        var point = e.GetCurrentPoint(IncidentLayer);
        if (point.PointerDeviceType == PointerDeviceType.Touch) return;
        TrackPoint(point.Position);
    }

    private void TrackPoint(Windows.Foundation.Point pos)
    {
        if (_incident == null) return;
        if (!double.IsFinite(pos.X) || !double.IsFinite(pos.Y) || pos.X < 0 || pos.Y < 0 ||
            pos.X >= IncidentLayer.ActualWidth || pos.Y >= IncidentLayer.ActualHeight)
        {
            SetTracking(false);
            return;
        }
        var center = new Vector2((float)pos.X, (float)pos.Y);
        if (_tracking && center == _last) return;
        _incident.EllipseCenter = _last = center;
        SetTracking(true);
    }

    private void OnPointerLeave(object sender, PointerRoutedEventArgs e)
    {
        if (!_tracking || e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
        var point = e.GetCurrentPoint(IncidentLayer).Position;
        if (!ReferenceEquals(e.OriginalSource, _host) && point.X >= 0 && point.Y >= 0 &&
            point.X < IncidentLayer.ActualWidth && point.Y < IncidentLayer.ActualHeight) return;
        SetTracking(false);
    }

    internal void SuspendPointer() => SetTracking(false);

    private void SetTracking(bool tracking)
    {
        if (_pool is null || _tracking == tracking) return;
        _tracking = tracking;
        using var opacity = _pool.Compositor.CreateScalarKeyFrameAnimation();
        opacity.Duration = TimeSpan.FromMilliseconds(tracking ? 130 : 220);
        opacity.InsertKeyFrame(1, tracking ? 1 : 0);
        _pool.StartAnimation(nameof(Visual.Opacity), opacity);
    }
}
