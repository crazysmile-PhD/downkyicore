using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DownKyi.Platform;

internal static class WindowsSparseFile
{
    private const uint SetSparse = 0x000900C4;
    private const int ErrorIoPending = 997;

    // A hint only. Unsupported volumes keep the ordinary file and the same checkpoint format.
    internal static bool TrySet(SafeFileHandle handle, bool enabled)
    {
        if (!OperatingSystem.IsWindows()) return false;

        using var completed = new ManualResetEvent(false);
        // This handle is also used by RandomAccess. Suppress completion-port delivery
        // for this one control request so the runtime cannot mistake it for its own I/O.
        var operation = new NativeOverlapped
        {
            EventHandle = completed.SafeWaitHandle.DangerousGetHandle() | 1
        };
        byte value = enabled ? (byte)1 : (byte)0;
        return SafeNativeMethods.DeviceIoControl(handle, SetSparse, ref value, 1, 0, 0, 0, ref operation)
            || (Marshal.GetLastPInvokeError() == ErrorIoPending &&
                SafeNativeMethods.GetOverlappedResult(handle, ref operation, out _, true));
    }

    private static class SafeNativeMethods
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeviceIoControl(
            SafeFileHandle handle, uint code, ref byte input, uint inputSize,
            nint output, uint outputSize, nint returned, ref NativeOverlapped operation);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetOverlappedResult(
            SafeFileHandle handle, ref NativeOverlapped operation, out uint transferred,
            [MarshalAs(UnmanagedType.Bool)] bool wait);
    }
}
