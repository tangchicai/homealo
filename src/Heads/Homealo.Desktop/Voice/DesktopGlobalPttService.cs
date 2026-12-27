using System.Runtime.InteropServices;
using Homealo.Core;
using SharpHook;
using SharpHook.Data;

namespace Homealo.Desktop.Voice;

/// <summary>
/// Desktop global Push-to-Talk hotkey service powered by SharpHook (Windows &amp; Linux X11).
/// Supports keyboard keys (RightCtrl, F9, V, CapsLock, etc.) and gaming mouse side buttons (Button4, Button5).
/// Automatically reports a Wayland hint when running under a Linux Wayland session.
/// </summary>
public sealed class DesktopGlobalPttService : IGlobalPttService
{
    private readonly Lock _gate = new();
    private SimpleGlobalHook? _hook;
    private bool _enabled;
    private bool _isPressed;
    private string _activeBinding = "VcRightControl";
    private string _statusHint = "全局 PTT 就绪";
    private bool _disposed;

    public bool IsSupported { get; }
    public bool IsPressed { get { lock (_gate) return _isPressed; } }
    public string ActiveBinding { get { lock (_gate) return _activeBinding; } }
    public string StatusHint { get { lock (_gate) return _statusHint; } }

    public event Action<bool>? PttStateChanged;
    public event Action<string>? StatusChanged;

    public DesktopGlobalPttService(string? initialBinding = null)
    {
        if (!string.IsNullOrWhiteSpace(initialBinding))
            _activeBinding = initialBinding.Trim();

        bool isWayland = OperatingSystem.IsLinux() &&
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        IsSupported = OperatingSystem.IsWindows() || (OperatingSystem.IsLinux() && !isWayland);

        _statusHint = isWayland
            ? "检测到 Linux Wayland 桌面：系统限制全局键盘钩子，请使用 VAD 语音激活或界面按住说话按钮"
            : $"全局 PTT 绑定：{_activeBinding}（仅在进入房间并选择 PTT 模式时激活）";
    }

    public void SetBinding(string keyName)
    {
        if (string.IsNullOrWhiteSpace(keyName)) return;
        lock (_gate)
        {
            _activeBinding = keyName.Trim();
            if (_isPressed)
            {
                _isPressed = false;
                PttStateChanged?.Invoke(false);
            }
            UpdateStatusLocked();
        }
        StatusChanged?.Invoke(StatusHint);
    }

    public void SetEnabled(bool enabled)
    {
        if (_disposed) return;
        lock (_gate)
        {
            _enabled = enabled;
            if (!enabled)
            {
                if (_isPressed)
                {
                    _isPressed = false;
                    PttStateChanged?.Invoke(false);
                }
                StopHookLocked();
                UpdateStatusLocked();
            }
            else if (IsSupported)
            {
                StartHookLocked();
                UpdateStatusLocked();
            }
        }
        StatusChanged?.Invoke(StatusHint);
    }

    private void StartHookLocked()
    {
        if (_hook is not null) return;
        try
        {
            var hook = new SimpleGlobalHook();
            hook.KeyPressed += OnKeyPressed;
            hook.KeyReleased += OnKeyReleased;
            hook.MousePressed += OnMousePressed;
            hook.MouseReleased += OnMouseReleased;
            _hook = hook;
            _ = hook.RunAsync();
        }
        catch (Exception ex)
        {
            _hook = null;
            _statusHint = $"全局 PTT 启动失败 ({ex.Message})，请改用 VAD 或界面按住说话";
        }
    }

    private void StopHookLocked()
    {
        SimpleGlobalHook? hook = _hook;
        _hook = null;
        if (hook is not null)
        {
            hook.KeyPressed -= OnKeyPressed;
            hook.KeyReleased -= OnKeyReleased;
            hook.MousePressed -= OnMousePressed;
            hook.MouseReleased -= OnMouseReleased;
            try { hook.Dispose(); } catch { }
        }
    }

    private void OnKeyPressed(object? sender, KeyboardHookEventArgs e)
    {
        if (MatchesKey(e.Data.KeyCode))
            SetPressedState(true);
    }

    private void OnKeyReleased(object? sender, KeyboardHookEventArgs e)
    {
        if (MatchesKey(e.Data.KeyCode))
            SetPressedState(false);
    }

    private void OnMousePressed(object? sender, MouseHookEventArgs e)
    {
        if (MatchesMouse(e.Data.Button))
            SetPressedState(true);
    }

    private void OnMouseReleased(object? sender, MouseHookEventArgs e)
    {
        if (MatchesMouse(e.Data.Button))
            SetPressedState(false);
    }

    private bool MatchesKey(KeyCode code)
    {
        string binding;
        lock (_gate)
        {
            if (!_enabled) return false;
            binding = _activeBinding;
        }
        return Enum.TryParse(binding, ignoreCase: true, out KeyCode target) && target == code;
    }

    private bool MatchesMouse(MouseButton button)
    {
        string binding;
        lock (_gate)
        {
            if (!_enabled) return false;
            binding = _activeBinding;
        }
        return binding.StartsWith("Mouse", StringComparison.OrdinalIgnoreCase) &&
               Enum.TryParse(binding.Substring(5), ignoreCase: true, out MouseButton target) &&
               target == button;
    }

    private void SetPressedState(bool pressed)
    {
        bool changed = false;
        lock (_gate)
        {
            if (_enabled && _isPressed != pressed)
            {
                _isPressed = pressed;
                changed = true;
            }
        }
        if (changed)
            PttStateChanged?.Invoke(pressed);
    }

    private void UpdateStatusLocked()
    {
        if (!IsSupported) return;
        _statusHint = _enabled && _hook is not null
            ? $"✅ 全局 PTT 监听中：按住 [{_activeBinding}] 说话"
            : $"全局 PTT 待命（绑定：{_activeBinding}）";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_gate)
        {
            _enabled = false;
            StopHookLocked();
        }
    }
}
