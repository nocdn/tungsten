using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Devices.WiFi;

namespace Tungsten;

enum ItemKind { Minimize, Blackout, Settings, Game, Add, Bluetooth, Volume, Wifi }

sealed class GameModel
{
    public ResolvedGame? Pinned;
    public WinInfo? Window;
    public string Name = "";
    public string? Exe;
    public BitmapSource? Icon, Art;
    public Color Accent;
    public string Key => Pinned != null ? "g:" + Pinned.Entry.Id : "w:" + (Exe ?? Window!.Hwnd.ToString());
}

sealed class BarItem
{
    public ItemKind Kind;
    public string Key = "";
    /// <summary>0 left actions, 1 running games, 2 other games and +, 3 right actions.</summary>
    public int Group;
    public GameModel? Game;
    public Grid Root = null!;
    public Border Face = null!;
    public Border? Ring;
    public FrameworkElement? Glyph;
    public readonly ScaleTransform Scale = new(1, 1);
    /// <summary>Game tiles: final x in the games strip (the tile may still be sliding there).</summary>
    public double Left;
}

sealed class MItem
{
    public string Key = "", Glyph = "", Label = "", Detail = "";
    public Brush? DetailBrush;
    public bool Enabled = true, Header, KeepOpen;
    public Action? A, Y;
    public Action<int>? Adjust;
    public Func<FrameworkElement>? Control;
    public bool Focusable => Enabled && !Header;
}

sealed class DropMenu
{
    public string Kind = "", Title = "", AnchorKey = "";
    public double Width = 320;
    public double MaxListHeight = 46 * 9;
    public Func<List<MItem>> Build = () => new();
    public Func<(bool busy, string? status)>? Status;
    public Action? Closed;
    public List<MItem> Items = new();
}

sealed class PadKey
{
    public int Row, Col, Span = 1;
    public string Cmd = "";
    public string? Ch;
    public Border View = null!;
    public TextBlock Text = null!;
}

sealed class PadState
{
    public string Title = "", Error = "";
    public readonly StringBuilder Text = new();
    public bool Reveal, Shift;
    public int Layer, Row = 1, Col;
    public Action<string> Done = _ => { };
    public Border View = null!;
    public TextBlock Field = null!;
    public Grid Keys = null!;
    public readonly List<PadKey> KeyList = new();
}

/// <summary>The Xbox-style guide bar. One full-monitor, transparent, topmost window, reused between opens.</summary>
public sealed class Overlay : Window
{
    const double Tile = 72;
    /// <summary>A tile plus its 8px margins on either side.</summary>
    const double Slot = Tile + 16;
    /// <summary>The divider between running and other games, spaced like the separators between groups.</summary>
    const double DividerSlot = 21;

