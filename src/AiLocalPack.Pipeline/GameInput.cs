using System.Runtime.InteropServices;
using System.Text;
using AiLocalPack.Core.Storage;

namespace AiLocalPack.Pipeline;

public enum GameButton
{
    Left,
    Right,
    Middle,
}

/// <summary>
/// Keys and mouse for the game the agent plays (_Playing the game_ in <c>docs/generation.md</c>). Everything names the
/// game's process: input that can only go to whatever is in front (Windows, X11) is given by the caller only while
/// <see cref="IsActive"/> says the game is. Never throws.
/// </summary>
public interface IGameInput
{
    /// <summary>Why input can't be given here (in English), or <c>null</c>.</summary>
    string? Problem { get; }

    /// <summary>Whether the game's window gets the input now.</summary>
    bool IsActive(int processId);

    /// <summary>Asks the OS to bring the game's window to the front.</summary>
    void Activate(int processId);

    /// <summary>Presses or lets go of a key (<see cref="GameKeys"/>); false = the OS has no such key.</summary>
    bool Key(int processId, string key, bool down);

    /// <summary>Types one character; false = it can't be typed here.</summary>
    bool Type(int processId, Rune character);

    /// <summary>Moves the pointer to a place of the window's picture (0–1 of its width and height); false = no window.</summary>
    bool Move(int processId, double x, double y);

    void Button(int processId, GameButton button, bool down);

    /// <summary>Turns the wheel; positive = down.</summary>
    void Wheel(int processId, int steps);
}

/// <summary>The key names the agent uses, the same on every OS.</summary>
public static class GameKeys
{
    /// <summary>Keys that are held while another is pressed.</summary>
    private static readonly string[] Modifiers = ["shift", "ctrl", "alt"];

    private static readonly HashSet<string> Named = new(StringComparer.Ordinal)
    {
        "enter", "escape", "space", "tab", "up", "down", "left", "right", "backspace", "delete", "insert", "home", "end", "pageup", "pagedown",
        "f1", "f2", "f3", "f4", "f5", "f6", "f7", "f8", "f9", "f10", "f11", "f12", "shift", "ctrl", "alt",
        "minus", "equals", "comma", "period", "slash", "semicolon", "quote", "backquote", "backslash", "leftbracket", "rightbracket",
    };

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["return"] = "enter", ["esc"] = "escape", [" "] = "space", ["spacebar"] = "space", ["del"] = "delete", ["ins"] = "insert", ["control"] = "ctrl",
        ["arrowup"] = "up", ["arrowdown"] = "down", ["arrowleft"] = "left", ["arrowright"] = "right", ["page_up"] = "pageup", ["page_down"] = "pagedown", ["pgup"] = "pageup", ["pgdn"] = "pagedown",
        ["-"] = "minus", ["="] = "equals", [","] = "comma", ["."] = "period", ["/"] = "slash", [";"] = "semicolon", ["'"] = "quote", ["`"] = "backquote", ["~"] = "backquote", ["\\"] = "backslash", ["["] = "leftbracket", ["]"] = "rightbracket",
    };

    /// <summary>
    /// <c>shift+tab</c> as its keys in the order they are pressed, or <c>null</c> with the reason: an unknown name, or a
    /// combination that leaves the game (Alt+Tab, Alt+Escape, Ctrl+Escape).
    /// </summary>
    public static IReadOnlyList<string>? Parse(string? text, out string? problem)
    {
        problem = null;
        if (string.IsNullOrEmpty(text))
        {
            problem = "`key` is missing.";
            return null;
        }

        var parts = text.Length == 1 ? [text] : text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var keys = new List<string>();
        foreach (var part in parts)
        {
            var name = part.ToLowerInvariant();
            name = Aliases.GetValueOrDefault(name, name);
            if (!Named.Contains(name) && !(name.Length == 1 && char.IsAsciiLetterOrDigit(name[0])))
            {
                problem = $"There is no key '{part}'.";
                return null;
            }

            keys.Add(name);
        }

        if (keys.Count is 0 or > 4 || keys.SkipLast(1).Any(k => !Modifiers.Contains(k)))
        {
            problem = $"'{text}' isn't a key or shift / ctrl / alt with one key.";
            return null;
        }

        if ((keys.Contains("alt") && keys[^1] is "tab" or "escape") || (keys.Contains("ctrl") && keys[^1] == "escape"))
        {
            problem = $"'{text}' leaves the game, so it isn't pressed.";
            return null;
        }

        return keys;
    }
}

