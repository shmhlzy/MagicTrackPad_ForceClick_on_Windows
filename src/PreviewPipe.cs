using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace TrackpadForceClick
{
    internal static class PreviewPipe
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int len);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        internal static string ProcessImage(int pid)
        {
            IntPtr process = OpenProcess(0x1000, false, pid);
            if (process == IntPtr.Zero) return null;
            try
            {
                int size = 32768;
                var name = new StringBuilder(size);
                return QueryFullProcessImageName(process, 0, name, ref size) ? name.ToString() : null;
            }
            finally { CloseHandle(process); }
        }

        internal static NamedPipeServerStream CreateServer(string name)
        {
            var acl = new PipeSecurity();
            acl.SetAccessRuleProtection(true, false);
            using (var identity = WindowsIdentity.GetCurrent())
                acl.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            return new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 512, 512, acl);
        }

        internal static Task WaitForConnection(NamedPipeServerStream server)
        {
            Task pending = Task.Factory.FromAsync(server.BeginWaitForConnection, server.EndWaitForConnection, null);
            ObserveFailure(pending);
            return pending;
        }

        internal static bool ReadExact(PipeStream stream, byte[] buffer, int timeout)
        {
            var timer = Stopwatch.StartNew();
            int offset = 0;
            while (offset < buffer.Length)
            {
                int left = timeout - (int)timer.ElapsedMilliseconds;
                if (left <= 0) return false;
                Task<int> result = stream.ReadAsync(buffer, offset, buffer.Length - offset);
                if (!Wait(result, left)) return false;
                int count = result.GetAwaiter().GetResult();
                if (count == 0) return false;
                offset += count;
            }
            return true;
        }

        internal static bool Write(PipeStream stream, byte[] buffer, int timeout)
        {
            return Wait(stream.WriteAsync(buffer, 0, buffer.Length), timeout);
        }

        private static bool Wait(Task operation, int timeout)
        {
            try
            {
                if (operation.Wait(timeout)) return true;
            }
            catch (AggregateException)
            {
                operation.GetAwaiter().GetResult();
                throw;
            }
            ObserveFailure(operation);
            return false;
        }

        private static void ObserveFailure(Task operation)
        {
            operation.ContinueWith(failed => failed.Exception.Handle(e => true), CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }
}
