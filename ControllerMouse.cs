using System;
using System.Runtime.InteropServices;

namespace Tungsten;

/// <summary>Converts Mouse Mode controller samples into Windows mouse and keyboard input.</summary>
internal sealed class ControllerMouse
{
    const double LeftDeadzone = 7849, RightDeadzone = 8689;
    const double MoveSpeed = 1900, ScrollSpeed = 18;
    const int WheelDelta = 120;
    const ushort MappedButtons = Gamepad.BtnA | Gamepad.BtnB | Gamepad.BtnX;
    const Modifier ShortcutKeys = Modifier.Control | Modifier.Windows;

    readonly Func<MouseEvent, int, int, int, bool> _send;
    readonly Func<Modifier, bool, Modifier> _sendKeys;
    readonly Func<Modifier> _readKeys;
    int _slot = -1;
    bool _moveReady, _scrollReady;
    ushort _sentButtons, _blockedButtons;
    Modifier _sentKeys;
    double _moveX, _moveY, _scrollX, _scrollY;

    internal ControllerMouse(Func<MouseEvent, int, int, int, bool>? send = null,
        Func<Modifier, bool, Modifier>? sendKeys = null, Func<Modifier>? readKeys = null)
    {
        _send = send ?? Send;
        _sendKeys = sendKeys ?? SendKeys;
        _readKeys = readKeys ?? ReadKeys;
    }

    internal void Update(int slot, XGamepad pad, double seconds)
    {
        if (_slot != slot)
        {
            Suspend();
            _slot = slot;
            // Ignore buttons carried over from navigating the bar or reconnecting.
            _blockedButtons = (ushort)(pad.Buttons & MappedButtons);
        }

        _blockedButtons &= pad.Buttons;
        ushort buttons = (ushort)(pad.Buttons & ~_blockedButtons);
        UpdateShortcut((buttons & Gamepad.BtnX) != 0);

        // A slow poll or a system resume should never produce a large jump.
        seconds = Math.Min(seconds, 0.05);
        var (x, y) = Stick(pad.LX, pad.LY, LeftDeadzone);
        if (x == 0 && y == 0) _moveReady = true;
        if (_moveReady)
        {
            int dx = TakeSteps(ref _moveX, x * MoveSpeed * seconds);
            int dy = TakeSteps(ref _moveY, -y * MoveSpeed * seconds);
            if (dx != 0 || dy != 0) _send(MouseEvent.Move, dx, dy, 0);
        }

        (x, y) = Stick(pad.RX, pad.RY, RightDeadzone);
        if (x == 0 && y == 0) _scrollReady = true;
        if (_scrollReady)
        {
            // Ignore small off-axis deflections while still allowing intentional diagonal scrolling.
            if (Math.Abs(x) < Math.Abs(y) / 2) x = 0;
            if (Math.Abs(y) < Math.Abs(x) / 2) y = 0;
            int vertical = TakeSteps(ref _scrollY, y * ScrollSpeed * seconds);
            int horizontal = TakeSteps(ref _scrollX, x * ScrollSpeed * seconds);
            if (vertical != 0) _send(MouseEvent.Wheel, 0, 0, vertical * WheelDelta);
            if (horizontal != 0) _send(MouseEvent.HorizontalWheel, 0, 0, horizontal * WheelDelta);
        }

        UpdateButtons(buttons);
    }

    internal void Suspend()
    {
        // Only release buttons whose down event was sent by Mouse Mode.
        UpdateButtons(0);
        ReleaseKeys();
        _slot = -1;
        _moveReady = _scrollReady = false;
        _moveX = _moveY = _scrollX = _scrollY = 0;
    }

    void UpdateShortcut(bool pressed)
    {
        if (!pressed) { ReleaseKeys(); return; }
        if (_sentKeys == ShortcutKeys) return;

        // Borrow an already-held modifier without taking ownership of its release.
        Modifier missing = ShortcutKeys & ~(_sentKeys | _readKeys());
        if (missing == 0) return;
        Modifier sent = _sendKeys(missing, true);
        _sentKeys |= sent;
        if (sent != missing)
        {
            _blockedButtons |= Gamepad.BtnX;
            ReleaseKeys(); // Roll back a partially accepted chord and wait for a fresh press.
        }
    }

    void ReleaseKeys()
    {
        if (_sentKeys != 0) _sentKeys &= ~_sendKeys(_sentKeys, false);
    }