public static class GameInputs
{
    /// <summary>The input of this OS, or <c>null</c> when it has none.</summary>
    public static IGameInput? For(OsKind os) => os switch
    {
        OsKind.Windows when OperatingSystem.IsWindows() => new WindowsGameInput(),
        OsKind.Linux when OperatingSystem.IsLinux() => new LinuxGameInput(),
        OsKind.MacOS when OperatingSystem.IsMacOS() => new MacGameInput(),
        _ => null,
    };
}

/// <summary>
/// Windows: <c>SendInput</c> with scan codes (games that read the keyboard through DirectInput or raw input see those),
/// text as Unicode characters. It goes to the window in front, so the caller checks <see cref="IsActive"/> before every
/// piece. A game run as administrator doesn't take input from this app.
/// </summary>
internal sealed class WindowsGameInput : IGameInput
{
    private const uint KeyUp = 2;
    private const uint Extended = 1;
    private const uint Unicode = 4;
    private const uint ScanCode = 8;

    private static readonly Dictionary<string, ushort> Keys = new(StringComparer.Ordinal)
    {
        ["enter"] = 0x0D, ["escape"] = 0x1B, ["space"] = 0x20, ["tab"] = 0x09, ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
        ["backspace"] = 0x08, ["delete"] = 0x2E, ["insert"] = 0x2D, ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
        ["shift"] = 0x10, ["ctrl"] = 0x11, ["alt"] = 0x12,
        ["minus"] = 0xBD, ["equals"] = 0xBB, ["comma"] = 0xBC, ["period"] = 0xBE, ["slash"] = 0xBF, ["semicolon"] = 0xBA, ["quote"] = 0xDE,
        ["backquote"] = 0xC0, ["backslash"] = 0xDC, ["leftbracket"] = 0xDB, ["rightbracket"] = 0xDD,
    };

    public string? Problem => null;

    public bool IsActive(int processId)
    {
        var front = GetForegroundWindow();
        if (front == IntPtr.Zero)
        {
            return false;
        }

        GetWindowThreadProcessId(front, out var owner);
        return WindowsGameProbe.Tree(processId).Contains((int)owner);
    }

    public void Activate(int processId)
    {
        var window = WindowsGameProbe.MainWindow(WindowsGameProbe.Tree(processId));
        if (window == IntPtr.Zero)
        {
            return;
        }

        if (IsIconic(window))
        {
            ShowWindow(window, 9);
        }

        // Windows lets only the thread in front hand the front on: join it for a moment.
        var front = GetForegroundWindow();
        var other = front == IntPtr.Zero ? 0 : GetWindowThreadProcessId(front, out _);
        var own = GetCurrentThreadId();
        var joined = other != 0 && other != own && AttachThreadInput(own, other, true);
        BringWindowToTop(window);
        SetForegroundWindow(window);
        if (joined)
        {
            AttachThreadInput(own, other, false);
        }
    }

    public bool Key(int processId, string key, bool down)
    {
        if (VirtualKey(key) is not { } code)
        {
            return false;
        }

        var scan = (ushort)MapVirtualKey(code, 0);
        var flags = ScanCode | (down ? 0 : KeyUp) | (code is >= 0x21 and <= 0x28 or 0x2D or 0x2E ? Extended : 0);
        return Send(new Input { Type = 1, Data = new InputData { Key = new KeyInput { Scan = scan, Flags = flags } } });
    }

    public bool Type(int processId, Rune character)
    {
        Span<char> units = stackalloc char[2];
        var count = character.EncodeToUtf16(units);
        var ok = true;
        for (var i = 0; i < count; i++)
        {
            ok &= Send(new Input { Type = 1, Data = new InputData { Key = new KeyInput { Scan = units[i], Flags = Unicode } } });
            ok &= Send(new Input { Type = 1, Data = new InputData { Key = new KeyInput { Scan = units[i], Flags = Unicode | KeyUp } } });
        }

        return ok;
    }

