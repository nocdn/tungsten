using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace Tungsten;

static class BarMotion
{
    // Rise iOS: BrowserViewController.swapMenuPanel uses PeekPresentationController.closeSpring.
    // BlurCrossfade.panel runs independently of that geometry spring.
    internal static readonly Spring Shape = new(response: 0.26, bounce: 0);
    internal static readonly Spring Hover = new(response: 0.24, bounce: 0.15);
    internal static readonly Duration Swap = TimeSpan.FromSeconds(0.27);
    internal static readonly Duration ExitFade = TimeSpan.FromSeconds(0.19);
    internal static readonly Bezier Curve = new(0.26, 0.08, 0.25, 1);
    internal const double Scale = 0.96, BlurSigma = 1;
}

/// <summary>The full and compact contents share a frame, so only one bar expands or contracts.</summary>
sealed class GuideChrome : Grid
{
    const double FullCorner = 16.5, CompactCorner = 12, HoverInset = 4;
    const double RestWidth = 114, HoverWidth = 169, CompactHeight = 40;
    // The full bar keeps its slight translucency; the Mouse mode pill is solid.
    const double FullFillOpacity = 0xF4 / 255.0, CompactFillOpacity = 1;
    static readonly DependencyProperty CornerProperty = DependencyProperty.Register(
        "Corner", typeof(double), typeof(GuideChrome),
        new PropertyMetadata(FullCorner, (d, e) => ((GuideChrome)d).ApplyCorner((double)e.NewValue)));
    readonly DropShadowEffect _shadow = new() { BlurRadius = 36, ShadowDepth = 7.5, Opacity = 0.6, Direction = 270 };
    readonly SolidColorBrush _fill = new(Color.FromRgb(0x20, 0x21, 0x23)) { Opacity = FullFillOpacity };
    readonly Border _frame;
    readonly Border _hoverFill = new()
    {
        Background = Ui.ItemBg, Margin = new Thickness(HoverInset), IsHitTestVisible = false, Opacity = 0,
    };
    readonly TextBlock _mouse = Ui.Glyph("\uE962", 14, Ui.Fg2), _close = Ui.Glyph("\uE711", 13, Ui.Fg);
    readonly Button _button;
    readonly ContentSwap _full, _compact;
    readonly CenteredContents _contents;
    bool _hovered, _hoverReady;
    internal bool Compact { get; private set; }
    internal double FullHeight => _contents.FullSize.Height;

    internal GuideChrome(FrameworkElement fullBar, Action stopMouseMode)
    {
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(0, 52, 0, 0);
        _frame = new Border
        {
            Background = _fill, BorderBrush = Ui.Stroke, BorderThickness = new Thickness(0.75), Effect = _shadow,
        };
        Children.Add(_frame);
        Children.Add(_hoverFill);

        var label = Ui.Text("Mouse mode", 14, Ui.Fg, FontWeights.SemiBold);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        _mouse.HorizontalAlignment = HorizontalAlignment.Left;
        _close.HorizontalAlignment = HorizontalAlignment.Right;
        _mouse.Margin = _close.Margin = new Thickness(15, 0, 15, 0);
        _mouse.Opacity = _close.Opacity = 0;
        var face = new Grid { Width = HoverWidth, Height = CompactHeight };
        face.Children.Add(label);
        face.Children.Add(_mouse);
        face.Children.Add(_close);

        var surface = new FrameworkElementFactory(typeof(Border));
        surface.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        surface.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        _button = new Button
        {
            Content = face, Focusable = false, Cursor = System.Windows.Input.Cursors.Hand,
            Template = new ControlTemplate(typeof(Button)) { VisualTree = surface },
        };
        AutomationProperties.SetName(_button, "Stop Mouse Mode");
        _button.Click += (_, _) => stopMouseMode();
        _button.MouseEnter += (_, _) => SetHover(true);
        _button.MouseLeave += (_, _) => SetHover(false);

        _full = new ContentSwap(fullBar);
        _compact = new ContentSwap(_button);
        _contents = new CenteredContents(_full, _compact);
        Children.Add(_contents);
        ApplyCorner(FullCorner);
        Present(compact: false, animate: false);
    }

