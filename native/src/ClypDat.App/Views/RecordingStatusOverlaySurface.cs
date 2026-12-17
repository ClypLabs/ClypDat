using System.Runtime.InteropServices;
using ClypDat.App.Services;

namespace ClypDat.App.Views;

internal sealed record RecordingStatusOverlayState(ClipOverlayFrame Frame, int X, int Y, bool ExcludeFromCapture, nint TargetWindow, byte Alpha = 255);

// The always-on recording status pill. Same window layer as the clip
// notification surface: a topmost, click-through, never-activated tool popup
// owned by its own thread, so a busy UI thread never leaves it stale and it
// never takes focus from the game. It changes once a second at most and does
// not animate, so it presents with UpdateLayeredWindow - the clip overlay's
// own fallback presenter - rather than a DirectComposition swap chain.
internal sealed class RecordingStatusOverlaySurface : IDisposable
{
    private const uint WmAppApply = 0x8001, WmClose = 0x0010, WmDestroy = 0x0002;
    private const int WsExTopmost = 0x00000008, WsExLayered = 0x00080000, WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;
    private const uint WsPopup = 0x80000000, WdaNone = 0, WdaExcludeFromCapture = 0x11, UlwAlpha = 2;
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoActivate = 0x0010, SwpShowWindow = 0x0040;
    private const uint EventObjectReorder = 0x8004, WinEventOutOfContext = 0;
    private const string ClassName = "ClypDat.RecordingStatusOverlay";
    private static readonly nint HwndTopmost = new(-1);
    private static readonly WindowProc SharedWindowProc = WindowProcedure;
    private static readonly WinEventProc SharedReorderProc = Reordered;
    private static RecordingStatusOverlaySurface? _instance;
    private static int _classRegistered;

    private readonly object _gate = new();
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private RecordingStatusOverlayState? _pending, _shown;
    private bool _hideRequested, _disposed, _visible;
    private bool? _excluded;
    private nint _window, _reorderHook, _memoryDc, _bitmap, _oldBitmap, _bits;
    private int _bitmapWidth, _bitmapHeight;

