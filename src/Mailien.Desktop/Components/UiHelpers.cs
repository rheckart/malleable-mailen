using System;
using System.Collections.Generic;
using AwAUI.Shadcn;
using AwAUI.UI;
using Mailien.UI.Services;
using ShadcnButton = AwAUI.Shadcn.Button;
using UIText = AwAUI.UI.Text;

namespace Mailien.Desktop.Components;

internal static class UiHelpers
{
    public static Div Box(string? className = null, params Node[] children)
    {
        var div = new Div();
        if (!string.IsNullOrWhiteSpace(className))
            div.Class = className;
        if (children.Length > 0)
            div.Children = new NodeList(children);
        return div;
    }

    public static Div Box(string? className, IEnumerable<Node> children)
    {
        var div = new Div();
        if (!string.IsNullOrWhiteSpace(className))
            div.Class = className;
        div.Children = new NodeList(children);
        return div;
    }

    public static UIText Label(string text, string? className = null)
    {
        var t = new UIText(text);
        if (!string.IsNullOrWhiteSpace(className))
            t.Class = className;
        return t;
    }

    public static Badge Chip(string text, BadgeVariant variant = BadgeVariant.Outline, string? className = null)
    {
        return new Badge
        {
            Variant = variant,
            Class = className,
            Children = [new UIText(text)]
        };
    }

    public static ShadcnButton Btn(
        string text,
        Action onClick,
        ButtonVariant variant = ButtonVariant.Outline,
        ButtonSize size = ButtonSize.Sm,
        bool disabled = false,
        string? className = null)
    {
        return new ShadcnButton
        {
            Variant = variant,
            Size = size,
            Disabled = disabled,
            Class = className,
            OnClick = _ => onClick(),
            Children = [new UIText(text)]
        };
    }

    public static Div Field(string label, Node control) =>
        Box("mln-aw-col", Label(label, "mln-aw-section-label"), control);

    public static void ApplyOmarchyTheme(UIRoot? root, WorkspaceStateService state)
    {
        if (root is null)
            return;

        var isDark = !string.Equals(state.ThemePalette.Mode, "light", StringComparison.OrdinalIgnoreCase);
        ShadcnTheme.SetDark(root, isDark);

        var tokens = state.EffectiveThemeTokens;
        var el = root.RootElement;

        void Map(string srcKey, params string[] targetVars)
        {
            if (tokens.TryGetValue(srcKey, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                foreach (var target in targetVars)
                    el.SetStyleOverride(target, value);
            }
        }

        Map("--bg", "--background");
        Map("--bg-dark", "--card", "--popover", "--mln-bg-dark");
        Map("--surface", "--secondary", "--muted", "--mln-surface");
        Map("--surface-hover", "--accent", "--mln-surface-hover");
        Map("--fg", "--foreground", "--card-foreground", "--popover-foreground", "--secondary-foreground", "--accent-foreground");
        Map("--fg-muted", "--muted-foreground");
        Map("--accent", "--primary", "--ring");
        Map("--border", "--border", "--input");
        Map("--danger", "--destructive");
        Map("--warning", "--mln-warning");
        el.SetStyleOverride("--primary-foreground", isDark ? "#0d1117" : "#ffffff");
    }

    public static string FormatRelativeTime(DateTimeOffset timestamp) =>
        WidgetHelpers.FormatRelativeTime(timestamp);
}
