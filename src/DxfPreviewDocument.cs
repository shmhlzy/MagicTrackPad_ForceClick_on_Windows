using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;

namespace TrackpadForceClick
{
    internal sealed class DxfPreviewDocument
    {
        internal const int FileLimit = 64 * 1024 * 1024;
        private const int GroupLimit = 1000000, RecordLimit = 95000;
        private static readonly byte[] BinarySignature = Encoding.ASCII.GetBytes("AutoCAD Binary DXF\r\n\u001A\0");
        internal readonly List<DxfRecord> Entities = new List<DxfRecord>();
        internal readonly Dictionary<string, DxfBlock> Blocks = new Dictionary<string, DxfBlock>(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string, DxfRecord> Layers = new Dictionary<string, DxfRecord>(StringComparer.OrdinalIgnoreCase);
        internal readonly List<CadPreviewSheet> Sheets = new List<CadPreviewSheet>();
        internal CadModelView SavedView;

        internal static DxfPreviewDocument Read(Stream input, CancellationToken token)
        {
            if (input.Length > FileLimit) throw new InvalidDataException("DXF 图纸超出预览大小上限");
            var prefix = new byte[BinarySignature.Length];
            bool binary = input.Read(prefix, 0, prefix.Length) == prefix.Length && prefix.SequenceEqual(BinarySignature);
            Encoding encoding = DetectEncoding(input, binary, token);
            using (var reader = new Reader(input, binary, encoding))
            {
                var document = new DxfPreviewDocument();
                var entities = document.Entities;
                DxfRecord polyline = null;
                string section = null;
                bool hasSection = false, ended = false;
                DxfRecord active = null;
                bool paperSpace = false, multipleViews = false;
                int records = 0;
                for (DxfRecord record; (record = reader.Next(token)) != null;)
                {
                    if (++records > RecordLimit) throw new InvalidDataException("DXF 图元超出预览数量上限");
                    switch (record.Type)
                    {
                        case "SECTION":
                            hasSection = true;
                            section = record.Text(2).ToUpperInvariant();
                            if (section == "HEADER")
                            {
                                for (int i = 0; i + 1 < record.Groups.Count; i++)
                                {
                                    var key = record.Groups[i];
                                    var value = record.Groups[i+1];
                                    if (key.Code == 9 && key.Value.Trim() == "$TILEMODE" && value.Code == 70)
                                        paperSpace = value.Value.Trim() == "0";
                                }
                            }
                            polyline = null;
                            continue;
                        case "ENDSEC":
                            section = null;
                            polyline = null;
                            continue;
                        case "EOF":
                            ended = true;
                            break;
                    }
                    if (ended) break;
                    if (section == "TABLES" && record.Type == "LAYER")
                    {
                        string name = record.Text(2);
                        if (name.Length != 0) document.Layers[name] = record;
                    }
                    else if (section == "TABLES" && record.Type == "VPORT" &&
                        record.Text(2).Trim().Equals("*ACTIVE", StringComparison.OrdinalIgnoreCase))
                    {
                        if (active != null) multipleViews = true;
                        active = record;
                    }
                    else if (section == "BLOCKS")
                    {
                        if (record.Type == "BLOCK")
                        {
                            string name = record.Text(2);
                            if (name.Length == 0) name = record.Text(3);
                            var block = new DxfBlock(record.Point(10), record.Text(330).Trim());
                            if (name.Length != 0) document.Blocks[name] = block;
                            entities = block.Entities;
                            polyline = null;
                        }
                        else if (record.Type == "ENDBLK") { entities = document.Entities; polyline = null; }
                        else if (entities != document.Entities) Append(entities, record, ref polyline);
                    }
                    else if (section == "ENTITIES") Append(document.Entities, record, ref polyline);
                    else if (section == "OBJECTS" && record.Type == "LAYOUT")
                    {
                        var sheet = ReadSheet(record);
                        if (sheet != null) document.Sheets.Add(sheet);
                    }
                }
                if (!hasSection || !ended) throw new InvalidDataException("DXF 图纸内容不完整");
                if (!paperSpace && !multipleViews) document.SavedView = CadModelView.FromTable(active);
                return document;
            }
        }

        private static CadPreviewSheet ReadSheet(DxfRecord record)
        {
            string subclass = null, name = null, block = null;
            int order = 0, flags = 0, rotation = 0;
            double width = 0, height = 0;
            foreach (var group in record.Groups)
            {
                if (group.Code == 100) subclass = group.Value.Trim();
                else if (subclass == "AcDbPlotSettings")
                {
                    if (group.Code == 44) width = DxfRecord.ParseNumber(group.Value);
                    else if (group.Code == 45) height = DxfRecord.ParseNumber(group.Value);
                    else if (group.Code == 70) Int32.TryParse(group.Value, out flags);
                    else if (group.Code == 73) Int32.TryParse(group.Value, out rotation);
                }
                else if (subclass == "AcDbLayout")
                {
                    if (group.Code == 1) name = group.Value.Trim();
                    else if (group.Code == 71) Int32.TryParse(group.Value, out order);
                    else if (group.Code == 330) block = group.Value.Trim();
                }
            }
            if (string.IsNullOrEmpty(name) || (flags & 1024) != 0 || name.Equals("Model", StringComparison.OrdinalIgnoreCase))
                return null;
            if (rotation == 1 || rotation == 3) { double previous = width; width = height; height = previous; }
            return new CadPreviewSheet(name, order, block, width, height);
        }

        private static void Append(List<DxfRecord> list, DxfRecord record, ref DxfRecord polyline)
        {
            if (record.Type == "VERTEX")
            {
                if (polyline != null) polyline.Vertices.Add(record);
                return;
            }
            polyline = record.Type == "POLYLINE" ? record : null;
            if (record.Type != "SEQEND") list.Add(record);
        }

        private static Encoding DetectEncoding(Stream input, bool binary, CancellationToken token)
        {
            // Keywords and the code-page number are ASCII even in older DXF files.
            using (var probe = new Reader(input, binary, Encoding.GetEncoding(1252)))
            {
                Encoding selected = null;
                int version = 0;
                bool inHeader = false;
                for (int i = 0; i < 4096; i++)
                {
                    token.ThrowIfCancellationRequested();
                    DxfGroup group;
                    if (!probe.Group(out group)) break;
                    if (group.Code == 2 && group.Value.Trim() == "HEADER") inHeader = true;
                    if (!inHeader) continue;
                    if (group.Code == 0 && group.Value.Trim() == "ENDSEC") break;
                    if (group.Code != 9) continue;
                    string key = group.Value.Trim();
                    if (key != "$DWGCODEPAGE" && key != "$ACADVER") continue;
                    if (!probe.Group(out group)) break;
                    string value = group.Value.Trim();
                    if (key == "$ACADVER" && value.StartsWith("AC", StringComparison.Ordinal))
                        Int32.TryParse(value.Substring(2), out version);
                    else if (key == "$DWGCODEPAGE")
                    {
                        int underscore = value.LastIndexOf('_'), code;
                        string number = underscore >= 0 ? value.Substring(underscore + 1) :
                            value.StartsWith("DOS", StringComparison.OrdinalIgnoreCase) ? value.Substring(3) : string.Empty;
                        if (Int32.TryParse(number, out code))
                        {
                            try { selected = Encoding.GetEncoding(code); }
                            catch (ArgumentException) { }
                            catch (NotSupportedException) { }
                        }
                    }
                }
                return version >= 1021 ? Encoding.UTF8 : selected ?? Encoding.UTF8;
            }
        }

        private sealed class Reader : IDisposable
        {
            private const int ValueLimit = 16384;
            private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
            private readonly BinaryReader binary;
            private readonly StreamReader text;
            private readonly Encoding encoding;
            private readonly bool legacyCodes;
            private DxfGroup lookahead;
            private bool buffered;
            private int groups;

            internal Reader(Stream input, bool isBinary, Encoding encoding)
            {
                this.encoding = encoding;
                input.Position = 0;
                if (isBinary)
                {
                    input.Position = BinarySignature.Length;
                    int first = input.ReadByte(), second = input.ReadByte();
                    if (second < 0) throw new InvalidDataException("二进制 DXF 头部不完整");
                    legacyCodes = (first == 0 && second != 0) || first == 255;
                    input.Position = BinarySignature.Length;
                    binary = new BinaryReader(input, encoding, true);
                }
                else text = new StreamReader(input, encoding, true, 8192, true);
            }

            internal DxfRecord Next(CancellationToken token)
            {
                DxfGroup group;
                while (Group(out group))
                {
                    token.ThrowIfCancellationRequested();
                    if (group.Code != 0) continue;
                    var result = new DxfRecord(group.Value.Trim().ToUpperInvariant());
                    while (Group(out group))
                    {
                        if ((groups & 255) == 0) token.ThrowIfCancellationRequested();
                        if (group.Code == 0)
                        {
                            lookahead = group;
                            buffered = true;
                            break;
                        }
                        result.Groups.Add(group);
                    }
                    return result;
                }
                return null;
            }

            internal bool Group(out DxfGroup group)
            {
                if (buffered)
                {
                    group = lookahead;
                    buffered = false;
                    return true;
                }
                group = default(DxfGroup);
                if (++groups > GroupLimit) throw new InvalidDataException("DXF 数据组超出预览数量上限");
                int code;
                string value;
                if (text != null)
                {
                    string line;
                    do { line = text.ReadLine(); } while (line != null && string.IsNullOrWhiteSpace(line));
                    if (line == null) return false;
                    if (!Int32.TryParse(line, NumberStyles.Integer, Invariant, out code) || code < -5 || code > 1071)
                        throw new InvalidDataException("DXF 组码无效");
                    value = text.ReadLine();
                    if (value == null || value.Length > ValueLimit)
                        throw new InvalidDataException("DXF 数据组不完整或过长");
                }
                else
                {
                    if (binary.BaseStream.Position == binary.BaseStream.Length) return false;
                    code = legacyCodes ? binary.ReadByte() : binary.ReadUInt16();
                    if (legacyCodes && code == 255) code = binary.ReadUInt16();
                    value = ReadBinaryValue(code);
                }
                group = new DxfGroup(code, value);
                return true;
            }

            private string ReadBinaryValue(int code)
            {
                if (In(code, 10, 59) || In(code, 110, 149) || In(code, 210, 239) ||
                    In(code, 460, 469) || In(code, 1010, 1059))
                    return binary.ReadDouble().ToString("R", Invariant);
                if (In(code, 60, 79) || In(code, 170, 179) || In(code, 270, 289) ||
                    In(code, 370, 389) || In(code, 400, 409) || code == 1070)
                    return binary.ReadInt16().ToString(Invariant);
                if (In(code, 90, 99) || In(code, 420, 429) || In(code, 440, 459) || code == 1071)
                    return binary.ReadInt32().ToString(Invariant);
                if (In(code, 160, 169)) return binary.ReadInt64().ToString(Invariant);
                if (In(code, 290, 299)) return binary.ReadByte().ToString(Invariant);
                if (In(code, 310, 319) || code == 1004)
                {
                    int length = binary.ReadByte();
                    if (binary.ReadBytes(length).Length != length) throw new EndOfStreamException();
                    return string.Empty;
                }
                if (In(code, 0, 9) || In(code, 100, 105) || In(code, 300, 309) || In(code, 320, 369) ||
                    In(code, 390, 399) || In(code, 410, 419) || In(code, 430, 439) || In(code, 470, 481) ||
                    code == 999 || In(code, 1000, 1003) || code == 1005)
                {
                    var bytes = new List<byte>();
                    while (bytes.Count < ValueLimit)
                    {
                        byte next = binary.ReadByte();
                        if (next == 0) return encoding.GetString(bytes.ToArray());
                        bytes.Add(next);
                    }
                    throw new InvalidDataException("二进制 DXF 字符串超出预览长度上限");
                }
                throw new InvalidDataException("无法识别二进制 DXF 组码");
            }

            private static bool In(int code, int first, int last) { return code >= first && code <= last; }

            public void Dispose()
            {
                if (text != null) text.Dispose();
                if (binary != null) binary.Dispose();
            }
        }
    }

