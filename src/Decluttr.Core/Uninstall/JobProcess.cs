using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Decluttr.Core.Uninstall;

/// <summary>
/// Starts a program inside a Windows job object and waits until it <em>and every process it
/// started</em> have exited. Many uninstallers copy themselves to a temp folder, relaunch and exit
/// straight away; waiting on the first process alone would report "done" too early.
/// The process is created suspended and added to the job before it runs, so no child escapes.
/// Nothing is ever killed: closing Decluttr or cancelling leaves the uninstaller running.
/// </summary>
public static class JobProcess
{
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const int JobObjectBasicAccountingInformation = 1;
    private const uint Infinite = 0xFFFFFFFF;

    /// <summary>Runs <paramref name="program"/> and returns the first process's exit code once the whole tree has exited.</summary>
    public static async Task<int> RunAndWaitForTreeAsync(string program, string arguments, bool hidden)
    {
        string commandLine = CommandLine.Build(program, arguments);
        var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
        uint flags = CreateSuspended | CreateUnicodeEnvironment | (hidden ? CreateNoWindow : 0);

        IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        try
        {
            // lpApplicationName is the exact program, so an unquoted path can never resolve to e.g. C:\Program.exe.
            if (!CreateProcessW(program, new System.Text.StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false, flags,
                    IntPtr.Zero, Path.GetDirectoryName(program), ref startup, out ProcessInformation info))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Couldn't start " + program);
            }

            try
            {
                // Can fail if Decluttr's own job forbids nesting; then we fall back to waiting on the first process.
                bool inJob = AssignProcessToJobObject(job, info.hProcess);
                _ = ResumeThread(info.hThread);

                await Task.Run(() => WaitForSingleObject(info.hProcess, Infinite)).ConfigureAwait(false);
                if (inJob)
                {
                    while (ActiveProcesses(job) > 0)
                    {
                        await Task.Delay(500).ConfigureAwait(false);
                    }
                }

                return GetExitCodeProcess(info.hProcess, out uint exitCode) ? unchecked((int)exitCode) : -1;
            }
            finally
            {
                CloseHandle(info.hThread);
                CloseHandle(info.hProcess);
            }
        }
        finally
        {
            CloseHandle(job); // The job has no kill-on-close limit, so this never ends anything.
        }
    }

    private static uint ActiveProcesses(IntPtr job)
    {
        int size = Marshal.SizeOf<JobBasicAccounting>();
        return QueryInformationJobObject(job, JobObjectBasicAccountingInformation, out JobBasicAccounting info, size, IntPtr.Zero)
            ? info.ActiveProcesses
            : 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicAccounting
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string applicationName, System.Text.StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory,
        ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, out JobBasicAccounting info, int length, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
