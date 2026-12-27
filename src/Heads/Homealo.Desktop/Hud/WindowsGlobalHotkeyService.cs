using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Homealo.Desktop.Hud;

/// <summary>
/// Lightweight zero-CPU-idle Windows global hotkey listener using a dedicated Win32 message thread.
/// Registers Ctrl+Alt+L (toggle HUD click-through lock) and Ctrl+Alt+H (toggle HUD visibility).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsGlobalHotkeyService : IDisposable
{
    private const int HotkeyIdToggleLock = 0x5101;
    private const int HotkeyIdToggleVisible = 0x5102;

    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModNoRepeat = 0x4000;

    private const uint VkH = 0x48;
    private const uint VkL = 0x4C;

    private const uint WmQuit = 0x0012;
    private const uint WmHotkey = 0x0312;

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private uint _win32ThreadId;
    private bool _lockRegistered;
    private bool _visibleRegistered;
    private bool _disposed;

    public bool IsLockHotkeyRegistered => _lockRegistered;
    public bool IsVisibleHotkeyRegistered => _visibleRegistered;
    public string StatusHint { get; private set; } = "正在注册全局热键...";

    public event Action? ToggleLockPressed;
    public event Action? ToggleVisiblePressed;

    public WindowsGlobalHotkeyService()
    {
        _thread = new Thread(MessageLoop)
        {
            IsBackground = true,
            Name = "Homealo.Win32GlobalHotkeys"
        };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(1));
    }

    private void MessageLoop()
    {
        _win32ThreadId = GetCurrentThreadId();
        uint mods = ModControl | ModAlt | ModNoRepeat;

        _lockRegistered = RegisterHotKey(0, HotkeyIdToggleLock, mods, VkL);
        _visibleRegistered = RegisterHotKey(0, HotkeyIdToggleVisible, mods, VkH);

        StatusHint = (_lockRegistered, _visibleRegistered) switch
        {
            (true, true) => "全局热键就绪：Ctrl+Alt+L 锁定/解锁穿透 · Ctrl+Alt+H 显示/隐藏 HUD",
            (true, false) => "全局热键部分就绪：Ctrl+Alt+L 可用（Ctrl+Alt+H 被其他程序占用）",
            (false, true) => "全局热键部分就绪：Ctrl+Alt+H 可用（Ctrl+Alt+L 被其他程序占用）",
            _ => "全局热键被其他程序占用，可使用页面按钮控制 HUD 锁定与显隐"
        };

        _ready.Set();

        try
        {
            while (GetMessageW(out Win32Msg msg, 0, 0, 0) > 0)
            {
                if (msg.Message != WmHotkey)
                    continue;

                int id = (int)msg.WParam;
                if (id == HotkeyIdToggleLock)
                    ToggleLockPressed?.Invoke();
                else if (id == HotkeyIdToggleVisible)
                    ToggleVisiblePressed?.Invoke();
            }
        }
        finally
        {
            if (_lockRegistered) UnregisterHotKey(0, HotkeyIdToggleLock);
            if (_visibleRegistered) UnregisterHotKey(0, HotkeyIdToggleVisible);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        uint tid = _win32ThreadId;
        if (tid != 0)
        {
            PostThreadMessageW(tid, WmQuit, 0, 0);
            _thread.Join(TimeSpan.FromMilliseconds(500));
        }
        _ready.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Msg
    {
        public nint Hwnd;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public Win32Point Pt;
        public uint Private;
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterHotKey(nint hWnd, int id);

    [LibraryImport("user32.dll", EntryPoint = "GetMessageW")]
    private static partial int GetMessageW(out Win32Msg lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [LibraryImport("user32.dll", EntryPoint = "PostThreadMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostThreadMessageW(uint idThread, uint msg, nuint wParam, nint lParam);
}
