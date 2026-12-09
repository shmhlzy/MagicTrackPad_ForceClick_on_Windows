using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using System.Xml;
using StorageStat = System.Runtime.InteropServices.ComTypes.STATSTG;

namespace TrackpadForceClick
{
    // This is a second opinion after a reader fails. A format mismatch,
    // unsupported feature, incomplete evidence or an I/O error stays unknown.
    internal static class PreviewIssueEvidence
    {
        private const int ImageInspectionLimit = 16 * 1024 * 1024;
        private const int OfficeMetadataLimit = 64 * 1024;
        private const long OfficeCompoundLimit = 128L * 1024 * 1024;
        private const string EncryptionNamespace = "http://schemas.microsoft.com/office/2006/encryption";
        private const string PasswordNamespace = "http://schemas.microsoft.com/office/2006/keyEncryptor/password";
        private static readonly byte[] PngSignature = { 137, 80, 78, 71, 13, 10, 26, 10 };
        private static readonly byte[] JfifSignature = { 74, 70, 73, 70, 0 };
        private static readonly byte[] ExifSignature = { 69, 120, 105, 102, 0, 0 };
        private static readonly byte[] CompoundSignature = { 0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1 };
        private static readonly uint[] CrcTable = BuildCrcTable();

        internal static LocalPreviewIssue Inspect(string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(path)) return LocalPreviewIssue.Unreadable;
            try
            {
                string extension = Path.GetExtension(path);
                bool png = string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase);
                bool jpeg = string.Equals(extension, ".jpg", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(extension, ".jfif", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(extension, ".jpe", StringComparison.OrdinalIgnoreCase);
                bool office = LocalPreviewContent.IsOfficePackage(extension);
                if (!png && !jpeg && !office && !string.Equals(extension, ".zip", StringComparison.OrdinalIgnoreCase))
                    return LocalPreviewIssue.Unreadable;

                // Do not diagnose structural damage while another process is
                // writing the file.
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    var header = new byte[8];
                    if (!ReadExactly(file, header, header.Length)) return LocalPreviewIssue.Unreadable;
                    file.Position = 0;
                    if (png)
                        return HasSignature(header, PngSignature) && IsDamagedPng(file, token)
                            ? LocalPreviewIssue.Damaged : LocalPreviewIssue.Unreadable;
                    if (jpeg)
                        return header[0] == 0xff && header[1] == 0xd8 && IsDamagedJpeg(file, token)
                            ? LocalPreviewIssue.Damaged : LocalPreviewIssue.Unreadable;
                    if (office && HasSignature(header, CompoundSignature))
                        return file.Length <= OfficeCompoundLimit && IsPasswordProtectedOffice(path, token)
                            ? LocalPreviewIssue.PasswordRequired : LocalPreviewIssue.Unreadable;
                    return IsDamagedZip(file, token) ? LocalPreviewIssue.Damaged : LocalPreviewIssue.Unreadable;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (COMException) { }
            catch (XmlException) { }
            return LocalPreviewIssue.Unreadable;
        }

        private static bool IsDamagedPng(Stream file, CancellationToken token)
        {
            const uint ihdr = 0x49484452, idat = 0x49444154, iend = 0x49454e44;
            file.Position = PngSignature.Length;
            var header = new byte[8];
            var block = new byte[8192];
            var storedCrc = new byte[4];
            bool seenData = false;
            for (int chunk = 0; chunk < 4096; chunk++)
            {
                token.ThrowIfCancellationRequested();
                if (file.Position + header.Length > file.Length) return true;
                if (!ReadExactly(file, header, header.Length)) return false;
                uint length = BigEndian32(header, 0);
                uint type = BigEndian32(header, 4);
                if (length > int.MaxValue || length > file.Length - file.Position - 4) return true;
                if (chunk == 0 && (type != ihdr || length != 13)) return true;
                if (type == iend && (length != 0 || !seenData)) return true;
                if (file.Position + length > ImageInspectionLimit) return false;
                uint crc = UpdateCrc(uint.MaxValue, header, 4, 4);
                for (int remaining = (int)length; remaining > 0;)
                {
                    token.ThrowIfCancellationRequested();
                    int count = Math.Min(remaining, block.Length);
                    if (!ReadExactly(file, block, count)) return false;
                    if (chunk == 0 && (BigEndian32(block, 0) == 0 || BigEndian32(block, 4) == 0 ||
                        BigEndian32(block, 0) > int.MaxValue || BigEndian32(block, 4) > int.MaxValue))
                        return true;
                    crc = UpdateCrc(crc, block, 0, count);
                    remaining -= count;
                }
                if (!ReadExactly(file, storedCrc, storedCrc.Length)) return false;
                if (BigEndian32(storedCrc, 0) != ~crc) return true;
                if (type == idat) seenData = true;
                if (type == iend) return false;
            }
            return false;
        }

        private static bool IsDamagedJpeg(Stream file, CancellationToken token)
        {
            file.Position = 2;
            bool recognized = false, hasFrame = false;
            var prefix = new byte[6];
            for (int segment = 0; segment < 1024 && file.Position < ImageInspectionLimit; segment++)
            {
                token.ThrowIfCancellationRequested();
                int start = file.ReadByte();
                if (start < 0) return recognized;
                if (start != 0xff) return false;
                int marker;
                do { marker = file.ReadByte(); } while (marker == 0xff && file.Position < ImageInspectionLimit);
                if (marker < 0) return recognized;
                if (marker == 0xd9 || marker == 0 || marker == 0xd8 || marker == 1 ||
                    (marker >= 0xd0 && marker <= 0xd7)) return false;
                int high = file.ReadByte(), low = file.ReadByte();
                if (high < 0 || low < 0) return recognized;
                int length = (high << 8) | low;
                if (length < 2) return false;
                long payload = file.Position;
                long end = payload + length - 2;
                if (length >= 8 && (marker == 0xe0 || marker == 0xe1) &&
                    ReadExactly(file, prefix, prefix.Length))
                    recognized |= HasSignature(prefix, marker == 0xe0 ? JfifSignature : ExifSignature);
                if (end > file.Length) return recognized;

                bool frameMarker = marker >= 0xc0 && marker <= 0xcf &&
                    marker != 0xc4 && marker != 0xc8 && marker != 0xcc;
                if (frameMarker && length >= 11 && ReadExactly(file, prefix, prefix.Length) &&
                    (prefix[3] != 0 || prefix[4] != 0) && prefix[5] > 0 && length == 8 + 3 * prefix[5])
                    recognized = hasFrame = true;
                file.Position = end;
                if (marker == 0xda) // start of scan
                    return hasFrame && file.Length <= ImageInspectionLimit && EndsBeforeJpegEnd(file, token);
            }
            return false;
        }

        private static bool EndsBeforeJpegEnd(Stream file, CancellationToken token)
        {
            var data = new byte[8192];
            bool marker = false;
            int read;
            while ((read = file.Read(data, 0, data.Length)) != 0)
            {
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < read; i++)
                {
                    if (marker && data[i] == 0xd9) return false;
                    marker = data[i] == 0xff;
                }
            }
            return true;
        }

