using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;

namespace TrackpadForceClick
{
    // Keep the independent edition's privilege and executable discovery rules.
    internal static class StandalonePreview
    {
        internal static readonly bool Elevated = LoginStartup.IsAdministrator;
        internal static bool CanUsePeek { get { return true; } }
        internal static bool CanDrawDwg { get { return true; } }
        internal static readonly string Executable = typeof(StandalonePreview).Assembly.Location;
        internal static string Root { get { return Path.GetDirectoryName(Executable); } }
        internal static int Pid { get { using (var p = Process.GetCurrentProcess()) return p.Id; } }
        internal static string CurrentSid() { using (var id = WindowsIdentity.GetCurrent()) return id.User.Value; }
        internal static bool ValidId(string id) { Guid parsed; return Guid.TryParseExact(id, "N", out parsed); }

        private static string launchHash;
        private static string Hash(Stream stream)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
        }
        internal static void RememberImage()
        {
            try { using (var image = File.OpenRead(Executable)) launchHash = Hash(image); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        internal static PreviewPins PinWorkerCopy()
        {
            var pins = new PreviewPins();
            try
            {
                if (launchHash == null || Hash(pins.PinFile(Executable)) != launchHash)
                    throw new IOException("预览程序文件已变化，请重新启动。");
                return pins;
            }
            catch { pins.Dispose(); throw; }
        }

        private static readonly string[] CadFiles = {
            "ACadSharp.dll",
            "System.Buffers.dll",
            "System.Memory.dll",
            "System.Numerics.Vectors.dll",
            "System.Runtime.CompilerServices.Unsafe.dll",
        };
        private static readonly string[] CadHashes = {
            "C18883F545C98BAE51249CCA6B14F8F540474754C6A7F118095632BD80CCFAF9",
            "2D78D770C9CB997199154AE8C018B9F1D1EFBC86729F7264DDE6DBAD2A12CAC3",
            "D5E8E4866F9CFA66F7765660F84B210198893E55335487AFE5EBDA342C0E913D",
            "20C2FA81B8C70D651099D762954F285FD4F942E63B2D7217C145DAB8D4B2F4C9",
            "08CBD7278B66F1E68425A82D4B97181A4130D93E3DD91831407ABA7212CCDACF",
        };

        internal static string InvalidCadLibrary(string directory, PreviewPins pin)
        {
            for (int i=0;i<CadFiles.Length;i++)
            {
                try
                {
                    var file=pin.PinFile(Path.Combine(directory,CadFiles[i]));
                    if (Hash(file)!=CadHashes[i]) return CadFiles[i];
                }
                catch(IOException) { return CadFiles[i]; }
                catch(UnauthorizedAccessException) { return CadFiles[i]; }
            }
            return null;
        }
    }
}