    public bool Move(int processId, double x, double y)
    {
        var window = WindowsGameProbe.MainWindow(WindowsGameProbe.Tree(processId));
        if (window == IntPtr.Zero || !GetClientRect(window, out var rect))
        {
            return false;
        }

        var point = new Point { X = (int)(x * rect.Right), Y = (int)(y * rect.Bottom) };
        if (!ClientToScreen(window, ref point))
        {
            return false;
        }

        // Absolute places are 0–65535 over the whole virtual screen.
        double left = GetSystemMetrics(76), top = GetSystemMetrics(77), width = GetSystemMetrics(78), height = GetSystemMetrics(79);
        return Send(new Input
        {
            Type = 0,
            Data = new InputData
            {
                Mouse = new MouseInput
                {
                    X = (int)Math.Round((point.X - left) * 65535 / Math.Max(1, width - 1)),
                    Y = (int)Math.Round((point.Y - top) * 65535 / Math.Max(1, height - 1)),
                    Flags = 0x1 | 0x8000 | 0x4000,
                },
            },
        });
    }

    public void Button(int processId, GameButton button, bool down) => Send(new Input
    {
        Type = 0,
        Data = new InputData
        {
            Mouse = new MouseInput
            {
                Flags = button switch
                {
                    GameButton.Right => down ? 0x8u : 0x10u,
                    GameButton.Middle => down ? 0x20u : 0x40u,
                    _ => down ? 0x2u : 0x4u,
                },
            },
        },
    });

    public void Wheel(int processId, int steps) =>
        Send(new Input { Type = 0, Data = new InputData { Mouse = new MouseInput { Data = unchecked((uint)(-steps * 120)), Flags = 0x800 } } });

    private static ushort? VirtualKey(string key) =>
        Keys.TryGetValue(key, out var code) ? code
        : key.Length == 1 ? char.ToUpperInvariant(key[0])
        : key[0] == 'f' && ushort.TryParse(key.AsSpan(1), out var n) ? (ushort)(0x6F + n)
        : null;

    private static bool Send(Input input) => SendInput(1, [input], Marshal.SizeOf<Input>()) == 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)]
        public MouseInput Mouse;

        [FieldOffset(0)]
        public KeyInput Key;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint Data;
        public uint Flags;
        public uint Time;
        public IntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyInput
    {
        public ushort Code;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int size);

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static extern uint MapVirtualKey(uint code, uint type);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint from, uint to, bool attach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr window, ref Point point);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}

/// <summary>
/// Linux under X11 or XWayland: the XTest extension (<c>libXtst.so.6</c>), which types to the focused window, so the
/// caller checks <see cref="IsActive"/> (<c>_NET_ACTIVE_WINDOW</c>) before every piece. Without X or the library there
/// is no input.
/// </summary>
internal sealed class LinuxGameInput : IGameInput
{
    private static readonly Dictionary<string, string> Keys = new(StringComparer.Ordinal)
    {
        ["enter"] = "Return", ["escape"] = "Escape", ["space"] = "space", ["tab"] = "Tab", ["up"] = "Up", ["down"] = "Down", ["left"] = "Left", ["right"] = "Right",
        ["backspace"] = "BackSpace", ["delete"] = "Delete", ["insert"] = "Insert", ["home"] = "Home", ["end"] = "End", ["pageup"] = "Prior", ["pagedown"] = "Next",
        ["shift"] = "Shift_L", ["ctrl"] = "Control_L", ["alt"] = "Alt_L",
        ["minus"] = "minus", ["equals"] = "equal", ["comma"] = "comma", ["period"] = "period", ["slash"] = "slash", ["semicolon"] = "semicolon", ["quote"] = "apostrophe",
        ["backquote"] = "grave", ["backslash"] = "backslash", ["leftbracket"] = "bracketleft", ["rightbracket"] = "bracketright",
    };

    // An X error (a window that closed meanwhile) would end the app with Xlib's own handler.
    private static readonly ErrorHandler IgnoreErrors = (_, _) => 0;

    private static readonly Lazy<string?> Missing = new(() =>
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            return "Keys and mouse need an X11 display (or XWayland), and there is none.";
        }

        try
        {
            var display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero)
            {
                return "The X11 display can't be opened.";
            }

