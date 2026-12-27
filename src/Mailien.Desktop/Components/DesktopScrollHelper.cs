using System;
using AwAUI.Css.Values;
using AwAUI.Platform;
using AwAUI.UI;

namespace Mailien.Desktop.Components;

static class DesktopScrollHelper
{
    public const double WheelMultiplier = 1.8;
    public const double TouchpadMultiplier = 1.6;
    public const double PageStepRatio = 0.875;
    public const double MinPageStep = 40.0;

    public static void ConfigurePipeline(UIRoot? root)
    {
        if (root?.Pipeline is not RenderPipeline pipeline)
            return;

        pipeline.WheelAnimation = ScrollAnimation.Instant;

        bool isSoftware =
            (root.Host?.BackendName?.Contains("Software", StringComparison.OrdinalIgnoreCase) ?? false)
            || string.Equals(Environment.GetEnvironmentVariable("AWAUI_RENDERER"), "software", StringComparison.OrdinalIgnoreCase);
        if (isSoftware)
        {
            pipeline.SmoothScrolling = false;
            pipeline.InterpolatePreciseWheel = false;
        }
    }

    public static bool IsVerticallyScrollable(Element el) =>
        el.ComputedStyle?.OverflowY is CssOverflow.Auto or CssOverflow.Scroll;

    public static bool IsHorizontallyScrollable(Element el) =>
        el.ComputedStyle?.OverflowX is CssOverflow.Auto or CssOverflow.Scroll;

    public static void HandleWheel(WheelEvent e)
    {
        if (e.DefaultPrevented)
            return;
        if ((e.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0)
            return;

        double dx = e.DeltaX;
        double dy = e.DeltaY;
        if (Math.Abs(dx) < 0.001 && Math.Abs(dy) < 0.001)
            return;

        var root = e.Target?.Root;
        bool hasOverflowOnRequestedAxis = false;
        var cur = e.Target;

        while (cur is not null)
        {
            if (IsUnlocked(root, cur))
            {
                bool hasY = IsVerticallyScrollable(cur);
                bool hasX = IsHorizontallyScrollable(cur);
                if (hasY || hasX)
                {
                    var sc = cur.ScrollController;
                    double stepX;
                    double stepY;
                    if (e.DeltaMode == WheelDeltaMode.Page)
                    {
                        stepX = dx * Math.Max(MinPageStep, sc.ViewportSize.Width * PageStepRatio);
                        stepY = dy * Math.Max(MinPageStep, sc.ViewportSize.Height * PageStepRatio);
                    }
                    else
                    {
                        double scale = e.IsPrecise ? TouchpadMultiplier : WheelMultiplier;
                        stepX = dx * scale;
                        stepY = dy * scale;
                    }

                    bool overflowY = hasY && Math.Abs(stepY) >= 0.001 && sc.MaxOffset.Y > 0.5;
                    bool overflowX = hasX && Math.Abs(stepX) >= 0.001 && sc.MaxOffset.X > 0.5;
                    if (overflowY || overflowX)
                        hasOverflowOnRequestedAxis = true;

                    bool canMoveY = overflowY
                        && ((stepY > 0 && sc.OffsetY < sc.MaxOffset.Y - 0.5)
                            || (stepY < 0 && sc.OffsetY > 0.5));
                    bool canMoveX = overflowX
                        && ((stepX > 0 && sc.OffsetX < sc.MaxOffset.X - 0.5)
                            || (stepX < 0 && sc.OffsetX > 0.5));

                    if (canMoveX || canMoveY)
                    {
                        double nextX = canMoveX ? Math.Clamp(sc.OffsetX + stepX, 0.0, sc.MaxOffset.X) : sc.OffsetX;
                        double nextY = canMoveY ? Math.Clamp(sc.OffsetY + stepY, 0.0, sc.MaxOffset.Y) : sc.OffsetY;
                        sc.JumpTo(nextX, nextY);
                        e.PreventDefault();
                        e.StopPropagation();
                        return;
                    }
                }
            }

            cur = cur.Parent;
        }

        if (hasOverflowOnRequestedAxis)
            e.PreventDefault();
    }

    public static bool TryHandlePageKey(UIRoot? root, KeyEvent e, Element? lastPointerTarget)
    {
        if (root is null || e.DefaultPrevented)
            return false;
        if ((e.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta | KeyModifiers.Shift)) != 0)
            return false;

        bool isPageUp = string.Equals(e.Key, "PageUp", StringComparison.Ordinal) || e.PhysicalKey == PhysicalKey.PageUp;
        bool isPageDown = string.Equals(e.Key, "PageDown", StringComparison.Ordinal) || e.PhysicalKey == PhysicalKey.PageDown;
        if (!isPageUp && !isPageDown)
            return false;

        var input = e.Target as InputElement ?? root.FocusManager.FocusedElement as InputElement;
        if (input is not null)
        {
            if (!input.IsMultiline)
                return false;

            if (IsUnlocked(root, input) && IsVerticallyScrollable(input) && input.ScrollController.MaxOffset.Y > 0.5)
            {
                JumpByPage(input.ScrollController, isPageUp);
                e.PreventDefault();
                e.StopPropagation();
                return true;
            }

            return false;
        }

        var scroller = FindBestVerticalScroller(root, e.Target, lastPointerTarget);
        if (scroller is null)
            return false;

        JumpByPage(scroller, isPageUp);
        e.PreventDefault();
        e.StopPropagation();
        return true;
    }

