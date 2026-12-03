using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Octopus.App.Plugins;
using TKCode.Arc;

namespace Octopus.App.Appearance;

/// <summary>
/// Renders Apple Liquid Glass double-rim specular highlights (outer hairline silhouette + directional Fresnel white
/// specular edge + soft inner top sheen + optional pointer-following glint) on floating cards, capsules, and modals.
/// Strictly event-driven (zero timers, zero idle CPU/GPU cost) and does zero work when no glass theme is active.
/// </summary>
public sealed class ThemeGlassRimOverlay : Control
{
    public static readonly StyledProperty<double> CornerRadiusProperty =
        AvaloniaProperty.Register<ThemeGlassRimOverlay, double>(nameof(CornerRadius), defaultValue: 12.0);

    public static readonly StyledProperty<double> IntensityScaleProperty =
        AvaloniaProperty.Register<ThemeGlassRimOverlay, double>(nameof(IntensityScale), defaultValue: 1.0);

    private Control? _trackedParent;
    private Point? _pointerNorm;

    static ThemeGlassRimOverlay()
    {
        AffectsRender<ThemeGlassRimOverlay>(CornerRadiusProperty, IntensityScaleProperty);
    }

    public ThemeGlassRimOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = false;
    }

    public double CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public double IntensityScale
    {
        get => GetValue(IntensityScaleProperty);
        set => SetValue(IntensityScaleProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        PluginThemes.ActiveEffectsChanged += OnEffectsChanged;
        AttachPointerTracker();
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        PluginThemes.ActiveEffectsChanged -= OnEffectsChanged;
        DetachPointerTracker();
    }

    private void OnEffectsChanged(object? sender, EventArgs e)
    {
        AttachPointerTracker();
        InvalidateVisual();
    }

    private void AttachPointerTracker()
    {
        var rim = PluginThemes.CurrentGlass?.SpecularRim;
        var wantsPointer = rim is { Enabled: true, PointerFollow: true } && !PluginThemes.IsReduceMotionEnabled;
        if (!wantsPointer)
        {
            DetachPointerTracker();
            return;
        }
        var target = Parent as Control;
        if (ReferenceEquals(_trackedParent, target)) return;
        DetachPointerTracker();
        if (target is null) return;
        _trackedParent = target;
        _trackedParent.PointerMoved += OnParentPointerMoved;
        _trackedParent.PointerExited += OnParentPointerExited;
    }

    private void DetachPointerTracker()
    {
        if (_trackedParent is not null)
        {
            _trackedParent.PointerMoved -= OnParentPointerMoved;
            _trackedParent.PointerExited -= OnParentPointerExited;
            _trackedParent = null;
        }
        _pointerNorm = null;
    }

    private static readonly Dictionary<(bool IsDark, int IntensityBucket, bool Boosted), CachedStaticRim> StaticRimCache = [];

    private sealed record CachedStaticRim(IPen? OuterPen, IBrush BevelBrush, IPen FresnelPen);

    private static CachedStaticRim GetStaticRim(bool isDark, double intensity, bool boosted)
    {
        var bucket = Math.Clamp((int)Math.Round(intensity * 50.0), 1, 50);
        var key = (isDark, bucket, boosted);
        if (StaticRimCache.TryGetValue(key, out var cached))
        {
            return cached;
        }
        if (StaticRimCache.Count >= 64)
        {
            StaticRimCache.Clear();
        }
        var quantized = bucket / 50.0;
        IPen? outerPen = null;
        if (!boosted)
        {
            var outerAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 112 : 30) * Math.Max(0.55, quantized)), 12, 140);
            var outerColor = isDark
                ? Color.FromArgb(outerAlpha, 0, 0, 0)
                : Color.FromArgb(outerAlpha, 15, 23, 42);
            outerPen = new Pen(new SolidColorBrush(outerColor).ToImmutable(), isDark ? 0.9 : 0.85).ToImmutable();
        }

        var bevelAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 16 : 44) * quantized), 3, 64);
        var bevelBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0.5, 0.0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.5, 1.0, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.FromArgb(bevelAlpha, 255, 255, 255), 0.0),
                new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0),
            ],
        }.ToImmutable();

        var focusScale = boosted ? 0.65 : 1.0;
        var peakAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 108 : 215) * quantized * focusScale), 12, 235);
        var upperMidAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 28 : 96) * quantized * focusScale), 5, 115);
        var lowerMidAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 18 : 62) * quantized * focusScale), 4, 80);
        var tailAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 66 : 162) * quantized * focusScale), 10, 190);
        var fresnelBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0.0, 0.0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1.0, 1.0, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.FromArgb(peakAlpha, 255, 255, 255), 0.00),
                new GradientStop(Color.FromArgb(upperMidAlpha, 255, 255, 255), 0.30),
                new GradientStop(Color.FromArgb(lowerMidAlpha, 255, 255, 255), 0.66),
                new GradientStop(Color.FromArgb(tailAlpha, 255, 255, 255), 1.00),
            ],
        }.ToImmutable();
        var fresnelPen = new Pen(fresnelBrush, 1.0).ToImmutable();
        cached = new CachedStaticRim(outerPen, bevelBrush, fresnelPen);
        StaticRimCache[key] = cached;
        return cached;
    }

    private void OnParentPointerMoved(object? sender, PointerEventArgs e)
    {
        // Never invalidate full-island surfaces (WorkspaceIsland / SidebarIsland / RightIsland) on pointer motion:
        // dirtying an 800x600+ overlay forces Skia to repaint the entire terminal/timeline/blur stack at 60-120 Hz.
        if (Bounds.Width < 8 || Bounds.Height < 8 || Bounds.Width > 640 || Bounds.Height > 360) return;
        var pos = e.GetPosition(this);
        var nx = Math.Clamp(pos.X / Bounds.Width, 0.0, 1.0);
        var ny = Math.Clamp(pos.Y / Bounds.Height, 0.0, 1.0);
        if (_pointerNorm is { } prev && Math.Abs(prev.X - nx) < 0.025 && Math.Abs(prev.Y - ny) < 0.025) return;
        _pointerNorm = new Point(nx, ny);
        InvalidateVisual();
    }

    private void OnParentPointerExited(object? sender, PointerEventArgs e)
    {
        if (_pointerNorm is null) return;
        _pointerNorm = null;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var rim = PluginThemes.CurrentGlass?.SpecularRim;
        if (rim is null || !rim.Enabled || rim.Intensity <= 0.001) return;
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 6 || h < 6) return;

        var isDark = ArcTheme.Manager.IsDark;
        var inactiveScale = PluginThemes.IsWindowActive ? 1.0 : 0.55;
        var intensity = Math.Clamp(rim.Intensity * IntensityScale * inactiveScale, 0.0, 1.0);
        var radius = Math.Clamp(CornerRadius, 0.0, Math.Min(w, h) * 0.5);
        DrawDoubleRim(context, new Rect(0, 0, w, h), radius, isDark, intensity, _pointerNorm);
    }

    /// <summary>
    /// Draws Apple Liquid Glass concentric double-rim geometry strictly inside <paramref name="rect"/> so parent
    /// <c>ClipToBounds="True"</c> never clips or inverts the contour:
    /// 1) 0.85px outer cool-slate/obsidian silhouette hairline at <c>Deflate(0.45)</c>,
    /// 2) 1.0px concentric directional Fresnel specular edge at <c>Deflate(1.25)</c> (top-left catch + bottom-right bounce),
    /// 3) Subtle curved top lip bevel (keeps header text &amp; icons crisp instead of washing them out),
    /// 4) Optional aspect-aware cursor-tracking specular glint aligned with the inner Fresnel rim.
    /// </summary>
    internal static void DrawDoubleRim(
        DrawingContext context,
        Rect rect,
        double radius,
        bool isDark,
        double intensity,
        Point? pointerNorm,
        bool boosted = false)
    {
        if (intensity <= 0.01) return;

        var cached = GetStaticRim(isDark, intensity, boosted);

        // 1. Concentric outer hairline contour strictly inside rect (never clipped, crisp against any wallpaper).
        var outerInset = 0.45;
        var outerRect = rect.Deflate(outerInset);
        var outerRadius = Math.Max(0, radius - outerInset);
        if (cached.OuterPen is { } outerPen)
        {
            context.DrawRectangle(null, outerPen, new RoundedRect(outerRect, outerRadius));
        }

        // 2. Delicate curved top glass lip bevel (narrow overhead light catch; leaves header typography crisp).
        var bevelHeight = Math.Min(18.0, rect.Height * 0.12);
        var bevelRect = new Rect(rect.X + 1.0, rect.Y + 1.0, Math.Max(0, rect.Width - 2.0), Math.Max(0, bevelHeight));
        if (bevelRect.Width > 4 && bevelRect.Height > 2)
        {
            using (context.PushClip(new RoundedRect(rect.Deflate(1.0), Math.Max(0, radius - 1.0))))
            {
                context.FillRectangle(cached.BevelBrush, bevelRect);
            }
        }

        // 3. Concentric inner directional Fresnel specular rim (sits cleanly inside outer hairline).
        var rimInset = 1.25;
        var rimRect = rect.Deflate(rimInset);
        var rimRadius = Math.Max(0, radius - rimInset);
        var focusScale = boosted ? 0.65 : 1.0;
        context.DrawRectangle(null, cached.FresnelPen, new RoundedRect(rimRect, rimRadius));

        // 4. Optional aspect-aware cursor-following specular glint along the inner Fresnel rim (event-driven, zero timer).
        if (pointerNorm is { } pt)
        {
            var glintAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 150 : 235) * intensity * focusScale), 16, 245);
            const double targetRadiusPx = 150.0;
            var rx = Math.Clamp(targetRadiusPx / Math.Max(1.0, rect.Width), 0.14, 0.55);
            var ry = Math.Clamp(targetRadiusPx / Math.Max(1.0, rect.Height), 0.14, 0.55);
            var glintBrush = new RadialGradientBrush
            {
                Center = new RelativePoint(pt.X, pt.Y, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(pt.X, pt.Y, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(rx, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(ry, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(glintAlpha, 255, 255, 255), 0.0),
                    new GradientStop(Color.FromArgb((byte)(glintAlpha / 4), 255, 255, 255), 0.48),
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0),
                ],
            };
            var glintPen = new Pen(glintBrush, 1.25);
            context.DrawRectangle(null, glintPen, new RoundedRect(rimRect, rimRadius));
        }
    }
}