            XSetErrorHandler(IgnoreErrors);
            var ok = XTestQueryExtension(display, out _, out _, out _, out _);
            XCloseDisplay(display);
            return ok ? null : "The X server has no XTest extension, which keys and mouse need.";
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return "libXtst isn't installed, which keys and mouse need.";
        }
    });

    private delegate int ErrorHandler(IntPtr display, IntPtr error);

    public string? Problem => Missing.Value;

    public bool IsActive(int processId) => With(false, display =>
    {
        var root = XDefaultRootWindow(display);
        var active = LinuxGameProbe.Longs(display, root, XInternAtom(display, "_NET_ACTIVE_WINDOW", false)).FirstOrDefault();
        var owner = active == 0 ? 0 : LinuxGameProbe.Longs(display, active, XInternAtom(display, "_NET_WM_PID", false)).FirstOrDefault();
        return owner is > 0 and <= int.MaxValue && ProcTree.Of(processId).Contains((int)owner);
    });

    public void Activate(int processId) => With(false, display =>
    {
        var window = LinuxGameProbe.MainWindow(display, XDefaultRootWindow(display), ProcTree.Of(processId)).Window;
        if (window != 0)
        {
            XRaiseWindow(display, window);
            XSetInputFocus(display, window, 1, 0);
        }

        return true;
    });

    public bool Key(int processId, string key, bool down) => With(false, display =>
    {
        var code = XKeysymToKeycode(display, XStringToKeysym(Keys.TryGetValue(key, out var name) ? name : key.Length > 1 ? key.ToUpperInvariant() : key));
        return code != 0 && XTestFakeKeyEvent(display, code, down, 0) != 0;
    });

    public bool Type(int processId, Rune character) => With(false, display =>
    {
        // Latin-1 characters are their own keysyms, others have the Unicode ones.
        var symbol = character.Value < 0x100 ? (ulong)character.Value : 0x01000000UL + (ulong)character.Value;
        var code = XKeysymToKeycode(display, symbol);
        if (code == 0)
        {
            return false;
        }

        var shift = XkbKeycodeToKeysym(display, code, 0, 0) != symbol;
        var shiftCode = XKeysymToKeycode(display, XStringToKeysym("Shift_L"));
        if (shift)
        {
            XTestFakeKeyEvent(display, shiftCode, true, 0);
        }

        XTestFakeKeyEvent(display, code, true, 0);
        XTestFakeKeyEvent(display, code, false, 0);
        if (shift)
        {
            XTestFakeKeyEvent(display, shiftCode, false, 0);
        }

        return true;
    });

    public bool Move(int processId, double x, double y) => With(false, display =>
    {
        var root = XDefaultRootWindow(display);
        var (window, width, height) = LinuxGameProbe.MainWindow(display, root, ProcTree.Of(processId));
        return window != 0
            && XTranslateCoordinates(display, window, root, (int)(x * width), (int)(y * height), out var left, out var top, out _) != 0
            && XTestFakeMotionEvent(display, -1, left, top, 0) != 0;
    });

    public void Button(int processId, GameButton button, bool down) => With(false, display =>
        XTestFakeButtonEvent(display, button switch { GameButton.Right => 3u, GameButton.Middle => 2u, _ => 1u }, down, 0) != 0);

    public void Wheel(int processId, int steps) => With(false, display =>
    {
        for (var i = 0; i < Math.Abs(steps); i++)
        {
            XTestFakeButtonEvent(display, steps > 0 ? 5u : 4u, true, 0);
            XTestFakeButtonEvent(display, steps > 0 ? 5u : 4u, false, 0);
        }

        return true;
    });

    private T With<T>(T otherwise, Func<IntPtr, T> act)
    {
        if (Problem is not null)
        {
            return otherwise;
        }

        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero)
        {
            return otherwise;
        }

        try
        {
            var result = act(display);
            _ = XSync(display, false);
            return result;
        }
        finally
        {
            _ = XCloseDisplay(display);
        }
    }

    [DllImport("libX11.so.6")]
    private static extern IntPtr XOpenDisplay(IntPtr name);

    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(IntPtr display);

    [DllImport("libX11.so.6")]
    private static extern int XSync(IntPtr display, bool discard);

    [DllImport("libX11.so.6")]
    private static extern IntPtr XSetErrorHandler(ErrorHandler handler);

    [DllImport("libX11.so.6")]
    private static extern ulong XDefaultRootWindow(IntPtr display);

    [DllImport("libX11.so.6")]
    private static extern ulong XInternAtom(IntPtr display, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, bool onlyIfExists);

    [DllImport("libX11.so.6")]
    private static extern int XRaiseWindow(IntPtr display, ulong window);

    [DllImport("libX11.so.6")]
    private static extern int XSetInputFocus(IntPtr display, ulong window, int revertTo, ulong time);

    [DllImport("libX11.so.6")]
    private static extern int XTranslateCoordinates(IntPtr display, ulong source, ulong destination, int x, int y, out int destinationX, out int destinationY, out ulong child);

    [DllImport("libX11.so.6")]
    private static extern ulong XStringToKeysym([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("libX11.so.6")]
    private static extern byte XKeysymToKeycode(IntPtr display, ulong symbol);

    [DllImport("libX11.so.6")]
    private static extern ulong XkbKeycodeToKeysym(IntPtr display, byte code, uint group, uint level);

    [DllImport("libXtst.so.6")]
    private static extern bool XTestQueryExtension(IntPtr display, out int eventBase, out int errorBase, out int major, out int minor);

    [DllImport("libXtst.so.6")]
    private static extern int XTestFakeKeyEvent(IntPtr display, uint code, bool down, ulong delay);

    [DllImport("libXtst.so.6")]
    private static extern int XTestFakeButtonEvent(IntPtr display, uint button, bool down, ulong delay);

    [DllImport("libXtst.so.6")]
    private static extern int XTestFakeMotionEvent(IntPtr display, int screen, int x, int y, ulong delay);
}

