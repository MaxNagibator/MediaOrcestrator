using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MediaOrcestrator.Modules;

internal static class WindowsProcessCpuLimit
{
    private const int JobObjectCpuRateControlInformation = 15;
    private const uint EnableHardCap = 0x1 | 0x4;

    public static SafeFileHandle Apply(Process process, int percent)
    {
        var job = CreateJobObject(IntPtr.Zero, IntPtr.Zero);
        var limits = new CpuRateControl
        {
            ControlFlags = EnableHardCap,
            CpuRate = (uint)(percent * 100),
        };

        if (job.IsInvalid ||
            !SetInformationJobObject(job, JobObjectCpuRateControlInformation, ref limits, Marshal.SizeOf<CpuRateControl>()) ||
            !AssignProcessToJobObject(job, process.SafeHandle))
        {
            var error = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new Win32Exception(error);
        }

        return job;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CpuRateControl
    {
        public uint ControlFlags;
        public uint CpuRate;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, IntPtr name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref CpuRateControl information, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
