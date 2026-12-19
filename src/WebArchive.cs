using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace TrackpadForceClick
{
    // RFC 2557 multipart/related. The only addresses resolved here are aliases
    // for parts of this file.
    internal sealed class WebArchive
    {
        private static readonly Encoding ByteEncoding = Encoding.GetEncoding(28591);
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Regex Parameter = new Regex(
            "(?:^|;)\\s*([\\w-]+)\\s*=\\s*(?:\"([^\"]*)\"|([^;\\s]+))", RegexOptions.CultureInvariant);
        private static readonly Regex MetaCharset = new Regex(
            "charset\\s*=\\s*['\"]?([\\w.-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private sealed class Part
        {
            internal string Type, Charset, Location, Id, Transfer, Boundary, RootId;
            internal int Start, End;
            internal readonly List<Part> Children = new List<Part>();
        }

        private readonly Dictionary<string, Part> aliases = new Dictionary<string, Part>(StringComparer.Ordinal);
        private readonly string source;
        private readonly CancellationToken token;
        private Part main;
        private string localDirectory;
        private int remainingParts = 192;

        private WebArchive(string source, CancellationToken token)
        {
            this.source = source;
            this.token = token;
        }

        internal string Html { get; private set; }

        internal static WebArchive Read(byte[] bytes, CancellationToken token)
        {
            var archive = new WebArchive(ByteEncoding.GetString(bytes), token);
            Part tree = archive.ReadPart(0, archive.source.Length, 0);
            archive.main = FindHtml(tree);
            if (archive.main == null) throw new InvalidDataException("网页存档没有可读的 HTML 正文。");
            archive.Index(tree);
            try { archive.Html = DecodeText(archive.Decode(archive.main), archive.main.Charset, true); }
            catch (FormatException ex) { throw new InvalidDataException("网页存档正文编码无效。", ex); }
            return archive;
        }

        internal static WebArchive ReadHtml(string path, byte[] bytes, CancellationToken token)
        {
            var page = new WebArchive(null, token) { Html = DecodeText(bytes, null, true) };
            string directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory) && !PreviewNetwork.IsRemote(directory))
                page.localDirectory = directory;
            return page;
        }

        internal byte[] Image(string address)
        {
            if (address.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return InlineImage(address);
            if (main == null) return LocalResource(address, false);
            Part part = Find(address);
            if (part == null || part.End - part.Start > 4 * 1024 * 1024 ||
                (part.Type != "image/png" && part.Type != "image/jpeg" && part.Type != "image/gif" && part.Type != "image/webp"))
                return null;
            try { return Decode(part); }
            catch (FormatException) { return null; }
        }

        internal string StyleSheet(string address)
        {
            if (main == null)
            {
                byte[] data = LocalResource(address, true);
                return data == null ? null : DecodeText(data, null, false);
            }
            Part part = Find(address);
            if (part == null || part.Type != "text/css" || part.End - part.Start > 256 * 1024) return null;
            try { return DecodeText(Decode(part), part.Charset, false); }
            catch (FormatException) { return null; }
        }

        private static byte[] InlineImage(string address)
        {
            int comma = address.IndexOf(',');
            if (comma < 0 || comma > 40 || address.Length - comma > 4 * 1024 * 1024) return null;
            switch (address.Substring(0, comma).ToLowerInvariant())
            {
                case "data:image/png;base64": case "data:image/jpeg;base64":
                case "data:image/gif;base64": case "data:image/webp;base64":
                    try { return Convert.FromBase64String(address.Substring(comma + 1)); }
                    catch (FormatException) { return null; }
                default: return null;
            }
        }

        private byte[] LocalResource(string address, bool stylesheet)
        {
            if (localDirectory == null || address.Length == 0 || address.Length > 4096) return null;
            int suffix = address.IndexOfAny(new[] { '#', '?' });
            if (suffix >= 0) address = address.Substring(0, suffix);
            string path = localDirectory;
            try
            {
                string[] components = Uri.UnescapeDataString(address.Trim()).Split('/', '\\');
                if (components.Length > 12) return null;
                string extension = Path.GetExtension(components[components.Length - 1]).ToLowerInvariant();
                if (stylesheet ? extension != ".css" :
                    extension != ".png" && extension != ".jpg" && extension != ".jpeg" && extension != ".gif" && extension != ".webp")
                    return null;
                int limit = stylesheet ? 256 * 1024 : 4 * 1024 * 1024;
                for (int i = 0; i < components.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    string component = components[i];
                    if (component == ".") continue;
                    if (component.Length == 0 || component.EndsWith(".", StringComparison.Ordinal) ||
                        component.EndsWith(" ", StringComparison.Ordinal) || component.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                        return null;
                    path = Path.Combine(path, component);
                    var status = PreviewFileAvailability.Read(path);
                    bool parent = i < components.Length - 1;
                    if (status.State != CloudAvailability.Available || !status.HasMetadata ||
                        (status.Attributes & FileAttributes.ReparsePoint) != 0 ||
                        ((status.Attributes & FileAttributes.Directory) != 0) != parent ||
                        (!parent && status.Length > limit)) return null;
                }
                return LocalPreviewRichDocument.ReadFile(path, token, limit);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (UriFormatException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        private Part Find(string address)
        {
            if (string.IsNullOrWhiteSpace(address) || address.Length > 4096) return null;
            address = address.Trim();
            Part part;
            if (address.StartsWith("cid:", StringComparison.OrdinalIgnoreCase))
            {
                string cid = "cid:" + NormalizeCid(Uri.UnescapeDataString(address.Substring(4)));
                return aliases.TryGetValue(cid, out part) ? part : null;
            }
            int fragment = address.IndexOf('#');
            if (fragment >= 0) address = address.Substring(0, fragment);
            string canonical = AbsoluteAddress(main.Location, address);
            if (canonical != null && aliases.TryGetValue(canonical, out part)) return part;
            return aliases.TryGetValue(address, out part) ? part : null;
        }

        private void Index(Part part)
        {
            if (part.Children.Count != 0)
            {
                foreach (Part child in part.Children) Index(child);
                return;
            }
            if (!string.IsNullOrEmpty(part.Id)) AddAlias("cid:" + part.Id, part);
            if (!string.IsNullOrEmpty(part.Location))
            {
                AddAlias(part.Location, part);
                AddAlias(AbsoluteAddress(main.Location, part.Location), part);
            }
        }

        private void AddAlias(string key, Part part)
        {
            if (key != null && !aliases.ContainsKey(key)) aliases.Add(key, part);
        }

        private static string AbsoluteAddress(string root, string value)
        {
            Uri resolved, home;
            if (Uri.TryCreate(value, UriKind.Absolute, out resolved) ||
                (Uri.TryCreate(root, UriKind.Absolute, out home) && Uri.TryCreate(home, value, out resolved)))
                return resolved.AbsoluteUri;
            return null;
        }

        private static Part FindHtml(Part part)
        {
            if (part.Type == "text/html" || part.Type == "application/xhtml+xml") return part;
            if (part.RootId != null)
                foreach (Part child in part.Children)
                    if (string.Equals(child.Id, part.RootId, StringComparison.OrdinalIgnoreCase)) return FindHtml(child);
            foreach (Part child in part.Children)
            {
                Part html = FindHtml(child);
                if (html != null) return html;
            }
            return null;
        }

        private Part ReadPart(int start, int end, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (--remainingParts < 0 || depth > 8) throw new InvalidDataException("网页存档包含过多 MIME 分段。");
            const int headerLimit = 32768;
            int limit = Math.Min(end, start + headerLimit), at = start;
            var headers = new Dictionary<string, StringBuilder>(StringComparer.OrdinalIgnoreCase);
            StringBuilder previous = null;
            bool complete = false;
            while (at < limit)
            {
                token.ThrowIfCancellationRequested();
                int endOfLine;
                int line = at;
                at = NextLine(line, limit, out endOfLine);
                if (line == endOfLine) { complete = true; break; }
                if ((source[line] == ' ' || source[line] == '\t') && previous != null)
                {
                    previous.Append(' ').Append(source.Substring(line, endOfLine - line).Trim());
                    continue;
                }
                int colon = source.IndexOf(':', line, endOfLine - line);
                if (colon <= line) { previous = null; continue; }
                string name = source.Substring(line, colon - line);
                previous = new StringBuilder(source.Substring(colon + 1, endOfLine - colon - 1).Trim());
                headers[name] = previous;
            }
            if (!complete) throw new InvalidDataException("网页存档 MIME 文件头未结束。");
            string mime = Header(headers, "Content-Type") ?? "text/plain";
            int semicolon = mime.IndexOf(';');
            var part = new Part {
                Type = (semicolon < 0 ? mime : mime.Substring(0, semicolon)).Trim().ToLowerInvariant(),
                Location = Header(headers, "Content-Location"),
                Id = NormalizeCid(Header(headers, "Content-ID")),
                Transfer = (Header(headers, "Content-Transfer-Encoding") ?? string.Empty).ToLowerInvariant(),
                Start = at, End = end
            };
            foreach (Match item in Parameter.Matches(mime))
            {
                string value = item.Groups[2].Success ? item.Groups[2].Value : item.Groups[3].Value;
                switch (item.Groups[1].Value.ToLowerInvariant())
                {
                    case "charset": part.Charset = value; break;
                    case "boundary": part.Boundary = value; break;
                    case "start": part.RootId = NormalizeCid(value); break;
                }
            }
            if (!part.Type.StartsWith("multipart/", StringComparison.Ordinal)) return part;
            if (string.IsNullOrEmpty(part.Boundary) || part.Boundary.Length > 200)
                throw new InvalidDataException("网页存档 MIME 边界无效。");
            ReadChildren(part, depth);
            return part;
        }

        private void ReadChildren(Part part, int depth)
        {
            string marker = "--" + part.Boundary;
            int child = -1;
            int nextCheck = part.Start;
            for (int at = part.Start; at < part.End;)
            {
                if (at >= nextCheck) { token.ThrowIfCancellationRequested(); nextCheck = at + 16384; }
                int line = at, lineEnd;
                at = NextLine(line, part.End, out lineEnd);
                if (lineEnd - line < marker.Length || string.CompareOrdinal(source, line, marker, 0, marker.Length) != 0) continue;
                int suffix = line + marker.Length;
                bool final = suffix + 2 <= lineEnd && source[suffix] == '-' && source[suffix + 1] == '-';
                if (final) suffix += 2;
                while (suffix < lineEnd && (source[suffix] == ' ' || source[suffix] == '\t')) suffix++;
                if (suffix != lineEnd) continue;
                if (child >= 0)
                {
                    int childEnd = line;
                    if (childEnd > child && source[childEnd - 1] == '\n') childEnd--;
                    if (childEnd > child && source[childEnd - 1] == '\r') childEnd--;
                    part.Children.Add(ReadPart(child, childEnd, depth + 1));
                }
                if (final) return;
                child = at;
            }
            if (child >= 0 && child < part.End) part.Children.Add(ReadPart(child, part.End, depth + 1));
        }

        private int NextLine(int at, int limit, out int endOfLine)
        {
            int next = source.IndexOf('\n', at, limit - at);
            endOfLine = next < 0 ? limit : next;
            if (endOfLine > at && source[endOfLine - 1] == '\r') endOfLine--;
            return next < 0 ? limit : next + 1;
        }

        private byte[] Decode(Part part)
        {
            token.ThrowIfCancellationRequested();
            int length = part.End - part.Start;
            switch (part.Transfer)
            {
                case "base64":
                    return Convert.FromBase64String(source.Substring(part.Start, length));
                case "quoted-printable":
                    using (var output = new MemoryStream(Math.Min(length, 65536)))
                    {
                        int nextCheck = part.Start;
                        for (int i = part.Start; i < part.End; i++)
                        {
                            if (i >= nextCheck) { token.ThrowIfCancellationRequested(); nextCheck = i + 16384; }
                            char c = source[i];
                            if (c == '=' && i + 1 < part.End)
                            {
                                if (source[i + 1] == '\n') { i++; continue; }
                                if (i + 2 < part.End)
                                {
                                    char first = source[i + 1], second = source[i + 2];
                                    if (first == '\r' && second == '\n') { i += 2; continue; }
                                    int high = Hex(first), low = Hex(second);
                                    if (high >= 0 && low >= 0) { c = (char)((high << 4) | low); i += 2; }
                                }
                            }
                            output.WriteByte((byte)c);
                        }
                        return output.ToArray();
                    }
                case "8bit": case "7bit": case "binary": case "":
                    return ByteEncoding.GetBytes(source.Substring(part.Start, length));
                default: throw new FormatException("网页存档使用了未知的 MIME 传输编码。");
            }
        }

        private static string DecodeText(byte[] data, string charset, bool html)
        {
            using (var input = new MemoryStream(data, false))
            using (var reader = new StreamReader(input, TextEncoding(charset, data, html), true))
            {
                try { return reader.ReadToEnd(); }
                catch (DecoderFallbackException) { return Encoding.GetEncoding(1252).GetString(data); }
            }
        }

        private static Encoding TextEncoding(string charset, byte[] data, bool html)
        {
            if (string.IsNullOrEmpty(charset) && html)
            {
                Match match = MetaCharset.Match(ByteEncoding.GetString(data, 0, Math.Min(data.Length, 4096)));
                if (match.Success) charset = match.Groups[1].Value;
            }
            if (!string.IsNullOrEmpty(charset))
            {
                try { return Encoding.GetEncoding(charset); }
                catch (ArgumentException) { }
            }
            return Utf8;
        }

        private static string Header(Dictionary<string, StringBuilder> headers, string key)
        {
            StringBuilder value;
            return headers.TryGetValue(key, out value) ? value.ToString() : null;
        }

        private static string NormalizeCid(string value)
        {
            return value == null ? null : value.Trim().Trim('<', '>').ToLowerInvariant();
        }

        internal static int Hex(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }
    }
}