/// <summary>
/// macOS: Quartz events posted to the game's process itself (<c>CGEventPostToPid</c>), so nothing else can get them;
/// they need the Accessibility permission, which the OS asks the player for the first time.
/// </summary>
internal sealed class MacGameInput : IGameInput
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    private static readonly Dictionary<string, ushort> Keys = new(StringComparer.Ordinal)
    {
        ["a"] = 0, ["s"] = 1, ["d"] = 2, ["f"] = 3, ["h"] = 4, ["g"] = 5, ["z"] = 6, ["x"] = 7, ["c"] = 8, ["v"] = 9, ["b"] = 11, ["q"] = 12, ["w"] = 13, ["e"] = 14, ["r"] = 15,
        ["y"] = 16, ["t"] = 17, ["1"] = 18, ["2"] = 19, ["3"] = 20, ["4"] = 21, ["6"] = 22, ["5"] = 23, ["equals"] = 24, ["9"] = 25, ["7"] = 26, ["minus"] = 27, ["8"] = 28, ["0"] = 29,
        ["rightbracket"] = 30, ["o"] = 31, ["u"] = 32, ["leftbracket"] = 33, ["i"] = 34, ["p"] = 35, ["enter"] = 36, ["l"] = 37, ["j"] = 38, ["quote"] = 39, ["k"] = 40, ["semicolon"] = 41,
        ["backslash"] = 42, ["comma"] = 43, ["slash"] = 44, ["n"] = 45, ["m"] = 46, ["period"] = 47, ["tab"] = 48, ["space"] = 49, ["backquote"] = 50, ["backspace"] = 51, ["escape"] = 53,
        ["shift"] = 56, ["alt"] = 58, ["ctrl"] = 59, ["f5"] = 96, ["f6"] = 97, ["f7"] = 98, ["f3"] = 99, ["f8"] = 100, ["f9"] = 101, ["f11"] = 103, ["f10"] = 109, ["f12"] = 111,
        ["insert"] = 114, ["home"] = 115, ["pageup"] = 116, ["delete"] = 117, ["f4"] = 118, ["end"] = 119, ["f2"] = 120, ["pagedown"] = 121, ["f1"] = 122, ["left"] = 123, ["right"] = 124, ["down"] = 125, ["up"] = 126,
    };

    private readonly HashSet<string> _held = new(StringComparer.Ordinal);
    private Place _at;
    private GameButton? _down;
    private int _asked;

    public string? Problem
    {
        get
        {
            try
            {
                if (CGPreflightPostEventAccess())
                {
                    return null;
                }

                if (Interlocked.Exchange(ref _asked, 1) == 0)
                {
                    CGRequestPostEventAccess();
                }

                return "macOS needs the player's permission for keys and mouse: System Settings → Privacy & Security → Accessibility → AI Local Pack.";
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                return "This macOS can't send keys and mouse to a program.";
            }
        }
    }

    /// <summary>Events go to the process itself, whatever is in front.</summary>
    public bool IsActive(int processId) => true;

    public void Activate(int processId)
    {
    }

    public bool Key(int processId, string key, bool down)
    {
        if (!Keys.TryGetValue(key, out var code))
        {
            return false;
        }

        if (key is "shift" or "ctrl" or "alt")
        {
            _ = down ? _held.Add(key) : _held.Remove(key);
        }

        Post(processId, CGEventCreateKeyboardEvent(IntPtr.Zero, code, down), flags: true);
        return true;
    }

    public bool Type(int processId, Rune character)
    {
        var units = character.ToString();
        foreach (var down in new[] { true, false })
        {
            var e = CGEventCreateKeyboardEvent(IntPtr.Zero, 0, down);
            if (e != IntPtr.Zero)
            {
                CGEventKeyboardSetUnicodeString(e, (nuint)units.Length, units);
            }

            Post(processId, e, flags: false);
        }

        return true;
    }

    public bool Move(int processId, double x, double y)
    {
        if (MacGameProbe.MainWindow(MacGameProbe.Tree(processId)) is not { Bounds: var bounds })
        {
            return false;
        }

        _at = new Place { X = bounds.X + x * bounds.Width, Y = bounds.Y + y * bounds.Height };
        Post(processId, CGEventCreateMouseEvent(IntPtr.Zero, _down switch { GameButton.Left => 6u, GameButton.Right => 7u, GameButton.Middle => 27u, _ => 5u }, _at, Number(_down ?? GameButton.Left)), flags: true);
        return true;
    }

    public void Button(int processId, GameButton button, bool down)
    {
        _down = down ? button : null;
        var type = button switch { GameButton.Right => down ? 3u : 4u, GameButton.Middle => down ? 25u : 26u, _ => down ? 1u : 2u };
        Post(processId, CGEventCreateMouseEvent(IntPtr.Zero, type, _at, Number(button)), flags: true);
    }

    public void Wheel(int processId, int steps) => Post(processId, CGEventCreateScrollWheelEvent2(IntPtr.Zero, 1, 1, -steps, 0, 0), flags: true);

    private static uint Number(GameButton button) => button switch { GameButton.Right => 1u, GameButton.Middle => 2u, _ => 0u };

    private void Post(int processId, IntPtr e, bool flags)
    {
        if (e == IntPtr.Zero)
        {
            return;
        }

        if (flags)
        {
            CGEventSetFlags(e, (_held.Contains("shift") ? 0x20000UL : 0) | (_held.Contains("ctrl") ? 0x40000UL : 0) | (_held.Contains("alt") ? 0x80000UL : 0));
        }

        CGEventPostToPid(processId, e);
        CFRelease(e);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Place
    {
        public double X;
        public double Y;
    }

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CGPreflightPostEventAccess();

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CGRequestPostEventAccess();

    [DllImport(CoreGraphics)]
    private static extern IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort code, [MarshalAs(UnmanagedType.I1)] bool down);

    [DllImport(CoreGraphics)]
    private static extern void CGEventKeyboardSetUnicodeString(IntPtr e, nuint length, [MarshalAs(UnmanagedType.LPWStr)] string text);

    [DllImport(CoreGraphics)]
    private static extern IntPtr CGEventCreateMouseEvent(IntPtr source, uint type, Place at, uint button);

    [DllImport(CoreGraphics)]
    private static extern IntPtr CGEventCreateScrollWheelEvent2(IntPtr source, uint unit, uint wheels, int first, int second, int third);

    [DllImport(CoreGraphics)]
    private static extern void CGEventSetFlags(IntPtr e, ulong flags);

    [DllImport(CoreGraphics)]
    private static extern void CGEventPostToPid(int processId, IntPtr e);

    [DllImport(CoreFoundation)]
    private static extern void CFRelease(IntPtr value);
}