    void UpdateButtons(ushort buttons)
    {
        UpdateButton(buttons, Gamepad.BtnA, MouseEvent.LeftDown, MouseEvent.LeftUp);
        UpdateButton(buttons, Gamepad.BtnB, MouseEvent.RightDown, MouseEvent.RightUp);
    }

    void UpdateButton(ushort buttons, ushort bit, MouseEvent down, MouseEvent up)
    {
        bool pressed = (buttons & bit) != 0;
        if (pressed == ((_sentButtons & bit) != 0)) return;
        if (_send(pressed ? down : up, 0, 0, 0)) _sentButtons ^= bit;
        else if (pressed) _blockedButtons |= bit; // Don't replay a rejected click after focus changes.
    }

    static (double x, double y) Stick(short x, short y, double deadzone)
    {
        double magnitude = Math.Sqrt((double)x * x + (double)y * y);
        if (magnitude <= deadzone) return (0, 0);
        double strength = (Math.Min(magnitude, short.MaxValue) - deadzone) / (short.MaxValue - deadzone);
        // Slow near the center for precision, quick at full tilt for crossing the desktop.
        double scale = strength * (0.2 + 0.8 * strength) / magnitude;
        return (x * scale, y * scale);
    }

    static int TakeSteps(ref double remainder, double delta)
    {
        if (delta == 0 || Math.Sign(remainder) != Math.Sign(delta)) remainder = 0;
        remainder += delta;
        int steps = (int)remainder;
        remainder -= steps;
        return steps;
    }

    internal enum MouseEvent : uint
    {
        Move = 0x0001, LeftDown = 0x0002, LeftUp = 0x0004, RightDown = 0x0008, RightUp = 0x0010,
        Wheel = 0x0800, HorizontalWheel = 0x1000,
    }

    [Flags]
    internal enum Modifier { Control = 1, Windows = 2 }

    [StructLayout(LayoutKind.Sequential)]
    struct MouseInput
    {
        public int X, Y, Data;
        public MouseEvent Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KeyboardInput
    {
        public ushort VirtualKey, ScanCode;
        public uint Flags, Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    struct InputData
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Input
    {
        public uint Type;
        public InputData Data;
    }

    static readonly int InputSize = Marshal.SizeOf<Input>();

    [DllImport("user32.dll")]
    static extern uint SendInput(uint count, ref Input input, int size);

    [DllImport("user32.dll")]
    static extern uint SendInput(uint count, [In] Input[] inputs, int size);

    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int key);

    static bool Send(MouseEvent flags, int x, int y, int data)
    {
        // Type 0 is INPUT_MOUSE. Send wheel directions separately because they share the data field.
        var input = new Input { Data = new InputData { Mouse = new MouseInput { Flags = flags, X = x, Y = y, Data = data } } };
        return SendInput(1, ref input, InputSize) == 1;
    }

    static Modifier ReadKeys()
    {
        Modifier held = 0;
        if (GetAsyncKeyState(0xA2 /* VK_LCONTROL */) < 0) held |= Modifier.Control;
        if (GetAsyncKeyState(0x5B /* VK_LWIN */) < 0) held |= Modifier.Windows;
        return held;
    }

    static Modifier SendKeys(Modifier keys, bool down)
    {
        if (keys != ShortcutKeys)
        {
            var input = KeyInput(keys, down);
            return SendInput(1, ref input, InputSize) == 1 ? keys : 0;
        }

        // Insert the pair together in the system input queue. Release in reverse order.
        Modifier first = down ? Modifier.Control : Modifier.Windows;
        Input[] inputs = { KeyInput(first, down), KeyInput(keys & ~first, down) };
        return SendInput(2, inputs, InputSize) switch { 2 => keys, 1 => first, _ => 0 };
    }

    static Input KeyInput(Modifier key, bool down)
    {
        const uint ScanCode = 0x0008, ExtendedKey = 0x0001, KeyUp = 0x0002;
        bool windows = key == Modifier.Windows;
        return new Input
        {
            Type = 1, // INPUT_KEYBOARD
            Data = new InputData
            {
                Keyboard = new KeyboardInput
                {
                    ScanCode = windows ? (ushort)0x5B : (ushort)0x1D,
                    Flags = ScanCode | (windows ? ExtendedKey : 0) | (down ? 0 : KeyUp),
                },
            },
        };
    }
}
