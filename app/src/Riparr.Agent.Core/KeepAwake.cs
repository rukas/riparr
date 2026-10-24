using System.Runtime.InteropServices;

namespace Riparr.Agent.Core;

/// <summary>
/// Keeps Windows from sleeping while the agent is scanning, ripping or uploading, with a power request
/// (what <c>powercfg /requests</c> lists), cleared again when idle. The screen may still turn off. A no-op
/// on other platforms.
/// </summary>
public sealed class KeepAwake : IDisposable
{
    private readonly IntPtr _request;
    private readonly object _gate = new();
    private int _holds;

    public KeepAwake()
    {
        if (!OperatingSystem.IsWindows()) return;
        var context = new ReasonContext
        {
            Version = 0,
            Flags = PowerRequestContextSimpleString,
            Reason = "Riparr Agent is ripping or uploading a disc",
        };
        _request = PowerCreateRequest(ref context);
    }

    /// <summary>Stay awake until the returned handle is disposed. Holds nest.</summary>
    public IDisposable Hold()
    {
        lock (_gate)
        {
            if (_holds++ == 0 && _request != IntPtr.Zero && _request != InvalidHandle)
                PowerSetRequest(_request, PowerRequestSystemRequired);
        }
        return new Release(this);
    }

    private void Drop()
    {
        lock (_gate)
        {
            if (--_holds == 0 && _request != IntPtr.Zero && _request != InvalidHandle)
                PowerClearRequest(_request, PowerRequestSystemRequired);
        }
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows() && _request != IntPtr.Zero && _request != InvalidHandle)
            CloseHandle(_request);
    }

    private sealed class Release(KeepAwake owner) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) owner.Drop();
        }
    }

    private static readonly IntPtr InvalidHandle = new(-1);
    private const uint PowerRequestContextSimpleString = 0x1;
    private const int PowerRequestSystemRequired = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string Reason;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerSetRequest(IntPtr request, int requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerClearRequest(IntPtr request, int requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
