using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CANDesk.Core.Scheduling;

/// <summary>
/// High-resolution wait primitive for <see cref="TxScheduler"/>'s dedicated cyclic thread.
/// On Windows 10 1803+ / Windows 11, uses <c>CREATE_WAITABLE_TIMER_HIGH_RESOLUTION</c> paired with
/// a wake event so sleeping consumes ~0% CPU while avoiding 15.6ms ThreadPool/timer-coalescing
/// jitter, followed by a brief sub-millisecond spin to hit the exact <see cref="Stopwatch"/>
/// deadline. Falls back to <see cref="AutoResetEvent"/> on older OSes or non-Windows platforms.
/// </summary>
internal sealed partial class HighResolutionWaitTimer : IDisposable
{
    private const uint CreateWaitableTimerHighResolution = 0x0000_0002;
    private const uint TimerAllAccess = 0x001F_0003;
    private const uint Infinite = 0xFFFF_FFFF;
    private const uint WaitObject0 = 0x0000_0000;
    private static readonly double SpinThresholdMs = 1.5;

    private readonly nint _timerHandle;
    private readonly nint _wakeEventHandle;
    private readonly AutoResetEvent? _fallbackWakeEvent;
    private readonly bool _useNativeTimer;
    private int _wakeRequested;
    private int _disposed;

    public HighResolutionWaitTimer()
    {
        if (OperatingSystem.IsWindows())
        {
            var timer = CreateWaitableTimerEx(nint.Zero, nint.Zero, CreateWaitableTimerHighResolution, TimerAllAccess);
            if (timer != nint.Zero)
            {
                var wakeEvent = CreateEvent(nint.Zero, bManualReset: false, bInitialState: false, nint.Zero);
                if (wakeEvent != nint.Zero)
                {
                    _timerHandle = timer;
                    _wakeEventHandle = wakeEvent;
                    _useNativeTimer = true;
                    return;
                }

                CloseHandle(timer);
            }
        }

        _fallbackWakeEvent = new AutoResetEvent(false);
    }

    public void Wake()
    {
        Interlocked.Exchange(ref _wakeRequested, 1);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_useNativeTimer && OperatingSystem.IsWindows())
        {
            SetEvent(_wakeEventHandle);
        }
        else
        {
            try
            {
                _fallbackWakeEvent?.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public void WaitForWake()
    {
        if (Interlocked.Exchange(ref _wakeRequested, 0) != 0)
        {
            return;
        }

        if (_useNativeTimer && OperatingSystem.IsWindows())
        {
            WaitForSingleObject(_wakeEventHandle, Infinite);
        }
        else
        {
            _fallbackWakeEvent?.WaitOne();
        }

        Interlocked.Exchange(ref _wakeRequested, 0);
    }

    /// <summary>Waits until <paramref name="targetStopwatchTicks"/> or until <see cref="Wake"/> is
    /// signalled. Returns immediately if the deadline has already passed or a wake is pending.</summary>
    public void WaitUntilOrWake(long targetStopwatchTicks)
    {
        if (Interlocked.Exchange(ref _wakeRequested, 0) != 0)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (now >= targetStopwatchTicks)
        {
            return;
        }

        var remainingMs = (targetStopwatchTicks - now) * 1000.0 / Stopwatch.Frequency;
        if (remainingMs > SpinThresholdMs)
        {
            var sleepMs = remainingMs - SpinThresholdMs;
            if (_useNativeTimer && OperatingSystem.IsWindows())
            {
                if (WaitNativeTimer(sleepMs))
                {
                    return;
                }
            }
            else
            {
                var waitMs = (int)Math.Floor(sleepMs);
                if (waitMs > 0 && _fallbackWakeEvent?.WaitOne(waitMs) == true)
                {
                    Interlocked.Exchange(ref _wakeRequested, 0);
                    return;
                }
            }
        }

        var spinner = new SpinWait();
        while (Stopwatch.GetTimestamp() < targetStopwatchTicks)
        {
            if (Volatile.Read(ref _wakeRequested) != 0)
            {
                Interlocked.Exchange(ref _wakeRequested, 0);
                return;
            }

            spinner.SpinOnce(sleep1Threshold: -1);
        }
    }

    [SupportedOSPlatform("windows")]
    private bool WaitNativeTimer(double sleepMs)
    {
        // Relative due time in negative 100-nanosecond intervals.
        var dueTime100ns = -Math.Max(1L, (long)(sleepMs * 10_000.0));
        if (!SetWaitableTimer(_timerHandle, ref dueTime100ns, 0, nint.Zero, nint.Zero, false))
        {
            return false;
        }

        Span<nint> handles = [_wakeEventHandle, _timerHandle];
        var result = WaitForMultipleObjects(2, ref MemoryMarshal.GetReference(handles), false, Infinite);
        if (result == WaitObject0)
        {
            Interlocked.Exchange(ref _wakeRequested, 0);
            return true;
        }

        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_useNativeTimer && OperatingSystem.IsWindows())
        {
            SetEvent(_wakeEventHandle);
            CloseHandle(_timerHandle);
            CloseHandle(_wakeEventHandle);
        }
        else
        {
            _fallbackWakeEvent?.Set();
            _fallbackWakeEvent?.Dispose();
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", SetLastError = true)]
    [SupportedOSPlatform("windows")]
    private static partial nint CreateWaitableTimerEx(nint lpTimerAttributes, nint lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [SupportedOSPlatform("windows")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWaitableTimer(nint hTimer, ref long lpDueTime, int lPeriod, nint pfnCompletionRoutine, nint lpArgToCompletionRoutine, [MarshalAs(UnmanagedType.Bool)] bool fResume);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateEventW", SetLastError = true)]
    [SupportedOSPlatform("windows")]
    private static partial nint CreateEvent(nint lpEventAttributes, [MarshalAs(UnmanagedType.Bool)] bool bManualReset, [MarshalAs(UnmanagedType.Bool)] bool bInitialState, nint lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [SupportedOSPlatform("windows")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetEvent(nint hEvent);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [SupportedOSPlatform("windows")]
    private static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [SupportedOSPlatform("windows")]
    private static partial uint WaitForMultipleObjects(uint nCount, ref nint lpHandles, [MarshalAs(UnmanagedType.Bool)] bool bWaitAll, uint dwMilliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [SupportedOSPlatform("windows")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);
}
