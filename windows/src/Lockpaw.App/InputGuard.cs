using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Lockpaw;

internal readonly record struct InputSnapshot(
    bool Covered,
    bool PasswordOpen,
    bool HelloOpen,
    HotkeyChord Hotkey,
    IntPtr[] Windows);

internal sealed class InputGuard : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly NativeMethods.HookProc _keyboard;
    private readonly NativeMethods.HookProc _mouse;
    private IntPtr _keyboardHook;
    private IntPtr _mouseHook;
    private long _lastActivity;

    public InputGuard(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _keyboard = KeyboardProc;
        _mouse = MouseProc;
    }

    public Func<InputSnapshot>? Query { get; set; }
    public Action? Hotkey { get; set; }
    public Action? Activity { get; set; }
    public bool Installed => _keyboardHook != IntPtr.Zero && _mouseHook != IntPtr.Zero;

    public bool Ensure()
    {
        if (_keyboardHook == IntPtr.Zero)
            _keyboardHook = NativeMethods.SetWindowsHookEx(NativeMethods.WhKeyboardLl, _keyboard, NativeMethods.GetModuleHandle(null), 0);
        if (_mouseHook == IntPtr.Zero)
            _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WhMouseLl, _mouse, NativeMethods.GetModuleHandle(null), 0);
        return Installed;
    }

    public void Dispose()
    {
        if (_keyboardHook != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_keyboardHook);
        if (_mouseHook != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_mouseHook);
        _keyboardHook = IntPtr.Zero;
        _mouseHook = IntPtr.Zero;
    }

    private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0) return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        try
        {
            var data = Marshal.PtrToStructure<NativeMethods.KeyboardHook>(lParam);
            var message = (int)wParam;
            var down = message is NativeMethods.WmKeyDown or NativeMethods.WmSysKeyDown;
            var up = message is NativeMethods.WmKeyUp or NativeMethods.WmSysKeyUp;
            if (!down && !up) return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);

            var snap = Query?.Invoke() ?? default;
            var ctrl = Down(NativeMethods.VkControl);
            var alt = Down(NativeMethods.VkMenu);
            var shift = Down(NativeMethods.VkShift);
            var win = Down(NativeMethods.VkLWin) || Down(NativeMethods.VkRWin);
            var action = InputBlockPolicy.Decide(
                snap.Covered, snap.PasswordOpen, snap.HelloOpen, snap.Hotkey,
                (int)data.vkCode, down, ctrl, alt, shift, win);

            if (action == HookAction.Hotkey && down)
            {
                _dispatcher.InvokeAsync(() => Hotkey?.Invoke());
                return (IntPtr)1;
            }
            if (snap.Covered && down) NoteActivity();
            if (action == HookAction.Swallow) return (IntPtr)1;
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }
        catch (Exception ex)
        {
            AppLog.Write("keyboard hook: " + ex.Message);
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }
    }

    private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0) return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        try
        {
            var snap = Query?.Invoke() ?? default;
            if (!snap.Covered) return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);

            var data = Marshal.PtrToStructure<NativeMethods.MouseHook>(lParam);
            var under = NativeMethods.WindowFromPoint(data.pt);
            var ours = false;
            foreach (var hwnd in snap.Windows)
            {
                if (hwnd == under) { ours = true; break; }
            }
            NoteActivity();
            if (InputBlockPolicy.SwallowMouse(snap.Covered, snap.HelloOpen, ours)) return (IntPtr)1;
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }
        catch (Exception ex)
        {
            AppLog.Write("mouse hook: " + ex.Message);
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }
    }

    private void NoteActivity()
    {
        var now = Environment.TickCount64;
        if (now - _lastActivity < 250) return;
        _lastActivity = now;
        _dispatcher.InvokeAsync(() => Activity?.Invoke());
    }

    private static bool Down(int virtualKey) => (NativeMethods.GetAsyncKeyState(virtualKey) & 0x8000) != 0;
}
