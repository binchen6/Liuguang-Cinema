using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TV.Views;

namespace TV.Controls;

/// <summary>
/// Reusable card hover, artwork zoom, and press feedback helper for virtualized GridView/ListView items.
/// Caches resolved template child references per card instance to avoid repeated visual-tree scans
/// and eliminates duplicated card pointer-handler boilerplate across pages.
/// </summary>
public sealed class CardHoverTracker
{
    private sealed record CardParts(FrameworkElement? Overlay, FrameworkElement? Badge, FrameworkElement? Art);

    private readonly string _artName;
    private readonly bool _withPlayOverlay;
    private readonly ConditionalWeakTable<FrameworkElement, CardParts> _cache = new();

    public CardHoverTracker(string artName, bool withPlayOverlay = false)
    {
        _artName = artName;
        _withPlayOverlay = withPlayOverlay;
    }

    private CardParts Resolve(FrameworkElement card)
    {
        if (_cache.TryGetValue(card, out var cached))
            return cached;
        var overlay = _withPlayOverlay ? VisualTreeHelpers.FindDescendantByName(card, "PlayOverlay") : null;
        var badge = _withPlayOverlay ? VisualTreeHelpers.FindDescendantByName(card, "PlayBadge") : null;
        var art = VisualTreeHelpers.FindDescendantByName(card, _artName);
        var parts = new CardParts(overlay, badge, art);
        // Cache negative lookups once the template has produced children, and wire OnLeave at most once per card.
        if (art is not null || overlay is not null || VisualTreeHelper.GetChildrenCount(card) > 0)
        {
            _cache.AddOrUpdate(card, parts);
            PointerFeedback.OnLeave(card, () => MotionService.ReleaseCardHover(card, overlay, badge, art));
        }
        return parts;
    }

    public void Reset(FrameworkElement card)
    {
        var parts = Resolve(card);
        MotionService.ResetCard(card, parts.Overlay, parts.Badge, parts.Art);
    }

    public void SetHovered(object sender, bool hovered)
    {
        if (sender is not FrameworkElement element) return;
        var parts = Resolve(element);
        if (hovered) MotionService.SetCardHover(element, parts.Overlay, parts.Badge, parts.Art, true);
        else MotionService.ReleaseCardHover(element, parts.Overlay, parts.Badge, parts.Art);
    }

    public static void SetPressed(object sender, bool pressed)
    {
        if (sender is FrameworkElement element)
            MotionService.SetCardPressed(element, pressed);
    }
}
