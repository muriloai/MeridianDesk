using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MeridianDesk.App.Services;

public sealed class IdleLockMonitor : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    private readonly DispatcherTimer _timer;
    private readonly Action _onLockRequested;
    private readonly Action _onPowerResumed;
    private readonly Func<Task> _onPowerSuspending;
    private int _idleMinutes = 5;
    private bool _lockOnSessionLock = true;

    public IdleLockMonitor(Action onLockRequested, Action onPowerResumed, Func<Task> onPowerSuspending)
    {
        _onLockRequested = onLockRequested;
        _onPowerResumed = onPowerResumed;
        _onPowerSuspending = onPowerSuspending;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _timer.Tick += OnTick;
        _timer.Start();

        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    public void UpdatePolicy(int idleMinutes, bool lockOnWindowsSessionLock)
    {
        _idleMinutes = Math.Max(0, idleMinutes);
        _lockOnSessionLock = lockOnWindowsSessionLock;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_idleMinutes <= 0)
            return;

        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info))
            return;

        var idleMs = unchecked((uint)Environment.TickCount - info.dwTime);
        if (idleMs >= (uint)_idleMinutes * 60_000)
        {
            _onLockRequested();
        }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (_lockOnSessionLock && e.Reason == SessionSwitchReason.SessionLock)
        {
            _onLockRequested();
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            // Persist before Windows stops this process. The timer never
            // restarts itself after resume.
            try
            { _onPowerSuspending().GetAwaiter().GetResult(); }
            catch { /* The dock surfaces a checkpoint failure on its next refresh. */ }
        }
        else if (e.Mode == PowerModes.Resume)
        {
            _onPowerResumed();
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
    }
}
