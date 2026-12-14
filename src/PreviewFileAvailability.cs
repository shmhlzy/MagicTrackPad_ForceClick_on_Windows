using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TrackpadForceClick
{
    internal enum CloudAvailability { Available, CloudOnly, Incomplete, Unknown }

    internal sealed class PreviewFileAvailability
    {
        private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
        private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
        private const FileAttributes DataNotLocal = FileAttributes.Offline | RecallOnDataAccess;
        private const FileAttributes RequiresRecall = DataNotLocal | RecallOnOpen;
        private const uint CloudTag = 0x9000001a;
        private const uint CloudTagVariants = 0x0000f000;
        private const uint Placeholder = 0x01;
        private const uint Partial = 0x10;
        private const uint PartiallyOnDisk = 0x20;
        private const uint InvalidPlaceholderState = uint.MaxValue;

        internal static readonly PreviewFileAvailability Indeterminate =
            new PreviewFileAvailability(CloudAvailability.Unknown, 0, 0, DateTime.MinValue, false);

        internal readonly CloudAvailability State;
        internal readonly FileAttributes Attributes;
        internal readonly long Length;
        internal readonly DateTime LastWriteTime, CreationTime;
        internal readonly bool HasMetadata;
        internal readonly bool IsCloudPlaceholder;
        internal readonly LocalPreviewIssue Issue;

        internal PreviewFileAvailability(CloudAvailability state, FileAttributes attributes,
            long length, DateTime lastWriteTime, bool hasMetadata, bool isCloudPlaceholder = false,
            LocalPreviewIssue issue = LocalPreviewIssue.None, DateTime creationTime = default(DateTime))
        {
            State = state;
            Attributes = attributes;
            Length = length;
            LastWriteTime = lastWriteTime;
            CreationTime = creationTime;
            HasMetadata = hasMetadata;
            IsCloudPlaceholder = isCloudPlaceholder;
            Issue = issue;
        }

        internal PreviewFileAvailability WithIssue(LocalPreviewIssue issue)
        {
            return new PreviewFileAvailability(CloudAvailability.Unknown, Attributes, Length, LastWriteTime,
                HasMetadata, IsCloudPlaceholder, issue, CreationTime);
        }

        // Check directory links before querying a child. A drive-letter path
        // can cross a junction or link to a network share at any level.
        internal static PreviewFileAvailability ReadLocalTarget(string path)
        {
            if (string.IsNullOrEmpty(path)) return Indeterminate;
            string root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return Indeterminate;
            for (int i = root.Length; i < path.Length - 1; i++)
            {
                if (path[i] != '\\' && path[i] != '/') continue;
                FindData parent;
                using (var find = FindFirstFile(path.Substring(0, i), out parent))
                    if (find.IsInvalid) return Indeterminate;
                if ((parent.Attributes & RecallOnOpen) != 0 ||
                    ((parent.Attributes & FileAttributes.ReparsePoint) != 0 && !HasCloudTag(parent.Attributes, parent.Tag)))
                    return Indeterminate;
            }
            return Read(path);
        }

        internal static PreviewFileAvailability Read(string path, FileAttributes? knownAttributes = null, bool remote = false)
        {
            if (string.IsNullOrEmpty(path)) return Indeterminate;
            PreviewFileAvailability knownLocal = remote ? null : FromKnownAttributes(knownAttributes);
            if (knownLocal != null) return knownLocal;

            // An exact lookup gives us the tag as well as ordinary metadata. It does not open a data stream.
            int prefixLength = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? 4 : 0;
            if (path.IndexOf('*') >= 0 || path.IndexOf('?', prefixLength) >= 0) return Indeterminate;
            string query = path.TrimEnd('\\', '/');
            if ((query.Length == 2 && query[1] == ':') || (query.Length == 6 && prefixLength == 4 && query[5] == ':'))
                return ReadVolumeRoot(query + "\\", remote);
            if (IsShareRoot(query)) return ReadShareRoot(query, remote);

            FindData data;
            using (var find = FindFirstFile(query, out data))
                if (find.IsInvalid) return FailedRead(remote);

            var snapshot = FromFindData(query, data);
            return remote && snapshot.State != CloudAvailability.Available && !snapshot.IsCloudPlaceholder
                ? snapshot.WithIssue(LocalPreviewIssue.NetworkUnavailable) : snapshot;
        }

        private static PreviewFileAvailability FailedRead(bool remote)
        {
            return remote ? Indeterminate.WithIssue(PreviewNetwork.Issue(Marshal.GetLastWin32Error())) : Indeterminate;
        }

        internal static bool CanEnumerateDirectory(PreviewFileAvailability info)
        {
            return (info.Attributes & FileAttributes.Directory) != 0 && IsAvailableOnLocalDisk(info);
        }

        internal static bool SettingsMissing(int error) { return error == 2 || error == 18; }

        internal static bool CanInspectFolderSettings(string path, out bool exists)
        {
            int error;
            return CanInspectFolderSettings(path, out exists, out error);
        }

        internal static bool CanInspectFolderSettings(string path, out bool exists, out int error)
        {
            error = 0;
            FindData data;
            using (var find = FindFirstFile(path, out data))
            {
                exists = !find.IsInvalid;
                if (!exists)
                {
                    error = Marshal.GetLastWin32Error();
                    return SettingsMissing(error);
                }
            }
            if ((data.Attributes & (FileAttributes.Directory | RequiresRecall)) != 0) return false;
            return IsAvailableOnLocalDisk(FromFindData(path, data));
        }

        private static bool IsAvailableOnLocalDisk(PreviewFileAvailability info)
        {
            return info.HasMetadata && info.State == CloudAvailability.Available &&
                (info.Attributes & RequiresRecall) == 0 &&
                ((info.Attributes & FileAttributes.ReparsePoint) == 0 || info.IsCloudPlaceholder);
        }

        private static PreviewFileAvailability FromFindData(string query, FindData data)
        {

            long length = Combine(data.SizeHigh, data.SizeLow);
            uint state = 0;
            bool cloudTag = HasCloudTag(data.Attributes, data.Tag);
            if (cloudTag)
            {
                try { state = CfGetPlaceholderStateFromAttributeTag(data.Attributes, data.Tag); }
                catch (DllNotFoundException) { state = InvalidPlaceholderState; }
                catch (EntryPointNotFoundException) { state = InvalidPlaceholderState; }
            }

            CloudAvailability availability = ClassifyEntry(data.Attributes, data.Tag, state);
            bool isCloudPlaceholder = cloudTag || (data.Attributes & RecallOnOpen) != 0;
            bool dataNotLocal = (data.Attributes & DataNotLocal) != 0 ||
                (cloudTag && state != InvalidPlaceholderState && (state & PartiallyOnDisk) != 0);
            if (availability == CloudAvailability.Incomplete && dataNotLocal && length > 0 &&
                (data.Attributes & FileAttributes.Directory) == 0)
            {
                long localBytes;
                // A provider can hide the reparse tag from a reader. A successful Cloud Files
                // information query still identifies a placeholder and tells us if it has local data.
                if (TryGetCloudDiskSize(query, out localBytes))
                {
                    isCloudPlaceholder = true;
                    if (localBytes == 0) availability = CloudAvailability.CloudOnly;
                }
            }
            return FromMetadata(availability, data.Attributes, length, data.LastWriteLow, data.LastWriteHigh,
                isCloudPlaceholder, LocalFileTime(data.CreationHigh, data.CreationLow));
        }

        internal static PreviewFileAvailability FromKnownAttributes(FileAttributes? attributes)
        {
            if (!attributes.HasValue || (attributes.Value & (FileAttributes.ReparsePoint | RequiresRecall)) != 0) return null;
            return new PreviewFileAvailability(CloudAvailability.Available, attributes.Value, 0, DateTime.MinValue, false);
        }

        internal static CloudAvailability ClassifyEntry(FileAttributes attributes, uint tag, uint state)
        {
            if ((attributes & RecallOnOpen) != 0) return CloudAvailability.CloudOnly;
            if ((attributes & FileAttributes.ReparsePoint) != 0 && !HasCloudTag(attributes, tag)) return CloudAvailability.Unknown;
            return Classify(attributes, tag, state);
        }

        internal static CloudAvailability Classify(FileAttributes attributes, uint tag, uint state)
        {
            if (!HasCloudTag(attributes, tag))
            {
                // Offline or recall-on-read data may belong to a provider without a Cloud Files tag.
                // These attributes rule out a body preview without proving that all content is remote.
                return (attributes & DataNotLocal) != 0
                    ? CloudAvailability.Incomplete : CloudAvailability.Available;
            }
            // The recall-on-open bit has an alternative meaning outside directory enumeration data.
            if ((attributes & RecallOnOpen) != 0) return CloudAvailability.CloudOnly;
            if ((attributes & DataNotLocal) != 0) return CloudAvailability.Incomplete;
            if (state == InvalidPlaceholderState || (state & Placeholder) == 0) return CloudAvailability.Unknown;
            if ((state & PartiallyOnDisk) != 0) return CloudAvailability.Incomplete;
            // PARTIAL alone can also describe data already present but awaiting provider verification.
            return (state & Partial) != 0 ? CloudAvailability.Unknown : CloudAvailability.Available;
        }

        private static bool HasCloudTag(FileAttributes attributes, uint tag)
        {
            return (attributes & FileAttributes.ReparsePoint) != 0 && (tag & ~CloudTagVariants) == CloudTag;
        }

        private static PreviewFileAvailability ReadVolumeRoot(string path, bool remote)
        {
            AttributeData data;
            if (!GetFileAttributesEx(path, 0, out data)) return FailedRead(remote);
            CloudAvailability state = Classify(data.Attributes, 0, 0);
            var root = FromMetadata(state, data.Attributes, 0, data.LastWriteLow, data.LastWriteHigh);
            return remote && state != CloudAvailability.Available ? root.WithIssue(LocalPreviewIssue.NetworkUnavailable) : root;
        }

        internal static bool IsShareRoot(string path)
        {
            path = path.TrimEnd('\\', '/');
            int start;
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) start = 8;
            else if (path.StartsWith(@"\\", StringComparison.Ordinal) &&
                !path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\.\", StringComparison.Ordinal)) start = 2;
            else return false;
            int separator = path.IndexOf('\\', start);
            return separator > start && separator < path.Length - 1 && path.IndexOfAny(new[] { '\\', '/' }, separator + 1) < 0;
        }

        private static PreviewFileAvailability ReadShareRoot(string path, bool remote)
        {
            // FindFirstFile and GetFileAttributesEx cannot stat a share root by name.
            const uint readAttributes = 0x80, shareReadWriteDelete = 7, openExisting = 3;
            const uint directoryMetadata = 0x02000000 | 0x00200000 | 0x00100000;
            using (var file = CreateFile(path + "\\", readAttributes, shareReadWriteDelete, IntPtr.Zero,
                openExisting, directoryMetadata, IntPtr.Zero))
            {
                BasicFileData data;
                if (file.IsInvalid || !GetFileInformationByHandleEx(file, 0, out data, (uint)Marshal.SizeOf(typeof(BasicFileData))))
                    return FailedRead(remote);
                CloudAvailability state = Classify(data.Attributes, 0, 0);
                if ((data.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    TagData tag;
                    const uint dfs = 0x8000000a, dfsReplication = 0x80000012;
                    if ((data.Attributes & FileAttributes.Directory) == 0 ||
                        !GetFileInformationByHandleEx(file, 9, out tag, (uint)Marshal.SizeOf(typeof(TagData))) ||
                        (tag.Tag != dfs && tag.Tag != dfsReplication)) state = CloudAvailability.Unknown;
                }
                var root = FromMetadata(state, data.Attributes, 0, unchecked((uint)data.LastWrite), (uint)(data.LastWrite >> 32));
                return remote && state != CloudAvailability.Available ? root.WithIssue(LocalPreviewIssue.NetworkUnavailable) : root;
            }
        }

        private static PreviewFileAvailability FromMetadata(CloudAvailability state, FileAttributes attributes,
            long length, uint lastWriteLow, uint lastWriteHigh, bool isCloudPlaceholder = false,
            DateTime creationTime = default(DateTime))
        {
            return new PreviewFileAvailability(state, attributes, length, LocalFileTime(lastWriteHigh, lastWriteLow),
                true, isCloudPlaceholder, creationTime: creationTime);
        }

        private static DateTime LocalFileTime(uint high, uint low)
        {
            try { return DateTime.FromFileTime(Combine(high, low)); }
            catch (ArgumentOutOfRangeException) { return DateTime.MinValue; }
        }

        private static long Combine(uint high, uint low) { return ((long)high << 32) | low; }

        private static bool TryGetCloudDiskSize(string path, out long localBytes)
        {
            localBytes = 0;
            const uint readAttributes = 0x80, shareReadWriteDelete = 7, openExisting = 3;
            const uint openReparsePoint = 0x00200000, openNoRecall = 0x00100000;
            using (var file = CreateFile(path, readAttributes, shareReadWriteDelete, IntPtr.Zero, openExisting,
                openReparsePoint | openNoRecall, IntPtr.Zero))
            {
                if (file.IsInvalid) return false;
                // CF_PLACEHOLDER_STANDARD_INFO starts with OnDiskDataSize and ends with a variable-length identity.
                const int infoStandard = 1, infoSize = 64 + 4096;
                IntPtr info = Marshal.AllocHGlobal(infoSize);
                try
                {
                    uint returned;
                    if (CfGetPlaceholderInfo(file, infoStandard, info, infoSize, out returned) != 0 || returned < sizeof(long))
                        return false;
                    localBytes = Marshal.ReadInt64(info);
                    return localBytes >= 0;
                }
                catch (DllNotFoundException) { return false; }
                catch (EntryPointNotFoundException) { return false; }
                finally { Marshal.FreeHGlobal(info); }
            }
        }

        // The unused WCHAR file name and alternate name arrays occupy bytes 44-591.
        [StructLayout(LayoutKind.Sequential, Size = 592)]
        private struct FindData
        {
            internal FileAttributes Attributes;
            internal uint CreationLow, CreationHigh, LastAccessLow, LastAccessHigh, LastWriteLow, LastWriteHigh;
            internal uint SizeHigh, SizeLow, Tag, Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AttributeData
        {
            internal FileAttributes Attributes;
            internal uint CreationLow, CreationHigh, LastAccessLow, LastAccessHigh, LastWriteLow, LastWriteHigh;
            internal uint SizeHigh, SizeLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TagData { internal FileAttributes Attributes; internal uint Tag; }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicFileData
        {
            internal long Creation, LastAccess, LastWrite, Change;
            internal FileAttributes Attributes;
        }

        private sealed class FindHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            private FindHandle() : base(true) { }
            protected override bool ReleaseHandle() { return FindClose(handle); }
        }

        [DllImport("kernel32.dll", EntryPoint = "FindFirstFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern FindHandle FindFirstFile(string path, out FindData data);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool FindClose(IntPtr find);
        [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesExW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetFileAttributesEx(string path, int level, out AttributeData data);
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out BasicFileData data, uint size);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out TagData data, uint size);
        [DllImport("cldapi.dll", ExactSpelling = true)]
        private static extern uint CfGetPlaceholderStateFromAttributeTag(FileAttributes attributes, uint reparseTag);
        [DllImport("cldapi.dll", ExactSpelling = true)]
        private static extern int CfGetPlaceholderInfo(SafeFileHandle file, int infoClass, IntPtr buffer, uint size, out uint returned);
    }
}
