using System.Runtime.InteropServices;

namespace Glide.App.Services;

/// <summary>
/// 5.2.3 RAM (audit #6): "is Windows short of memory right now". Polled (cheap, from the idle-trim timer, no thread of its own):
/// the kernel's low-memory resource notification, or the GC's own memory load at its high-load threshold as a fallback.
/// Windows only; elsewhere <see cref="IsLow"/> only uses the GC signal.
/// </summary>
internal sealed class MemoryPressureMonitor : IDisposable
{
    private const int LowMemoryResourceNotification = 0;
    private IntPtr _handle;

    public MemoryPressureMonitor()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { _handle = CreateMemoryResourceNotification(LowMemoryResourceNotification); }
        catch { _handle = IntPtr.Zero; } // signal unavailable: the GC fallback still works
    }

    /// <summary>True when the system reports low memory or the GC memory load is at/above its high threshold.</summary>
    public bool IsLow()
    {
        if (_handle != IntPtr.Zero)
        {
            try
            {
                if (QueryMemoryResourceNotification(_handle, out var state) != 0 && state != 0) return true;
            }
            catch { /* fall through to the GC signal */ }
        }
        try
        {
            var info = GC.GetGCMemoryInfo();
            return info.HighMemoryLoadThresholdBytes > 0 && info.MemoryLoadBytes >= info.HighMemoryLoadThresholdBytes;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        var handle = _handle;
        _handle = IntPtr.Zero;
        if (handle != IntPtr.Zero) { try { CloseHandle(handle); } catch { } }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateMemoryResourceNotification(int notificationType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int QueryMemoryResourceNotification(IntPtr handle, out int state);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CloseHandle(IntPtr handle);
}
