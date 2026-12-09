using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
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

        private static string ProcessImage(int pid)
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
            return Process.Start(new ProcessStartInfo(ProcessImage(parent))
            {
                Arguments = command + " " + parent.ToString(CultureInfo.InvariantCulture) + " " + nonce,
                WorkingDirectory = Environment.SystemDirectory,
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden
            });
        }

        internal static void Accept(NamedPipeServerStream server, IAsyncResult pending, Process child, byte ready)
        {
            if (child == null || !Haptics.WaitIo(pending, 12000)) throw new IOException("助手未连接。");
            server.EndWaitForConnection(pending);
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
            string image = ProcessImage(OwnPid());
            if (string.IsNullOrEmpty(image) || !string.Equals(ProcessImage(parent), image, StringComparison.OrdinalIgnoreCase))
                return null;

            // The main process owns this pipe. Anonymous SQOS keeps the elevated
            // identity out of the parent, which is verified by PID after connect.
            var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
            try
            {
                client.Connect(7000);
                uint pid;
                if (GetNamedPipeServerProcessId(client.SafePipeHandle, out pid) && pid == (uint)parent)
                    return client;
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
                var result = stream.BeginRead(buffer, offset, buffer.Length - offset, null, null);
                if (!Haptics.WaitIo(result, left)) return false;
                int count = stream.EndRead(result);
                if (count == 0) return false;
                offset += count;
            }
            return true;
        }

        internal static bool Write(PipeStream stream, byte[] buffer, int timeout)
        {
            var result = stream.BeginWrite(buffer, 0, buffer.Length, null, null);
            if (!Haptics.WaitIo(result, timeout)) return false;
            stream.EndWrite(result);
            return true;
        }
    }
}
