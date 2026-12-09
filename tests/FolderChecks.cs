using System;
using System.IO;
using System.Runtime.InteropServices;

namespace TrackpadForceClick
{
    internal static class FolderChecks
    {
        [DllImport("shell32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);
        [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);

        private static void Verify(bool value, string name, ref int checks)
        {
            if (!value) throw new InvalidOperationException("Folder preview: " + name);
            checks++;
        }

        private static bool ArgumentRoundTrips(string path)
        {
            int count;
            IntPtr argv = CommandLineToArgvW("Peek.exe " + Preview.QuoteItemPath(path),out count);
            if (argv == IntPtr.Zero) return false;
            try { return count == 2 && Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv,IntPtr.Size)) == path; }
            finally { LocalFree(argv); }
        }

        internal static int Run()
        {
            int checks = 0;
            string temp = Path.Combine(Path.GetTempPath(),"Trackpad folder checks " + Guid.NewGuid().ToString("N"));
            string folder = Path.Combine(temp,"资料 v2.1");
            string file = folder + ".txt";
            try
            {
                Directory.CreateDirectory(folder);
                bool isFolder;
                Verify(ShellSelection.TryGetItemKind(folder,out isFolder) && isFolder,"filesystem directory",ref checks);
                Verify(!ShellSelection.HasAmbiguousDisplayName(folder,"资料 v2.1",true),"dotted folder kept on resident path",ref checks);
                File.WriteAllText(file,"test");
                Verify(ShellSelection.TryGetItemKind(file,out isFolder) && !isFolder,"file remains supported",ref checks);
                Verify(ShellSelection.HasAmbiguousDisplayName(folder,"资料 v2.1",true),"folder vs hidden-extension file",ref checks);
                Verify(ShellSelection.HasAmbiguousDisplayName(file,"资料 v2.1",false),"hidden-extension file vs folder",ref checks);
                Verify(!ShellSelection.HasAmbiguousDisplayName(file,"资料 v2.1.txt",false),"full displayed filename remains unambiguous",ref checks);
                Verify(!ShellSelection.TryGetItemKind(Path.Combine(temp,"gone"),out isFolder),"missing path",ref checks);
                Verify(!ShellSelection.TryGetItemKind("shell:Downloads",out isFolder),"virtual item",ref checks);
                Verify(!ShellSelection.TryGetItemKind("资料 v2.1",out isFolder),"relative path",ref checks);
                Verify(!ShellSelection.TryGetItemKind("C:relative",out isFolder),"drive-relative path",ref checks);
                string root = Path.GetPathRoot(temp);
                Verify(ShellSelection.TryGetItemKind(root,out isFolder) && isFolder,"drive root",ref checks);
                Verify(!ShellSelection.HasAmbiguousDisplayName(root,root,true),"drive root has no sibling names",ref checks);
                foreach (string path in new[] {root,folder,folder+"\\",file,@"\\server\shared folder\"})
                    Verify(ArgumentRoundTrips(path),"command-line path " + path,ref checks);
                return checks;
            }
            finally
            {
                if (File.Exists(file)) File.Delete(file);
                if (Directory.Exists(folder)) Directory.Delete(folder);
                if (Directory.Exists(temp)) Directory.Delete(temp);
            }
        }
    }
}
