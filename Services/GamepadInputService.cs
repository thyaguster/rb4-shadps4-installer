using System.Runtime.InteropServices;

namespace RB4ShadPS4Installer.Services;

internal enum InputDeviceKind
{
    Keyboard,
    Xbox,
    PlayStation
}

[Flags]
internal enum GamepadAction
{
    None = 0,
    Up = 1 << 0,
    Down = 1 << 1,
    Left = 1 << 2,
    Right = 1 << 3,
    Confirm = 1 << 4,
    Back = 1 << 5
}

internal sealed class GamepadInputService
{
    private const ushort DpadUp = 0x0001;
    private const ushort DpadDown = 0x0002;
    private const ushort DpadLeft = 0x0004;
    private const ushort DpadRight = 0x0008;
    private const ushort LeftShoulder = 0x0100;
    private const ushort RightShoulder = 0x0200;
    private const ushort ButtonA = 0x1000;
    private const ushort ButtonB = 0x2000;
    private const short StickThreshold = 16000;

    private const ushort SonyVendorId = 0x054C;
    private const uint JoyReturnAll = 0xFF;
    private const uint JoyPovCentered = 0xFFFF;
    private const int MaxWinMmDevices = 16;

    private readonly GamepadAction[] _previousXInputActions = new GamepadAction[4];
    private readonly GamepadAction[] _previousDirectInputActions = new GamepadAction[MaxWinMmDevices];
    private bool _xinputUnavailable;
    private bool _winMmUnavailable;

    public InputDeviceKind DetectInitialDevice()
    {
        if (HasSonyController()) return InputDeviceKind.PlayStation;
        if (HasXInputController()) return InputDeviceKind.Xbox;
        if (HasAnyDirectInputController()) return InputDeviceKind.Xbox;
        return InputDeviceKind.Keyboard;
    }

    public GamepadAction PollPressed(out InputDeviceKind deviceKind)
    {
        var newlyPressed = GamepadAction.None;
        deviceKind = InputDeviceKind.Keyboard;

        if (!_xinputUnavailable)
        {
            for (uint userIndex = 0; userIndex < 4; userIndex++)
            {
                var current = ReadXInputState(userIndex);
                var pressed = current & ~_previousXInputActions[userIndex];
                if (pressed != GamepadAction.None)
                {
                    newlyPressed |= pressed;
                    deviceKind = InputDeviceKind.Xbox;
                }
                _previousXInputActions[userIndex] = current;
            }
        }

        if (!_winMmUnavailable)
        {
            var xinputActive = HasXInputController();
            var deviceCount = Math.Min(MaxWinMmDevices, (int)GetWinMmDeviceCount());
            for (uint joyId = 0; joyId < deviceCount; joyId++)
            {
                var current = ReadDirectInputState(joyId, skipNonSony: xinputActive, out var isSony);
                var pressed = current & ~_previousDirectInputActions[joyId];
                if (pressed != GamepadAction.None)
                {
                    newlyPressed |= pressed;
                    deviceKind = isSony ? InputDeviceKind.PlayStation : InputDeviceKind.Xbox;
                }
                _previousDirectInputActions[joyId] = current;
            }
        }

        return newlyPressed;
    }

    private bool HasXInputController()
    {
        if (_xinputUnavailable) return false;
        for (uint userIndex = 0; userIndex < 4; userIndex++)
        {
            try
            {
                if (XInputGetState(userIndex, out _) == 0)
                    return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _xinputUnavailable = true;
                return false;
            }
        }
        return false;
    }

    private bool HasSonyController()
    {
        if (_winMmUnavailable) return false;
        var deviceCount = Math.Min(MaxWinMmDevices, (int)GetWinMmDeviceCount());
        for (uint joyId = 0; joyId < deviceCount; joyId++)
        {
            if (TryGetJoyCaps(joyId, out var caps) && caps.wMid == SonyVendorId && TryGetJoyPos(joyId, out _))
                return true;
        }
        return false;
    }

    private bool HasAnyDirectInputController()
    {
        if (_winMmUnavailable) return false;
        var deviceCount = Math.Min(MaxWinMmDevices, (int)GetWinMmDeviceCount());
        for (uint joyId = 0; joyId < deviceCount; joyId++)
        {
            if (TryGetJoyCaps(joyId, out _) && TryGetJoyPos(joyId, out _))
                return true;
        }
        return false;
    }

    private GamepadAction ReadXInputState(uint userIndex)
    {
        try
        {
            if (XInputGetState(userIndex, out var state) != 0)
                return GamepadAction.None;

            var buttons = state.Gamepad.wButtons;
            var action = GamepadAction.None;

            if ((buttons & DpadUp) != 0 || state.Gamepad.sThumbLY > StickThreshold) action |= GamepadAction.Up;
            if ((buttons & DpadDown) != 0 || state.Gamepad.sThumbLY < -StickThreshold) action |= GamepadAction.Down;
            if ((buttons & (DpadLeft | LeftShoulder)) != 0 || state.Gamepad.sThumbLX < -StickThreshold) action |= GamepadAction.Left;
            if ((buttons & (DpadRight | RightShoulder)) != 0 || state.Gamepad.sThumbLX > StickThreshold) action |= GamepadAction.Right;
            if ((buttons & ButtonA) != 0) action |= GamepadAction.Confirm;
            if ((buttons & ButtonB) != 0) action |= GamepadAction.Back;

            return action;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _xinputUnavailable = true;
            return GamepadAction.None;
        }
    }

