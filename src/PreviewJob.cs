using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TrackpadForceClick
{
    internal static class PreviewJob
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Limits
        {
            internal long ProcessTime, JobTime;
            internal uint Flags;
            internal UIntPtr MinimumWorkingSet, MaximumWorkingSet;
            internal uint ActiveProcessLimit;
            internal UIntPtr Affinity;
            internal uint Priority, Scheduling;
            internal ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
            internal UIntPtr ProcessMemory, JobMemory, PeakProcess, PeakJob;
        }

        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll",SetLastError=true)]
        private static extern bool SetInformationJobObject(SafeFileHandle job,int kind,ref Limits limits,int bytes);
        [DllImport("kernel32.dll",SetLastError=true)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

        internal static SafeFileHandle Attach(Process worker,int megabytes,bool killOnClose)
        {
            const uint memory=0x100, kill=0x2000, noErrorDialog=0x400;
            var limits=new Limits {
                Flags=memory|noErrorDialog|(killOnClose?kill:0),
                ProcessMemory=new UIntPtr((ulong)megabytes*1024*1024)
            };
            var job=CreateJobObject(IntPtr.Zero,null);
            try
            {
                if(job.IsInvalid || !SetInformationJobObject(job,9,ref limits,Marshal.SizeOf(typeof(Limits))) ||
                    !AssignProcessToJobObject(job,worker.Handle))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                return job;
            }
            catch { job.Dispose(); throw; }
        }
    }
}
