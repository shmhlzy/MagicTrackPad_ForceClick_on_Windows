using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Media.Imaging;

namespace TrackpadForceClick
{
    internal enum LocalPreviewKind { None, Details, Text, Archive, Pdf, ShellItem, Office, Visio, RichDocument, Cad }
    internal enum PowerPointPreviewState { None, Loading, Rendered, Partial, Fallback }
    internal enum WordPreviewState { None, Preliminary, Paginated, Partial }

    internal sealed class LocalArchiveItem
    {
        internal string Name;
        internal bool IsFolder;
        internal long Length;
        internal LocalArchiveItem[] Children;
    }

    internal sealed class LocalPreviewContent
    {
        private const int TextByteLimit = 96 * 1024;
        private const int TextLineLimit = 1600;
        private const int FolderEntryLimit = 4096;
        private const int ZipEntryLimit = 20000;
        private const int ZipDirectoryLimit = 16 * 1024 * 1024;
        private const int ZipTreeLimit = 2400;
        private const int ZipPathLimit = 1024;
        private static readonly LocalArchiveItem[] NoEntries = new LocalArchiveItem[0];
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private static readonly HashSet<string> TextExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            ".txt", ".text", ".log", ".csv", ".tsv", ".md", ".markdown", ".ini", ".cfg", ".conf", ".config",
            ".json", ".jsonl", ".xml", ".yaml", ".yml", ".toml", ".ps1", ".psm1", ".psd1", ".bat", ".cmd",
            ".sh", ".bash", ".zsh", ".py", ".pyw", ".cs", ".csx", ".js", ".mjs", ".jsx", ".ts", ".tsx",
            ".java", ".c", ".cpp", ".cc", ".cxx", ".h", ".hpp", ".go", ".rs", ".sql", ".lua", ".rb",
            ".php", ".vbs", ".reg", ".diff", ".patch", ".sln", ".csproj", ".props", ".targets", ".css",
            ".r", ".swift", ".m", ".asm", ".tex", ".srt", ".vtt"
        };
        private static readonly HashSet<string> PeekContentExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            ".doc", ".docx", ".docm", ".dot", ".dotx", ".xls", ".xlsx", ".xlsm", ".xlsb", ".ppt", ".pptx", ".pptm",
            ".pps", ".ppsx", ".rtf", ".odt", ".ods", ".odp", ".html", ".htm", ".mht", ".mhtml", ".sqlite", ".sqlite3", ".db",
            ".svg", ".eml", ".msg", ".avif", ".heic", ".heif", ".ico", ".webp",
            ".mp3", ".wav", ".flac", ".aac", ".m4a", ".ogg", ".wma", ".mp4", ".m4v", ".mkv", ".mov", ".avi",
            ".webm", ".wmv", ".mpeg", ".mpg", ".ts", ".mts", ".m2ts", ".rar", ".cab", ".iso"
        };

        internal LocalPreviewKind Kind;
        internal LocalPreviewIssue Issue;
        internal string Title, Summary, Text, PageTitle;
        internal string CadFooter;
        internal string SpeakerNotes;
        internal PowerPointPreviewState PowerPoint;
        internal WordPreviewState Word;
        internal KeyValuePair<string, string>[] Details;
        internal LocalArchiveItem[] Entries;
        internal string[][] Table;
        internal ExcelSheetPreview Excel;
        internal BitmapSource Icon, PageImage, MotionPageImage;
        internal int PageIndex, PageCount;
        internal bool OfferPeek;

        internal static bool IsPaged(LocalPreviewKind kind)
        {
            return kind == LocalPreviewKind.Pdf || kind == LocalPreviewKind.Visio || kind == LocalPreviewKind.Cad;
        }

        internal static bool IsOfficePackage(string extension)
        {
            return LocalPreviewOffice.Supports(extension) || LocalPreviewVisio.SupportsPackage(extension);
        }

        // Selection has already established the Shell item. Do not touch the
        // filesystem or the Shell again to choose a viewer on the input thread.
        internal static LocalPreviewKind Classify(string path, ShellPreviewItem item)
        {
            if (item != null && item.NativeOnly) return LocalPreviewKind.ShellItem;
            if (string.IsNullOrEmpty(path)) return LocalPreviewKind.None;
            if (item != null && item.Directory) return LocalPreviewKind.Details;
            string extension = Path.GetExtension(path);
            if (TextExtensions.Contains(extension)) return LocalPreviewKind.Text;
            if (LocalPreviewSevenZip.Supports(extension)) return LocalPreviewKind.Archive;
            if (LocalPreviewOffice.Supports(extension) || LocalPreviewLegacyOffice.Supports(extension)) return LocalPreviewKind.Office;
            if (LocalPreviewVisio.SupportsPackage(extension) || LocalPreviewVisio.SupportsLegacy(extension))
                return LocalPreviewKind.Visio;
            switch (extension.ToLowerInvariant())
            {
                case ".exe": case ".lnk": case ".url": return LocalPreviewKind.Details;
                case ".zip": return LocalPreviewKind.Archive;
                case ".pdf": return LocalPreviewKind.Pdf;
                case ".dwg": case ".dwt": case ".dwf": case ".dwfx": case ".dxf": return LocalPreviewKind.Cad;
                case ".rtf": case ".mht": case ".mhtml": case ".htm": case ".html": return LocalPreviewKind.RichDocument;
                default: return LocalPreviewKind.Details;
            }
        }

        internal static LocalPreviewContent Read(string path, LocalPreviewKind kind, CancellationToken token,
            System.Drawing.Size? limit = null)
        {
            token.ThrowIfCancellationRequested();
            switch (kind)
            {
                case LocalPreviewKind.Details: return ReadDetails(path, token, limit: limit);
                case LocalPreviewKind.Text: return ReadText(path, token);
                case LocalPreviewKind.Archive: return ReadArchive(path, token);
                case LocalPreviewKind.Office: return ReadOffice(path, token, limit);
                case LocalPreviewKind.Visio: return LocalPreviewVisio.Read(path, 0, limit ?? new System.Drawing.Size(1600, 1200), token);
                case LocalPreviewKind.RichDocument: return LocalPreviewRichDocument.Read(path, limit, token);
                default: throw new ArgumentOutOfRangeException("kind");
            }
        }

        internal static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes.ToString("N0", CultureInfo.CurrentCulture) + " 字节";
            string[] units = { "KB", "MB", "GB", "TB", "PB", "EB" };
            double scaled = bytes / 1024d;
            int index = 0;
            while (scaled >= 1024 && index < units.Length - 1)
            {
                scaled /= 1024;
                index++;
            }
            return string.Format(CultureInfo.CurrentCulture, "{0:0.##} {1} ({2:N0} 字节)", scaled, units[index], bytes);
        }

        private static string DisplayName(string path)
        {
            string name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return string.IsNullOrEmpty(name) ? path : name;
        }

        private static KeyValuePair<string, string> Detail(string key, string value)
        {
            return new KeyValuePair<string, string>(key, value);
        }

        internal static LocalPreviewContent ReadCloudDetails(string path, PreviewFileAvailability snapshot, CancellationToken token,
            System.Drawing.Size imageSize = default(System.Drawing.Size))
        {
            path = path ?? string.Empty;
            token.ThrowIfCancellationRequested();
            bool hasMetadata = snapshot != null && snapshot.HasMetadata;
            bool directory = hasMetadata && (snapshot.Attributes & FileAttributes.Directory) != 0;
            string extension = Path.GetExtension(path);
            string shellType;
            BitmapSource icon = PeekShellArtwork.ReadAssociatedType(extension, directory, out shellType);
            token.ThrowIfCancellationRequested();

            string type = directory ? "文件夹" : shellType;
            if (string.IsNullOrWhiteSpace(type))
                type = extension.Length > 1 ? extension.Substring(1).ToUpperInvariant() + " 文件" : "文件";
            var details = new List<KeyValuePair<string, string>> { Detail("文件类型", type) };
            bool overBytes = snapshot != null && snapshot.Issue == LocalPreviewIssue.ImageFileTooLarge;
            if (overBytes) details.Add(Detail("预览限制", "文件大小超过 100 MB（100,000,000 字节）"));
            if (snapshot != null && snapshot.Issue == LocalPreviewIssue.ImageTooManyPixels)
            {
                details.Add(Detail("预览限制", "像素总数超过 2.56 亿"));
                if (!imageSize.IsEmpty) details.Add(Detail("图片尺寸", string.Format("{0} × {1} 像素", imageSize.Width, imageSize.Height)));
            }
            if (hasMetadata && !directory && snapshot.Length >= 0)
                details.Add(Detail("大小", overBytes || snapshot.Issue == LocalPreviewIssue.ImageTooManyPixels
                    ? PeekImagePreviewer.FormatImageBytes(snapshot.Length) : FormatSize(snapshot.Length)));
            if (hasMetadata && snapshot.LastWriteTime != DateTime.MinValue)
                details.Add(Detail("修改日期", snapshot.LastWriteTime.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.CurrentCulture)));

            LocalPreviewIssue issue = LocalPreviewIssue.Unreadable;
            if (snapshot != null && snapshot.Issue != LocalPreviewIssue.None) issue = snapshot.Issue;
            else if (snapshot != null && snapshot.State == CloudAvailability.CloudOnly) issue = LocalPreviewIssue.CloudOnly;
            else if (snapshot != null && snapshot.State == CloudAvailability.Incomplete) issue = LocalPreviewIssue.CloudIncomplete;
            return new LocalPreviewContent {
                Kind = LocalPreviewKind.Details, Title = DisplayName(path), Issue = issue,
                Details = details.ToArray(), Icon = icon ?? PeekShellArtwork.ReadGenericFileIcon()
            };
        }

        private static LocalPreviewContent ReadDetails(string path, CancellationToken token, bool tryArchive = true,
            System.Drawing.Size? limit = null)
        {
            FileAttributes attributes = File.GetAttributes(path);
            bool directory = (attributes & FileAttributes.Directory) != 0;
            string extension = Path.GetExtension(path);
            // Legacy Shell Automation can report a navigable ZIP as a folder.
            // The worker has verified the physical attributes by this point.
            if (tryArchive && !directory && (string.Equals(extension, ".zip", StringComparison.OrdinalIgnoreCase) ||
                LocalPreviewSevenZip.Supports(extension))) return ReadArchive(path, token);
            if (tryArchive && !directory && (LocalPreviewOffice.Supports(extension) || LocalPreviewLegacyOffice.Supports(extension)))
                return ReadOffice(path, token, limit);
            if (tryArchive && !directory && (LocalPreviewVisio.SupportsPackage(extension) || LocalPreviewVisio.SupportsLegacy(extension)))
                return LocalPreviewVisio.Read(path, 0, limit ?? new System.Drawing.Size(1600, 1200), token);
            if (tryArchive && !directory && (extension.Equals(".dwf", StringComparison.OrdinalIgnoreCase) || extension.Equals(".dwfx", StringComparison.OrdinalIgnoreCase)))
                return LocalPreviewCad.Read(path, 0, limit ?? new System.Drawing.Size(1600, 1200), token);
            string type = directory ? "文件夹" :
                string.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase) ? "应用程序" :
                string.Equals(extension, ".url", StringComparison.OrdinalIgnoreCase) ? "Internet 快捷方式" :
                string.Equals(extension, ".lnk", StringComparison.OrdinalIgnoreCase) ? "快捷方式" : null;
            bool generic = type == null;
            var details = new List<KeyValuePair<string, string>>();
            string summary = null;
            if (directory)
            {
                FolderSize size = MeasureFolder(path, attributes, token);
                string prefix = size.Partial ? "至少 " : string.Empty;
                details.Add(Detail("大小", prefix + FormatSize(size.Bytes)));
                details.Add(Detail("包含", prefix + string.Format(CultureInfo.CurrentCulture,
                    "{0:N0} 个文件，{1:N0} 个文件夹", size.Files, size.Directories)));
                if (size.Partial) summary = "显示已完成的部分统计";
            }
            else
            {
                details.Add(Detail("大小", FormatSize(new FileInfo(path).Length)));
            }
            details.Add(Detail("修改日期", File.GetLastWriteTime(path).ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.CurrentCulture)));
            token.ThrowIfCancellationRequested();
            string shellType;
            BitmapSource icon = PeekShellArtwork.ReadFile(path, attributes, generic, out shellType);
            token.ThrowIfCancellationRequested();
            if (generic)
                type = !string.IsNullOrWhiteSpace(shellType) ? shellType :
                    (extension.Length > 1 ? extension.Substring(1).ToUpperInvariant() + " 文件" : "文件");
            details.Insert(0, Detail("文件类型", type));
            return new LocalPreviewContent {
                Kind = LocalPreviewKind.Details, Title = DisplayName(path), Summary = summary,
                Details = details.ToArray(), Icon = icon,
                OfferPeek = generic && (PeekContentExtensions.Contains(extension) || HasPreviewHandler(extension))
            };
        }

        private static bool HasPreviewHandler(string extension)
        {
            if (string.IsNullOrEmpty(extension)) return false;
            var handler = new StringBuilder(64);
            uint size = (uint)handler.Capacity;
            const uint shellExtension = 16;
            const string previewHandler = "{8895b1c6-b41f-4c1c-a562-0d564250836f}";
            Guid id;
            return AssocQueryString(0, shellExtension, extension, previewHandler, handler, ref size) == 0 &&
                Guid.TryParse(handler.ToString(), out id) && id != Guid.Empty;
        }

        private sealed class FolderSize
        {
            internal long Bytes;
            internal int Files, Directories;
            internal bool Partial;
        }

        private static FolderSize MeasureFolder(string path, FileAttributes attributes, CancellationToken token)
        {
            var size = new FolderSize();
            // Links and junctions can point to another disk or back to a parent.
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                size.Partial = true;
                return size;
            }
            var directories = new Stack<DirectoryInfo>();
            directories.Push(new DirectoryInfo(path));
            var timer = Stopwatch.StartNew();
            while (directories.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    foreach (FileSystemInfo entry in directories.Pop().EnumerateFileSystemInfos())
                    {
                        token.ThrowIfCancellationRequested();
                        if (size.Files + size.Directories >= FolderEntryLimit || timer.ElapsedMilliseconds >= 320)
                        {
                            size.Partial = true;
                            return size;
                        }
                        try
                        {
                            FileAttributes entryAttributes = entry.Attributes;
                            bool subdirectory = (entryAttributes & FileAttributes.Directory) != 0;
                            if (subdirectory) size.Directories++;
                            else size.Files++;
                            if ((entryAttributes & FileAttributes.ReparsePoint) != 0) size.Partial = true;
                            else if (subdirectory) directories.Push((DirectoryInfo)entry);
                            else size.Bytes = Add(size.Bytes, ((FileInfo)entry).Length);
                        }
                        catch (IOException) { size.Partial = true; }
                        catch (UnauthorizedAccessException) { size.Partial = true; }
                    }
                }
                catch (IOException) { size.Partial = true; }
                catch (UnauthorizedAccessException) { size.Partial = true; }
            }
            return size;
        }

        private static LocalPreviewContent ReadText(string path, CancellationToken token)
        {
            var bytes = new byte[TextByteLimit];
            int count = 0;
            long length;
            bool partial;
            using (var file = OpenRead(path))
            {
                length = file.Length;
                int read;
                while (count < bytes.Length)
                {
                    token.ThrowIfCancellationRequested();
                    read = file.Read(bytes, count, Math.Min(8192, bytes.Length - count));
                    if (read == 0) break;
                    count += read;
                }
                partial = file.ReadByte() != -1;
            }
            token.ThrowIfCancellationRequested();
            int start;
            Encoding codec = DetectEncoding(bytes, count, out start);
            string value;
            try { value = DecodeText(codec, bytes, start, count - start, partial); }
            catch (DecoderFallbackException)
            {
                codec = Encoding.Default.CodePage == 65001 ? Encoding.GetEncoding(54936) : Encoding.Default;
                value = DecodeText(codec, bytes, start, count - start, partial);
            }
            if (value.IndexOf('\0') >= 0) throw new InvalidDataException("文件内容无法作为文本显示。");
            int lines = 0;
            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] != '\n' && (value[i] != '\r' || (i + 1 < value.Length && value[i + 1] == '\n'))) continue;
                if (++lines >= TextLineLimit && i + 1 < value.Length)
                {
                    value = value.Substring(0, i + 1);
                    partial = true;
                    break;
                }
            }
            return new LocalPreviewContent {
                Kind = LocalPreviewKind.Text, Title = DisplayName(path), Text = value,
                Summary = codec.WebName.ToUpperInvariant() + " · " + FormatSize(length) + (partial ? " · 仅显示文件开头" : string.Empty)
            };
        }

        private static string DecodeText(Encoding codec, byte[] bytes, int start, int count, bool partial)
        {
            var chars = new char[codec.GetMaxCharCount(count)];
            int length = codec.GetDecoder().GetChars(bytes, start, count, chars, 0, !partial);
            return new string(chars, 0, length);
        }

        private static Encoding DetectEncoding(byte[] bytes, int count, out int start)
        {
            start = 0;
            if (count >= 4)
            {
                uint bom = UInt32At(bytes, 0);
                if (bom == 0x0000FEFF) { start = 4; return Encoding.UTF32; }
                if (bom == 0xFFFE0000) { start = 4; return new UTF32Encoding(true, false); }
            }
            if (count >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                start = 3;
                return Encoding.UTF8;
            }
            if (count >= 2)
            {
                int marker = UInt16At(bytes, 0);
                if (marker == 0xFEFF) { start = 2; return Encoding.Unicode; }
                if (marker == 0xFFFE) { start = 2; return Encoding.BigEndianUnicode; }
            }
            // A consistent zero-byte parity is a reliable signal for common
            // BOM-less UTF-16 logs, scripts and CSVs containing ASCII.
            int zeroEven = 0, zeroOdd = 0, sample = Math.Min(count, 512) & ~1;
            for (int i = 0; i < sample; i += 2)
            {
                if (bytes[i] == 0) zeroEven++;
                if (bytes[i + 1] == 0) zeroOdd++;
            }
            if (sample >= 8 && zeroOdd > sample / 8 && zeroEven == 0) return Encoding.Unicode;
            if (sample >= 8 && zeroEven > sample / 8 && zeroOdd == 0) return Encoding.BigEndianUnicode;
            return StrictUtf8;
        }

        private static LocalPreviewContent ReadArchive(string path, CancellationToken token)
        {
            try
            {
                if (string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
                    return ReadZip(path, token);
                var summary = new ArchiveSummary();
                bool complete = LocalPreviewSevenZip.Read(path, token, summary.AddEntry);
                return summary.ToContent(path, new FileInfo(path).Length, complete);
            }
            catch (LocalPreviewReadException ex) { return ReadFallbackDetails(path, token, ex.Issue); }
            catch (IOException) { if (PreviewNetwork.IsReading) throw; return ReadFallbackDetails(path, token); }
            catch (InvalidDataException) { return ReadFallbackDetails(path, token); }
            catch (TimeoutException) { if (PreviewNetwork.IsReading) throw; return ReadFallbackDetails(path, token); }
            catch (System.ComponentModel.Win32Exception) { if (PreviewNetwork.IsReading) throw; return ReadFallbackDetails(path, token); }
            catch (DecoderFallbackException) { return ReadFallbackDetails(path, token); }
        }

        internal static LocalPreviewContent ReadOffice(string path, CancellationToken token,
            System.Drawing.Size? limit = null, Action<LocalPreviewContent> firstPage = null)
        {
            try
            {
                return LocalPreviewLegacyOffice.Supports(Path.GetExtension(path))
                    ? LocalPreviewLegacyOffice.Read(path, limit, token)
                    : LocalPreviewOffice.Read(path, token, limit, firstPage);
            }
            catch (LocalPreviewReadException ex) { return ReadFallbackDetails(path, token, ex.Issue); }
            catch (IOException) { if (PreviewNetwork.IsReading) throw; return ReadFallbackDetails(path, token); }
            catch (InvalidDataException) { return ReadFallbackDetails(path, token); }
            catch (System.Xml.XmlException) { return ReadFallbackDetails(path, token); }
        }

        internal static LocalPreviewContent ReadFallbackDetails(string path, CancellationToken token,
            LocalPreviewIssue issue = LocalPreviewIssue.Unreadable, BitmapSource thumbnail = null)
        {
            token.ThrowIfCancellationRequested();
            if (PreviewNetwork.IsReading)
                throw new LocalPreviewReadException(issue, "读取网络文件预览失败");
            if (issue == LocalPreviewIssue.None || issue == LocalPreviewIssue.Unreadable)
                issue = PreviewIssueEvidence.Inspect(path, token);
            if (thumbnail == null && issue == LocalPreviewIssue.Unreadable && IsOfficePackage(Path.GetExtension(path)))
                thumbnail = LocalPreviewOffice.ReadEmbeddedThumbnail(path, token);
            token.ThrowIfCancellationRequested();
            LocalPreviewContent details;
            try { details = ReadDetails(path, token, false); }
            catch (IOException) { details = UnavailableDetails(path); }
            catch (UnauthorizedAccessException) { details = UnavailableDetails(path); }
            details.Issue = issue == LocalPreviewIssue.None ? LocalPreviewIssue.Unreadable : issue;
            details.OfferPeek = false;
            details.Summary = null;
            if (thumbnail != null) details.Icon = thumbnail;
            if (details.Icon == null) details.Icon = PeekShellArtwork.ReadGenericFileIcon();
            return details;
        }

        private static LocalPreviewContent UnavailableDetails(string path)
        {
            string extension = Path.GetExtension(path);
            return new LocalPreviewContent {
                Kind = LocalPreviewKind.Details,
                Title = DisplayName(path),
                Details = new[] {
                    Detail("文件类型", string.IsNullOrEmpty(extension) ? "文件" : extension.Substring(1).ToUpperInvariant() + " 文件")
                }
            };
        }

        internal static void ValidateOfficeZip(Stream file, CancellationToken token)
        {
            ZipDirectory central = InspectZipDirectory(file, token);
            if (central.Count > ZipEntryLimit || central.Bytes > ZipDirectoryLimit)
            {
                throw new InvalidDataException("Office 文档目录过大。");
            }
            ValidateZipDirectory(file, central, token);
        }

        private static LocalPreviewContent ReadZip(string path, CancellationToken token)
        {
            using (var file = OpenRead(path))
            {
                ZipDirectory central = InspectZipDirectory(file, token);
                string archiveSize = FormatSize(file.Length);
                if (central.Count > ZipEntryLimit || central.Bytes > ZipDirectoryLimit)
                {
                    return new LocalPreviewContent {
                        Kind = LocalPreviewKind.Archive, Title = DisplayName(path), Entries = NoEntries,
                        Summary = string.Format(CultureInfo.CurrentCulture, "{0:N0} 个条目 · {1} · 目录过大，未展开", central.Count, archiveSize)
                    };
                }
                ValidateZipDirectory(file, central, token);
                var summary = new ArchiveSummary();
                using (var archive = new ZipArchive(file, ZipArchiveMode.Read, true))
                {
                    foreach (ZipArchiveEntry item in archive.Entries)
                    {
                        token.ThrowIfCancellationRequested();
                        string name = item.FullName;
                        if (name.Length == 0) continue;
                        bool directory = name.EndsWith("/", StringComparison.Ordinal) || name.EndsWith("\\", StringComparison.Ordinal);
                        summary.AddEntry(name, directory, directory ? 0 : item.Length);
                    }
                }
                return summary.ToContent(path, file.Length, true);
            }
        }

        private sealed class ArchiveSummary
        {
            private readonly HashSet<string> directories = new HashSet<string>(StringComparer.Ordinal);
            private readonly ArchiveFolder tree = new ArchiveFolder(string.Empty);
            private int files, nodes;
            private long total;
            private bool partial;

            internal void AddEntry(string name, bool directory, long length)
            {
                if (length < 0) throw new InvalidDataException("压缩包条目大小无效。");
                if (!directory)
                {
                    files++;
                    total = Add(total, length);
                }
                if (name.Length > ZipPathLimit) { partial = true; return; }
                string[] parts = name.Replace('\\', '/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0 || parts.Length > 32) { partial = true; return; }
                int levelCount = directory ? parts.Length : parts.Length - 1;
                for (int i = 1; i <= levelCount && directories.Count < ZipEntryLimit; i++)
                    directories.Add(string.Join("/", parts, 0, i));
                if (nodes >= ZipTreeLimit) return;
                ArchiveFolder current = tree;
                for (int i = 0; i < levelCount && current != null; i++)
                    current = current.FindOrAdd(parts[i], ref nodes);
                if (!directory && current != null && nodes < ZipTreeLimit)
                {
                    current.Files.Add(new LocalArchiveItem { Name = parts[parts.Length - 1], Length = length, Children = NoEntries });
                    nodes++;
                }
            }

            internal LocalPreviewContent ToContent(string path, long archiveBytes, bool complete)
            {
                bool partialDirectories = partial || directories.Count >= ZipEntryLimit || !complete;
                string footer = string.Format(CultureInfo.CurrentCulture,
                    "{0}{1:N0} 个目录 · {2}{3:N0} 个文件 · {4} · 解压后 {5}{6}",
                    partialDirectories ? "至少 " : string.Empty, directories.Count, complete ? string.Empty : "至少 ",
                    files, FormatSize(archiveBytes), complete ? string.Empty : "至少 ", FormatSize(total));
                if (partialDirectories || nodes >= ZipTreeLimit) footer += " · 部分目录未显示";
                return new LocalPreviewContent {
                    Kind = LocalPreviewKind.Archive, Title = DisplayName(path), Summary = footer, Entries = tree.ToArray()
                };
            }
        }

        private sealed class ArchiveFolder
        {
            private readonly string name;
            private readonly Dictionary<string, ArchiveFolder> children = new Dictionary<string, ArchiveFolder>(StringComparer.Ordinal);
            internal readonly List<LocalArchiveItem> Files = new List<LocalArchiveItem>();

            internal ArchiveFolder(string name) { this.name = name; }

            internal ArchiveFolder FindOrAdd(string child, ref int nodes)
            {
                ArchiveFolder result;
                if (!children.TryGetValue(child, out result) && nodes < ZipTreeLimit)
                {
                    result = new ArchiveFolder(child);
                    children.Add(child, result);
                    nodes++;
                }
                return result;
            }

            internal LocalArchiveItem[] ToArray()
            {
                var result = new List<LocalArchiveItem>(children.Count + Files.Count);
                foreach (ArchiveFolder child in children.Values)
                    result.Add(new LocalArchiveItem { Name = child.name, IsFolder = true, Children = child.ToArray() });
                result.AddRange(Files);
                result.Sort(delegate(LocalArchiveItem left, LocalArchiveItem right) {
                    return left.IsFolder != right.IsFolder ? (left.IsFolder ? -1 : 1) :
                        StringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name);
                });
                return result.ToArray();
            }
        }

        private struct ZipDirectory
        {
            internal readonly ulong Count, Bytes, Offset;
            internal ZipDirectory(ulong count, ulong bytes, ulong offset) { Count = count; Bytes = bytes; Offset = offset; }
        }

        // ZipArchive materializes the central directory before exposing Entries.
        // Read the small end record first so hostile/huge directory sizes are not
        // opened in the preview process. ZIP64 stores that record out of line.
        private static ZipDirectory InspectZipDirectory(Stream file, CancellationToken token)
        {
            int tailLength = (int)Math.Min(file.Length, 65535 + 22);
            long tailPosition = file.Length - tailLength;
            var tail = new byte[tailLength];
            file.Position = tailPosition;
            ReadExactly(file, tail, token);
            for (int i = tail.Length - 22; i >= 0; i--)
            {
                if (UInt32At(tail, i) != 0x06054B50 || i + 22 + UInt16At(tail, i + 20) != tail.Length) continue;
                int disk = UInt16At(tail, i + 4), directoryDisk = UInt16At(tail, i + 6);
                int diskCount = UInt16At(tail, i + 8), count = UInt16At(tail, i + 10);
                uint size = UInt32At(tail, i + 12), offset = UInt32At(tail, i + 16);
                if (count == 0xFFFF || diskCount == 0xFFFF || size == uint.MaxValue || offset == uint.MaxValue)
                    return ReadZip64Directory(file, tailPosition + i, token);
                if (disk != 0 || directoryDisk != 0 || diskCount != count)
                    throw new InvalidDataException("此预览暂不支持分卷 ZIP。");
                if ((ulong)offset + size > (ulong)(tailPosition + i))
                    throw new InvalidDataException("ZIP 目录超出了文件范围。");
                return new ZipDirectory((ulong)count, size, offset);
            }
            throw new InvalidDataException("未找到 ZIP 目录。");
        }

        private static ZipDirectory ReadZip64Directory(Stream file, long end, CancellationToken token)
        {
            if (end < 20) throw new InvalidDataException("ZIP64 目录不完整。");
            var locator = new byte[20];
            file.Position = end - locator.Length;
            ReadExactly(file, locator, token);
            if (UInt32At(locator, 0) != 0x07064B50 || UInt32At(locator, 4) != 0 || UInt32At(locator, 16) != 1)
                throw new InvalidDataException("ZIP64 目录无效或属于分卷压缩包。");
            ulong position = UInt64At(locator, 8);
            if (end < 76 || position > (ulong)(end - 76)) throw new InvalidDataException("ZIP64 目录超出了文件范围。");
            var header = new byte[56];
            file.Position = (long)position;
            ReadExactly(file, header, token);
            if (UInt32At(header, 0) != 0x06064B50 || UInt64At(header, 4) < 44 ||
                UInt32At(header, 16) != 0 || UInt32At(header, 20) != 0 ||
                UInt64At(header, 24) != UInt64At(header, 32))
                throw new InvalidDataException("ZIP64 目录无效或属于分卷压缩包。");
            ulong size = UInt64At(header, 40), offset = UInt64At(header, 48);
            if (offset > position || size > position - offset)
                throw new InvalidDataException("ZIP64 目录超出了文件范围。");
            return new ZipDirectory(UInt64At(header, 32), size, offset);
        }

        private static void ValidateZipDirectory(Stream file, ZipDirectory directory, CancellationToken token)
        {
            // A malformed end record could understate the directory count. Verify
            // header boundaries before passing the file to the general ZIP reader.
            const uint signature = 0x02014B50;
            var header = new byte[46];
            file.Position = (long)directory.Offset;
            long end = file.Position + (long)directory.Bytes;
            for (int i = 0; i < (int)directory.Count; i++)
            {
                if (end - file.Position < header.Length) throw new InvalidDataException("ZIP 目录长度无效。");
                ReadExactly(file, header, token);
                if (UInt32At(header, 0) != signature) throw new InvalidDataException("ZIP 目录条目无效。");
                int variableBytes = UInt16At(header, 28) + UInt16At(header, 30) + UInt16At(header, 32);
                if (variableBytes > end - file.Position) throw new InvalidDataException("ZIP 目录条目超出目录范围。");
                file.Position += variableBytes;
            }
            var next = new byte[4];
            if (file.Length - file.Position >= next.Length)
            {
                ReadExactly(file, next, token);
                if (UInt32At(next, 0) == signature) throw new InvalidDataException("ZIP 目录条目数与记录不符。");
            }
            file.Position = 0;
        }

        private static void ReadExactly(Stream file, byte[] bytes, CancellationToken token)
        {
            for (int read = 0; read < bytes.Length;)
            {
                token.ThrowIfCancellationRequested();
                int count = file.Read(bytes, read, bytes.Length - read);
                if (count == 0) throw new InvalidDataException("文件内容不完整。");
                read += count;
            }
        }

        private static FileStream OpenRead(string path)
        {
            return PreviewNetwork.OpenRead(path, FileShare.ReadWrite | FileShare.Delete);
        }

        private static int UInt16At(byte[] bytes, int offset) { return bytes[offset] | (bytes[offset + 1] << 8); }
        private static uint UInt32At(byte[] bytes, int offset)
        {
            return (uint)UInt16At(bytes, offset) | ((uint)UInt16At(bytes, offset + 2) << 16);
        }
        private static ulong UInt64At(byte[] bytes, int offset)
        {
            return UInt32At(bytes, offset) | ((ulong)UInt32At(bytes, offset + 4) << 32);
        }

        private static long Add(long value, long extra)
        {
            return extra > long.MaxValue - value ? long.MaxValue : value + extra;
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int AssocQueryString(uint flags, uint association, string extension, string extra,
            StringBuilder result, ref uint count);
    }
}
