using System;
using System.IO;
using System.Security.Principal;

namespace TrackpadForceClick
{
    // A task starts a protected copy. Run commands and cleanup refer to its verified source.
    internal static class StartupPackage
    {
        internal static string Executable { get; private set; }

        static StartupPackage() { Executable = typeof(StartupPackage).Assembly.Location; }

        internal static void Initialize(string executable, string[] args)
        {
            Executable = Path.GetFullPath(executable);
            if (!LoginStartup.IsAdministrator) return;
            using (var identity = WindowsIdentity.GetCurrent())
            {
                var kind = args.Length == 1 && args[0] == "--tray" ? ElevatedTaskKind.Logon : ElevatedTaskKind.Manual;
                Executable = ElevatedLoginTask.PackageForLaunch(identity.User.Value, Executable, kind);
            }
        }

        internal static void VerifyPath(string path)
        {
            for (string part = Path.GetFullPath(path); !string.IsNullOrEmpty(part); part = Path.GetDirectoryName(part))
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("无法核实重定向的程序路径。");
        }
    }
}
