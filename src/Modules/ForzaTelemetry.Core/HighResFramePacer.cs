using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ForzaTelemetry.Core;

/// <summary>
/// Cross-platform high-resolution frame pacer for 60..240 Hz simulator loops.
/// Uses Windows CREATE_WAITABLE_TIMER_HIGH_RESOLUTION (~0.5ms kernel accuracy, 0% spin CPU, zero global timer pollution)
/// and falls back to Task.Delay + short SpinWait on non-Windows platforms.
/// </summary>
internal sealed partial class HighResFramePacer : IDisposable
{
    private nint _winTimerHandle;
    private bool _disposed;

    public HighResFramePacer()
    {
        if (OperatingSystem.IsWindows())
            _winTimerHandle = TryCreateWindowsHighResTimer();
    }

    public async ValueTask WaitUntilAsync(long targetTimestamp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            long remainingTicks = targetTimestamp - Stopwatch.GetTimestamp();
            if (remainingTicks <= 0)
                return;

            double remainingMs = remainingTicks * 1000.0 / Stopwatch.Frequency;
            if (OperatingSystem.IsWindows() && _winTimerHandle != 0 && remainingMs > 0.65)
            {
                // Leave ~0.35ms margin for wake latency, then finish accurately
                double sleepMs = Math.Min(remainingMs - 0.35, 100.0);
                if (sleepMs > 0.2)
                {
                    long dueTime100Ns = -(long)(sleepMs * 10_000.0);
                    if (SetWaitableTimerEx(_winTimerHandle, ref dueTime100Ns, 0, 0, 0, 0, 0))
                    {
                        uint waitRes = WaitForSingleObject(_winTimerHandle, 200);
                        if (waitRes == 0)
                            continue;
                    }
                }
            }
            else if (remainingMs > 2.2)
            {
                await Task.Delay(Math.Max(1, (int)(remainingMs - 1.5)), ct);
                continue;
            }

            if (remainingMs > 0.05)
                Thread.SpinWait(25);
            else
                return;
        }

        ct.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (OperatingSystem.IsWindows() && _winTimerHandle != 0)
        {
            CloseHandle(_winTimerHandle);
            _winTimerHandle = 0;
        }
    }

    private const uint CreateWaitableTimerHighResolution = 0x0000_0002;
    private const uint TimerAllAccess = 0x001F_0003;

    [SupportedOSPlatform("windows")]
    private static nint TryCreateWindowsHighResTimer()
    {
        try
        {
            nint h = CreateWaitableTimerExW(0, 0, CreateWaitableTimerHighResolution, TimerAllAccess);
            return h;
        }
        catch
        {
            return 0;
        }
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateWaitableTimerExW(nint lpTimerAttributes, nint lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWaitableTimerEx(nint hTimer, ref long lpDueTime, int lPeriod, nint pfnCompletionRoutine, nint lpArgToCompletionRoutine, nint wakeContext, uint tolerableDelay);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);
}
