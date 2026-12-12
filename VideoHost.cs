using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ReelPlayer;

/// <summary>
/// A plain black native child window that mpv renders into (via --wid).
/// It is disabled so it never takes keyboard focus or mouse input: the overlay window handles input.
/// </summary>
public sealed class VideoHost : HwndHost
{
    const string ClassName = "ReelVideoHost";
    static Native.WndProc? s_wndProc;

    public IntPtr Hwnd { get; private set; }

    public event Action? PositionChanged;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureClass();
        Hwnd = Native.CreateWindowEx(0, ClassName, "",
            Native.WS_CHILD | Native.WS_VISIBLE | Native.WS_CLIPCHILDREN | Native.WS_CLIPSIBLINGS | Native.WS_DISABLED,
            0, 0, 1, 1, hwndParent.Handle, IntPtr.Zero, Native.GetModuleHandle(null), IntPtr.Zero);
        if (Hwnd == IntPtr.Zero)
            throw new Win32Exception();
        return new HandleRef(this, Hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        Native.DestroyWindow(hwnd.Handle);
        Hwnd = IntPtr.Zero;
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        PositionChanged?.Invoke();
    }

    static void EnsureClass()
    {
        if (s_wndProc != null) return;
        s_wndProc = WndProc;
        var wc = new Native.WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<Native.WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_wndProc),
            hInstance = Native.GetModuleHandle(null),
            hbrBackground = Native.BlackBrush,
            hCursor = Native.ArrowCursor,
            lpszClassName = ClassName,
        };
        if (Native.RegisterClassEx(ref wc) == 0)
            throw new Win32Exception();
    }

    static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == Native.WM_SIZE)
        {
            // Keep mpv's child window filling the host.
            long lp = lParam.ToInt64();
            int width = (int)(lp & 0xFFFF), height = (int)((lp >> 16) & 0xFFFF);
            var child = Native.GetWindow(hwnd, Native.GW_CHILD);
            if (child != IntPtr.Zero)
                Native.SetWindowPos(child, IntPtr.Zero, 0, 0, width, height,
                    Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_ASYNCWINDOWPOS);
        }
        return Native.DefWindowProc(hwnd, msg, wParam, lParam);
    }
}