    void ApplyCorner(double radius)
    {
        _frame.CornerRadius = new CornerRadius(radius);
        _hoverFill.CornerRadius = new CornerRadius(Math.Max(0, radius - HoverInset));
        _contents.SetCorner(radius);
    }

    internal void Present(bool compact, bool animate)
    {
        Compact = compact;
        _hoverReady = false;
        _hovered = false;
        if (compact || !animate)
        {
            Snap(_hoverFill, OpacityProperty, 0);
            Snap(_mouse, OpacityProperty, 0);
            Snap(_close, OpacityProperty, 0);
        }
        else _hoverFill.BeginAnimation(OpacityProperty, Ui.Anim(0, BarMotion.ExitFade, BarMotion.Curve, _hoverFill.Opacity));
        _full.IsHitTestVisible = !compact;
        _compact.IsHitTestVisible = compact;
        _contents.Request(compact ? new Size(RestWidth, CompactHeight) : null);
        _full.Show(!compact, animate);
        _compact.Show(compact, animate);
        Change(_shadow, DropShadowEffect.OpacityProperty, compact ? 0 : 0.6, BarMotion.Shape, animate);
        Change(_fill, Brush.OpacityProperty, compact ? CompactFillOpacity : FullFillOpacity, BarMotion.Shape, animate);
        Change(this, CornerProperty, compact ? CompactCorner : FullCorner, BarMotion.Shape, animate);
        Resize(BarMotion.Shape, animate);
    }

    internal void EnableHover()
    {
        _hoverReady = true;
        SetHover(_button.IsMouseOver);
    }

    void SetHover(bool hover)
    {
        if (!_hoverReady || _hovered == hover) return;
        _hovered = hover;
        bool animate = SystemParameters.ClientAreaAnimation;
        double opacity = hover ? 1 : 0;
        foreach (var icon in new[] { _mouse, _close })
            if (animate) icon.BeginAnimation(OpacityProperty, Ui.Anim(opacity, BarMotion.Swap, BarMotion.Curve, icon.Opacity));
            else Snap(icon, OpacityProperty, opacity);
        if (animate) Ui.Anim(_hoverFill, OpacityProperty, opacity, 65, _hoverFill.Opacity);
        else Snap(_hoverFill, OpacityProperty, opacity);
        _contents.Request(new Size(hover ? HoverWidth : RestWidth, CompactHeight));
        Resize(hover ? BarMotion.Hover : BarMotion.Shape, animate);
    }

    void Resize(Spring spring, bool animate)
    {
        Size size = _contents.TargetSize;
        Resize(WidthProperty, ActualWidth, size.Width);
        Resize(HeightProperty, ActualHeight, size.Height);

        void Resize(DependencyProperty property, double from, double to)
        {
            if (!animate || from <= 0)
            {
                BeginAnimation(property, null);
                return;
            }
            var animation = Ui.Anim(to, spring.Duration, spring, from);
            // Return to natural layout after the transition, including when the game list changes.
            animation.FillBehavior = FillBehavior.Stop;
            BeginAnimation(property, animation);
        }
    }

    static void Change<T>(T element, DependencyProperty property, double value, Spring spring, bool animate)
        where T : DependencyObject, IAnimatable
    {
        if (animate)
            element.BeginAnimation(property, Ui.Anim(value, spring.Duration, spring, (double)element.GetValue(property)));
        else Snap(element, property, value);
    }

    static void Snap<T>(T element, DependencyProperty property, double value) where T : DependencyObject, IAnimatable
    {
        element.BeginAnimation(property, null);
        element.SetValue(property, value);
    }

    // Keep both layouts at their own sizes as the shared, rounded viewport moves between them.
    sealed class CenteredContents : Panel
    {
        static readonly Size Unbounded = new(double.PositiveInfinity, double.PositiveInfinity);
        readonly RectangleGeometry _clip = new();
        Size? _compactSize;

        internal void SetCorner(double radius) => _clip.RadiusX = _clip.RadiusY = radius;

