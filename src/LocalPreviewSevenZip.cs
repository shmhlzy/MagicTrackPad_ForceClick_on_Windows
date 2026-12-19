using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TrackpadForceClick
{
    internal static class LocalPreviewSevenZip
    {
        private const int EntryLimit = 20000;
        private const int ListingLimit = 16 * 1024 * 1024;
        private const int LineLimit = 8192;
        private const int TimeoutMs = 6500;
        private const string SevenZipPasswordPrompt = "Enter password (will not be echoed):";
        private static readonly byte[] Signature = { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C };
        private static readonly byte[] Rar4Signature = { 0x52, 0x61, 0x72, 0x21, 0x1a, 0x07, 0x00 };
        private static readonly HashSet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            ".7z", ".rar", ".tar", ".tgz", ".tbz", ".tbz2", ".txz", ".gz", ".bz2", ".xz"
        };
        private static readonly Regex TarEntry = new Regex(
            @"^(?<kind>[-dlh])\S{9}[+@.]?\s+\d+\s+-?\d+\s+-?\d+\s+(?<size>\d+)\s+\S+\s+\S+\s+\S+ (?<path>.+)$",
            RegexOptions.CultureInvariant);

        private sealed class Entry
        {
            internal string Path;
            internal bool Directory;
            internal long Size;
        }

        internal static bool Supports(string extension)
        {
            return Extensions.Contains(extension);
        }

        internal static string SystemTarPath()
        {
            string directory = Environment.SystemDirectory;
            if (string.IsNullOrEmpty(directory)) return null;
            string path = Path.Combine(directory, "tar.exe");
            return File.Exists(path) ? path : null;
        }

        internal static string BundledSevenZipPath()
        {
            string application = Path.GetDirectoryName(typeof(LocalPreviewSevenZip).Assembly.Location);
            if (string.IsNullOrEmpty(application)) return null;
            string directory = Path.Combine(application, "tools", "7-Zip");
            string executable = Path.Combine(directory, "7z.exe");
            return File.Exists(executable) && File.Exists(Path.Combine(directory, "7z.dll")) ? executable : null;
        }

        internal static string SevenZipPath()
        {
#if SURFACE_PEN_PEEK
            // The pen release uses the machine's installed copy of 7-Zip.
            foreach (var location in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            {
                string directory = Environment.GetFolderPath(location);
                if (string.IsNullOrEmpty(directory)) continue;
                string path = Path.Combine(directory, "7-Zip", "7z.exe");
                if (File.Exists(path)) return path;
            }
            return null;
#else
            string executable = BundledSevenZipPath();
            if (executable != null && StandalonePreview.Elevated &&
                !ElevatedLoginTask.IsTrustedArchiveRuntime(typeof(LocalPreviewSevenZip).Assembly.Location)) return null;
            return executable;
#endif
        }

        // Returns false if the listing reached its display limit.
        internal static bool Read(string path, CancellationToken token, Action<string, bool, long> addEntry)
        {
            token.ThrowIfCancellationRequested();
            path = Path.GetFullPath(path);
            string extension = Path.GetExtension(path);
            if (extension.Equals(".7z", StringComparison.OrdinalIgnoreCase))
                CheckSevenZipHeader(path);

            var entries = new List<Entry>();
            bool complete;
            // The technical listing preserves names outside the Windows ANSI code page.
            bool prefersSevenZip = extension.Equals(".7z", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".rar", StringComparison.OrdinalIgnoreCase);
            string tar = SystemTarPath();
            string sevenZip = prefersSevenZip || tar == null ? SevenZipPath() : null;
            if (tar == null) complete = ReadWithSevenZip(path, entries, token, sevenZip);
            else
            {
                Func<bool> viaTar = delegate {
                    entries.Clear();
                    return RunListing(tar, "-tvf " + Preview.QuoteItemPath(path) + " --numeric-owner",
                        Encoding.GetEncoding((int)GetACP()), path, false, token, line => AddTarEntry(line, entries));
                };
                if (sevenZip != null)
                    complete = ReadWithFallback(() => ReadWithSevenZip(path, entries, token, sevenZip), () => viaTar());
                else if (prefersSevenZip) complete = viaTar();
                else complete = ReadWithFallback(viaTar, delegate {
                    var fallback = SevenZipPath();
                    return fallback == null ? (bool?)null : ReadWithSevenZip(path, entries, token, fallback);
                });
            }

            foreach (Entry entry in entries)
            {
                token.ThrowIfCancellationRequested();
                string name = entry.Path.Replace('\\', '/');
                while (name.StartsWith("./", StringComparison.Ordinal)) name = name.Substring(2);
                if (name != "." && name.Length != 0) addEntry(name, entry.Directory, entry.Directory ? 0 : entry.Size);
            }
            return complete;
        }

        internal static bool ReadWithFallback(Func<bool> primary, Func<bool?> fallback)
        {
            try { return primary(); }
            catch (Exception error)
            {
                if (error is LocalPreviewReadException ||
                    !(error is IOException || error is InvalidDataException || error is Win32Exception || error is DecoderFallbackException)) throw;
                bool? result = fallback();
                if (!result.HasValue) throw;
                return result.Value;
            }
        }

        private static bool HasEncryptedRar4Headers(string path)
        {
            // libarchive reuses its RAR4 diagnostic for encrypted payloads. Only the main header flag confirms this case.
            using (var file = PreviewNetwork.OpenRead(path,FileShare.Read | FileShare.Delete))
            using (var reader = new BinaryReader(file))
            {
                foreach (byte value in Rar4Signature)
                    if (file.ReadByte() != value) return false;

                const int minimumHeaderSize = 13;
                const int encryptedBlockWithSaltSize = 24;
                const int passwordFlag = 0x0080;
                byte[] prefix = reader.ReadBytes(7);
                if (prefix.Length != 7 || prefix[2] != 0x73 || (BitConverter.ToUInt16(prefix, 3) & passwordFlag) == 0)
                    return false;
                int headerSize = BitConverter.ToUInt16(prefix, 5);
                if (headerSize < minimumHeaderSize || file.Length - Rar4Signature.Length < headerSize + encryptedBlockWithSaltSize)
                    return false;
                file.Position = Rar4Signature.Length;
                byte[] header = reader.ReadBytes(headerSize);
                return header.Length == headerSize && (Crc32(header, 2, headerSize - 2) & 0xffffU) == BitConverter.ToUInt16(header, 0);
            }
        }

        private static void CheckSevenZipHeader(string path)
        {
            // A download or copy may still be filling in the archive header and directory.
            using (var file = PreviewNetwork.OpenRead(path,FileShare.Read | FileShare.Delete))
            using (var reader = new BinaryReader(file))
            {
                byte[] header = reader.ReadBytes(32);
                for (int i = 0; i < Signature.Length; i++)
                    if (i >= header.Length || header[i] != Signature[i])
                        throw new InvalidDataException("无法识别此 7z 文件。");

                if (header.Length != 32)
                    throw new LocalPreviewReadException(LocalPreviewIssue.Damaged, "7z 文件头不完整。");
                if (header[6] != 0) return; // Leave unknown format versions to the installed readers.
                if (BitConverter.ToUInt32(header, 8) != Crc32(header, 12, 20))
                    throw new LocalPreviewReadException(LocalPreviewIssue.Damaged, "7z 文件头校验失败。");

                ulong remaining = (ulong)Math.Max(0, file.Length - header.Length);
                ulong nextOffset = BitConverter.ToUInt64(header, 12);
                ulong nextSize = BitConverter.ToUInt64(header, 20);
                if (nextOffset > remaining || nextSize > remaining - nextOffset)
                    throw new LocalPreviewReadException(LocalPreviewIssue.Damaged, "7z 压缩包目录不完整。");
            }
        }

        private static uint Crc32(byte[] data, int offset, int length)
        {
            uint crc = uint.MaxValue;
            for (int i = offset; i < offset + length; i++)
            {
                crc ^= data[i];
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320U : 0);
            }
            return ~crc;
        }

        private static bool AddTarEntry(string line, List<Entry> entries)
        {
            var match = TarEntry.Match(line);
            long size;
            if (!match.Success || !TrySize(match.Groups["size"].Value, out size))
                throw new InvalidDataException("无法读取压缩包目录项。");
            string path = match.Groups["path"].Value;
            char kind = match.Groups["kind"].Value[0];
            string separator = kind == 'l' ? " -> " : kind == 'h' ? " link to " : null;
            if (separator != null)
            {
                int index = path.IndexOf(separator, StringComparison.Ordinal);
                // Ambiguous link names cannot be split losslessly from the textual listing.
                if (index > 0 && path.IndexOf(separator,index+separator.Length,StringComparison.Ordinal)<0)
                    path = path.Substring(0, index);
            }
            return Add(entries, new Entry { Path = path, Directory = kind == 'd', Size = size });
        }

        private static bool ReadWithSevenZip(string path, List<Entry> entries, CancellationToken token, string executable)
        {
            token.ThrowIfCancellationRequested();
            if (executable == null) throw new InvalidDataException("系统无法读取此压缩包目录。");

            // The Windows tar build uses its ANSI code page for filenames.
            // Technical listing in 7-Zip also handles names outside that code page.
            entries.Clear();
            var listing = new TechnicalListing(entries);
            string extension = Path.GetExtension(path);
            bool complete = RunListing(executable, "l -slt -ba -sccUTF-8 -- " + Preview.QuoteItemPath(path),
                new UTF8Encoding(false, true), path, true, token, listing.ReadLine);
            complete = complete && listing.FinishEntry();
            if (complete && entries.Count == 0 &&
                (string.Equals(extension, ".bz2", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(extension, ".xz", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("此单文件压缩流没有可读取的目录。");
            return complete;
        }

        private sealed class TechnicalListing
        {
            private readonly List<Entry> entries;
            private Entry entry;

            internal TechnicalListing(List<Entry> entries) { this.entries = entries; }

            internal bool ReadLine(string line)
            {
                if (line.Length == 0) return FinishEntry();
                if (line.StartsWith("Path = ", StringComparison.Ordinal))
                {
                    if (!FinishEntry()) return false;
                    entry = new Entry { Path = line.Substring(7), Size = -1 };
                }
                else if (entry != null)
                {
                    if (line.StartsWith("Attributes = D", StringComparison.Ordinal) ||
                        line.Equals("Folder = +", StringComparison.Ordinal)) entry.Directory = true;
                    else if (line.StartsWith("Size = ", StringComparison.Ordinal) &&
                        !TrySize(line.Substring(7), out entry.Size))
                        throw new InvalidDataException("压缩包条目大小无效。");
                }
                return true;
            }

            internal bool FinishEntry()
            {
                if (entry == null) return true;
                if (entry.Path.Length == 0 || (entry.Size < 0 && !entry.Directory))
                    throw new InvalidDataException("压缩包目录项不完整。");
                bool added = Add(entries, entry);
                entry = null;
                return added;
            }
        }

        private static bool Add(List<Entry> entries, Entry entry)
        {
            if (entries.Count == EntryLimit) return false;
            entries.Add(entry);
            return true;
        }

        private static bool TrySize(string value, out long size)
        {
            return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out size);
        }

        private static bool RunListing(string executable, string arguments, Encoding encoding, string path,
            bool sevenZip, CancellationToken token, Func<string, bool> readLine)
        {
            var startup = new ProcessStartInfo(executable, arguments) {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = encoding
            };
            startup.WorkingDirectory = Path.GetDirectoryName(executable);
            startup.EnvironmentVariables.Remove("TAR_READER_OPTIONS");
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var process = Process.Start(startup))
            {
                if (process == null) throw new IOException("无法启动压缩包目录读取程序。");
                using (PreviewNetwork.WatchProcess(process))
                using (deadline.Token.Register(delegate { Stop(process); }))
                {
                    var elapsed=Stopwatch.StartNew();
                    deadline.CancelAfter(TimeoutMs);
                    Task<string> errors = null;
                    try
                    {
                        process.StandardInput.Close();
                        errors = ReadDiagnosticsAsync(process.StandardError);
                        bool sawPrompt = false;
                        bool sawListing = false;
                        bool complete = ReadLines(process.StandardOutput, delegate (string line)
                        {
                            if (sevenZip && line.Equals(SevenZipPasswordPrompt, StringComparison.Ordinal))
                            {
                                sawPrompt = true;
                                return true;
                            }
                            if (line.Length != 0) sawListing = true;
                            return readLine(line);
                        }, deadline.Token);
                        if (!complete) Stop(process);
                        deadline.Token.ThrowIfCancellationRequested();
                        if (!process.WaitForExit((int)Math.Max(1,TimeoutMs-elapsed.ElapsedMilliseconds))) throw new TimeoutException("压缩包目录读取程序未退出。");
                        Task untilDeadline = Task.Delay(Timeout.Infinite, deadline.Token);
                        if (Task.WhenAny(errors, untilDeadline).GetAwaiter().GetResult() != errors)
                            deadline.Token.ThrowIfCancellationRequested();
                        string diagnostic = errors.GetAwaiter().GetResult();
                        deadline.Token.ThrowIfCancellationRequested();
                        if (complete && process.ExitCode != 0)
                        {
                            if (!sawListing && NeedsHeaderPassword(path, sevenZip, sawPrompt, process.ExitCode, diagnostic))
                                throw new LocalPreviewReadException(LocalPreviewIssue.PasswordRequired, "压缩包目录需要密码。");
                            throw new InvalidDataException("无法读取压缩包目录。");
                        }
                        return complete;
                    }
                    catch (Exception ex)
                    {
                        token.ThrowIfCancellationRequested();
                        if (deadline.IsCancellationRequested) throw new TimeoutException("压缩包目录读取超时。", ex);
                        throw;
                    }
                    finally
                    {
                        Stop(process);
                        if (errors != null)
                        {
                            try
                            {
                                if (!errors.Wait((int)Math.Max(0,Math.Min(1000,TimeoutMs-elapsed.ElapsedMilliseconds))))
                                    errors.ContinueWith(failed => failed.Exception.Handle(error => true),
                                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                            }
                            catch (AggregateException ex) { Debug.WriteLine(ex); }
                        }
                    }
                }
            }
        }

        private static bool NeedsHeaderPassword(string path, bool sevenZip, bool sawPrompt, int exitCode, string diagnostic)
        {
            string extension = Path.GetExtension(path);
            bool isSevenZip = extension.Equals(".7z", StringComparison.OrdinalIgnoreCase);
            bool isRar = extension.Equals(".rar", StringComparison.OrdinalIgnoreCase);
            if (!isSevenZip && !isRar) return false;
            if (sevenZip)
                return sawPrompt && exitCode == 255 && diagnostic.Trim().Equals("Break signaled", StringComparison.Ordinal);

            // Windows tar reports a distinct error when libarchive cannot open the directory itself.
            if (isSevenZip) return HasTarDiagnostic(diagnostic, "The archive header is encrypted, but currently not supported");
            return HasTarDiagnostic(diagnostic, "Encryption is not supported") ||
                (HasTarDiagnostic(diagnostic, "RAR encryption support unavailable") && HasEncryptedRar4Headers(path));
        }

        private static bool HasTarDiagnostic(string diagnostic, string message)
        {
            using (var lines = new StringReader(diagnostic))
            {
                string line;
                while ((line = lines.ReadLine()) != null)
                    if (line.Equals("tar.exe: " + message, StringComparison.Ordinal) ||
                        line.Equals("tar: " + message, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static async Task<string> ReadDiagnosticsAsync(TextReader reader)
        {
            var diagnostic = new StringBuilder();
            var buffer = new char[2048];
            int count;
            while ((count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0)
                diagnostic.Append(buffer, 0, Math.Min(count, LineLimit - diagnostic.Length));
            return diagnostic.ToString();
        }

        private static bool ReadLines(TextReader reader, Func<string, bool> readLine, CancellationToken token)
        {
            var buffer = new char[4096];
            var line = new StringBuilder();
            int count, total = 0;
            while ((count = reader.Read(buffer, 0, buffer.Length)) != 0)
            {
                token.ThrowIfCancellationRequested();
                total += count;
                if (total > ListingLimit) return false;
                for (int i = 0; i < count; i++)
                {
                    char value = buffer[i];
                    if (value == '\n')
                    {
                        if (line.Length != 0 && line[line.Length - 1] == '\r') line.Length--;
                        if (!readLine(line.ToString())) return false;
                        line.Clear();
                    }
                    else
                    {
                        if (line.Length == LineLimit) return false;
                        line.Append(value);
                    }
                }
            }
            return line.Length == 0 || readLine(line.ToString());
        }

        private static void Stop(Process process)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }

        [DllImport("kernel32.dll")] private static extern uint GetACP();
    }
}