    private GamepadAction ReadDirectInputState(uint joyId, bool skipNonSony, out bool isSony)
    {
        isSony = false;
        if (!TryGetJoyCaps(joyId, out var caps))
            return GamepadAction.None;

        isSony = caps.wMid == SonyVendorId;
        if (skipNonSony && !isSony)
            return GamepadAction.None;

        if (!TryGetJoyPos(joyId, out var info))
            return GamepadAction.None;

        var action = GamepadAction.None;

        // D-Pad (POV hat in hundredths of a degree)
        if (info.dwPOV != JoyPovCentered && info.dwPOV < 36000)
        {
            if (info.dwPOV >= 31500 || info.dwPOV <= 4500) action |= GamepadAction.Up;
            if (info.dwPOV >= 4500 && info.dwPOV <= 13500) action |= GamepadAction.Right;
            if (info.dwPOV >= 13500 && info.dwPOV <= 22500) action |= GamepadAction.Down;
            if (info.dwPOV >= 22500 && info.dwPOV <= 31500) action |= GamepadAction.Left;
        }

        // Left analog stick
        var xMin = caps.wXmin;
        var xMax = caps.wXmax > xMin ? caps.wXmax : 65535u;
        var yMin = caps.wYmin;
        var yMax = caps.wYmax > yMin ? caps.wYmax : 65535u;

        var normX = (info.dwXpos - xMin) / (double)(xMax - xMin);
        var normY = (info.dwYpos - yMin) / (double)(yMax - yMin);

        if (normY < 0.25) action |= GamepadAction.Up;
        if (normY > 0.75) action |= GamepadAction.Down;
        if (normX < 0.25) action |= GamepadAction.Left;
        if (normX > 0.75) action |= GamepadAction.Right;

        if (isSony)
        {
            // DualShock 4 / DualSense DirectInput mapping: Cross=bit 1, Circle=bit 2, L1=bit 4, R1=bit 5
            if ((info.dwButtons & 0x0002) != 0) action |= GamepadAction.Confirm;
            if ((info.dwButtons & 0x0004) != 0) action |= GamepadAction.Back;
            if ((info.dwButtons & 0x0010) != 0) action |= GamepadAction.Left;
            if ((info.dwButtons & 0x0020) != 0) action |= GamepadAction.Right;
        }
        else
        {
            // Generic DirectInput / instrument fallback
            if ((info.dwButtons & 0x0001) != 0) action |= GamepadAction.Confirm;
            if ((info.dwButtons & 0x0002) != 0) action |= GamepadAction.Back;
        }

        return action;
    }

    private uint GetWinMmDeviceCount()
    {
        try
        {
            return joyGetNumDevs();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _winMmUnavailable = true;
            return 0;
        }
    }

    private bool TryGetJoyCaps(uint joyId, out JOYCAPS caps)
    {
        caps = new JOYCAPS();
        try
        {
            return joyGetDevCapsW((UIntPtr)joyId, ref caps, (uint)Marshal.SizeOf<JOYCAPS>()) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _winMmUnavailable = true;
            return false;
        }
    }

    private bool TryGetJoyPos(uint joyId, out JOYINFOEX info)
    {
        info = new JOYINFOEX
        {
            dwSize = (uint)Marshal.SizeOf<JOYINFOEX>(),
            dwFlags = JoyReturnAll
        };
        try
        {
            return joyGetPosEx(joyId, ref info) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _winMmUnavailable = true;
            return false;
        }
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern int XInputGetState(uint dwUserIndex, out XInputState pState);

    [DllImport("winmm.dll")]
    private static extern uint joyGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern uint joyGetDevCapsW(UIntPtr uJoyID, ref JOYCAPS pjc, uint cbjc);

    [DllImport("winmm.dll")]
    private static extern uint joyGetPosEx(uint uJoyID, ref JOYINFOEX pji);

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint dwPacketNumber;
        public XInputGamepad Gamepad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort wButtons;
        public byte bLeftTrigger;
        public byte bRightTrigger;
        public short sThumbLX;
        public short sThumbLY;
        public short sThumbRX;
        public short sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct JOYCAPS
    {
        public ushort wMid;
        public ushort wPid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint wXmin;
        public uint wXmax;
        public uint wYmin;
        public uint wYmax;
        public uint wZmin;
        public uint wZmax;
        public uint wNumButtons;
        public uint wPeriodMin;
        public uint wPeriodMax;
        public uint wRmin;
        public uint wRmax;
        public uint wUmin;
        public uint wUmax;
        public uint wVmin;
        public uint wVmax;
        public uint wCaps;
        public uint wMaxAxes;
        public uint wNumAxes;
        public uint wMaxButtons;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szRegKey;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szOEMVxD;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOYINFOEX
    {
        public uint dwSize;
        public uint dwFlags;
        public uint dwXpos;
        public uint dwYpos;
        public uint dwZpos;
        public uint dwRpos;
        public uint dwUpos;
        public uint dwVpos;
        public uint dwButtons;
        public uint dwButtonNumber;
        public uint dwPOV;
        public uint dwReserved1;
        public uint dwReserved2;
    }
}