        internal CenteredContents(ContentSwap full, ContentSwap compact)
        {
            Children.Add(full);
            Children.Add(compact);
            Clip = _clip;
        }

        internal Size TargetSize
        {
            get
            {
                Children[0].Measure(Unbounded);
                return _compactSize ?? Children[0].DesiredSize;
            }
        }

        internal Size FullSize => Children[0].DesiredSize;

        internal void Request(Size? size)
        {
            _compactSize = size;
            InvalidateMeasure();
        }

        protected override Size MeasureOverride(Size available)
        {
            foreach (UIElement child in Children) child.Measure(Unbounded);
            var target = _compactSize ?? Children[0].DesiredSize;
            return new Size(Math.Min(available.Width, target.Width), Math.Min(available.Height, target.Height));
        }

        protected override Size ArrangeOverride(Size size)
        {
            _clip.Rect = new Rect(size);
            foreach (UIElement child in Children)
            {
                var desired = child.DesiredSize;
                child.Arrange(new Rect(new Point((size.Width - desired.Width) / 2, (size.Height - desired.Height) / 2), desired));
            }
            return size;
        }
    }

    sealed class ContentSwap : Grid
    {
        readonly Grid _body = new();
        readonly ScaleTransform _scale = new();
        readonly Image _softCopy = new()
        {
            // WPF's Gaussian kernel uses sigma = radius / 3; Core Image is given sigma directly.
            Effect = new BlurEffect { Radius = 3 * BarMotion.BlurSigma, KernelType = KernelType.Gaussian },
            IsHitTestVisible = false,
        };
        int _swap;

        internal ContentSwap(FrameworkElement child)
        {
            _body.Children.Add(child);
            Children.Add(_body);
            var layer = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
            layer.Children.Add(_softCopy);
            Children.Add(layer);
            RenderTransform = _scale;
            RenderTransformOrigin = new Point(0.5, 0.5);
        }

        internal void Show(bool incoming, bool animate)
        {
            int swap = ++_swap;
            if (!animate || (!incoming && Opacity == 0))
            {
                Snap(this, OpacityProperty, incoming ? 1 : 0);
                Snap(_scale, ScaleTransform.ScaleXProperty, 1);
                Snap(_scale, ScaleTransform.ScaleYProperty, 1);
                Snap(_softCopy, OpacityProperty, 0);
                _softCopy.Source = null;
                return;
            }

            bool hidden = Opacity == 0;
            if (_softCopy.Source == null) MakeSoftCopy(incoming && hidden);
            double scale = incoming ? 1 : BarMotion.Scale;
            double from = hidden ? BarMotion.Scale : _scale.ScaleX;
            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, Ui.Anim(scale, BarMotion.Swap, BarMotion.Curve, from));
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, Ui.Anim(scale, BarMotion.Swap, BarMotion.Curve, from));
            BeginAnimation(OpacityProperty, Ui.Anim(incoming ? 1 : 0, incoming ? BarMotion.Swap : BarMotion.ExitFade, BarMotion.Curve, Opacity));
            var blur = Ui.Anim(incoming ? 0 : 1, BarMotion.Swap, BarMotion.Curve, _softCopy.Opacity);
            blur.Completed += (_, _) => { if (_swap == swap) _softCopy.Source = null; };
            _softCopy.BeginAnimation(OpacityProperty, blur);
        }

        void MakeSoftCopy(bool startsBlurred)
        {
            Size size = _body.RenderSize;
            if (size.Width <= 0 || size.Height <= 0) return;
            double scale = Math.Clamp(VisualTreeHelper.GetDpi(_body).DpiScaleX, 1, 1.5 / BarMotion.BlurSigma);
            var image = new RenderTargetBitmap((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale),
                96 * scale, 96 * scale, PixelFormats.Pbgra32);
            image.Render(_body);
            image.Freeze();
            _softCopy.Width = size.Width;
            _softCopy.Height = size.Height;
            _softCopy.Source = image;
            Snap(_softCopy, OpacityProperty, startsBlurred ? 1 : 0);
        }
    }
}
