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
    internal static class ElevatedPipe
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

        private static int OwnPid()
        {
            using (var process = Process.GetCurrentProcess()) return process.Id;
        }

        internal static NamedPipeServerStream CreateServer(string name, bool allowOtherAdministrator = false)
        {
            var acl = new PipeSecurity();
            acl.SetAccessRuleProtection(true, false);
            using (var identity = WindowsIdentity.GetCurrent())
                acl.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            if (allowOtherAdministrator)
                acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    PipeAccessRights.FullControl, AccessControlType.Allow));
            return new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 512, 512, acl);
        }

        internal static Process Start(string command, string nonce)
        {
            int parent = OwnPid();
            string image = ProcessImage(parent);
            if (string.IsNullOrEmpty(image)) throw new IOException("无法确定提权助手的程序路径。");
            return Process.Start(new ProcessStartInfo(image)
            {
                Arguments = command + " " + parent.ToString(CultureInfo.InvariantCulture) + " " + nonce,
                WorkingDirectory = Environment.SystemDirectory,
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden
            });
        }

        internal static Task WaitForConnection(NamedPipeServerStream server)
        {
            Task pending = Task.Factory.FromAsync(server.BeginWaitForConnection, server.EndWaitForConnection, null);
            ObserveFailure(pending);
            return pending;
        }

        internal static void Accept(NamedPipeServerStream server, Task pending, Process child, byte ready)
        {
            if (child == null || !Wait(pending, 12000)) throw new IOException("助手未连接。");
            uint pid;
            if (!GetNamedPipeClientProcessId(server.SafePipeHandle, out pid) || pid != (uint)child.Id)
                throw new IOException("助手身份不匹配。");
            byte[] hello = new byte[1];
            if (!ReadExact(server, hello, 3000) || hello[0] != ready) throw new IOException("助手验证失败。");
        }

        internal static NamedPipeClientStream ConnectToParent(string name, int parent)
        {
            using (var identity = WindowsIdentity.GetCurrent())
                if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return null;
            // The main process owns this pipe. Anonymous SQOS keeps the elevated
            // identity out of the parent, which is verified by PID after connect.
            var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
            try
            {
                client.Connect(7000);
                uint pid;
                if (GetNamedPipeServerProcessId(client.SafePipeHandle, out pid) && pid == (uint)parent)
                {
                    string image = ProcessImage(OwnPid());
                    if (!string.IsNullOrEmpty(image) && string.Equals(ProcessImage((int)pid), image, StringComparison.OrdinalIgnoreCase))
                        return client;
                }
            }
            catch { client.Dispose(); throw; }
            client.Dispose();
            return null;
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
            operation.ContinueWith(failed => Debug.WriteLine(failed.Exception), CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }
}
