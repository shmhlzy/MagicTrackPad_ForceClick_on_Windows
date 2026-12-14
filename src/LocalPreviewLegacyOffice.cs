using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using PixelSize = System.Drawing.Size;
using StorageStat = System.Runtime.InteropServices.ComTypes.STATSTG;

namespace TrackpadForceClick
{
    internal static class LocalPreviewLegacyOffice
    {
        private static readonly SemaphoreSlim SlidesRenderer = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim NetworkSlidesRenderer = new SemaphoreSlim(1, 1);

        internal static bool Supports(string extension)
        {
            switch ((extension ?? string.Empty).ToLowerInvariant())
            {
                case ".doc": case ".dot": case ".xls": case ".xlt":
                case ".ppt": case ".pot": case ".pps": return true;
                default: return false;
            }
        }

        internal static LocalPreviewContent Read(string path, PixelSize? limit, CancellationToken token)
        {
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if ((extension == ".doc" || extension == ".dot") && IsRtfFile(path))
                return LocalPreviewRichDocument.ReadRtf(path, LocalPreviewRichDocument.ReadFile(path, token),
                    LocalPreviewKind.Office, limit, token);
            if (extension == ".ppt" || extension == ".pot" || extension == ".pps")
            {
                try
                {
                    return PreviewSta.Render(PreviewNetwork.IsReading ? NetworkSlidesRenderer : SlidesRenderer,
                        "TrackpadForceClick.LegacySlidePage", token, workerToken => {
                        using (var slides = new CompoundPreviewStorage(path))
                            return LegacyPowerPointPreview.Read(path, slides, limit, workerToken);
                    });
                }
                catch (TimeoutException)
                {
                    return new LocalPreviewContent { Kind = LocalPreviewKind.Office, Title = Path.GetFileName(path),
                        PowerPoint = PowerPointPreviewState.Partial, Summary = "幻灯片排版超出预览时间上限" };
                }
            }
            using (var storage = new CompoundPreviewStorage(path))
            {
                switch (extension)
                {
                    case ".doc": case ".dot": return LegacyWordPreview.Read(path, storage, limit, token);
                    case ".xls": case ".xlt": return LegacyExcelPreview.Read(path, storage, token);
                    default: throw new InvalidDataException("旧版 Office 文件类型不受支持。");
                }
            }
        }

        private static bool IsRtfFile(string path)
        {
            var data = new byte[5];
            using (var file = PreviewNetwork.OpenRead(path, FileShare.ReadWrite | FileShare.Delete))
                return file.Read(data, 0, data.Length) == data.Length && LocalPreviewRichDocument.IsRtf(data);
        }

        internal static LocalPreviewReadException Password()
        {
            return new LocalPreviewReadException(LocalPreviewIssue.PasswordRequired, "旧版 Office 文件需要密码。");
        }
    }

    // Read named streams from CFB without loading classes or embedded objects.
    internal sealed class CompoundPreviewStorage : IDisposable
    {
        private IOfficeStorage storage;
        private bool uninitialize;

        internal CompoundPreviewStorage(string path)
        {
            const long storageLimit = 256L * 1024 * 1024;
            if (new FileInfo(path).Length > storageLimit) throw new InvalidDataException("复合文档超出预览读取上限。");
            int apartment = CoInitializeEx(IntPtr.Zero, 0);
            if (apartment < 0 && apartment != unchecked((int)0x80010106)) throw new IOException("无法初始化文档读取。");
            uninitialize = apartment >= 0;
            int status = StgOpenStorage(path, IntPtr.Zero, 0x20, IntPtr.Zero, 0, out storage);
            if (status != 0 || storage == null)
            {
                Dispose();
                if (status == unchecked((int)0x80030020)) throw new IOException("文档被占用。");
                throw new InvalidDataException("无可读取的复合文档。");
            }
        }

        internal byte[] Read(string name, int limit, CancellationToken token, bool optional = false)
        {
            token.ThrowIfCancellationRequested();
            IStream stream = null;
            IntPtr received = IntPtr.Zero;
            try
            {
                if (storage.OpenStream(name, IntPtr.Zero, 0x10, 0, out stream) != 0 || stream == null)
                {
                    if (optional) return null;
                    throw new InvalidDataException("复合文档缺少所需的数据流。");
                }
                StorageStat stat;
                stream.Stat(out stat, 1);
                if (stat.cbSize < 0 || stat.cbSize > limit)
                {
                    if (optional) return null;
                    throw new InvalidDataException("复合文档的数据流超出预览读取上限。");
                }
                var result = new byte[(int)stat.cbSize];
                var buffer = new byte[Math.Min(65536, result.Length)];
                received = Marshal.AllocCoTaskMem(sizeof(int));
                for (int offset = 0; offset < result.Length;)
                {
                    token.ThrowIfCancellationRequested();
                    int count = Math.Min(buffer.Length, result.Length - offset);
                    Marshal.WriteInt32(received, 0);
                    stream.Read(buffer, count, received);
                    if (Marshal.ReadInt32(received) != count) throw new EndOfStreamException();
                    PreviewNetwork.Progress();
                    Buffer.BlockCopy(buffer, 0, result, offset, count);
                    offset += count;
                }
                return result;
            }
            catch (COMException ex) { throw new IOException("无法读取复合文档流。", ex); }
            finally
            {
                if (received != IntPtr.Zero) Marshal.FreeCoTaskMem(received);
                if (stream != null) Marshal.ReleaseComObject(stream);
            }
        }

        public void Dispose()
        {
            if (storage != null)
            {
                Marshal.ReleaseComObject(storage);
                storage = null;
            }
            if (uninitialize)
            {
                uninitialize = false;
                CoUninitialize();
            }
        }

        [DllImport("ole32.dll")] internal static extern int CoInitializeEx(IntPtr reserved, uint mode);
        [DllImport("ole32.dll")] internal static extern void CoUninitialize();
        [DllImport("ole32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern int StgOpenStorage(string path, IntPtr priority, uint flags, IntPtr excluded,
            uint reserved, out IOfficeStorage storage);

        [ComImport, Guid("0000000B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IOfficeStorage
        {
            [PreserveSig] int CreateStream([MarshalAs(UnmanagedType.LPWStr)] string name, uint mode,
                uint reserved1, uint reserved2, out IStream stream);
            [PreserveSig] int OpenStream([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr reserved1,
                uint mode, uint reserved2, out IStream stream);
        }
    }

    internal static class LegacyBytes
    {
        internal static bool Fits(byte[] bytes, int offset, int length)
        {
            return bytes != null && offset >= 0 && length >= 0 && offset <= bytes.Length - length;
        }

        internal static void Require(byte[] bytes, int offset, int length)
        {
            if (!Fits(bytes, offset, length)) throw new InvalidDataException("旧版 Office 二进制字段超出记录范围。");
        }

        internal static int U16(byte[] bytes, int i)
        {
            Require(bytes, i, 2);
            return bytes[i] | bytes[i + 1] << 8;
        }

        internal static int I32(byte[] bytes, int i)
        {
            Require(bytes, i, 4);
            return bytes[i] | bytes[i + 1] << 8 | bytes[i + 2] << 16 | bytes[i + 3] << 24;
        }

        internal static double F64(byte[] bytes, int i)
        {
            Require(bytes, i, 8);
            return BitConverter.ToDouble(bytes, i);
        }
    }
}
