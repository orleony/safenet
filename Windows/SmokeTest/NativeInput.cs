using System.ComponentModel;
using System.Runtime.InteropServices;

internal static class NativeInput
{
    private const uint LeftDown = 0x0002;
    private const uint LeftUp = 0x0004;
    private const uint Wheel = 0x0800;
    private const uint KeyUp = 0x0002;
    private const uint Unicode = 0x0004;
    private const ushort Control = 0x11;

    internal static void Click(nint window, int x, int y)
    {
        PointAt(window, x, y);
        Send(Mouse(LeftDown), Mouse(LeftUp));
    }

    internal static void ScrollDown(nint window, int x, int y)
    {
        PointAt(window, x, y);
        Send(Mouse(Wheel, unchecked((uint)-120)));
    }

    internal static void Drag(nint window, int x, int y, int endX)
    {
        PointAt(window, x, y);
        Send(Mouse(LeftDown));
        try
        {
            Thread.Sleep(100);
            Move(endX, y);
            Thread.Sleep(150);
        }
        finally
        {
            Send(Mouse(LeftUp));
        }
    }

    internal static void Press(ushort key) => Send(Key(key), Key(key, flags: KeyUp));

    internal static void PressControl(ushort key) =>
        Send(Key(Control), Key(key), Key(key, flags: KeyUp), Key(Control, flags: KeyUp));

    internal static void Type(string text)
    {
        var inputs = new List<Input>();
        foreach (char character in text)
        {
            inputs.Add(Key(0, character, Unicode));
            inputs.Add(Key(0, character, Unicode | KeyUp));
        }
        Send(inputs.ToArray());
    }

    private static void PointAt(nint window, int x, int y)
    {
        _ = GetWindowThreadProcessId(window, out uint windowProcess);
        _ = GetWindowThreadProcessId(WindowFromPhysicalPoint(new Point { X = x, Y = y }), out uint hitProcess);
        if (windowProcess == 0 || hitProcess != windowProcess)
            throw new InvalidOperationException($"The SafeNet input target at ({x}, {y}) is covered or outside its window.");
        Move(x, y);
    }

    private static void Move(int x, int y)
    {
        if (!SetPhysicalCursorPos(x, y))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not move the Windows pointer.");
    }

    private static Input Mouse(uint flags, uint data = 0) => new()
    {
        Data = new InputData { Mouse = new MouseInput { Flags = flags, Data = data } }
    };

    private static Input Key(ushort virtualKey, ushort scan = 0, uint flags = 0) => new()
    {
        Type = 1,
        Data = new InputData { Keyboard = new KeyboardInput { VirtualKey = virtualKey, Scan = scan, Flags = flags } }
    };

    private static void Send(params Input[] inputs)
    {
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not send Windows pointer or keyboard input.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        internal int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        internal uint Type;
        internal InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] internal MouseInput Mouse;
        [FieldOffset(0)] internal KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        internal int X, Y;
        internal uint Data, Flags, Time;
        internal nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        internal ushort VirtualKey, Scan;
        internal uint Flags, Time;
        internal nuint ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int inputSize);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetPhysicalCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPhysicalPoint(Point point);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);
}