        private static bool IsDamagedZip(Stream file, CancellationToken token)
        {
            // A complete, ordinary first local record can prove physical
            // truncation. Leave SFX, streaming, encrypted and split archives
            // alone unless their normal viewer can identify the exact issue.
            const int localSize = 30, centralSize = 46, endSize = 22;
            const int uncertainFlags = 0x2049; // encryption, strong encryption, masked header, data descriptor
            var local = new byte[localSize];
            if (!ReadExactly(file, local, local.Length) || LittleEndian32(local, 0) != 0x04034b50)
                return false;
            int version = LittleEndian16(local, 4), flags = LittleEndian16(local, 6);
            int nameLength = LittleEndian16(local, 26), extraLength = LittleEndian16(local, 28);
            uint compressedLength = LittleEndian32(local, 18);
            if (version < 10 || version > 63 || (flags & uncertainFlags) != 0 ||
                nameLength == 0 || nameLength > 4096 || compressedLength == uint.MaxValue ||
                LittleEndian32(local, 22) == uint.MaxValue || extraLength != 0)
                return false;

            var name = new byte[nameLength];
            if (!ReadExactly(file, name, name.Length)) return false;
            long centralOffset = file.Position + compressedLength;
            if (centralOffset > file.Length) return true;
            token.ThrowIfCancellationRequested();
            file.Position = centralOffset;
            var central = new byte[centralSize];
            if (!ReadExactly(file, central, central.Length) || LittleEndian32(central, 0) != 0x02014b50 ||
                LittleEndian16(central, 8) != flags || LittleEndian32(central, 20) != compressedLength ||
                LittleEndian16(central, 28) != nameLength || LittleEndian16(central, 34) != 0 ||
                LittleEndian32(central, 42) != 0)
                return false;
            var centralName = new byte[nameLength];
            if (!ReadExactly(file, centralName, centralName.Length) || !HasSignature(centralName, name))
                return false;
            long centralEnd = file.Position + LittleEndian16(central, 30) + LittleEndian16(central, 32);
            return file.Length - centralEnd < endSize;
        }

