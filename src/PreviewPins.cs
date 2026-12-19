using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TrackpadForceClick
{
    // Walk from the root, keeping each component open without delete sharing.
    // Inspect the opened object itself, never follow a junction while acquiring it.
    internal sealed class PreviewPins : IDisposable
    {
        private const uint ListDirectory = 1, ReadAttributes = 0x80, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
        private const int FileAttributeTagInfo = 9;
        private readonly Stack<IDisposable> handles = new Stack<IDisposable>();
        private readonly HashSet<string> directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share,
            IntPtr security, FileMode mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out long info, int size);
        private static IOException Error(string path)
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            return new IOException(path + " " + error.Message, error);
        }

        private void PinDirectory(string path)
        {
            var parts = new Stack<string>();
            for (var part = new DirectoryInfo(path); part != null && !directories.Contains(part.FullName); part = part.Parent)
                parts.Push(part.FullName);
            foreach (string part in parts)
            {
                // Attribute-only handles do not participate in Windows share checks.
                Open(part, ListDirectory | ReadAttributes, FileAttributes.Directory);
                directories.Add(part);
            }
        }

        private SafeFileHandle Open(string path, uint access, FileAttributes expected)
        {
            // Publishing a child entry needs write sharing on its parent directory.
            var share = expected == FileAttributes.Directory ? FileShare.ReadWrite : FileShare.Read;
            var handle = CreateFile(path, access, share, IntPtr.Zero, FileMode.Open,
                BackupSemantics | OpenReparsePoint, IntPtr.Zero);
            handles.Push(handle);
            long info;
            if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out info, 8))
                throw Error(path);
            if (((FileAttributes)info & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != expected)
                throw new UnauthorizedAccessException("无法使用重定向路径：" + path);
            return handle;
        }

        internal Stream PinFile(string file)
        {
            PinDirectory(Path.GetDirectoryName(file));
            var input = new FileStream(Open(file, 0x80000000, 0), FileAccess.Read);
            handles.Push(input);
            return input;
        }

        public void Dispose()
        {
            while (handles.Count != 0) handles.Pop().Dispose();
        }
    }
}
