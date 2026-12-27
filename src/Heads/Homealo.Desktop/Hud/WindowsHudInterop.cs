using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Homealo.Desktop.Hud;

/// <summary>
/// Source-generated Win32 user32.dll interop for transparent click-through always-on-top HUD windows.
/// Toggles WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE while preserving Avalonia composition flags.
/// </summary>
public static partial class WindowsHudInterop
{
    public const int GwlExStyle = -20;

    public const nint WsExTransparent = 0x0000_0020;
    public const nint WsExToolWindow = 0x0000_0080;
    public const nint WsExLayered = 0x0008_0000;
    public const nint WsExNoActivate = 0x0800_0000;

    private const nint HwndTopMost = -1;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    /// <summary>
    /// Computes the desired extended window style bits for HUD click-through vs interactive layout edit mode.
    /// Preserves all unrelated bits (including WS_EX_NOREDIRECTIONBITMAP used by Avalonia DirectComposition).
    /// </summary>
    public static nint ComputeHudExStyle(nint currentExStyle, bool clickThroughLocked)
    {
        nint style = currentExStyle | WsExToolWindow;
        if (clickThroughLocked)
        {
            style |= WsExLayered | WsExTransparent | WsExNoActivate;
        }
        else
        {
            style &= ~(WsExTransparent | WsExNoActivate);
        }
        return style;
    }

    [SupportedOSPlatform("windows")]
    public static nint GetWindowExStyle(nint hwnd)
    {
        if (hwnd == 0) return 0;
        return nint.Size == 8
            ? GetWindowLongPtrW(hwnd, GwlExStyle)
            : GetWindowLongW(hwnd, GwlExStyle);
    }

    [SupportedOSPlatform("windows")]
    public static bool ApplyClickThroughStyle(nint hwnd, bool clickThroughLocked)
    {
        if (hwnd == 0)
            return false;

        nint current = GetWindowExStyle(hwnd);
        nint next = ComputeHudExStyle(current, clickThroughLocked);

        if (nint.Size == 8)
            SetWindowLongPtrW(hwnd, GwlExStyle, next);
        else
            SetWindowLongW(hwnd, GwlExStyle, (int)next);

        return SetWindowPos(hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpFrameChanged);
    }

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static partial nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static partial nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static partial int GetWindowLongW(nint hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static partial int SetWindowLongW(nint hWnd, int nIndex, int dwNewLong);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(
        nint hWnd,
        nint hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);
}
