using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace VSModToolkit.Core.DebugBridge;

public interface IDebugProcessLauncher
{
    int StartDetached(ProcessStartInfo psi);
    bool IsProcessAlive(int pid);
    bool TryCloseAndKill(int pid, bool isClientWindow, int gracefulWaitMs);
}

public sealed class SystemDebugProcessLauncher : IDebugProcessLauncher
{
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNewProcessGroup = 0x00000200;
    private const uint CreateNoWindow = 0x08000000;
    private const int StartfUseShowWindow = 0x00000001;
    private const short SwShowNoActivate = 4;

    public int StartDetached(ProcessStartInfo psi)
    {
        if (OperatingSystem.IsWindows())
        {
            return StartDetachedWindowsNoInherit(psi);
        }

        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process '{psi.FileName}'.");
        var pid = process.Id;
        process.Dispose();
        return pid;
    }

    public bool IsProcessAlive(int pid) => IsProcessAliveById(pid);

    internal static bool IsProcessAliveById(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static int StartDetachedWindowsNoInherit(ProcessStartInfo psi)
    {
        var cmdLine = BuildCommandLine(psi);
        var envBlock = BuildUnicodeEnvironmentBlock(psi);
        var startupInfo = new STARTUPINFO
        {
            cb = Marshal.SizeOf<STARTUPINFO>(),
            dwFlags = StartfUseShowWindow,
            wShowWindow = SwShowNoActivate
        };

        IntPtr hiddenDesktop = IntPtr.Zero;
        if (!string.Equals(Environment.GetEnvironmentVariable("VSMOD_HIDDEN_DESKTOP"), "0", StringComparison.Ordinal) &&
            psi.Environment.TryGetValue("VSMOD_BRIDGE_SIDE", out var side) &&
            string.Equals(side, "client", StringComparison.OrdinalIgnoreCase))
        {
            var deskName = $"VSModToolkitHidden_{Guid.NewGuid():N}";
            hiddenDesktop = CreateDesktopW(deskName, null, IntPtr.Zero, 0, 0x10000000u, IntPtr.Zero);
            if (hiddenDesktop != IntPtr.Zero)
            {
                startupInfo.lpDesktop = deskName;
            }
        }

        var flags = CreateUnicodeEnvironment | CreateNewProcessGroup | CreateNoWindow;
        var workDir = string.IsNullOrWhiteSpace(psi.WorkingDirectory) ? null : psi.WorkingDirectory;

        // bInheritHandles=false prevents detached VS processes from inheriting MCP/CLI stdout/stderr pipes.
        bool ok = CreateProcessW(
            null,
            new StringBuilder(cmdLine),
            IntPtr.Zero,
            IntPtr.Zero,
            false,
            flags,
            envBlock,
            workDir,
            ref startupInfo,
            out var procInfo);

        if (!ok)
        {
            var err = Marshal.GetLastWin32Error();
            if (hiddenDesktop != IntPtr.Zero) CloseDesktop(hiddenDesktop);
            throw new InvalidOperationException($"CreateProcessW failed for '{psi.FileName}' (Win32 error {err}).");
        }

        CloseHandle(procInfo.hThread);
        CloseHandle(procInfo.hProcess);
        return (int)procInfo.dwProcessId;
    }

    internal static string BuildCommandLine(ProcessStartInfo psi)
    {
        var sb = new StringBuilder();
        AppendQuotedArg(sb, psi.FileName);
        foreach (var arg in psi.ArgumentList)
        {
            sb.Append(' ');
            AppendQuotedArg(sb, arg);
        }
        return sb.ToString();
    }

    private static void AppendQuotedArg(StringBuilder sb, string arg)
    {
        sb.Append('"');
        int backslashes = 0;
        foreach (var ch in arg)
        {
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                sb.Append('\\', backslashes);
                backslashes = 0;
                sb.Append(ch);
            }
        }
        sb.Append('\\', backslashes * 2);
        sb.Append('"');
    }

    internal static string BuildUnicodeEnvironmentBlock(ProcessStartInfo psi)
    {
        var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in psi.Environment)
        {
            if (kv.Key is not null && kv.Value is not null)
            {
                env[kv.Key] = kv.Value;
            }
        }

        var sb = new StringBuilder();
        foreach (var kv in env)
        {
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        }
        sb.Append('\0');
        return sb.ToString();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        [MarshalAs(UnmanagedType.LPWStr)] string lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateDesktopW(string lpszDesktop, string? lpszDevice, IntPtr pDevmode, int dwFlags, uint dwDesiredAccess, IntPtr lpsa);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    public bool TryCloseAndKill(int pid, bool isClientWindow, int gracefulWaitMs)
    {
        if (pid <= 0)
        {
            return true;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            return TerminateProcess(proc, isClientWindow, gracefulWaitMs);
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TerminateProcess(Process proc, bool isClientWindow, int gracefulWaitMs)
    {
        if (proc.HasExited) return true;
        if (isClientWindow)
            TryCloseWindowSafe(proc);
        if (gracefulWaitMs > 0 && proc.WaitForExit(gracefulWaitMs))
            return true;
        proc.Kill(entireProcessTree: true);
        return proc.WaitForExit(5_000);
    }

    private static void TryCloseWindowSafe(Process proc)
    {
        try { proc.CloseMainWindow(); }
        catch { /* Fall through to wait/kill. */ }
    }
}