    public RecordingStatusOverlaySurface()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "ClypDat recording status overlay" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
    }

    public void Show(RecordingStatusOverlayState state)
    {
        lock (_gate) { if (_disposed) return; _pending = state; _hideRequested = false; }
        if (_window != 0) PostMessage(_window, WmAppApply, 0, 0);
    }

    public void Hide()
    {
        lock (_gate) { if (_disposed) return; _pending = null; _hideRequested = true; }
        if (_window != 0) PostMessage(_window, WmAppApply, 0, 0);
    }

    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; }
        if (_window != 0) PostMessage(_window, WmClose, 0, 0);
        if (Thread.CurrentThread != _thread) _thread.Join(TimeSpan.FromSeconds(2));
        _ready.Dispose();
    }

    private void Run()
    {
        try
        {
            RegisterWindowClass();
            _window = CreateWindowEx(WsExTopmost | WsExLayered | WsExTransparent | WsExToolWindow | WsExNoActivate, ClassName, string.Empty, WsPopup, -32000, -32000, 1, 1, 0, 0, GetModuleHandle(null), 0);
            if (_window == 0) throw new InvalidOperationException($"Could not create the recording status window ({Marshal.GetLastWin32Error()}).");
            _instance = this;
            _ready.Set();
            while (GetMessage(out var message, 0, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        catch (Exception error) { AppLog.Error("Recording status overlay thread failed", error); _ready.Set(); }
        finally
        {
            Unhook();
            DestroyBitmap();
            if (ReferenceEquals(_instance, this)) _instance = null;
            _window = 0;
        }
    }

    private void Apply()
    {
        RecordingStatusOverlayState? state;
        bool hide;
        lock (_gate) { state = _pending; hide = _hideRequested; _pending = null; _hideRequested = false; }
        if (hide && state is null)
        {
            if (!_visible) return;
            ShowWindow(_window, 0);
            _visible = false;
            _shown = null;
            Unhook();
            return;
        }
        if (state is null) return;
        SetAffinity(state.ExcludeFromCapture);
        try { Present(state); }
        catch (Exception error)
        {
            AppLog.Error("Recording status overlay present failed", error);
            return;
        }
        _shown = state;
        _visible = true;
        if (_reorderHook == 0) _reorderHook = SetWinEventHook(EventObjectReorder, EventObjectReorder, 0, SharedReorderProc, 0, 0, WinEventOutOfContext);
    }

    // Best effort, as for the clip notifications: if Windows refuses (before
    // build 19041), the pill still shows on screen and is simply capturable.
    private void SetAffinity(bool exclude)
    {
        if (_excluded == exclude) return;
        if (SetWindowDisplayAffinity(_window, exclude ? WdaExcludeFromCapture : WdaNone)) _excluded = exclude;
        else
        {
            _excluded = exclude;
            AppLog.Info($"Recording status overlay SetWindowDisplayAffinity failed: exclude={exclude}, error={Marshal.GetLastWin32Error()}; the overlay stays visible.");
        }
    }

    private void Present(RecordingStatusOverlayState state)
    {
        var frame = state.Frame;
        if (_memoryDc == 0 || frame.Width != _bitmapWidth || frame.Height != _bitmapHeight) CreateBitmap(frame.Width, frame.Height);
        Marshal.Copy(frame.Pixels, 0, _bits, frame.Pixels.Length);
        var destination = new PointNative(state.X, state.Y);
        var source = new PointNative(0, 0);
        var size = new SizeNative(frame.Width, frame.Height);
        var blend = new BlendFunction(0, 0, state.Alpha, 1);
        if (!UpdateLayeredWindow(_window, 0, ref destination, ref size, _memoryDc, ref source, 0, ref blend, UlwAlpha))
            throw new InvalidOperationException($"UpdateLayeredWindow failed ({Marshal.GetLastWin32Error()}).");
        if (!SetWindowPos(_window, HwndTopmost, state.X, state.Y, frame.Width, frame.Height, SwpNoActivate | SwpShowWindow))
            throw new InvalidOperationException($"SetWindowPos failed ({Marshal.GetLastWin32Error()}).");
    }

    private static void Reordered(nint hook, uint eventType, nint window, int objectId, int childId, uint thread, uint time)
    {
        if (_instance is not { } instance || instance._reorderHook != hook) return;
        // Only a game that actually got above the pill is answered, so the
        // pill's own reassert does not feed back into this hook.
        if (instance._visible && instance._shown is { TargetWindow: not 0 } shown && ClipOverlayWindowCheck.IsBelow(instance._window, shown.TargetWindow))
            SetWindowPos(instance._window, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
    }

    private void Unhook()
    {
        if (_reorderHook == 0) return;
        UnhookWinEvent(_reorderHook);
        _reorderHook = 0;
    }

    private void CreateBitmap(int width, int height)
    {
        DestroyBitmap();
        _bitmapWidth = width;
        _bitmapHeight = height;
        _memoryDc = CreateCompatibleDC(0);
        var info = new BitmapInfo { Header = new BitmapInfoHeader { Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(), Width = width, Height = -height, Planes = 1, BitCount = 32 } };
        _bitmap = CreateDIBSection(_memoryDc, ref info, 0, out _bits, 0, 0);
        _oldBitmap = SelectObject(_memoryDc, _bitmap);
    }

    private void DestroyBitmap()
    {
        if (_memoryDc != 0 && _oldBitmap != 0) SelectObject(_memoryDc, _oldBitmap);
        if (_bitmap != 0) DeleteObject(_bitmap);
        if (_memoryDc != 0) DeleteDC(_memoryDc);
        _memoryDc = _bitmap = _oldBitmap = _bits = 0;
        _bitmapWidth = _bitmapHeight = 0;
    }

    private static void RegisterWindowClass()
    {
        if (Interlocked.Exchange(ref _classRegistered, 1) != 0) return;
        var value = new WindowClass { Size = (uint)Marshal.SizeOf<WindowClass>(), Instance = GetModuleHandle(null), ClassName = ClassName, WindowProcedure = SharedWindowProc };
        if (RegisterClassEx(ref value) == 0 && Marshal.GetLastWin32Error() != 1410) throw new InvalidOperationException($"Could not register the recording status class ({Marshal.GetLastWin32Error()}).");
    }

    private static nint WindowProcedure(nint window, uint message, nint wParam, nint lParam)
    {
        if (_instance is not { } instance || instance._window != window) return DefWindowProc(window, message, wParam, lParam);
        switch (message)
        {
            case WmAppApply: instance.Apply(); return 0;
            // Only Dispose closes it; a stray WM_CLOSE from elsewhere must not.
            case WmClose:
                if (instance._disposed) DestroyWindow(window);
                return 0;
            case WmDestroy: PostQuitMessage(0); return 0;
            default: return DefWindowProc(window, message, wParam, lParam);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct PointNative { public int X, Y; public PointNative(int x, int y) { X = x; Y = y; } }
    [StructLayout(LayoutKind.Sequential)] private struct SizeNative { public int Width, Height; public SizeNative(int width, int height) { Width = width; Height = height; } }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct BlendFunction { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; public BlendFunction(byte op, byte flags, byte alpha, byte format) { BlendOp = op; BlendFlags = flags; SourceConstantAlpha = alpha; AlphaFormat = format; } }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo { public BitmapInfoHeader Header; public uint Colors; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfoHeader { public uint Size; public int Width, Height; public ushort Planes, BitCount; public uint Compression, SizeImage; public int XPelsPerMeter, YPelsPerMeter; public uint ColorsUsed, ColorsImportant; }
    [StructLayout(LayoutKind.Sequential)] private struct Message { public nint Window; public uint Value; public nint WParam, LParam; public uint Time; public PointNative Point; public uint Private; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WindowClass { public uint Size, Style; public WindowProc? WindowProcedure; public int ClassExtra, WindowExtra; public nint Instance, Icon, Cursor, Background; [MarshalAs(UnmanagedType.LPWStr)] public string? MenuName; [MarshalAs(UnmanagedType.LPWStr)] public string ClassName; public nint SmallIcon; }
    private delegate nint WindowProc(nint window, uint message, nint wParam, nint lParam);
    private delegate void WinEventProc(nint hook, uint eventType, nint window, int objectId, int childId, uint thread, uint time);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint module, WinEventProc callback, uint processId, uint threadId, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? moduleName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WindowClass windowClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowEx(int extendedStyle, string className, string windowName, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern nint DefWindowProc(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out Message message, nint window, uint minimum, uint maximum);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] private static extern nint DispatchMessage(ref Message message);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, uint command);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UpdateLayeredWindow(nint window, nint destinationDc, ref PointNative destination, ref SizeNative size, nint sourceDc, ref PointNative source, uint colorKey, ref BlendFunction blend, uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint value);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint value);
}
