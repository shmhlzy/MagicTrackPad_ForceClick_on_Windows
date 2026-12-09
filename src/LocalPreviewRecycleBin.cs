using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Media.Imaging;

namespace TrackpadForceClick
{
    internal static class LocalPreviewRecycleBin
    {
        private static readonly Guid RecycleBinClass = new Guid("645FF040-5081-101B-9F08-00AA002F954E");
        private static readonly Guid RecycleBinFolder = new Guid("B7534046-3ECB-4C18-BE4E-64CD4CB7D6AC");

        internal static bool IsItem(ShellPreviewItem item)
        {
            if (item == null || !item.NativeOnly || string.IsNullOrEmpty(item.NativeIdentity)) return false;
            string identity = item.NativeIdentity.Trim();
            if (identity.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                identity = identity.Substring("shell:".Length);
                if (string.Equals(identity, "RecycleBinFolder", StringComparison.OrdinalIgnoreCase)) return true;
            }
            if (identity.StartsWith("::", StringComparison.Ordinal)) identity = identity.Substring(2);
            Guid id;
            return Guid.TryParse(identity, out id) && (id == RecycleBinClass || id == RecycleBinFolder);
        }

        internal static LocalPreviewContent Read(string title, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var data = new RecycleBinInfo { Size = (uint)Marshal.SizeOf(typeof(RecycleBinInfo)) };
            // A null root asks the Shell for the aggregate across drives.
            bool available = QueryRecycleBin(null, ref data) == 0 && data.ItemCount >= 0 && data.TotalBytes >= 0;
            token.ThrowIfCancellationRequested();
            string type;
            BitmapSource icon = ReadShellVisual(null, out type);
            token.ThrowIfCancellationRequested();
            return new LocalPreviewContent {
                Kind = LocalPreviewKind.Details,
                Title = string.IsNullOrWhiteSpace(title) ? "回收站" : title,
                Icon = icon,
                Summary = available ? null : "Windows 暂时无法读取回收站统计。",
                Details = new[] {
                    new KeyValuePair<string, string>("文件类型", "系统文件夹"),
                    new KeyValuePair<string, string>("包含", available
                        ? data.ItemCount.ToString("N0", CultureInfo.CurrentCulture) + " 个项目" : "—"),
                    new KeyValuePair<string, string>("大小", available
                        ? LocalPreviewContent.FormatSize(data.TotalBytes) : "—")
                }
            };
        }

        internal static LocalPreviewContent ReadShellItem(ShellPreviewItem item, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (IsItem(item)) return Read(item.DisplayName, token);

            string type = null;
            BitmapSource icon = null;
            string identity = item == null || !item.NativeOnly || item.NativeIdentity == null
                ? null : item.NativeIdentity.Trim();
            if (IsNamespacePath(identity)) icon = ReadShellVisual(identity, out type);
            token.ThrowIfCancellationRequested();
            string title = item == null ? null : item.DisplayName;
            return new LocalPreviewContent {
                Kind = LocalPreviewKind.Details,
                Title = string.IsNullOrWhiteSpace(title) ? "系统项目" : title,
                Icon = icon,
                Details = new[] {
                    new KeyValuePair<string, string>("文件类型",
                        string.IsNullOrWhiteSpace(type) ? "Windows Shell 项目" : type)
                }
            };
        }

        private static bool IsNamespacePath(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                name = name.Substring("shell:".Length);
                if (!name.StartsWith("::", StringComparison.Ordinal))
                {
                    if (name.Length == 0) return false;
                    foreach (char c in name)
                        if (!(c >= 'a' && c <= 'z') && !(c >= 'A' && c <= 'Z') && !(c >= '0' && c <= '9'))
                            return false;
                    return true;
                }
            }
            // Only ask the Shell to resolve canonical namespace names. Others
            // still show the name verified by selection and the generic type.
            foreach (string part in name.Split('\\'))
            {
                Guid id;
                if (!part.StartsWith("::", StringComparison.Ordinal) || !Guid.TryParseExact(part.Substring(2), "B", out id))
                    return false;
            }
            return true;
        }

        private static BitmapSource ReadShellVisual(string parsingName, out string type)
        {
            type = null;
            int initialized = CoInitializeEx(IntPtr.Zero, Thread.CurrentThread.GetApartmentState() == ApartmentState.STA ? 2u : 0u);
            if (initialized < 0 && initialized != unchecked((int)0x80010106)) return null;
            IntPtr pidl = IntPtr.Zero;
            try
            {
                int result;
                if (parsingName == null)
                {
                    Guid folder = RecycleBinFolder;
                    result = SHGetKnownFolderIDList(ref folder, 0, IntPtr.Zero, out pidl);
                }
                else
                {
                    result = SHParseDisplayName(parsingName, IntPtr.Zero, out pidl, 0, IntPtr.Zero);
                }
                if (result != 0 || pidl == IntPtr.Zero) return null;
                return PeekShellArtwork.ReadShellItem(pidl, out type);
            }
            catch (COMException) { return null; }
            catch (ArgumentException) { return null; }
            finally
            {
                if (pidl != IntPtr.Zero) ILFree(pidl);
                if (initialized >= 0) CoUninitialize();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RecycleBinInfo
        {
            internal uint Size;
            internal long TotalBytes, ItemCount;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "SHQueryRecycleBinW")]
        private static extern int QueryRecycleBin(string root, ref RecycleBinInfo info);
        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderIDList(ref Guid folder, uint flags, IntPtr token, out IntPtr pidl);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr pidl, uint attributes, IntPtr foundAttributes);
        [DllImport("shell32.dll")] private static extern void ILFree(IntPtr pidl);
        [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint apartment);
        [DllImport("ole32.dll")] private static extern void CoUninitialize();
    }
}
