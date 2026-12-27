using System.Runtime.InteropServices;

namespace ClypDat.App.Services;

// Uses RegisterHotKey instead of a WH_KEYBOARD_LL hook. Some anti-cheat
// drivers (observed with Marvel Rivals' Easy Anti-Cheat) suppress delivery
// of low-level keyboard hooks while their protected game window has focus,
// specifically to block macro/injection tools - which also silently killed
// ClypDat's save-clip hotkey while actually playing. RegisterHotKey is the
// standard Win32 "global hotkey" API (used by things like Discord's
// push-to-talk) and is delivered via the OS hotkey table rather than a raw
// input hook, so it isn't caught by that kind of filtering.
//
// RegisterHotKey has its own blind spot: a game that registers its keyboard
// for raw input with RIDEV_NOHOTKEYS (For Honor does) switches off every
// application hotkey while it has focus, so WM_HOTKEY never arrives. The same
// window therefore also listens to the keyboard as a raw-input sink and fires
// on whichever of the two paths sees the press first.
public sealed class GlobalHotkeyService : IDisposable
{
    private const int FirstHotkeyId = 1;
    private const int MaxHotkeyRegistrations = 4;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;
    private const int WmHotkey = 0x0312;
    private const int WmQuit = 0x0012;
    private const int WmApplyHotkey = 0x8000; // WM_APP
    private const int WmRawHotkey = 0x8001;
    private const int WmClaimRawInput = 0x8002;
    private const int WmInput = 0x00FF;
    private const uint RidevRemove = 0x00000001;
    private const uint RidevInputSink = 0x00000100;
    private const uint RidInput = 0x10000003;
    private const uint RimTypeKeyboard = 1;
    private const ushort RiKeyBreak = 0x01;
    private const uint VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12, VkLWin = 0x5B, VkRWin = 0x5C;
    // WM_HOTKEY and the raw-input sink both report the same physical press;
    // anything inside this window of the last fire is that second report.
    private static readonly TimeSpan DuplicateWindow = TimeSpan.FromMilliseconds(500);
    private static readonly IntPtr HwndMessage = new(-3);

    private Thread? _thread;
    private IntPtr _hwnd;
    private uint _modifiers;
    private uint _vk;
    private readonly ManualResetEventSlim _ready = new(false);
    private uint _threadId;
    private long _lastFiredTimestamp;

    // A process gets one raw-input target per device type: registering a second
    // window moves keyboard input to it. The capture worker runs two of these
    // services (clip and full-session), so one instance owns the sink and posts
    // matching presses to whichever instances' combos they complete.
    private static readonly object RawGate = new();
    private static readonly List<GlobalHotkeyService> Live = [];
    private static GlobalHotkeyService? _rawOwner;
    // Touched only on the current raw owner's thread.
    private static readonly HashSet<uint> RawKeysDown = [];

    public event EventHandler<ReplayHotkeyPressedEventArgs>? Pressed;

    public void SetHotkey(string hotkey)
    {
        var (modifiers, vk) = ToWin32Hotkey(hotkey);
        _modifiers = modifiers;
        _vk = vk;
        // RegisterHotKey/UnregisterHotKey are thread-affine to the window that
        // owns them, so if the hotkey thread is already running, ask it to
        // reapply instead of calling the Win32 APIs from the caller's thread.
        if (_threadId != 0) PostThreadMessage(_threadId, WmApplyHotkey, IntPtr.Zero, IntPtr.Zero);
    }