        private static bool IsPasswordProtectedOffice(string path, CancellationToken token)
        {
            // Open only these two real CFB streams, without extracting or
            // activating anything described by the Office file.
            const uint shareDenyWrite = 0x20;
            int apartment = CoInitializeEx(IntPtr.Zero, 0);
            if (apartment < 0 && apartment != unchecked((int)0x80010106)) return false;
            IOfficeStorage storage = null;
            IStream info = null, package = null;
            try
            {
                if (StgOpenStorage(path, IntPtr.Zero, shareDenyWrite, IntPtr.Zero, 0, out storage) != 0 ||
                    storage == null || storage.OpenStream("EncryptionInfo", IntPtr.Zero, 0x10, 0, out info) != 0 ||
                    info == null || storage.OpenStream("EncryptedPackage", IntPtr.Zero, 0x10, 0, out package) != 0 ||
                    package == null) return false;
                StorageStat packageStat, infoStat;
                package.Stat(out packageStat, 1);
                info.Stat(out infoStat, 1);
                if (packageStat.cbSize <= 8 || infoStat.cbSize < 8 || infoStat.cbSize > OfficeMetadataLimit)
                    return false;

                var data = new byte[(int)infoStat.cbSize];
                IntPtr length = Marshal.AllocCoTaskMem(sizeof(int));
                try
                {
                    Marshal.WriteInt32(length, 0);
                    info.Read(data, data.Length, length);
                    if (Marshal.ReadInt32(length) != data.Length) return false;
                }
                finally { Marshal.FreeCoTaskMem(length); }
                token.ThrowIfCancellationRequested();
                int major = LittleEndian16(data, 0), minor = LittleEndian16(data, 2);
                return minor == 4 && major == 4 ? HasAgilePassword(data) :
                    minor == 2 && major >= 2 && major <= 4 && HasStandardPassword(data);
            }
            finally
            {
                if (package != null) Marshal.ReleaseComObject(package);
                if (info != null) Marshal.ReleaseComObject(info);
                if (storage != null) Marshal.ReleaseComObject(storage);
                if (apartment >= 0) CoUninitialize();
            }
        }