    static void JumpByPage(ScrollController sc, bool isPageUp)
    {
        double page = Math.Max(MinPageStep, sc.ViewportSize.Height * PageStepRatio);
        double delta = isPageUp ? -page : page;
        double nextY = Math.Clamp(sc.OffsetY + delta, 0.0, sc.MaxOffset.Y);
        sc.JumpTo(sc.OffsetX, nextY);
    }

    static bool IsUnlocked(UIRoot? root, Element el)
    {
        if (!el.IsAttached)
            return false;
        if (root is null)
            return true;
        if (root.IsPointerBlocked(el))
            return false;
        return !root.IsScrollLockActive || root.Overlay is not { Layers.Count: > 0 } overlay || overlay.LayerOf(el) is not null;
    }

    static ScrollController? FindBestVerticalScroller(UIRoot root, Element? eventTarget, Element? lastPointerTarget) =>
        FindVerticalScrollerAncestor(root, root.Input.HoveredElement)
        ?? FindVerticalScrollerAncestor(root, root.FocusManager.FocusedElement)
        ?? FindVerticalScrollerAncestor(root, eventTarget)
        ?? FindVerticalScrollerAncestor(root, lastPointerTarget)
        ?? FindFallbackVerticalScroller(root);

    static ScrollController? FindVerticalScrollerAncestor(UIRoot root, Element? start)
    {
        var cur = start;
        while (cur is not null)
        {
            if (IsUnlocked(root, cur) && IsVerticallyScrollable(cur))
            {
                var sc = cur.ScrollController;
                if (sc.MaxOffset.Y > 0.5)
                    return sc;
            }
            cur = cur.Parent;
        }
        return null;
    }

    static ScrollController? FindFallbackVerticalScroller(UIRoot root)
    {
        if (root.Overlay?.Element is { } overlay && root.Overlay.Layers.Count > 0)
            return FindFirstVerticalScroller(root, overlay);

        ScrollController? bestPreferred = null;
        double bestPreferredArea = -1;
        ScrollController? bestAny = null;
        double bestAnyArea = -1;

        Visit(root.RootElement);
        return bestPreferred ?? bestAny;

        void Visit(Element el)
        {
            if (IsUnlocked(root, el) && IsVerticallyScrollable(el))
            {
                var sc = el.ScrollController;
                if (sc.MaxOffset.Y > 0.5)
                {
                    double area = sc.ViewportSize.Width * sc.ViewportSize.Height;
                    string cls = el.ClassName ?? string.Empty;
                    bool preferred = cls.Contains("mln-aw-pane-body", StringComparison.Ordinal)
                        || cls.Contains("mln-aw-cal-scroll-body", StringComparison.Ordinal);
                    if (preferred && area > bestPreferredArea)
                    {
                        bestPreferred = sc;
                        bestPreferredArea = area;
                    }
                    else if (area > bestAnyArea)
                    {
                        bestAny = sc;
                        bestAnyArea = area;
                    }
                }
            }

            foreach (var child in el.Children)
                Visit(child);
        }
    }

    static ScrollController? FindFirstVerticalScroller(UIRoot root, Element container)
    {
        if (IsUnlocked(root, container) && IsVerticallyScrollable(container))
        {
            var sc = container.ScrollController;
            if (sc.MaxOffset.Y > 0.5)
                return sc;
        }

        foreach (var child in container.Children)
        {
            var found = FindFirstVerticalScroller(root, child);
            if (found is not null)
                return found;
        }

        return null;
    }
}