    public void Start()
    {
        if (_thread is not null || !OperatingSystem.IsWindows()) return;
        _thread = new Thread(RunMessageLoop) { IsBackground = true, Name = "ClypDat Global Hotkey" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
    }

    public void Dispose()
    {
        // UnregisterHotKey is thread-affine to the window that owns the registration -
        // the same reason SetHotkey posts a message instead of calling it directly.
        // Calling it here, from the caller's thread, was a cross-thread Win32 call, and
        // clearing _hwnd immediately afterwards meant the message loop's own
        // DestroyWindow(_hwnd) then ran against IntPtr.Zero, leaking the message-only
        // window and its registration for the life of the process.
        //
        // Post WM_QUIT and let the owning thread unregister and destroy on its way out,
        // then join it before clearing the fields.
        var thread = _thread;
        if (_threadId != 0)
        {
            PostThreadMessage(_threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }

        if (thread is not null && thread != Thread.CurrentThread)
        {
            thread.Join(TimeSpan.FromSeconds(2));
        }

        _thread = null;
        _hwnd = IntPtr.Zero;
        _threadId = 0;
    }

    private void RunMessageLoop()
    {
        _hwnd = CreateWindowExW(0, "STATIC", "ClypDat Global Hotkey", 0, 0, 0, 0, 0, HwndMessage, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        _threadId = GetCurrentThreadId();
        if (_hwnd != IntPtr.Zero)
        {
            ApplyRegistration();
            lock (RawGate) Live.Add(this);
            TryClaimRawInput();
        }
        _ready.Set();

        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.Message == WmHotkey
                && msg.WParam.ToInt32() is >= FirstHotkeyId and < FirstHotkeyId + MaxHotkeyRegistrations)
            {
                Fire("hotkey");
            }
            else if (msg.Message == WmRawHotkey)
            {
                Fire("raw-input");
            }
            else if (msg.Message == WmInput)
            {
                HandleRawInput(msg.LParam);
            }
            else if (msg.Message == WmClaimRawInput)
            {
                TryClaimRawInput();
            }
            else if (msg.Message == WmApplyHotkey)
            {
                ApplyRegistration();
            }

            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        // Unregister on the owning thread, immediately before destroying its window.
        if (_hwnd != IntPtr.Zero)
        {
            ReleaseRawInput();
            UnregisterHotkeys();
            DestroyWindow(_hwnd);
        }
    }

    private void TryClaimRawInput()
    {
        lock (RawGate)
        {
            if (_rawOwner is not null) return;
            var keyboard = new[] { new RawInputDevice { UsagePage = 0x01, Usage = 0x06, Flags = RidevInputSink, Target = _hwnd } };
            if (!RegisterRawInputDevices(keyboard, 1, Marshal.SizeOf<RawInputDevice>()))
            {
                AppLog.Error($"Global hotkey raw-input fallback registration failed: error={Marshal.GetLastWin32Error()}.");
                return;
            }

            _rawOwner = this;
            RawKeysDown.Clear();
        }
    }

    private void ReleaseRawInput()
    {
        lock (RawGate)
        {
            Live.Remove(this);
            if (_rawOwner != this) return;
            _rawOwner = null;
            var keyboard = new[] { new RawInputDevice { UsagePage = 0x01, Usage = 0x06, Flags = RidevRemove, Target = IntPtr.Zero } };
            RegisterRawInputDevices(keyboard, 1, Marshal.SizeOf<RawInputDevice>());
            if (Live.Count > 0) PostThreadMessage(Live[0]._threadId, WmClaimRawInput, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private void Fire(string source)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_lastFiredTimestamp != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_lastFiredTimestamp, now) < DuplicateWindow) return;
        _lastFiredTimestamp = now;
        AppLog.Info($"Global hotkey pressed: source={source}.");
        Pressed?.Invoke(this, new ReplayHotkeyPressedEventArgs(MonotonicClock.UtcNow));
    }

    private void HandleRawInput(IntPtr handle)
    {
        var headerSize = Marshal.SizeOf<RawInputHeader>();
        var size = 0;
        if (GetRawInputData(handle, RidInput, IntPtr.Zero, ref size, headerSize) != 0 || size < headerSize + Marshal.SizeOf<RawKeyboard>()) return;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetRawInputData(handle, RidInput, buffer, ref size, headerSize) != size) return;
            if (Marshal.PtrToStructure<RawInputHeader>(buffer).Type != RimTypeKeyboard) return;
            var keyboard = Marshal.PtrToStructure<RawKeyboard>(buffer + headerSize);
            uint vk = keyboard.VKey;
            if ((keyboard.Flags & RiKeyBreak) != 0)
            {
                RawKeysDown.Remove(vk);
                return;
            }

            // Held keys auto-repeat make events; only the first one is a press,
            // matching MOD_NOREPEAT on the RegisterHotKey path.
            if (!RawKeysDown.Add(vk)) return;
            lock (RawGate)
            {
                foreach (var service in Live)
                {
                    if (service._vk != 0 && service._vk == vk && service.RawModifiersMatch())
                    {
                        PostThreadMessage(service._threadId, WmRawHotkey, IntPtr.Zero, IntPtr.Zero);
                    }
                }
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    // Same rule as the RegisterHotKey variants: every configured modifier held,
    // Ctrl/Shift may be held extra, Alt/Win only when configured.
    private bool RawModifiersMatch()
    {
        var ctrl = RawKeysDown.Contains(VkControl);
        var shift = RawKeysDown.Contains(VkShift);
        var alt = RawKeysDown.Contains(VkMenu);
        var win = RawKeysDown.Contains(VkLWin) || RawKeysDown.Contains(VkRWin);
        if ((_modifiers & ModControl) != 0 && !ctrl) return false;
        if ((_modifiers & ModShift) != 0 && !shift) return false;
        if (((_modifiers & ModAlt) != 0) != alt) return false;
        return ((_modifiers & ModWin) != 0) == win;
    }

    private void ApplyRegistration()
    {
        UnregisterHotkeys();
        if (_vk == 0) return;

        var modifierVariants = GetModifierVariants(_modifiers);
        for (var index = 0; index < modifierVariants.Length; index++)
        {
            var modifiers = modifierVariants[index];
            if (!RegisterHotKey(_hwnd, FirstHotkeyId + index, modifiers | ModNoRepeat, _vk))
            {
                AppLog.Error($"Global hotkey registration failed for vk=0x{_vk:X}, modifiers=0x{modifiers:X}.");
            }
        }
    }

    private void UnregisterHotkeys()
    {
        for (var index = 0; index < MaxHotkeyRegistrations; index++)
        {
            UnregisterHotKey(_hwnd, FirstHotkeyId + index);
        }
    }

    internal static uint[] GetModifierVariants(uint modifiers)
    {
        // RegisterHotKey matches modifiers exactly. Register the missing Ctrl/Shift
        // supersets too so gameplay inputs held during the clip key do not block it.
        var variants = new List<uint> { modifiers };
        foreach (var optionalModifier in new[] { ModControl, ModShift })
        {
            if ((modifiers & optionalModifier) != 0) continue;
            variants.AddRange(variants.Select(value => value | optionalModifier).ToArray());
        }

        return variants.ToArray();
    }

    private static (uint Modifiers, uint Vk) ToWin32Hotkey(string hotkey)
    {
        uint modifiers = 0;
        uint vk = 0;
        foreach (var key in HotkeyCombo.Parse(hotkey))
        {
            switch (key)
            {
                case "Ctrl": modifiers |= ModControl; break;
                case "Alt": modifiers |= ModAlt; break;
                case "Shift": modifiers |= ModShift; break;
                case "Win": modifiers |= ModWin; break;
                default:
                    var mapped = ToVirtualKey(key);
                    if (mapped != 0) vk = mapped;
                    break;
            }
        }

        return (modifiers, vk);
    }

    internal static uint ToVirtualKey(string key)
    {
        if (key.Length == 1)
        {
            var c = char.ToUpperInvariant(key[0]);
            if (c is >= '0' and <= '9' or >= 'A' and <= 'Z') return c;
        }

        if (key.Length is 2 or 3 && key[0] == 'F' && int.TryParse(key.AsSpan(1), out var fNumber) && fNumber is >= 1 and <= 24)
        {
            return (uint)(0x70 + (fNumber - 1));
        }

        if (key.Length == 7 && key.StartsWith("NumPad", StringComparison.Ordinal) && key[6] is >= '0' and <= '9')
        {
            return (uint)(0x60 + (key[6] - '0'));
        }

        // Only Space/arrows were mapped here - any other key (Home included)
        // silently fell through to 0, and ApplyRegistration treats vk==0 as
        // "no hotkey" and skips RegisterHotKey entirely, no error surfaced
        // anywhere. Filled out with the rest of the keys HotkeyCombo's own
        // capture (MainWindow_OnKeyDown, via Avalonia's Key.ToString()) can
        // actually produce, not just whichever ones happened to get used
        // first.
        return key switch
        {
            "Back" => 0x08,
            "Tab" => 0x09,
            "Return" or "Enter" => 0x0D,
            "Escape" => 0x1B,
            "Space" => 0x20,
            "PageUp" or "Prior" => 0x21,
            "PageDown" or "Next" => 0x22,
            "End" => 0x23,
            "Home" => 0x24,
            "Left" => 0x25,
            "Up" => 0x26,
            "Right" => 0x27,
            "Down" => 0x28,
            "Insert" => 0x2D,
            "Delete" => 0x2E,
            "Multiply" => 0x6A,
            "Add" => 0x6B,
            "Separator" => 0x6C,
            "Subtract" => 0x6D,
            "Decimal" => 0x6E,
            "Divide" => 0x6F,
            _ => 0
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr Hwnd;
        public int Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice { public ushort UsagePage; public ushort Usage; public uint Flags; public IntPtr Target; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader { public uint Type; public uint Size; public IntPtr Device; public IntPtr WParam; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawKeyboard { public ushort MakeCode; public ushort Flags; public ushort Reserved; public ushort VKey; public uint Message; public uint ExtraInformation; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices([In] RawInputDevice[] devices, int count, int size);

    [DllImport("user32.dll")]
    private static extern int GetRawInputData(IntPtr rawInput, uint command, IntPtr data, ref int size, int headerSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}

public sealed class ReplayHotkeyPressedEventArgs(DateTime pressedAtUtc) : EventArgs
{
    public DateTime PressedAtUtc { get; } = pressedAtUtc;
}