        private static bool HasAgilePassword(byte[] data)
        {
            if (LittleEndian32(data, 4) != 0x40) return false;
            var xml = new XmlDocument { XmlResolver = null };
            using (var stream = new MemoryStream(data, 8, data.Length - 8, false))
            using (var reader = XmlReader.Create(stream, new XmlReaderSettings {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = OfficeMetadataLimit
            }))
                xml.Load(reader);
            if (xml.DocumentElement == null || xml.DocumentElement.LocalName != "encryption" ||
                xml.DocumentElement.NamespaceURI != EncryptionNamespace) return false;
            XmlNodeList encryptors = xml.GetElementsByTagName("keyEncryptor", EncryptionNamespace);
            if (encryptors.Count == 0) return false;
            foreach (XmlElement entry in encryptors)
            {
                if (entry.GetAttribute("uri") != PasswordNamespace) return false;
                var key = entry["encryptedKey", PasswordNamespace];
                if (key == null || key.GetAttribute("encryptedVerifierHashInput").Length == 0 ||
                    key.GetAttribute("encryptedVerifierHashValue").Length == 0 ||
                    key.GetAttribute("encryptedKeyValue").Length == 0) return false;
            }
            return true;
        }

        private static bool HasStandardPassword(byte[] data)
        {
            if (data.Length < 44) return false;
            uint headerSize = LittleEndian32(data, 8);
            uint flags = LittleEndian32(data, 4), algorithm = LittleEndian32(data, 20);
            if (headerSize < 32 || 12L + headerSize + 72 > data.Length ||
                (flags & 0x3c) != 0x24 || flags != LittleEndian32(data, 12) ||
                algorithm < 0x660e || algorithm > 0x6610 || LittleEndian32(data, 24) != 0x8004)
                return false;
            int verifier = 12 + (int)headerSize;
            return LittleEndian32(data, verifier) == 16 && LittleEndian32(data, verifier + 36) == 20;
        }

        private static bool ReadExactly(Stream stream, byte[] bytes, int count)
        {
            int total = 0;
            while (total < count)
            {
                int read = stream.Read(bytes, total, count - total);
                if (read == 0) return false;
                total += read;
            }
            return true;
        }

        private static bool HasSignature(byte[] data, byte[] expected)
        {
            if (data.Length < expected.Length) return false;
            for (int i = 0; i < expected.Length; i++)
                if (data[i] != expected[i]) return false;
            return true;
        }

        private static int LittleEndian16(byte[] data, int at) { return data[at] | data[at + 1] << 8; }
        private static uint LittleEndian32(byte[] data, int at)
        {
            return (uint)data[at] | (uint)data[at + 1] << 8 | (uint)data[at + 2] << 16 | (uint)data[at + 3] << 24;
        }
        private static uint BigEndian32(byte[] data, int at)
        {
            return (uint)data[at] << 24 | (uint)data[at + 1] << 16 | (uint)data[at + 2] << 8 | data[at + 3];
        }

        private static uint UpdateCrc(uint crc, byte[] data, int start, int count)
        {
            for (int i = start; i < start + count; i++) crc = CrcTable[(crc ^ data[i]) & 0xff] ^ (crc >> 8);
            return crc;
        }

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < table.Length; i++)
            {
                uint value = i;
                for (int bit = 0; bit < 8; bit++)
                    value = (value & 1) != 0 ? 0xedb88320 ^ (value >> 1) : value >> 1;
                table[i] = value;
            }
            return table;
        }

        [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint mode);
        [DllImport("ole32.dll")] private static extern void CoUninitialize();
        [DllImport("ole32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int StgOpenStorage(string path, IntPtr priority, uint flags, IntPtr excluded,
            uint reserved, out IOfficeStorage storage);

        [ComImport, Guid("0000000B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IOfficeStorage
        {
            [PreserveSig] int CreateStream([MarshalAs(UnmanagedType.LPWStr)] string name, uint mode,
                uint reserved1, uint reserved2, out IStream stream);
            [PreserveSig] int OpenStream([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr reserved1,
                uint mode, uint reserved2, out IStream stream);
        }
    }
}