    internal struct DxfGroup
    {
        internal readonly int Code;
        internal readonly string Value;
        internal DxfGroup(int code, string value) { Code = code; Value = value; }
    }

    internal sealed class DxfBlock
    {
        internal readonly Point BasePoint;
        internal readonly string Handle;
        internal readonly List<DxfRecord> Entities = new List<DxfRecord>();
        internal DxfBlock(Point basePoint, string handle) { BasePoint = basePoint; Handle = handle; }
    }

    internal sealed class DxfRecord
    {
        internal readonly string Type;
        internal readonly List<DxfGroup> Groups = new List<DxfGroup>();
        internal readonly List<DxfRecord> Vertices;

        internal DxfRecord(string type)
        {
            Type = type;
            if (type == "POLYLINE") Vertices = new List<DxfRecord>();
        }

        internal string Text(int code)
        {
            foreach (var group in Groups) if (group.Code == code) return group.Value;
            return string.Empty;
        }

        internal int Integer(int code, int fallback = 0)
        {
            int value;
            return Int32.TryParse(Text(code), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : fallback;
        }

        internal double Number(int code, double fallback = 0)
        {
            return ParseNumber(Text(code), fallback);
        }

        internal Point Point(int code) { return new Point(Number(code), Number(code + 10)); }

        internal static double ParseNumber(string text, double fallback = 0)
        {
            double value;
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                !double.IsNaN(value) && !double.IsInfinity(value) && Math.Abs(value) <= 1e12 ? value : fallback;
        }
    }
}
