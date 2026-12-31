using System.Runtime.InteropServices;

namespace Rtfc.Core;

/// <summary>
/// OS-level path canonicalization: POSIX <c>realpath</c> on Unix and <c>GetFinalPathNameByHandleW</c>
/// (<c>FILE_NAME_NORMALIZED</c>) on Windows. Resolves every symlink, chained symlink, directory junction,
/// Windows 8.3 short name, and on-disk casing for an existing file or directory. Fails closed (<c>false</c>)
/// if the path does not exist, contains a symlink loop, or cannot be opened.
/// </summary>
public static class CanonicalPath
{
    private const uint FileShareAll = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileNameNormalized = 0x0;

    /// <summary>Resolves <paramref name="path"/> to its canonical OS path, returning <c>false</c> on any failure.</summary>
    public static bool TryResolve(string? path, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return OperatingSystem.IsWindows()
            ? TryResolveWindows(path, out canonical)
            : TryResolveUnix(path, out canonical);
    }

    private static bool TryResolveUnix(string path, out string canonical)
    {
        canonical = "";
        var input = Marshal.StringToCoTaskMemUTF8(path);
        var resolved = nint.Zero;
        try
        {
            resolved = UnixRealpath(input, nint.Zero);
            if (resolved == nint.Zero)
            {
                return false;
            }

            var text = Marshal.PtrToStringUTF8(resolved);
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            canonical = ProjectPaths.Full(text);
            return true;
        }
        finally
        {
            if (resolved != nint.Zero)
            {
                UnixFree(resolved);
            }

            Marshal.FreeCoTaskMem(input);
        }
    }

    private static bool TryResolveWindows(string path, out string canonical)
    {
        canonical = "";
        var input = Marshal.StringToHGlobalUni(path);
        var handle = (nint)(-1);
        try
        {
            handle = WinCreateFileW(
                input,
                dwDesiredAccess: 0,
                dwShareMode: FileShareAll,
                lpSecurityAttributes: nint.Zero,
                dwCreationDisposition: OpenExisting,
                dwFlagsAndAttributes: FileFlagBackupSemantics,
                hTemplateFile: nint.Zero);
            if (handle == (nint)(-1) || handle == nint.Zero)
            {
                return false;
            }

            var required = WinGetFinalPathNameByHandleW(handle, nint.Zero, 0, FileNameNormalized);
            if (required == 0 || required > 32768)
            {
                return false;
            }

            var buffer = Marshal.AllocHGlobal(checked((int)required * sizeof(char)));
            try
            {
                var written = WinGetFinalPathNameByHandleW(handle, buffer, required, FileNameNormalized);
                if (written == 0 || written >= required)
                {
                    return false;
                }

                var raw = Marshal.PtrToStringUni(buffer, (int)written);
                if (string.IsNullOrEmpty(raw))
                {
                    return false;
                }

                if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                {
                    raw = @"\\" + raw[8..];
                }
                else if (raw.StartsWith(@"\\?\", StringComparison.Ordinal))
                {
                    raw = raw[4..];
                }

                canonical = ProjectPaths.Full(raw);
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            if (handle != (nint)(-1) && handle != nint.Zero)
            {
                _ = WinCloseHandle(handle);
            }

            Marshal.FreeHGlobal(input);
        }
    }

    // Blittable signatures keep DllImport AOT-clean without unsafe code (same pattern as DaemonLauncher.setsid).
    [DllImport("libc", EntryPoint = "realpath", SetLastError = true)]
    private static extern nint UnixRealpath(nint path, nint resolvedPath);

    [DllImport("libc", EntryPoint = "free")]
    private static extern void UnixFree(nint ptr);

    [DllImport("kernel32", EntryPoint = "CreateFileW", SetLastError = true)]
    private static extern nint WinCreateFileW(
        nint lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [DllImport("kernel32", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static extern uint WinGetFinalPathNameByHandleW(
        nint hFile,
        nint lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    [DllImport("kernel32", EntryPoint = "CloseHandle", SetLastError = true)]
    private static extern int WinCloseHandle(nint hObject);
}
