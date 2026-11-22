using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Tungsten;

static class Ui
{
    public static readonly FontFamily Font = new("Segoe UI Variable Text, Segoe UI");
    public static readonly FontFamily Display = new("Segoe UI Variable Display, Segoe UI");
    public static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    public static SolidColorBrush B(uint argb)
    {
        var b = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        b.Freeze();
        return b;
    }

    public static readonly SolidColorBrush Fg = B(0xFFFFFFFF), Fg2 = B(0xB8FFFFFF), Fg3 = B(0x80FFFFFF), Black = B(0xFF101010),
        Ink2 = B(0xFF4A4A4A), ItemBg = B(0x1CFFFFFF), Stroke = B(0x2EFFFFFF), Green = B(0xFF7CD86E), DarkGreen = B(0xFF107C10),
        XboxGreen = B(0xFF107C10), Red = B(0xFFFF7A7A);

    public static TextBlock Text(string s, double size, Brush fg, FontWeight? w = null) => new()
    {
        Text = s, FontSize = size, Foreground = fg, FontWeight = w ?? FontWeights.Normal, FontFamily = Font,
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
    };

    public static TextBlock Glyph(string g, double size, Brush fg) => new()
    {
        Text = g, FontSize = size, Foreground = fg, FontFamily = Icons,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    public static void Anim(IAnimatable target, DependencyProperty dp, double to, int ms, double? from = null)
    {
        var a = new DoubleAnimation { To = to, Duration = TimeSpan.FromMilliseconds(ms), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        if (from.HasValue) a.From = from;
        target.BeginAnimation(dp, a);
    }

    /// <summary>A DoubleAnimation to <paramref name="to"/> (from the current value unless <paramref name="from"/> is given).</summary>
    public static DoubleAnimation Anim(double to, Duration time, IEasingFunction ease, double? from = null)
    {
        var a = new DoubleAnimation { To = to, Duration = time, EasingFunction = ease };
        if (from.HasValue) a.From = from;
        return a;
    }

    /// <summary>Controller button badge in Xbox colours.</summary>
    public static FrameworkElement Badge(string btn)
    {
        var (bg, fg, text, glyph) = btn switch
        {
            "A" => (B(0xFF3FA535), Fg, "A", false),
            "B" => (B(0xFFD8393B), Fg, "B", false),
            "X" => (B(0xFF2C7FE0), Fg, "X", false),
            "Y" => (B(0xFFEAB717), Black, "Y", false),
            "Menu" => (B(0xFF454545), Fg, "", true),
            "View" => (B(0xFF454545), Fg, "", true),
            _ => (B(0xFF454545), Fg, btn, false),
        };
        FrameworkElement child = glyph
            ? Glyph(text, 10, fg)
            : new TextBlock
            {
                Text = text, FontSize = text.Length > 1 ? 10 : 12, FontWeight = FontWeights.Bold, Foreground = fg, FontFamily = Font,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
        return new Border
        {
            Width = text.Length > 1 && !glyph ? 30 : 22, Height = 22, CornerRadius = new CornerRadius(11), Background = bg, Child = child,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    public static FrameworkElement Hint(string btn, string text)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 0, 0, 0) };
        sp.Children.Add(Badge(btn));
        var t = Text(text, 13, Fg2);
        t.Margin = new Thickness(6, 0, 0, 0);
        sp.Children.Add(t);
        return sp;
    }
}

/// <summary>
/// How a menu comes and goes: the motion of the hover cards beside Rise's tabs (its Google Chat, Gmail and Calendar cards;
/// <c>CardMotion.swift</c>, its default "Spring 0.18 s" preset). In: a spring from 80% (0.18 s response, 0.3 bounce)
/// with a 0.12 s ease-out fade. Out: an ease-in to 88% while it fades, both over 0.12 s × 0.18 / 0.26 ≈ 83 ms.
/// No slide: it only scales, about the point it grows from.
/// </summary>
static class MenuMotion
{
    public const double ScaleIn = 0.8, ScaleOut = 0.88;
    public static readonly Spring Grow = new(response: 0.18, bounce: 0.3);
    public static readonly Duration FadeIn = TimeSpan.FromSeconds(0.12);
    public static readonly Duration Out = TimeSpan.FromSeconds(0.12 * 0.18 / 0.26);
}

/// <summary>
/// Core Animation's spring as <c>CASpringAnimation(perceptualDuration:bounce:)</c> makes it: unit mass, stiffness
/// (2π / response)², a damping ratio of 1 − bounce, starting at rest. Played over <see cref="Duration"/>, its settling
/// time, so a DoubleAnimation with that duration follows the spring in real time.
/// </summary>
sealed class Spring : IEasingFunction
{
    readonly double _w0, _zeta, _wd, _seconds;
    public readonly Duration Duration;

    public Spring(double response, double bounce)
    {
        _w0 = 2 * Math.PI / response;
        _zeta = Math.Clamp(1 - bounce, 0.01, 1);
        _wd = _w0 * Math.Sqrt(1 - _zeta * _zeta);
        // Settled once it stays within 0.1% of the way there.
        double last = 0;
        for (double t = 0; t < 10 * response; t += 0.0005)
            if (Math.Abs(1 - At(t)) > 0.001) last = t;
        _seconds = last + 0.0005;
        Duration = TimeSpan.FromSeconds(_seconds);
    }

    /// <summary>How far along it is (0 → 1, overshooting on the way) after <paramref name="t"/> seconds.</summary>
    public double At(double t)
    {
        double decay = Math.Exp(-_zeta * _w0 * t);
        return _wd < 1e-9
            ? 1 - decay * (1 + _w0 * t)
            : 1 - decay * (Math.Cos(_wd * t) + _zeta * _w0 / _wd * Math.Sin(_wd * t));
    }

    public double Ease(double normalizedTime) => normalizedTime >= 1 ? 1 : At(normalizedTime * _seconds);
}

/// <summary>A cubic Bézier timing curve, like CSS's cubic-bezier() and CAMediaTimingFunction.</summary>
sealed class Bezier : IEasingFunction
{
    /// <summary>Core Animation's named curves.</summary>
    public static readonly Bezier EaseIn = new(0.42, 0, 1, 1), EaseOut = new(0, 0, 0.58, 1);

    readonly double _x1, _y1, _x2, _y2;
    public Bezier(double x1, double y1, double x2, double y2) => (_x1, _y1, _x2, _y2) = (x1, y1, x2, y2);

    static double Curve(double u, double p1, double p2) => 3 * (1 - u) * (1 - u) * u * p1 + 3 * (1 - u) * u * u * p2 + u * u * u;
    static double Slope(double u, double p1, double p2) => 3 * (1 - u) * (1 - u) * p1 + 6 * (1 - u) * u * (p2 - p1) + 3 * u * u * (1 - p2);

    public double Ease(double t)
    {
        if (t <= 0) return 0;
        if (t >= 1) return 1;
        // Find where the curve is at time t (x only ever grows): Newton's method, then bisection if that stalls.
        double u = t;
        for (int i = 0; i < 8; i++)
        {
            double err = Curve(u, _x1, _x2) - t, d = Slope(u, _x1, _x2);
            if (Math.Abs(err) < 1e-7) return Curve(u, _y1, _y2);
            if (Math.Abs(d) < 1e-6) break;
            u = Math.Clamp(u - err / d, 0, 1);
        }
        double lo = 0, hi = 1;
        u = t;
        for (int i = 0; i < 40; i++)
        {
            if (Curve(u, _x1, _x2) < t) lo = u; else hi = u;
            u = (lo + hi) / 2;
        }
        return Curve(u, _y1, _y2);
    }
}