    static readonly Duration MoveTime = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// Easing for tiles changing section: quick, then overshooting by about 11% of <paramref name="distance"/>
    /// before settling, but by at least ~5px so that even the divider's narrow gap visibly springs open.
    /// </summary>
    static IEasingFunction Bounce(double distance)
    {
        // BackEase (ease-out) overshoots ~11% at amplitude 0.45 and ~24% at 0.72, roughly linearly in between.
        double overshoot = Math.Max(0.11, 5 / Math.Max(1, Math.Abs(distance)));
        double amplitude = Math.Min(0.75, 0.45 + (overshoot - 0.11) * 2.1);
        return new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = amplitude };
    }

    readonly Hub _hub;
    IntPtr _hwnd;

    readonly Grid _root = new();
    readonly Border _backdrop = new();
    readonly Border _shell = new();
    readonly GuideChrome _chrome;
    readonly TranslateTransform _shellShift = new();
    readonly StackPanel _left = H(), _right = H();
    /// <summary>Game tiles are placed by hand so they can slide between the running and other sections.</summary>
    readonly Canvas _games = new() { Height = Tile };
    readonly Border _divider = Sep();
    readonly ScaleTransform _dividerScale = new(1, 0);
    bool _dividerShown;
    readonly ScrollViewer _gamesScroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        MaxWidth = 8 * Slot + 8 + DividerSlot, Focusable = false,
    };
    readonly Canvas _layer = new();
    readonly Border _toast = new();
    readonly TextBlock _toastText = Ui.Text("", 14, Ui.Fg);
    readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer _menuRefresh = new() { Interval = TimeSpan.FromMilliseconds(200) };
    readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.8) };

    List<BarItem> _items = new();
    int _focus;
    string _sig = "";

    DropMenu? _menu;
    int _menuFocus = -1;
    bool _menuTouched;
    Border? _menuView;
    ScaleTransform? _menuScale;
    StackPanel? _menuList;
    TextBlock? _menuStatus;
    FrameworkElement? _menuSpinner;
    readonly List<(Border row, TextBlock g, TextBlock l, TextBlock d, MItem item)> _rows = new();
    Slider? _audioSlider;
    bool _updatingAudioSlider;

    PadState? _pad;

    IntPtr _prevFg;
    WinInfo? _current;
    DateTime _openedAt;
    bool _modal;
    int _mouseButtonsPressedHere;
    int _closeToken;
    readonly HashSet<IntPtr> _hubMinimized = new();
    readonly Dictionary<string, ResolvedGame> _resolved = new();
    readonly Dictionary<string, (BitmapSource? icon, Color accent)> _exeCache = new(StringComparer.OrdinalIgnoreCase);

    public bool IsOpen { get; private set; }
    internal bool MouseModeReady { get; private set; }

    static StackPanel H() => new() { Orientation = Orientation.Horizontal };

    public Overlay(Hub hub)
    {
        _hub = hub;
        Title = "Tungsten";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        ShowActivated = true;
        Left = 0; Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;
        FontFamily = Ui.Font;
        Foreground = Ui.Fg;
        UseLayoutRounding = true;
        Content = _root;

        _chrome = new GuideChrome(_shell, () => _hub.SetMouseMode(false, reopenBar: true))
        {
            RenderTransform = _shellShift,
        };
        BuildChrome();

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            long ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
            Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_TOOLWINDOW));
            HwndSource.FromHwnd(_hwnd)?.AddHook(HandleWindowMessage);
        };
        PreviewKeyDown += OnKey;
        PreviewTextInput += OnText;
        PreviewMouseDown += (_, e) => _mouseButtonsPressedHere |= 1 << (int)e.ChangedButton;
        PreviewMouseUp += (_, e) =>
        {
            int button = 1 << (int)e.ChangedButton;
            // A release from an outside drag can arrive after Mouse Mode hands control back to the bar.
            if ((_mouseButtonsPressedHere & button) == 0) e.Handled = true;
            _mouseButtonsPressedHere &= ~button;
        };
        Deactivated += OnDeactivated;
        _backdrop.MouseLeftButtonDown += (_, _) => Dismiss(true);
        _tick.Tick += (_, _) => Tick();
        _menuRefresh.Tick += (_, _) => { _menuRefresh.Stop(); if (_menu != null) RenderMenuItems(true); };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Ui.Anim(_toast, OpacityProperty, 0, 250); };
        _hub.Bt.Changed += () => Dispatcher.BeginInvoke(new Action(() => QueueMenuRefresh("bt")));
        _hub.Wifi.Changed += () => Dispatcher.BeginInvoke(new Action(() => QueueMenuRefresh("wifi")));
        _hub.Audio.Changed += () => Dispatcher.BeginInvoke(new Action(() => QueueMenuRefresh("audio")));

        new WindowInteropHelper(this).EnsureHandle();
    }

    // ───────────────────────────── chrome ─────────────────────────────

    void BuildChrome()
    {
        _backdrop.Background = new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0xB0, 0, 0, 0), 0),
            new(Color.FromArgb(0x60, 0, 0, 0), 0.35),
            new(Color.FromArgb(0x38, 0, 0, 0), 1),
        }, 90);

        // Just the row of tiles: actions | games | actions. Every slot is the same size.
        var row = H();
        row.VerticalAlignment = VerticalAlignment.Center;
        var slotMargin = new Thickness(4, 14, 4, 14); // room for the focus ring
        _left.Margin = slotMargin;
        _games.Margin = slotMargin;
        _right.Margin = slotMargin;
        row.Children.Add(_left);
        row.Children.Add(Sep());
        _gamesScroll.Content = _games;
        row.Children.Add(_gamesScroll);

        _divider.Margin = new Thickness((DividerSlot - 1) / 2, 0, (DividerSlot - 1) / 2, 0);
        _divider.Opacity = 0;
        _divider.IsHitTestVisible = false;
        _divider.RenderTransform = _dividerScale;
        _divider.RenderTransformOrigin = new Point(0.5, 0.5);
        Canvas.SetTop(_divider, (Tile - _divider.Height) / 2);
        row.Children.Add(Sep());
        row.Children.Add(_right);

        _shell.Child = row;
        _shell.Padding = new Thickness(8, 0, 8, 0);
        _shell.BorderThickness = new Thickness(1);
        _shell.LayoutTransform = new ScaleTransform(0.75, 0.75); // whole bar at 75%
        _root.Children.Add(_backdrop);
        _root.Children.Add(_chrome);
        _root.Children.Add(_layer);

        _toast.Child = _toastText;
        _toast.CornerRadius = new CornerRadius(14);
        _toast.Background = Ui.B(0xF2303133);
        _toast.BorderBrush = Ui.Stroke;
        _toast.BorderThickness = new Thickness(1);
        _toast.Padding = new Thickness(20, 12, 20, 12);
        _toast.HorizontalAlignment = HorizontalAlignment.Center;
        _toast.VerticalAlignment = VerticalAlignment.Bottom;
        _toast.Margin = new Thickness(0, 0, 0, 110);
        _toast.Opacity = 0;
        _toast.IsHitTestVisible = false;
        _root.Children.Add(_toast);
    }

    static Border Sep() => new()
    {
        Width = 1, Height = 44, Background = Ui.B(0x26FFFFFF), Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
    };

    public void ShowToast(string msg) => Toast(msg);

    void Toast(string msg, double seconds = 2.8)
    {
        _toastText.Text = msg;
        Ui.Anim(_toast, OpacityProperty, 1, 150);
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(seconds);
        _toastTimer.Start();
    }

    // ───────────────────────────── open / close ─────────────────────────────

    public void Open()
    {
        if (IsOpen) return;
        try
        {
            bool fromCompact = IsVisible && _chrome.Compact;
            MouseModeReady = false;
            _hub.UpdateMouseMode();
            var foreground = Native.GetForegroundWindow();
            if (foreground != _hwnd || !fromCompact)
                _prevFg = foreground == _hwnd ? IntPtr.Zero : foreground;
            _prevWasShown = _prevFg != IntPtr.Zero && !Native.IsIconic(_prevFg);
            _current = Native.IsCandidate(_prevFg) ? Native.Describe(_prevFg) : null;
            if (_current != null && _current.Pid == (uint)Environment.ProcessId) _current = null;

            _menu = null;
            _pad = null;
            _rows.Clear();
            _layer.Children.Clear();
            _menuView = null;

            Rebuild(initial: true);

            IsOpen = true;
            _modal = false;
            _mouseButtonsPressedHere = 0;
            _openedAt = DateTime.UtcNow;
            _closeToken++;

            var m = Native.MonitorRect(fromCompact ? _hwnd : _prevFg);
            SetNoActivate(false);
            _hub.Pad.Navigation = true;
            _toast.Visibility = Visibility.Visible;
            if (!fromCompact)
            {
                _chrome.Present(compact: false, animate: false);
                SetBackdrop(1);
                _root.BeginAnimation(OpacityProperty, null);
                _root.Opacity = 0;
            }
            Show();
            Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, m.Left, m.Top, m.Width, m.Height, Native.SWP_SHOWWINDOW);
            Native.ForceForeground(_hwnd);
            Activate();
            Focus();

            if (fromCompact) MorphBar(compact: false);
            else
            {
                Ui.Anim(_root, OpacityProperty, 1, 140, 0);
                Ui.Anim(_shellShift, TranslateTransform.YProperty, 0, 260, -34);
            }
            _tick.Start();
            EnsureFocus(_closeToken);
            if (_current != null)
            {
                bool adminGame = !Elevation.IsElevated && Elevation.IsProcessElevated(_current.Pid);
                Program.Log($"Open over '{_current.Title}' fs={Native.IsFullscreen(_prevFg)} notif={Native.NotificationState()} adminGame={adminGame}");
                if (adminGame) Toast("This game runs as administrator - turn on Admin mode in Settings to show over it");
            }
        }
        catch (Exception e) { Program.Log("Open: " + e); }
    }

    /// <summary>Some games/apps grab focus back right after we appear; retry a few times.</summary>
    async void EnsureFocus(int token)
    {
        for (int i = 0; i < 3; i++)
        {
            await Task.Delay(180);
            if (!IsOpen || token != _closeToken || _modal) return;
            if (Native.GetForegroundWindow() == _hwnd) continue;
            Native.MakeTopmost(_hwnd);
            Native.ForceForeground(_hwnd);
        }
        if (!IsOpen || token != _closeToken || _modal || Native.GetForegroundWindow() == _hwnd) return;
        var fg = Native.GetForegroundWindow();
        if (fg != IntPtr.Zero && fg == _prevFg && Native.IsFullscreen(fg))
        {
            // A fullscreen game won't give up focus, so it would hide the guide. Minimise it instead
            // (closing the guide brings it back), then try once more.
            Program.Log("Overlay could not take focus from a fullscreen game - minimizing it so the guide is visible");
            Native.ShowWindowAsync(fg, Native.SW_MINIMIZE);
            await Task.Delay(250);
            if (!IsOpen || token != _closeToken || _modal) return;
            Native.MakeTopmost(_hwnd);
            Native.ForceForeground(_hwnd);
        }
        else Program.Log("Overlay could not take focus (controller still works).");
    }

    public void Dismiss(bool restoreFocus)
    {
        if (!IsOpen) return;
        IsOpen = false;
        _hub.Pad.Navigation = false;
        _tick.Stop();
        _pad = null;
        CloseMenu(animate: false);
        _layer.Children.Clear();
        int token = ++_closeToken;
        bool compact = _hub.MouseMode && !_hub.Pad.Blackout;
        if (compact)
        {
            SetNoActivate(true);
            _toast.Visibility = Visibility.Hidden;
            _toastTimer.Stop();
            _toast.BeginAnimation(OpacityProperty, null);
            _toast.Opacity = 0;
            MorphBar(compact: true);
        }

        if (restoreFocus && _prevFg != IntPtr.Zero && Native.IsWindow(_prevFg))
        {
            if (!Native.IsIconic(_prevFg)) Native.ForceForeground(_prevFg);
            // Exclusive-fullscreen games minimise themselves when the guide takes focus: bring them back.
            else if (_prevWasShown) RestoreAndFocus(_prevFg);
        }

        if (compact) return;
        var a = new DoubleAnimation(0, TimeSpan.FromMilliseconds(110));
        a.Completed += (_, _) => { if (token == _closeToken && !IsOpen) Hide(); };
        _root.BeginAnimation(OpacityProperty, a);
        Ui.Anim(_shellShift, TranslateTransform.YProperty, -20, 110);
    }

    void MorphBar(bool compact)
    {
        bool animate = SystemParameters.ClientAreaAnimation;
        _root.UpdateLayout();
        _chrome.Present(compact, animate);
        _backdrop.IsHitTestVisible = !compact;
        double opacity = compact ? 0 : 1;
        if (!animate)
        {
            SetBackdrop(opacity);
            _shellShift.BeginAnimation(TranslateTransform.YProperty, null);
            _shellShift.Y = 0;
            if (compact) CompactReady();
            return;
        }

        var spring = BarMotion.Shape;
        var dim = Ui.Anim(opacity, spring.Duration, spring, _backdrop.Opacity);
        int token = _closeToken;
        if (compact)
            dim.Completed += (_, _) => { if (token == _closeToken && !IsOpen) CompactReady(); };
        _backdrop.BeginAnimation(OpacityProperty, dim);
        _shellShift.BeginAnimation(TranslateTransform.YProperty, Ui.Anim(0, spring.Duration, spring, _shellShift.Y));
    }

    void CompactReady()
    {
        _chrome.EnableHover();
        MouseModeReady = true;
        _hub.UpdateMouseMode();
    }

    internal void HideMouseModeBar()
    {
        if (IsOpen || !_chrome.Compact) return;
        ++_closeToken;
        MouseModeReady = false;
        _chrome.Present(compact: false, animate: false);
        Hide();
    }

    // Blackout hides the whole guide. Restore the compact bar when it ends, without taking focus.
    internal void RestoreMouseModeBar()
    {
        if (IsOpen) return;
        ++_closeToken;
        _root.BeginAnimation(OpacityProperty, null);
        _root.Opacity = 1;
        _shellShift.BeginAnimation(TranslateTransform.YProperty, null);
        _shellShift.Y = 0;
        _toast.Visibility = Visibility.Hidden;
        SetBackdrop(0);
        _chrome.Present(compact: true, animate: false);
        SetNoActivate(true);
        Show();
        Native.MakeTopmost(_hwnd);
        CompactReady();
    }

    void SetBackdrop(double opacity)
    {
        _backdrop.BeginAnimation(OpacityProperty, null);
        _backdrop.Opacity = opacity;
        _backdrop.IsHitTestVisible = opacity > 0;
    }

    void SetNoActivate(bool noActivate)
    {
        ShowActivated = !noActivate;
        long style = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE,
            new IntPtr(noActivate ? style | Native.WS_EX_NOACTIVATE : style & ~Native.WS_EX_NOACTIVATE));
    }

    IntPtr HandleWindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int MouseActivate = 0x0021, NoActivate = 3;
        if (message != MouseActivate || IsOpen || !_chrome.Compact) return IntPtr.Zero;
        handled = true;
        return new IntPtr(NoActivate);
    }

    bool _prevWasShown;

    static async void RestoreAndFocus(IntPtr h)
    {
        Native.AllowSetForegroundWindow(-1);
        Native.ShowWindowAsync(h, Native.SW_RESTORE);
        for (int i = 0; i < 8; i++)
        {
            Native.ForceForeground(h);
            await Task.Delay(150);
            if (Native.GetForegroundWindow() == h && !Native.IsIconic(h)) return;
            if (Native.IsIconic(h)) Native.ShowWindowAsync(h, Native.SW_RESTORE);
        }
        Program.Log("Could not restore the game after closing the guide");
    }

    void OnDeactivated(object? sender, EventArgs e)
    {
        if (!IsOpen || _modal || (DateTime.UtcNow - _openedAt).TotalMilliseconds < 700) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            var fg = Native.GetForegroundWindow();
            // The user switched to another app (alt-tab / click). Our controller input doesn't need focus,
            // so anything else (focus bouncing back to the game, taskbar) keeps the guide open...
            if (IsOpen && !_modal && fg != _hwnd && fg != _prevFg && Native.IsCandidate(fg)) { Program.Log("Closed: switched to another app"); Dismiss(false); }
            // ...except an exclusive-fullscreen game taking focus back: it draws over us, so the guide would
            // stay "open" invisibly and the next Home press would close it instead of opening it.
            else if (IsOpen && !_modal && fg == _prevFg && Native.NotificationState() == 3) { Program.Log("Closed: fullscreen game took focus back"); Dismiss(false); }
        }));
    }

    // ───────────────────────────── input ─────────────────────────────

    public void OnPad(PadButton b)
    {
        if (_hub.Blackout.IsActive)
        {
            if (b is PadButton.Guide or PadButton.Y) _hub.StopBlackout();
            return;
        }
        if (b == PadButton.Y && IsOpen && !_modal) { _hub.StartBlackout(); return; }
        if (b == PadButton.Guide)
        {
            if (_modal || _hub.TestActive) return;
            if (IsOpen) Dismiss(true); else Open();
            return;
        }
        Nav(b);
    }

    void Nav(PadButton b)
    {
        if (_modal) return;
        if (b == PadButton.View && (_hub.MouseMode || (IsOpen && _pad == null)))
        {
            _hub.SetMouseMode(!_hub.MouseMode);
            if (_menu?.Kind == "settings") RenderMenuItems(true);
            return;
        }
        if (!IsOpen) return;
        if (_pad != null) { PadInput(b); return; }
        if (_menu != null) { MenuInput(b); return; }
        BarInput(b);
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (_pad != null)
        {
            switch (key)
            {
                case Key.Back: PadBackspace(); break;
                case Key.Enter: PadSubmit(); break;
                case Key.Escape: ClosePad(); break;
                case Key.Left: PadInput(PadButton.Left); break;
                case Key.Right: PadInput(PadButton.Right); break;
                case Key.Up: PadInput(PadButton.Up); break;
                case Key.Down: PadInput(PadButton.Down); break;
                default: return;
            }
            e.Handled = true;
            return;
        }
        PadButton? b = key switch
        {
            Key.Left => PadButton.Left, Key.Right => PadButton.Right, Key.Up => PadButton.Up, Key.Down => PadButton.Down,
            Key.Enter or Key.Space => PadButton.A, Key.Escape or Key.Back => PadButton.B,
            Key.Apps or Key.M => PadButton.Menu, Key.Delete or Key.Y => PadButton.Y,
            Key.PageUp => PadButton.LB, Key.PageDown => PadButton.RB,
            _ => null,
        };
        if (b != null) { e.Handled = true; Nav(b.Value); }
    }

    void OnText(object sender, TextCompositionEventArgs e)
    {
        if (_pad == null) return;
        foreach (char c in e.Text) if (!char.IsControl(c)) _pad.Text.Append(c);
        UpdatePadField();
        e.Handled = true;
    }

    // ───────────────────────────── models ─────────────────────────────

    ResolvedGame Resolved(GameEntry e)
    {
        if (!_resolved.TryGetValue(e.Id, out var r)) _resolved[e.Id] = r = GameResolver.Resolve(e);
        return r;
    }

    WinInfo? Pick(List<WinInfo> wins)
    {
        if (wins.Count == 0) return null;
        return wins.FirstOrDefault(w => _hubMinimized.Contains(w.Hwnd))
            ?? wins.FirstOrDefault(w => !w.Minimized && Native.IsFullscreen(w.Hwnd))
            ?? wins.FirstOrDefault(w => !w.Minimized)
            ?? wins[0];
    }

    (BitmapSource? icon, Color accent) ExeVisual(string? exe)
    {
        if (exe == null) return (null, Color.FromRgb(0x2B, 0x2B, 0x2B));
        if (!_exeCache.TryGetValue(exe, out var v))
        {
            var icon = ShellIcon.Get(exe, 256);
            _exeCache[exe] = v = (icon, ColorTools.Accent(icon));
        }
        return v;
    }

    string NameFor(WinInfo w)
    {
        var n = w.Exe != null ? GameResolver.ExeDisplayName(w.Exe) : null;
        if (string.IsNullOrWhiteSpace(n)) n = w.Title.Length is > 0 and <= 40 ? w.Title : Path.GetFileNameWithoutExtension(w.Exe ?? w.Title);
        return n!;
    }

    List<GameModel> BuildModels()
    {
        var wins = Native.AppWindows();
        _hubMinimized.RemoveWhere(h => !Native.IsWindow(h));
        var used = new HashSet<IntPtr>();
        var list = new List<GameModel>();
        foreach (var e in _hub.Config.Games)
        {
            var rg = Resolved(e);
            var matches = wins.Where(w => rg.Matches(w.Exe)).ToList();
            foreach (var mw in matches) used.Add(mw.Hwnd);
            list.Add(new GameModel { Pinned = rg, Window = Pick(matches), Name = e.Name, Exe = rg.ExePath, Icon = rg.Icon, Art = rg.Art, Accent = rg.Accent });
        }
        // Unpinned games still show up while they're running: anything Tungsten minimized, plus the
        // fullscreen app that was in front when the guide opened.
        var extra = wins.Where(w => !used.Contains(w.Hwnd) &&
            (_hubMinimized.Contains(w.Hwnd) || (_current != null && w.Hwnd == _current.Hwnd && Native.IsFullscreen(w.Hwnd))));
        foreach (var grp in extra.GroupBy(w => w.Exe ?? w.Hwnd.ToString(), StringComparer.OrdinalIgnoreCase))
        {
            var w = Pick(grp.ToList())!;
            var (icon, accent) = ExeVisual(w.Exe);
            list.Add(new GameModel { Window = w, Name = NameFor(w), Exe = w.Exe, Icon = icon, Accent = accent });
        }
        return list;
    }

    string CurrentName()
    {
        if (_current == null) return "";
        foreach (var it in _items)
            if (it.Game?.Window?.Hwnd == _current.Hwnd) return it.Game.Name;
        return NameFor(_current);
    }

    // ───────────────────────────── bar ─────────────────────────────

    BarItem? Cur => _focus >= 0 && _focus < _items.Count ? _items[_focus] : null;

    /// <summary>Changes whenever a game is pinned, unpinned, reordered, starts or stops.</summary>
    static string Sig(List<GameModel> models) => string.Join("|", models.Select(m => (m.Window != null ? "*" : "") + m.Key));

    HashSet<string> RunningPinned() => _items.Where(i => i.Group == 1 && i.Game?.Pinned != null).Select(i => i.Key).ToHashSet();

    void Rebuild(bool initial)
    {
        string? keep = initial ? null : Cur?.Key;
        // Where each game tile is now (or was when the bar was last shown), so the new layout can slide from there.
        var from = new Dictionary<string, (double left, int group)>();
        foreach (var old in _items)
            if (old.Group is 1 or 2) from[old.Key] = (Canvas.GetLeft(old.Root), old.Group);
        var wasRunning = RunningPinned();

        var models = BuildModels();
        _sig = Sig(models);

        _left.Children.Clear(); _games.Children.Clear(); _right.Children.Clear();
        _games.Children.Add(_divider);
        _items = new List<BarItem>();

        Add(_left, MakeAction(ItemKind.Minimize, "act:min", "\uE921", 0));
        Add(_left, MakeAction(ItemKind.Blackout, "act:blackout", "\uE708", 0));
        Add(_left, MakeAction(ItemKind.Settings, "act:set", "\uE713", 0));
        // Running games get their own section at the start of the games, split off by a divider.
        foreach (var m in models.Where(m => m.Window != null)) Add(_games, MakeGame(m, 1));
        foreach (var m in models.Where(m => m.Window == null)) Add(_games, MakeGame(m, 2));
        Add(_games, MakeAdd());
        Add(_right, MakeAction(ItemKind.Bluetooth, "act:bt", "\uE702", 3));
        Add(_right, MakeAction(ItemKind.Volume, "act:audio", "\uE767", 3));
        Add(_right, MakeAction(ItemKind.Wifi, "act:wifi", "\uE701", 3));

        // While the bar is open every change animates. When it opens, a game that started or stopped since it was
        // last shown slides into its new section just after the bar appears, so the move can be seen.
        bool moved = !wasRunning.SetEquals(RunningPinned());
        LayoutGames(from.Count > 0 && (!initial || moved) ? from : null, initial ? 180 : 0);

        int idx = -1;
        if (keep != null) idx = _items.FindIndex(i => i.Key == keep);
        if (idx < 0 && initial && _current != null)
            idx = _items.FindIndex(i => i.Game?.Window?.Hwnd == _current.Hwnd);
        if (idx < 0) idx = _items.FindIndex(i => i.Kind == ItemKind.Game);
        if (idx < 0) idx = _items.FindIndex(i => i.Kind == ItemKind.Add);
        bool sameTile = keep != null && idx >= 0 && _items[idx].Key == keep;
        _focus = -1;
        SetFocus(idx, animate: !initial && !sameTile); // the focused tile keeps its ring while it slides
        UpdateMinimizeState();
        if (_menu != null) PositionMenu(animate: true);
    }

    /// <summary>
    /// Places the game tiles: running games, the divider (only while something runs), the other games, then +.
    /// With <paramref name="from"/> (each tile's previous x and section, by key) tiles slide from there and the
    /// strip resizes with the same overshoot, so the divider opening or closing reads as a game changing section.
    /// </summary>
    void LayoutGames(Dictionary<string, (double left, int group)>? from, int delayMs)
    {
        var delay = TimeSpan.FromMilliseconds(delayMs);
        var fade = new Duration(TimeSpan.FromMilliseconds(180));
        var smooth = new CubicEase { EasingMode = EasingMode.EaseOut };
        double x = 0;

        void Place(BarItem it)
        {
            it.Left = x;
            x += Slot;
            if (from == null) { Canvas.SetLeft(it.Root, it.Left); return; }
            if (from.TryGetValue(it.Key, out var old) && !double.IsNaN(old.left))
            {
                if (Math.Abs(old.left - it.Left) < 0.5) { Canvas.SetLeft(it.Root, it.Left); return; }
                if (old.group != it.Group) Panel.SetZIndex(it.Root, 1); // the tile changing section passes over the others
                Tween(it.Root, Canvas.LeftProperty, it.Left, MoveTime, Bounce(it.Left - old.left), delay, start: old.left);
            }
            else
            {
                Canvas.SetLeft(it.Root, it.Left);
                Tween(it.Root, OpacityProperty, 1, fade, smooth, delay, start: 0);
            }
        }

        var running = _items.Where(i => i.Group == 1).ToList();
        foreach (var it in running) Place(it);
        double dividerX = x;
        bool showDivider = running.Count > 0;
        if (showDivider) x += DividerSlot;
        foreach (var it in _items.Where(i => i.Group == 2)) Place(it);

        double width = _games.Width;
        if (from != null && !double.IsNaN(width) && Math.Abs(width - x) >= 0.5) Tween(_games, WidthProperty, x, MoveTime, Bounce(x - width), delay);
        else { _games.BeginAnimation(WidthProperty, null); _games.Width = x; }

        if (from == null)
        {
            _divider.BeginAnimation(Canvas.LeftProperty, null);
            _divider.BeginAnimation(OpacityProperty, null);
            _dividerScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            Canvas.SetLeft(_divider, dividerX);
            _divider.Opacity = showDivider ? 1 : 0;
            _dividerScale.ScaleY = showDivider ? 1 : 0;
        }
        else if (showDivider && _dividerShown)
            Tween(_divider, Canvas.LeftProperty, dividerX, MoveTime, Bounce(dividerX - Canvas.GetLeft(_divider)), delay); // slides along with the tiles
        else if (showDivider)
        {
            // Grows out of the middle of the opening gap.
            _divider.BeginAnimation(Canvas.LeftProperty, null);
            Canvas.SetLeft(_divider, dividerX);
            Tween(_divider, OpacityProperty, 1, fade, smooth, delay, start: 0);
            Tween(_dividerScale, ScaleTransform.ScaleYProperty, 1, MoveTime, new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.6 }, delay, start: 0);
        }
        else if (_dividerShown)
        {
            // Shrinks away as the gap closes over it.
            Tween(_divider, OpacityProperty, 0, fade, smooth, delay);
            Tween(_dividerScale, ScaleTransform.ScaleYProperty, 0, fade, smooth, delay);
        }
        _dividerShown = showDivider;
    }

    /// <summary>
    /// Animates <paramref name="dp"/> to <paramref name="to"/>, starting from <paramref name="start"/> or from what is
    /// on screen now, so an interrupted move carries on smoothly. The start value also holds during <paramref name="delay"/>.
    /// </summary>
    static void Tween(IAnimatable target, DependencyProperty dp, double to, Duration time, IEasingFunction ease, TimeSpan delay, double? start = null)
    {
        var obj = (DependencyObject)target;
        double from = start ?? (double)obj.GetValue(dp);
        target.BeginAnimation(dp, null);
        obj.SetValue(dp, from);
        target.BeginAnimation(dp, new DoubleAnimation(to, time) { EasingFunction = ease, BeginTime = delay });
    }

    void Add(Panel p, BarItem it)
    {
        _items.Add(it);
        p.Children.Add(it.Root);
        int index = _items.Count - 1;
        it.Root.MouseLeftButtonUp += (_, e) => { e.Handled = true; if (_modal) return; CloseMenu(); SetFocus(_items.IndexOf(it)); Activate(it); };
        it.Root.MouseRightButtonUp += (_, e) => { e.Handled = true; if (_modal) return; CloseMenu(); SetFocus(_items.IndexOf(it)); Options(it); };
    }

    /// <summary>
    /// Myna UI "minimize" arrows (24-unit viewBox). Drawn at the same ink size (~26px) and stroke
    /// (~1.75px) as the 28px Segoe Fluent glyphs used for the other actions, so they read as one set.
    /// </summary>
    /// <summary>Menu rows use this in place of a font glyph to get the minimize arrows.</summary>
    const string MinimizeGlyph = "minimize-arrows";

    /// <param name="box">Square the icon sits in.</param>
    /// <param name="ink">Size of the drawn arrows (the gear glyph's ink is ~93% of its font size).</param>
    /// <param name="stroke">Line width in pixels, matched to Segoe Fluent at that size.</param>
    static System.Windows.Shapes.Path MinimizeIcon(double box = 40, double ink = 26, double stroke = 1.75)
    {
        double scale = ink / 16; // the artwork spans 16 of its 24 units
        var geo = Geometry.Parse("M20 10h-6V4M4 14h6v6M20 4l-6 6m-4 4l-6 6").Clone();
        geo.Transform = new TransformGroup
        {
            Children = { new ScaleTransform(scale, scale), new TranslateTransform((box - 24 * scale) / 2, (box - 24 * scale) / 2) },
        };
        return new System.Windows.Shapes.Path
        {
            Data = geo, Stroke = Ui.Fg, StrokeThickness = stroke, Width = box, Height = box,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, SnapsToDevicePixels = false,
        };
    }

    BarItem MakeAction(ItemKind kind, string key, string glyph, int group)
    {
        var it = new BarItem { Kind = kind, Key = key, Group = group };
        // Same footprint as a game tile, grey face, slightly larger icon.
        it.Glyph = kind == ItemKind.Minimize ? MinimizeIcon() : Ui.Glyph(glyph, 28, Ui.Fg);
        it.Face = new Border
        {
            Width = Tile, Height = Tile, CornerRadius = new CornerRadius(10), Background = Ui.B(0xFF38393B), Child = it.Glyph,
            BorderBrush = Ui.B(0x14FFFFFF), BorderThickness = new Thickness(1),
        };
        it.Ring = FocusRing();
        it.Root = TileRoot(it);
        it.Root.Children.Add(it.Ring);
        it.Root.Children.Add(it.Face);
        return it;
    }

    BarItem MakeGame(GameModel m, int group)
    {
        var it = new BarItem { Kind = ItemKind.Game, Key = m.Key, Group = group, Game = m };
        it.Face = new Border { Width = Tile, Height = Tile, CornerRadius = new CornerRadius(10), BorderBrush = Ui.B(0x22FFFFFF), BorderThickness = new Thickness(1) };
        // Solid square shortcut icons (Apex, Outlast...) fill the whole tile, like on the desktop.
        var prepared = m.Icon != null ? IconTools.Prepare(m.Icon) : default;
        if (m.Icon != null && prepared.fullBleed)
        {
            var brush = new ImageBrush(prepared.icon) { Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.HighQuality);
            it.Face.Background = brush;
        }
        else
        {
            var top = ColorTools.Scale(m.Accent, 1.35);
            var bottom = ColorTools.Scale(m.Accent, 0.6);
            it.Face.Background = new LinearGradientBrush(top, bottom, 60);
            if (m.Icon != null)
                it.Face.Child = new Image { Source = m.Icon, Width = 42, Height = 42, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            else
                it.Face.Child = Ui.Glyph("\uE7FC", 28, Ui.Fg);
            RenderOptions.SetBitmapScalingMode(it.Face.Child, BitmapScalingMode.HighQuality);
        }
        it.Ring = FocusRing();
        it.Root = TileRoot(it);
        it.Root.Children.Add(it.Ring);
        it.Root.Children.Add(it.Face);
        return it;
    }

    BarItem MakeAdd()
    {
        var it = new BarItem { Kind = ItemKind.Add, Key = "act:add", Group = 2 };
        var g = new Grid();
        g.Children.Add(new System.Windows.Shapes.Rectangle
        {
            RadiusX = 10, RadiusY = 10, Stroke = Ui.B(0x66FFFFFF), StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 4, 3 },
        });
        g.Children.Add(Ui.Glyph("\uE710", 24, Ui.Fg));
        it.Face = new Border { Width = Tile, Height = Tile, CornerRadius = new CornerRadius(10), Background = Ui.B(0xFF2E2F31), Child = g };
        it.Ring = FocusRing();
        it.Root = TileRoot(it);
        it.Root.Children.Add(it.Ring);
        it.Root.Children.Add(it.Face);
        return it;
    }

    static Border FocusRing() => new()
    {
        Margin = new Thickness(-6), CornerRadius = new CornerRadius(15), BorderThickness = new Thickness(3), BorderBrush = Ui.Fg, Opacity = 0,
        Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 0, Color = Colors.White, Opacity = 0.45 },
    };

    static Grid TileRoot(BarItem it) => new()
    {
        Margin = new Thickness(8, 0, 8, 0), RenderTransform = it.Scale, RenderTransformOrigin = new Point(0.5, 0.5),
        Background = Brushes.Transparent, Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center,
    };

    void Visual(BarItem it, bool on, bool animate = true)
    {
        int ms = animate ? 140 : 0;
        Ui.Anim(it.Scale, ScaleTransform.ScaleXProperty, on ? 1.05 : 1, ms);
        Ui.Anim(it.Scale, ScaleTransform.ScaleYProperty, on ? 1.05 : 1, ms);
        if (it.Ring != null) Ui.Anim(it.Ring, OpacityProperty, on ? 1 : 0, ms);
    }

    void SetFocus(int idx, bool animate = true)
    {
        if (_items.Count == 0) return;
        idx = Math.Clamp(idx, 0, _items.Count - 1);
        if (_focus >= 0 && _focus < _items.Count && _focus != idx) Visual(_items[_focus], false, animate);
        _focus = idx;
        Visual(_items[idx], true, animate);
        EnsureVisible(_items[idx]);
    }

    void FocusKey(string key)
    {
        int i = _items.FindIndex(x => x.Key == key);
        if (i >= 0) SetFocus(i);
    }

    void EnsureVisible(BarItem it)
    {
        if (it.Group is not (1 or 2)) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_games.IsAncestorOf(it.Root)) return;
            double x = it.Left + it.Root.Margin.Left; // where the tile ends up, even mid-slide
            double left = x + _games.Margin.Left - 14, right = x + _games.Margin.Left + it.Root.ActualWidth + 14;
            double off = _gamesScroll.HorizontalOffset, vw = _gamesScroll.ViewportWidth;
            if (left < off) _gamesScroll.ScrollToHorizontalOffset(left);
            else if (right > off + vw) _gamesScroll.ScrollToHorizontalOffset(right - vw);
        }));
    }

    void UpdateMinimizeState()
    {
        var it = _items.FirstOrDefault(i => i.Kind == ItemKind.Minimize);
        if (it?.Glyph != null) it.Root.Opacity = _current != null ? 1 : 0.45;
    }

    void Tick()
    {
        if (_current != null && !Native.IsWindow(_current.Hwnd)) { _current = null; UpdateMinimizeState(); }
        var models = BuildModels();
        if (Sig(models) == _sig)
        {
            foreach (var m in models)
            {
                var it = _items.FirstOrDefault(i => i.Key == m.Key);
                if (it != null) it.Game = m;
            }
        }
        // A game started or stopped: it slides into its section (once any open menu is closed).
        else if (_menu == null && _pad == null) Rebuild(false);
    }

    void BarInput(PadButton b)
    {
        var it = Cur;
        switch (b)
        {
            case PadButton.Left: SetFocus(_focus - 1); break;
            case PadButton.Right: SetFocus(_focus + 1); break;
            case PadButton.LB:
            case PadButton.RB:
                if (it == null) break;
                // Jump to the start of the previous/next section that has anything in it.
                int step = b == PadButton.LB ? -1 : 1;
                for (int g = it.Group + step; g >= 0 && g <= 3; g += step)
                {
                    int i = _items.FindIndex(x => x.Group == g);
                    if (i >= 0) { SetFocus(i); break; }
                }
                break;
            case PadButton.A: if (it != null) Activate(it); break;
            case PadButton.B: Dismiss(true); break;
            case PadButton.Down:
            case PadButton.Menu:
            case PadButton.X:
                if (it != null) Options(it);
                break;
        }
    }

    void Activate(BarItem it)
    {
        switch (it.Kind)
        {
            case ItemKind.Minimize:
                if (_current == null) { Toast("Nothing in focus to minimize"); return; }
                MinimizeWindow(_current, CurrentName());
                break;
            case ItemKind.Settings: OpenMenu(SettingsMenu(it)); break;
            case ItemKind.Blackout: _hub.StartBlackout(); break;
            case ItemKind.Game: ActivateGame(it.Game!); break;
            case ItemKind.Add: AddGames(); break;
            case ItemKind.Bluetooth: OpenMenu(BtMenu(it)); break;
            case ItemKind.Volume: OpenMenu(AudioMenu(it)); break;
            case ItemKind.Wifi: OpenMenu(WifiMenu(it)); break;
        }
    }

    void Options(BarItem it, bool instant = false)
    {
        if (MenuFor(it) is { } m) OpenMenu(m, instant);
    }

    /// <summary>The menu a tile opens: a game's options, or the menu of a settings/status tile. Null for the rest.</summary>
    DropMenu? MenuFor(BarItem it) => it.Kind switch
    {
        ItemKind.Game => GameMenu(it),
        ItemKind.Settings => SettingsMenu(it),
        ItemKind.Bluetooth => BtMenu(it),
        ItemKind.Volume => AudioMenu(it),
        ItemKind.Wifi => WifiMenu(it),
        _ => null,
    };

    static bool HasMenu(BarItem it) => it.Kind is ItemKind.Game or ItemKind.Settings or ItemKind.Bluetooth or ItemKind.Volume or ItemKind.Wifi;

    // ───────────────────────────── game actions ─────────────────────────────

    async void MinimizeWindow(WinInfo w, string name)
    {
        var h = w.Hwnd;
        _hubMinimized.Add(h);
        if (_current?.Hwnd == h) _current = null;
        Native.ShowWindowAsync(h, Native.SW_MINIMIZE);
        await Task.Delay(300);
        if (Native.IsWindow(h) && !Native.IsIconic(h))
        {
            Native.PostMessage(h, Native.WM_SYSCOMMAND, Native.SC_MINIMIZE, IntPtr.Zero);
            await Task.Delay(350);
        }
        if (Native.IsWindow(h) && !Native.IsIconic(h))
        {
            Native.ShowWindowAsync(h, Native.SW_FORCEMINIMIZE);
            await Task.Delay(300);
        }
        bool ok = !Native.IsWindow(h) || Native.IsIconic(h) || !Native.IsWindowVisible(h);
        if (!IsOpen) return;
        Native.MakeTopmost(_hwnd);
        Native.ForceForeground(_hwnd);
        if (_menu == null && _pad == null) Rebuild(false);
        var tile = _items.FirstOrDefault(i => i.Game?.Window?.Hwnd == h);
        if (tile != null) SetFocus(_items.IndexOf(tile));
        Toast(ok ? $"{name} minimized. Select it to jump back in." : $"Couldn't minimize {name}. If it runs as administrator, Tungsten needs to as well.");
    }

    async void ActivateGame(GameModel m) => await ActivateGameAsync(m);

    async Task ActivateGameAsync(GameModel m)
    {
        if (m.Window != null)
        {
            var h = m.Window.Hwnd;
            if (Native.IsIconic(h)) Native.ShowWindowAsync(h, Native.SW_RESTORE);
            Native.ForceForeground(h);
            _hubMinimized.Remove(h);
            Dismiss(false);
            // Restoring is asynchronous for fullscreen games; make sure it really ends up in front.
            for (int i = 0; i < 4; i++)
            {
                await Task.Delay(200);
                if (Native.GetForegroundWindow() == h) break;
                if (Native.IsIconic(h)) Native.ShowWindowAsync(h, Native.SW_RESTORE);
                Native.ForceForeground(h);
            }
        }
        else if (m.Pinned != null) Launch(m.Pinned.Entry);
    }

    void Launch(GameEntry e)
    {
        try
        {
            Native.AllowSetForegroundWindow(-1);
            string? dir = Path.GetExtension(e.Path).Equals(".exe", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(e.Path) : null;
            Elevation.Shell(e.Path, string.IsNullOrWhiteSpace(e.Arguments) ? null : e.Arguments, dir);
            Program.Log("Launched " + e.Path);
            Dismiss(false);
        }
        catch (Exception ex)
        {
            Program.Log($"Launch {e.Path}: {ex.Message}");
            Toast($"Couldn't start {e.Name}: {ex.Message}");
        }
    }

    void CloseApp(WinInfo w, string name, bool force)
    {
        try
        {
            if (force) Process.GetProcessById((int)w.Pid).Kill();
            else Native.PostMessage(w.Hwnd, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            Toast(force ? $"Force quit {name}" : $"Asked {name} to close");
            if (_current?.Hwnd == w.Hwnd) { _current = null; UpdateMinimizeState(); }
        }
        catch (Exception e) { Toast($"Couldn't close {name}: {e.Message}"); }
    }

    void AddGames()
    {
        _modal = true;
        try
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Add games to Tungsten",
                Filter = "Games and shortcuts (*.exe;*.lnk;*.url)|*.exe;*.lnk;*.url|All files (*.*)|*.*",
                DereferenceLinks = false,
                Multiselect = true,
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            };
            if (dlg.ShowDialog(this) != true) return;
            string? last = null;
            var added = new List<string>();
            foreach (var f in dlg.FileNames)
            {
                if (_hub.Config.Games.Any(g => string.Equals(g.Path, f, StringComparison.OrdinalIgnoreCase))) continue;
                var e = GameResolver.CreateEntry(f);
                _hub.Config.Games.Add(e);
                last = "g:" + e.Id;
                added.Add(e.Name);
            }
            _hub.SaveConfig();
            Rebuild(false);
            if (last != null) FocusKey(last);
            Toast(added.Count == 0 ? "Already in your bar" : $"Added {string.Join(", ", added)}");
        }
        catch (Exception e) { Program.Log("AddGames: " + e); Toast("Couldn't add that file"); }
        finally
        {
            _modal = false;
            if (IsOpen) { Native.MakeTopmost(_hwnd); Native.ForceForeground(_hwnd); Activate(); }
        }
    }

    bool IsRunning(GameEntry e) => _items.Any(x => x.Game?.Pinned?.Entry == e && x.Group == 1);

    /// <summary>
    /// Config index of the nearest pinned game on that side in the same section (running or not), or -1.
    /// Games only reorder within their section, so that is the tile they visibly swap with.
    /// </summary>
    int SectionNeighbour(GameEntry e, int dir)
    {
        var list = _hub.Config.Games;
        int i = list.IndexOf(e);
        if (i < 0) return -1;
        bool running = IsRunning(e);
        for (int j = i + dir; j >= 0 && j < list.Count; j += dir)
            if (IsRunning(list[j]) == running) return j;
        return -1;
    }

    void MoveGame(GameEntry e, int dir)
    {
        var list = _hub.Config.Games;
        int i = list.IndexOf(e), j = SectionNeighbour(e, dir);
        if (i < 0 || j < 0) return;
        (list[i], list[j]) = (list[j], list[i]);
        _hub.SaveConfig();
        Rebuild(false);
    }

    /// <summary>
    /// Games found putting themselves back on the monitor set in their own settings, by exe (or name), this session.
    /// GTA V does it whenever it has focus, so no move from outside can stick; the menu then says so instead.
    /// </summary>
    static readonly HashSet<string> _keepsMonitor = new(StringComparer.OrdinalIgnoreCase);

    static string MonitorKey(GameModel g, WinInfo w) => w.Exe ?? g.Name;

    static string KeepsMonitorMessage(GameModel g, WinInfo w) =>
        g.Name.Contains("Grand Theft Auto", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(w.Exe ?? "").StartsWith("GTA5", StringComparison.OrdinalIgnoreCase)
            ? $"{g.Name} keeps itself on the monitor set in its own settings. To move it, change Settings > Graphics > Output Monitor in the game."
            : $"{g.Name} keeps itself on the monitor set in its own settings. To move it, change the monitor in the game's display settings.";

    /// <summary>
    /// Sends a running game to the next display (with two, the other one, and back again next time),
    /// then brings it to the front there and closes the guide.
    /// </summary>
    async void MoveToOtherMonitor(GameModel g)
    {
        var w = g.Window;
        if (w == null) return;
        var h = w.Hwnd;
        if (_keepsMonitor.Contains(MonitorKey(g, w))) { Toast(KeepsMonitorMessage(g, w), 6); return; }
        var pair = Native.OtherMonitor(h);
        if (pair == null) { Toast("Only one monitor is connected"); return; }
        var (src, dst) = pair.Value;
        // Off the UI thread: moving another process's window waits for that process to respond.
        Task<bool> Move() => Task.Run(() =>
        {
            try { return Native.MoveToMonitor(h, src, dst); }
            catch (Exception e) { Program.Log("Move to monitor: " + e.Message); return false; }
        });
        bool ok = await Move();
        Program.Log($"Move '{g.Name}' to monitor at {dst.Bounds.Left},{dst.Bounds.Top}: {(ok ? "ok" : "failed")}");
        if (!ok)
        {
            if (!IsOpen) return;
            bool admin = !Elevation.IsElevated && Elevation.IsProcessElevated(w.Pid);
            Toast(admin ? $"Couldn't move {g.Name} - it runs as administrator, so turn on Admin mode in Settings"
                        : $"Couldn't move {g.Name}. If it uses exclusive fullscreen, switch it to borderless or windowed.");
            return;
        }

        // Bring it to the front there. Some games then put themselves straight back on the monitor in their own
        // settings when they get focus (GTA V within ~50 ms), so check it stayed, and if not move it once more now
        // that it has focus, for those that only do it as they're activated.
        await ActivateGameAsync(g);
        for (int attempt = 1; ; attempt++)
        {
            await Task.Delay(400);
            if (!Native.IsWindow(h) || Native.MonitorFromWindow(h, 2) != src.Handle) return; // it stayed (or has gone)
            if (attempt == 2) break;
            Program.Log($"'{g.Name}' moved itself back when focused - moving it again");
            await Move();
        }
        Program.Log($"'{g.Name}' keeps itself on its own monitor setting - not moving it again this session");
        _keepsMonitor.Add(MonitorKey(g, w));
        // The guide closed as the game came to the front, and Windows holds back notifications over fullscreen games,
        // so open the guide again to say why, unless you've gone to something else meanwhile.
        if (IsOpen || Native.GetForegroundWindow() != h) return;
        Open();
        Toast(KeepsMonitorMessage(g, w), 6);
    }

    void Unpin(GameEntry e)
    {
        _hub.Config.Games.Remove(e);
        _resolved.Remove(e.Id);
        _hub.SaveConfig();
        CloseMenu();
        int at = _focus;
        Rebuild(false);
        if (Cur?.Key == "g:" + e.Id || Cur == null) SetFocus(at);
        Toast($"Unpinned {e.Name}");
    }

    void Pin(GameModel m)
    {
        if (m.Exe == null) { Toast("Can't pin this one - pick it with + instead"); return; }
        var e = new GameEntry { Name = m.Name, Path = m.Exe };
        _hub.Config.Games.Add(e);
        _hub.SaveConfig();
        CloseMenu();
        Rebuild(false);
        FocusKey("g:" + e.Id);
        Toast($"Pinned {m.Name}");
    }

    static void Shell(string uri)
    {
        try { Elevation.Shell(uri); }
        catch (Exception e) { Program.Log("Shell " + uri + ": " + e.Message); }
    }

    // ───────────────────────────── dropdown menus ─────────────────────────────

    DropMenu SettingsMenu(BarItem anchor) => new()
    {
        Kind = "settings", Title = "Settings", Width = 360, AnchorKey = anchor.Key,
        Build = () =>
        {
            var cur = _current;
            string cn = cur != null ? CurrentName() : "";
            var c = _hub.Config;
            return new List<MItem>
            {
                new() { Key = "mouse", Glyph = "\uE962", Label = _hub.MouseMode ? "Stop Mouse Mode" : "Start Mouse Mode", KeepOpen = true, A = () => _hub.SetMouseMode(!_hub.MouseMode) },
                new() { Key = "close", Glyph = "\uE711", Label = cur != null ? $"Close {cn}" : "Close game", Enabled = cur != null, A = () => CloseApp(cur!, cn, false) },
                new() { Key = "kill", Glyph = "\uE7BA", Label = cur != null ? $"Force quit {cn}" : "Force quit game", Enabled = cur != null, A = () => CloseApp(cur!, cn, true) },
                new() { Key = "h", Header = true, Label = "Tungsten" },
                new() { Key = "startup", Glyph = "\uE823", Label = "Start with Windows", Detail = c.StartWithWindows ? "On" : "Off", KeepOpen = true, A = () => _hub.SetStartup(!c.StartWithWindows) },
                new() { Key = "guard", Glyph = "\uE72E", Label = "Block Windows controller bar", Detail = c.BlockGameBar ? "On" : "Off", KeepOpen = true, A = () => _hub.SetBlockGameBar(!c.BlockGameBar) },
                new() { Key = "admin", Glyph = "\uE7EF", Label = "Admin mode", Detail = Elevation.IsElevated ? "On" : "Off", A = () => { Dismiss(false); _hub.SetAdminMode(!Elevation.IsElevated); } },
                new() { Key = "test", Glyph = "\uE7FC", Label = "Controller test", A = () => { Dismiss(false); _hub.ShowTest(); } },
                new() { Key = "ws", Glyph = "\uE713", Label = "Windows Settings", A = () => { Dismiss(false); Shell("ms-settings:"); } },
                new() { Key = "quit", Glyph = "\uE7E8", Label = "Quit Tungsten", A = () => { Dismiss(true); _hub.Quit(); } },
            };
        },
    };

    DropMenu GameMenu(BarItem anchor)
    {
        string key = anchor.Key;
        return new DropMenu
        {
            Kind = "game", Title = anchor.Game!.Name, Width = 320, AnchorKey = key,
            Build = () =>
            {
                var g = _items.FirstOrDefault(i => i.Key == key)?.Game ?? anchor.Game!;
                var l = new List<MItem>();
                var w = g.Window;
                // Directly under Play / Switch to. Only a running game has a window to move.
                var monitor = new MItem
                {
                    Key = "monitor", Glyph = "\uEBC6", Label = "Move to other monitor",
                    Enabled = w != null && Native.Monitors().Count > 1, A = () => MoveToOtherMonitor(g),
                    // A game that keeps itself on its own monitor setting: picking it explains rather than flickers.
                    Detail = w != null && _keepsMonitor.Contains(MonitorKey(g, w)) ? "Set in game" : "",
                };
                if (w != null)
                {
                    l.Add(new MItem { Key = "resume", Glyph = "\uE768", Label = w.Minimized ? "Resume" : "Switch to", A = () => ActivateGame(g) });
                    l.Add(monitor);
                    if (!w.Minimized) l.Add(new MItem { Key = "min", Glyph = MinimizeGlyph, Label = "Minimize", A = () => MinimizeWindow(w, g.Name) });
                }
                else if (g.Pinned != null)
                {
                    l.Add(new MItem { Key = "play", Glyph = "\uE768", Label = "Play", A = () => Launch(g.Pinned.Entry) });
                    l.Add(monitor);
                }

                if (g.Pinned != null)
                {
                    var e = g.Pinned.Entry;
                    l.Add(new MItem { Key = "left", Glyph = "\uE76B", Label = "Move left", Enabled = SectionNeighbour(e, -1) >= 0, KeepOpen = true, A = () => MoveGame(e, -1) });
                    l.Add(new MItem { Key = "right", Glyph = "\uE76C", Label = "Move right", Enabled = SectionNeighbour(e, 1) >= 0, KeepOpen = true, A = () => MoveGame(e, 1) });
                    l.Add(new MItem { Key = "folder", Glyph = "\uE838", Label = "Show file location", A = () => { Dismiss(false); try { Elevation.Shell("explorer.exe", $"/select,\"{e.Path}\""); } catch { } } });
                    l.Add(new MItem { Key = "unpin", Glyph = "\uE77A", Label = "Unpin from bar", A = () => Unpin(e) });
                }
                else l.Add(new MItem { Key = "pin", Glyph = "\uE718", Label = "Pin to bar", A = () => Pin(g) });

                if (w != null)
                {
                    l.Add(new MItem { Key = "close", Glyph = "\uE711", Label = "Close game", A = () => CloseApp(w, g.Name, false) });
                    l.Add(new MItem { Key = "kill", Glyph = "\uE7BA", Label = "Force quit", A = () => CloseApp(w, g.Name, true) });
                }
                return l;
            },
        };
    }

    DropMenu BtMenu(BarItem anchor)
    {
        _hub.Bt.Start();
        return new DropMenu
        {
            Kind = "bt", Title = "Bluetooth", Width = 410, AnchorKey = anchor.Key,
            Status = () => (_hub.Bt.Active && _hub.Bt.RadioOn != false, _hub.Bt.Message ?? (_hub.Bt.RadioOn == false ? "Off" : "Scanning")),
            Closed = () => _hub.Bt.Stop(),
            Build = BuildBt,
        };
    }

    static string BtGlyph(BtDevice d)
    {
        var n = d.Name.ToLowerInvariant();
        if (n.Contains("controller") || n.Contains("gamepad") || n.Contains("xbox") || n.Contains("8bitdo") || n.Contains("dualsense") || n.Contains("dualshock")) return "\uE7FC";
        if (n.Contains("mouse") || n.Contains("viper") || n.Contains("mx ")) return "\uE962";
        if (n.Contains("keyboard") || n.Contains("keys")) return "\uE765";
        if (n.Contains("airpods") || n.Contains("buds") || n.Contains("headphone") || n.Contains("headset") || n.Contains("wh-") || n.Contains("wf-") || d.Major == 4) return "\uE7F6";
        if (d.Major == 2 || n.Contains("iphone") || n.Contains("phone") || n.Contains("galaxy") || n.Contains("pixel")) return "\uE8EA";
        if (d.Major == 1) return "\uE7F8";
        return "\uE702";
    }

    List<MItem> BuildBt()
    {
        var bt = _hub.Bt;
        var l = new List<MItem>
        {
            new() { Key = "radio", Glyph = "\uE702", Label = "Bluetooth", Detail = bt.RadioOn switch { true => "On", false => "Off", _ => "" }, Enabled = bt.HasRadio, KeepOpen = true, A = bt.ToggleRadio },
        };
        if (bt.RadioOn != false)
        {
            var devs = bt.Snapshot().Where(d => !string.IsNullOrWhiteSpace(d.Name)).ToList();
            devs = devs.Where(d => !(d.IsLe && !d.Paired && devs.Any(o => o != d && o.Name == d.Name && (o.Paired || !o.IsLe)))).ToList();
            var paired = devs.Where(d => d.Paired).GroupBy(d => d.Name).Select(g => g.OrderByDescending(d => d.Connected).ThenBy(d => d.IsLe).First())
                .OrderByDescending(d => d.Connected).ThenBy(d => d.Name).ToList();
            var avail = devs.Where(d => !d.Paired).GroupBy(d => d.Name).Select(g => g.OrderByDescending(d => d.Rssi ?? -999).First())
                .OrderByDescending(d => d.Rssi ?? -999).Take(16).ToList();

            if (paired.Count > 0)
            {
                l.Add(new MItem { Key = "h1", Header = true, Label = "My devices" });
                l.AddRange(paired.Select(BtItem));
            }
            l.Add(new MItem { Key = "h2", Header = true, Label = "Nearby" });
            if (avail.Count == 0) l.Add(new MItem { Key = "none", Glyph = "\uE895", Label = "Looking for devices…", Enabled = false });
            else l.AddRange(avail.Select(BtItem));
        }
        l.Add(new MItem { Key = "more", Glyph = "\uE713", Label = "More Bluetooth settings", A = () => { Dismiss(false); Shell("ms-settings:bluetooth"); } });
        return l;
    }

    MItem BtItem(BtDevice d) => new()
    {
        Key = "d:" + d.Name + (d.Paired ? ":p" : ""),
        Glyph = BtGlyph(d),
        Label = d.Name,
        Detail = d.Status ?? (d.Connected ? "Connected" : d.Paired ? "Not connected" : "Pair"),
        DetailBrush = d.Status == null && d.Connected ? Ui.Green : null,
        KeepOpen = true,
        A = () => _hub.Bt.Toggle(d),
        Y = d.Paired ? () => _hub.Bt.Forget(d) : null,
    };

    DropMenu AudioMenu(BarItem anchor)
    {
        _hub.Audio.Start();
        return new DropMenu
        {
            Kind = "audio", Title = "Volume", Width = 430, MaxListHeight = 620, AnchorKey = anchor.Key,
            Status = () => (false, _hub.Audio.Message),
            Closed = () => _hub.Audio.Stop(),
            Build = BuildAudio,
        };
    }

    List<MItem> BuildAudio()
    {
        var audio = _hub.Audio;
        var items = new List<MItem>
        {
            new() { Key = "volume", Glyph = "\uE767", Label = "Volume", Detail = $"{audio.Volume}%", Enabled = audio.HasOutput,
                KeepOpen = true, Control = AudioSlider, Adjust = direction => { audio.ChangeVolume(direction * 5); UpdateAudioVolume(); } },
            new() { Key = "mute", Glyph = audio.Muted ? "\uE74F" : "\uE767", Label = "Mute", Detail = audio.Muted ? "On" : "Off",
                Enabled = audio.HasOutput, KeepOpen = true, A = audio.ToggleMute },
            new() { Key = "outputs", Header = true, Label = "Output device" },
        };
        foreach (var output in audio.Outputs)
        {
            string id = output.Id;
            items.Add(new MItem { Key = "output:" + id, Glyph = output.IsDefault ? "\uE73E" : "\uE767", Label = output.Name,
                Detail = output.IsDefault ? "Selected" : "", DetailBrush = output.IsDefault ? Ui.Green : null,
                KeepOpen = true, A = () => audio.Select(id) });
        }
        if (audio.Outputs.Count == 0) items.Add(new MItem { Key = "empty", Label = "No audio outputs connected", Enabled = false });
        items.Add(new MItem { Key = "more", Glyph = "\uE713", Label = "More sound settings", A = () => { Dismiss(false); Shell("ms-settings:sound"); } });
        return items;
    }

    FrameworkElement AudioSlider()
    {
        var slider = new Slider
        {
            Minimum = 0, Maximum = 100, Value = _hub.Audio.Volume, TickFrequency = 1, IsSnapToTickEnabled = true,
            SmallChange = 5, LargeChange = 10, IsMoveToPointEnabled = true, Focusable = false,
            IsEnabled = _hub.Audio.HasOutput, VerticalAlignment = VerticalAlignment.Center,
            Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse("""
                <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="{x:Type Slider}">
                  <Grid Height="24" Margin="0,0,8,0" Background="Transparent">
                    <Track x:Name="PART_Track" Minimum="{TemplateBinding Minimum}" Maximum="{TemplateBinding Maximum}"
                        Value="{TemplateBinding Value}" Orientation="Horizontal">
                      <Track.DecreaseRepeatButton>
                        <RepeatButton Command="{x:Static Slider.DecreaseLarge}" Focusable="False">
                          <RepeatButton.Template><ControlTemplate TargetType="RepeatButton"><Border Height="4" CornerRadius="2" Background="#7CD86E"/></ControlTemplate></RepeatButton.Template>
                        </RepeatButton>
                      </Track.DecreaseRepeatButton>
                      <Track.Thumb>
                        <Thumb Width="16" Height="16" Focusable="False">
                          <Thumb.Template><ControlTemplate TargetType="Thumb"><Border CornerRadius="8" Background="#7CD86E" BorderBrush="#30572A" BorderThickness="1"/></ControlTemplate></Thumb.Template>
                        </Thumb>
                      </Track.Thumb>
                      <Track.IncreaseRepeatButton>
                        <RepeatButton Command="{x:Static Slider.IncreaseLarge}" Focusable="False">
                          <RepeatButton.Template><ControlTemplate TargetType="RepeatButton"><Border Height="4" CornerRadius="2" Background="#747576"/></ControlTemplate></RepeatButton.Template>
                        </RepeatButton>
                      </Track.IncreaseRepeatButton>
                    </Track>
                  </Grid>
                </ControlTemplate>
                """),
        };
        System.Windows.Automation.AutomationProperties.SetName(slider, "Output volume");
        slider.ValueChanged += (_, _) =>
        {
            if (_updatingAudioSlider) return;
            _menuTouched = true;
            int volumeRow = _menu?.Items.FindIndex(item => item.Key == "volume") ?? -1;
            if (volumeRow >= 0) SetMenuFocus(volumeRow);
            _hub.Audio.SetVolume((int)Math.Round(slider.Value));
            UpdateAudioVolume();
        };
        _audioSlider = slider;
        return slider;
    }

    void UpdateAudioVolume()
    {
        if (_menu?.Kind != "audio") return;
        foreach (var row in _rows.Where(r => r.item.Key == "volume"))
            row.d.Text = row.item.Detail = $"{_hub.Audio.Volume}%";
        if (_audioSlider == null) return;
        _updatingAudioSlider = true;
        try { _audioSlider.Value = _hub.Audio.Volume; }
        finally { _updatingAudioSlider = false; }
    }

    DropMenu WifiMenu(BarItem anchor)
    {
        _hub.Wifi.Start();
        return new DropMenu
        {
            Kind = "wifi", Title = "Wi-Fi", Width = 410, AnchorKey = anchor.Key,
            Status = () => (_hub.Wifi.Scanning, _hub.Wifi.Message ?? (_hub.Wifi.Scanning ? "Scanning" : "Live")),
            Closed = () => _hub.Wifi.Stop(),
            Build = BuildWifi,
        };
    }

    List<MItem> BuildWifi()
    {
        var w = _hub.Wifi;
        var l = new List<MItem>
        {
            new() { Key = "radio", Glyph = "\uE701", Label = "Wi-Fi", Detail = w.RadioOn switch { true => "On", false => "Off", _ => "" }, Enabled = w.HasRadio, KeepOpen = true, A = w.ToggleRadio },
        };
        if (w.RadioOn != false)
        {
            if (w.Networks.Count == 0)
                l.Add(new MItem { Key = "none", Glyph = "\uE895", Label = "Looking for networks…", Enabled = false });
            foreach (var n in w.Networks)
            {
                bool connected = n.Ssid == w.ConnectedSsid;
                var st = w.Status.GetValueOrDefault(n.Ssid);
                l.Add(new MItem
                {
                    Key = "n:" + n.Ssid,
                    Glyph = n.Bars switch { <= 1 => "\uE872", 2 => "\uE873", 3 => "\uE874", _ => "\uE701" },
                    Label = n.Ssid,
                    Detail = st ?? (connected ? "Connected" : n.Secured ? "Secured" : "Open"),
                    DetailBrush = st == null && connected ? Ui.Green : null,
                    KeepOpen = true,
                    A = () => WifiSelect(n),
                });
            }
        }
        l.Add(new MItem { Key = "more", Glyph = "\uE713", Label = "More Wi-Fi settings", A = () => { Dismiss(false); Shell("ms-settings:network-wifi"); } });
        return l;
    }

    async void WifiSelect(WifiNet n)
    {
        var w = _hub.Wifi;
        if (n.Ssid == w.ConnectedSsid) { w.Disconnect(); return; }
        if (n.Enterprise)
        {
            Toast("That network needs a username. Opening Windows Wi-Fi settings.");
            Dismiss(false);
            Shell("ms-settings:network-wifi");
            return;
        }
        if (!n.Secured || w.HasProfile(n.Ssid))
        {
            var r = await w.Connect(n, null);
            if (r == WiFiConnectionStatus.Success) { Toast($"Connected to {n.Ssid}"); return; }
            if (!n.Secured || r != WiFiConnectionStatus.InvalidCredential) return;
        }
        AskPassword(n, "");
    }

    void AskPassword(WifiNet n, string error)
    {
        ShowPad($"Password for {n.Ssid}", error, async pw =>
        {
            ClosePad();
            var r = await _hub.Wifi.Connect(n, pw);
            if (r == WiFiConnectionStatus.Success) Toast($"Connected to {n.Ssid}");
            else if (r == WiFiConnectionStatus.InvalidCredential && IsOpen && _menu?.Kind == "wifi") AskPassword(n, "That password didn't work. Try again.");
        });
    }

    void QueueMenuRefresh(string kind)
    {
        if (_menu?.Kind == kind && !_menuRefresh.IsEnabled) _menuRefresh.Start();
    }

    /// <param name="instant">Swap in place, with no way out for the old menu or way in for this one (the bumpers moving
    /// between tiles with a menu open).</param>
    void OpenMenu(DropMenu m, bool instant = false)
    {
        CloseMenu(animate: !instant); // a menu opening from another one's row: the old one goes as this one comes
        _menu = m;
        _menuFocus = -1;
        _menuTouched = false;

        var header = new Grid { Margin = new Thickness(10, 8, 10, 12) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = Ui.Text(m.Title, 16, Ui.Fg, FontWeights.SemiBold);
        title.FontFamily = Ui.Display;
        header.Children.Add(title);
        var statusRow = H();
        statusRow.VerticalAlignment = VerticalAlignment.Center;
        var spin = Ui.Glyph("\uE72C", 12, Ui.Fg2);
        var rot = new RotateTransform();
        spin.RenderTransform = rot;
        spin.RenderTransformOrigin = new Point(0.5, 0.5);
        rot.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever });
        _menuSpinner = spin;
        _menuStatus = Ui.Text("", 12, Ui.Fg2);
        _menuStatus.Margin = new Thickness(6, 0, 0, 0);
        _menuStatus.MaxWidth = m.Width - 140;
        statusRow.Children.Add(spin);
        statusRow.Children.Add(_menuStatus);
        Grid.SetColumn(statusRow, 1);
        header.Children.Add(statusRow);

        _menuList = new StackPanel();
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            MaxHeight = Math.Min(m.MaxListHeight, Math.Max(100, _root.ActualHeight - 240)), Content = _menuList, Focusable = false };

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(new Border { Height = 1, Background = Ui.B(0x1FFFFFFF), Margin = new Thickness(4, 0, 4, 6) });
        stack.Children.Add(scroll);

        // Springs out of its tile from 80% as it fades in (MenuMotion; PositionMenu sets the scale origin).
        double from = instant ? 1 : MenuMotion.ScaleIn;
        var scale = new ScaleTransform(from, from);
        _menuScale = scale;
        _menuView = new Border
        {
            // Rows keep a 1px margin below them, so 7 + 1 matches the 8px at the sides.
            Width = m.Width, CornerRadius = new CornerRadius(16), Padding = new Thickness(8, 8, 8, 7),
            Background = Ui.B(0xF7232426),
            BorderBrush = Ui.Stroke, BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 36, ShadowDepth = 8, Opacity = 0.55, Color = Colors.Black, Direction = 270 },
            Child = stack, RenderTransform = scale, Opacity = instant ? 1 : 0,
        };
        _menuView.MouseLeftButtonDown += (_, e) => e.Handled = true;
        _layer.Children.Add(_menuView);
        RenderMenuItems(false);
        PositionMenu();
        if (instant) return;
        _menuView.BeginAnimation(OpacityProperty, Ui.Anim(1, MenuMotion.FadeIn, Bezier.EaseOut, from: 0));
        var grow = Ui.Anim(1, MenuMotion.Grow.Duration, MenuMotion.Grow, from: MenuMotion.ScaleIn);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
    }

    void RenderMenuItems(bool preserve)
    {
        if (_menu == null || _menuList == null) return;
        // Do not replace the slider while the mouse is dragging it.
        if (_menu.Kind == "audio" && _audioSlider?.IsMouseCaptureWithin == true) { UpdateAudioVolume(); return; }
        // Until the user moves, keep focus on the first selectable row even while the list loads/refreshes.
        if (!_menuTouched) preserve = false;
        string? key = preserve && _menuFocus >= 0 && _menuFocus < _menu.Items.Count ? _menu.Items[_menuFocus].Key : null;
        int oldIdx = _menuFocus;
        _menu.Items = _menu.Build();
        _menuList.Children.Clear();
        _rows.Clear();
        foreach (var item in _menu.Items)
        {
            Border row;
            TextBlock g, l, d;
            if (item.Header)
            {
                l = Ui.Text(item.Label.ToUpperInvariant(), 11, Ui.Fg3, FontWeights.SemiBold);
                g = new TextBlock(); d = new TextBlock();
                row = new Border { Padding = new Thickness(12, 10, 12, 4), Child = l };
            }
            else
            {
                g = Ui.Glyph(item.Glyph, 17, Ui.Fg);
                l = Ui.Text(item.Label, 14.5, Ui.Fg);
                l.TextTrimming = TextTrimming.CharacterEllipsis;
                l.ToolTip = item.Label;
                d = Ui.Text(item.Detail, 12.5, item.DetailBrush ?? Ui.Fg2);
                d.Margin = new Thickness(10, 0, 0, 0);
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.HorizontalAlignment = HorizontalAlignment.Left;
                if (item.Glyph == MinimizeGlyph)
                {
                    // Same size/weight as the 17px menu glyphs; follows the glyph colour when the row is focused.
                    g.Text = "";
                    var icon = MinimizeIcon(box: 18, ink: 15.5, stroke: 1.15);
                    icon.HorizontalAlignment = HorizontalAlignment.Left;
                    icon.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(TextBlock.Foreground)) { Source = g });
                    grid.Children.Add(icon);
                }
                grid.Children.Add(g);
                Grid.SetColumn(l, 1); grid.Children.Add(l);
                Grid.SetColumn(d, 2); grid.Children.Add(d);
                if (item.Control != null)
                {
                    grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) });
                    grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) });
                    var control = item.Control();
                    Grid.SetRow(control, 1); Grid.SetColumn(control, 1); Grid.SetColumnSpan(control, 2);
                    grid.Children.Add(control);
                }
                row = new Border
                {
                    Height = item.Control != null ? 76 : 44, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(0, 1, 0, 1),
                    Background = Brushes.Transparent, Child = grid, Opacity = item.Enabled ? 1 : 0.4, Cursor = Cursors.Hand,
                };
                var captured = item;
                row.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    int i = _menu?.Items.IndexOf(captured) ?? -1;
                    if (i >= 0 && captured.Focusable) { _menuTouched = true; SetMenuFocus(i); MenuInput(PadButton.A); }
                };
            }
            _rows.Add((row, g, l, d, item));
            _menuList.Children.Add(row);
        }

        int idx = key != null ? _menu.Items.FindIndex(i => i.Key == key && i.Focusable) : -1;
        if (idx < 0 && preserve && oldIdx >= 0)
        {
            for (int dlt = 0; dlt < _menu.Items.Count && idx < 0; dlt++)
            {
                int a = oldIdx + dlt, b = oldIdx - dlt;
                if (a < _menu.Items.Count && _menu.Items[a].Focusable) idx = a;
                else if (b >= 0 && b < _menu.Items.Count && _menu.Items[b].Focusable) idx = b;
            }
        }
        if (idx < 0) idx = _menu.Items.FindIndex(i => i.Focusable);
        _menuFocus = -1;
        SetMenuFocus(idx);

        var (busy, st) = _menu.Status?.Invoke() ?? (false, null);
        if (_menuStatus != null) _menuStatus.Text = st ?? "";
        if (_menuSpinner != null) _menuSpinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    void SetMenuFocus(int idx)
    {
        if (_menuFocus >= 0 && _menuFocus < _rows.Count)
        {
            var (row, g, l, d, item) = _rows[_menuFocus];
            row.Background = Brushes.Transparent;
            g.Foreground = Ui.Fg; l.Foreground = Ui.Fg; d.Foreground = item.DetailBrush ?? Ui.Fg2;
        }
        _menuFocus = idx;
        if (idx >= 0 && idx < _rows.Count)
        {
            var (row, g, l, d, item) = _rows[idx];
            row.Background = Ui.Fg;
            g.Foreground = Ui.Black; l.Foreground = Ui.Black;
            d.Foreground = item.DetailBrush == Ui.Green ? Ui.DarkGreen : Ui.Ink2;
            row.BringIntoView();
        }
    }

    /// <param name="animate">Slide along with a tile that is moving (Move left/right) instead of jumping.</param>
    double FullBarBottom() => _chrome.TranslatePoint(new Point(0, _chrome.FullHeight), _layer).Y - _shellShift.Y;

    void PositionMenu(bool animate = false)
    {
        if (_menu == null || _menuView == null) return;
        var anchor = _items.FirstOrDefault(i => i.Key == _menu.AnchorKey) ?? Cur;
        if (anchor == null) return;
        _root.UpdateLayout();
        // Use where the tile ends up (game tiles may still be sliding) and where the bar ends up (it slides in on open).
        var pt = anchor.Group is 1 or 2
            ? _games.TranslatePoint(new Point(anchor.Left + anchor.Root.Margin.Left + anchor.Root.ActualWidth / 2, 0), _layer)
            : anchor.Root.TranslatePoint(new Point(anchor.Root.ActualWidth / 2, 0), _layer);
        double bottom = FullBarBottom();
        double left = Math.Clamp(pt.X - _menu.Width / 2, 16, Math.Max(16, _layer.ActualWidth - _menu.Width - 16));
        double was = Canvas.GetLeft(_menuView);
        if (animate && !double.IsNaN(was)) Tween(_menuView, Canvas.LeftProperty, left, MoveTime, Bounce(left - was), TimeSpan.Zero);
        else { _menuView.BeginAnimation(Canvas.LeftProperty, null); Canvas.SetLeft(_menuView, left); }
        Canvas.SetTop(_menuView, bottom + 12);
        // Scale from the tile: its centre horizontally, the menu's top edge vertically, so it grows downwards and
        // its top edge stays put (12px below the bar) even as the spring overshoots.
        if (_menuScale != null)
        {
            _menuScale.CenterX = Math.Clamp(pt.X - left, 0, _menu.Width);
            _menuScale.CenterY = 0;
        }
    }

    void CloseMenu(bool animate = true)
    {
        if (_menu == null) return;
        var m = _menu;
        _menu = null;
        _audioSlider = null;
        _rows.Clear();
        _menuFocus = -1;
        var view = _menuView;
        var scale = _menuScale;
        _menuView = null;
        _menuScale = null;
        _menuList = null;
        if (view != null)
        {
            if (animate)
            {
                // Back into its tile: from wherever it had got to, shrinks to 88% about the point it grew from as it fades.
                view.IsHitTestVisible = false;
                var fade = Ui.Anim(0, MenuMotion.Out, Bezier.EaseIn);
                fade.Completed += (_, _) => _layer.Children.Remove(view);
                view.BeginAnimation(OpacityProperty, fade);
                if (scale != null)
                {
                    var shrink = Ui.Anim(MenuMotion.ScaleOut, MenuMotion.Out, Bezier.EaseIn);
                    scale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
                    scale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
                }
            }
            else _layer.Children.Remove(view);
        }
        try { m.Closed?.Invoke(); } catch (Exception e) { Program.Log("menu closed: " + e.Message); }
    }

    void MenuInput(PadButton b)
    {
        var m = _menu!;
        switch (b)
        {
            case PadButton.Up:
            case PadButton.Down:
                int dir = b == PadButton.Up ? -1 : 1;
                _menuTouched = true;
                for (int i = _menuFocus + dir; i >= 0 && i < m.Items.Count; i += dir)
                    if (m.Items[i].Focusable) { SetMenuFocus(i); break; }
                break;
            case PadButton.A:
            {
                if (_menuFocus < 0 || _menuFocus >= m.Items.Count) break;
                var it = m.Items[_menuFocus];
                if (!it.Focusable) break;
                it.A?.Invoke();
                if (_menu != m) break; // the action replaced or closed the menu
                if (it.KeepOpen) RenderMenuItems(true); else CloseMenu();
                break;
            }
            case PadButton.Y:
            {
                if (_menuFocus < 0 || _menuFocus >= m.Items.Count) break;
                var it = m.Items[_menuFocus];
                if (it.Y == null) break;
                it.Y();
                if (_menu == m) RenderMenuItems(true);
                break;
            }
            case PadButton.B:
            case PadButton.Menu:
                CloseMenu();
                break;
            case PadButton.LB:
            case PadButton.RB:
            {
                // Step to the previous/next tile that has a menu and show its menu in place of this one, at once:
                // browsing with a menu open doesn't play the way out and back in, only closing it does.
                int step = b == PadButton.LB ? -1 : 1;
                int at = _items.FindIndex(x => x.Key == m.AnchorKey);
                if (at < 0) at = _focus;
                for (int i = at + step; i >= 0 && i < _items.Count; i += step)
                {
                    if (!HasMenu(_items[i])) continue;
                    SetFocus(i);
                    Options(_items[i], instant: true);
                    break;
                }
                break;
            }
            case PadButton.Left:
            case PadButton.Right:
                if (_menuFocus >= 0 && _menuFocus < m.Items.Count && m.Items[_menuFocus].Adjust is { } adjust)
                {
                    _menuTouched = true;
                    adjust(b == PadButton.Left ? -1 : 1);
                    break;
                }
                CloseMenu();
                SetFocus(_focus + (b == PadButton.Left ? -1 : 1));
                break;
        }
    }

    // ───────────────────────────── on-screen keyboard ─────────────────────────────

    static readonly string[][] Layers =
    {
        new[] { "1234567890", "qwertyuiop", "asdfghjkl@", "zxcvbnm-_." },
        new[] { "!@#$%^&*()", "-_=+[]{}\\|", ";:'\",.<>/?", "`~€£¥§°•¡¿" },
    };

    void ShowPad(string title, string error, Action<string> done)
    {
        if (_pad != null) ClosePad();
        _pad = new PadState { Title = title, Error = error, Done = done };
        var p = _pad;

        var titleText = Ui.Text(title, 18, Ui.Fg, FontWeights.SemiBold);
        titleText.FontFamily = Ui.Display;
        var errText = Ui.Text(error, 13, Ui.Red);
        errText.Visibility = string.IsNullOrEmpty(error) ? Visibility.Collapsed : Visibility.Visible;
        errText.Margin = new Thickness(0, 4, 0, 0);

        p.Field = Ui.Text("", 18, Ui.Fg);
        var field = new Border
        {
            Height = 50, CornerRadius = new CornerRadius(10), Background = Ui.B(0x16FFFFFF), BorderBrush = Ui.Stroke,
            BorderThickness = new Thickness(1), Padding = new Thickness(16, 0, 16, 0), Margin = new Thickness(0, 14, 0, 14), Child = p.Field,
        };

        p.Keys = new Grid();
        for (int c = 0; c < 10; c++) p.Keys.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
        for (int r = 0; r < 5; r++) p.Keys.RowDefinitions.Add(new RowDefinition { Height = new GridLength(52) });

        var stack = new StackPanel();
        stack.Children.Add(titleText);
        stack.Children.Add(errText);
        stack.Children.Add(field);
        stack.Children.Add(p.Keys);

        p.View = new Border
        {
            CornerRadius = new CornerRadius(18), Padding = new Thickness(22, 18, 22, 22), // bottom matches the sides
            Background = Ui.B(0xFA232426),
            BorderBrush = Ui.Stroke, BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 40, ShadowDepth = 10, Opacity = 0.6, Color = Colors.Black, Direction = 270 },
            Child = stack, Opacity = 0,
        };
        p.View.MouseLeftButtonDown += (_, e) => e.Handled = true;
        if (_menuView != null) _menuView.Visibility = Visibility.Collapsed;
        _layer.Children.Add(p.View);
        BuildPadKeys();
        UpdatePadField();
        _root.UpdateLayout();
        double bottom = FullBarBottom();
        Canvas.SetLeft(p.View, Math.Max(16, (_layer.ActualWidth - p.View.ActualWidth) / 2));
        Canvas.SetTop(p.View, bottom + 14);
        Ui.Anim(p.View, OpacityProperty, 1, 150);
    }

    void BuildPadKeys()
    {
        var p = _pad!;
        p.Keys.Children.Clear();
        p.KeyList.Clear();
        var rows = Layers[p.Layer];
        for (int r = 0; r < 4; r++)
            for (int c = 0; c < 10; c++)
            {
                char ch = rows[r][c];
                string s = p.Shift && p.Layer == 0 ? char.ToUpperInvariant(ch).ToString() : ch.ToString();
                AddKey(new PadKey { Row = r, Col = c, Ch = s }, s);
            }
        AddKey(new PadKey { Row = 4, Col = 0, Span = 2, Cmd = "shift" }, p.Shift ? "⇧ SHIFT" : "⇧ Shift");
        AddKey(new PadKey { Row = 4, Col = 2, Span = 2, Cmd = "sym" }, p.Layer == 0 ? "&123" : "abc");
        AddKey(new PadKey { Row = 4, Col = 4, Span = 3, Cmd = "space" }, "Space");
        AddKey(new PadKey { Row = 4, Col = 7, Span = 1, Cmd = "back" }, "⌫");
        AddKey(new PadKey { Row = 4, Col = 8, Span = 2, Cmd = "done" }, "Connect");
        HighlightPadKey();
    }

    void AddKey(PadKey k, string label)
    {
        var p = _pad!;
        k.Text = new TextBlock
        {
            Text = label, FontSize = k.Cmd == "" ? 19 : 14, FontFamily = Ui.Font, Foreground = Ui.Fg, FontWeight = k.Cmd == "" ? FontWeights.Normal : FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        k.View = new Border
        {
            Margin = new Thickness(3), CornerRadius = new CornerRadius(8), Child = k.Text, Cursor = Cursors.Hand,
            Background = k.Cmd == "done" ? Ui.XboxGreen : k.Cmd == "" ? Ui.B(0x1AFFFFFF) : Ui.B(0x2AFFFFFF),
        };
        k.View.MouseLeftButtonUp += (_, e) => { e.Handled = true; p.Row = k.Row; p.Col = k.Col; HighlightPadKey(); PressKey(k); };
        Grid.SetRow(k.View, k.Row);
        Grid.SetColumn(k.View, k.Col);
        Grid.SetColumnSpan(k.View, k.Span);
        p.Keys.Children.Add(k.View);
        p.KeyList.Add(k);
    }

    PadKey KeyAt(int row, int col) => _pad!.KeyList.First(k => k.Row == row && col >= k.Col && col < k.Col + k.Span);

    void HighlightPadKey()
    {
        var p = _pad!;
        var cur = KeyAt(p.Row, p.Col);
        foreach (var k in p.KeyList)
        {
            bool on = k == cur;
            k.View.BorderBrush = on ? Ui.Fg : null;
            k.View.BorderThickness = new Thickness(on ? 2 : 0);
            if (on) { k.View.Background = Ui.Fg; k.Text.Foreground = Ui.Black; }
            else
            {
                k.View.Background = k.Cmd == "done" ? Ui.XboxGreen : k.Cmd == "" ? Ui.B(0x1AFFFFFF) : Ui.B(0x2AFFFFFF);
                k.Text.Foreground = Ui.Fg;
            }
        }
    }

    void UpdatePadField()
    {
        var p = _pad;
        if (p == null) return;
        string shown = p.Reveal ? p.Text.ToString() : new string('•', p.Text.Length);
        p.Field.Text = shown + "▏";
    }

    void PadInput(PadButton b)
    {
        var p = _pad!;
        switch (b)
        {
            case PadButton.Left:
            {
                var k = KeyAt(p.Row, p.Col);
                p.Col = k.Col - 1 < 0 ? 9 : k.Col - 1;
                p.Col = KeyAt(p.Row, p.Col).Col;
                break;
            }
            case PadButton.Right:
            {
                var k = KeyAt(p.Row, p.Col);
                p.Col = k.Col + k.Span > 9 ? 0 : k.Col + k.Span;
                break;
            }
            case PadButton.Up: p.Row = Math.Max(0, p.Row - 1); break;
            case PadButton.Down: p.Row = Math.Min(4, p.Row + 1); break;
            case PadButton.A: PressKey(KeyAt(p.Row, p.Col)); return;
            case PadButton.X: PadBackspace(); return;
            case PadButton.Y: p.Text.Append(' '); UpdatePadField(); return;
            case PadButton.LB: p.Shift = !p.Shift; BuildPadKeys(); return;
            case PadButton.RB: p.Layer = 1 - p.Layer; BuildPadKeys(); return;
            case PadButton.View: p.Reveal = !p.Reveal; UpdatePadField(); return;
            case PadButton.Menu: PadSubmit(); return;
            case PadButton.B: ClosePad(); return;
            default: return;
        }
        HighlightPadKey();
    }

    void PressKey(PadKey k)
    {
        var p = _pad!;
        switch (k.Cmd)
        {
            case "shift": p.Shift = !p.Shift; BuildPadKeys(); break;
            case "sym": p.Layer = 1 - p.Layer; BuildPadKeys(); break;
            case "space": p.Text.Append(' '); UpdatePadField(); break;
            case "back": PadBackspace(); break;
            case "done": PadSubmit(); break;
            default:
                p.Text.Append(k.Ch);
                if (p.Shift && p.Layer == 0 && char.IsLetter(k.Ch![0])) { p.Shift = false; BuildPadKeys(); }
                UpdatePadField();
                break;
        }
    }

    void PadBackspace()
    {
        var p = _pad;
        if (p == null || p.Text.Length == 0) return;
        p.Text.Length--;
        UpdatePadField();
    }

    void PadSubmit()
    {
        var p = _pad;
        if (p == null || p.Text.Length == 0) return;
        p.Done(p.Text.ToString());
    }

    void ClosePad()
    {
        var p = _pad;
        if (p == null) return;
        _pad = null;
        _layer.Children.Remove(p.View);
        if (_menuView != null) _menuView.Visibility = Visibility.Visible;
    }
}
