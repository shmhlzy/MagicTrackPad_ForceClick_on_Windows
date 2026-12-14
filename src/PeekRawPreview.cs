using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;

namespace TrackpadForceClick
{
    // Locate camera-generated JPEGs through container fields. Do not search
    // raw sensor data or arbitrary files for an apparent JPEG signature.
    internal static class PeekRawPreview
    {
        private const uint MaximumJpegBytes = 24 * 1024 * 1024;
        private const int MaximumIfds = 16;
        private const int MaximumIfdEntries = 512;
        private static readonly byte[] RafSignature = Encoding.ASCII.GetBytes("FUJIFILMCCD-RAW ");
        private static readonly byte[] CanonPreviewUuid = {
            0xea, 0xf4, 0x2b, 0x5e, 0x1c, 0x98, 0x4b, 0x88, 0xb9, 0xfb, 0xb7, 0xdc, 0x40, 0x6e, 0x4d, 0x16
        };

        private struct JpegLocation
        {
            internal long Offset;
            internal uint Length;
        }

        private struct TiffInfo
        {
            internal JpegLocation Preview;
            internal Size RawSize;
            internal int Orientation;
        }

        internal static MemoryStream OpenJpeg(string path, out int orientation)
        {
            orientation = 1;
            using (var stream = PreviewNetwork.OpenRead(path, FileShare.ReadWrite | FileShare.Delete))
            {
                string extension = Path.GetExtension(path).ToLowerInvariant();
                JpegLocation location;
                switch (extension)
                {
                    case ".raf": location = FindRafPreview(stream); break;
                    case ".cr3":
                        location = FindCr3Preview(stream);
                        if (location.Length != 0) orientation = Cr3Orientation(stream, 0, stream.Length, 0);
                        break;
                    default:
                        var info = ReadTiffInfo(stream, true);
                        location = info.Preview;
                        orientation = info.Orientation;
                        break;
                }
                if (location.Length == 0) return null;
                byte[] jpeg = ReadAt(stream, location.Offset, (int)location.Length);
                return jpeg == null ? null : new MemoryStream(jpeg, false);
            }
        }

        internal static Size ReadOriginalSize(Stream stream)
        {
            return ReadTiffInfo(stream, false).RawSize;
        }

        private static JpegLocation FindRafPreview(Stream stream)
        {
            byte[] header = ReadAt(stream, 0, 92);
            // RAF directory offsets and lengths are big-endian.
            return header != null && Matches(header, RafSignature)
                ? ValidateJpeg(stream, UInt32At(header, 84, false), UInt32At(header, 88, false))
                : default(JpegLocation);
        }

        private static JpegLocation FindCr3Preview(Stream stream)
        {
            byte[] header = ReadAt(stream, 0, 16);
            if (header == null || UInt32At(header, 4, false) != 0x66747970 || // ftyp
                UInt32At(header, 8, false) != 0x63727820) return default(JpegLocation); // crx

            // A Canon preview UUID carries a PRVW box, whose header declares
            // the exact JPEG length. Other UUID and mdat data are skipped.
            long position = 0;
            for (int i = 0; i < 128 && position <= stream.Length - 8; i++)
            {
                byte[] box = ReadAt(stream, position, 8);
                if (box == null) break;
                long size = UInt32At(box, 0, false);
                int boxHeader = 8;
                if (size == 1)
                {
                    byte[] extended = ReadAt(stream, position + 8, 8);
                    if (extended == null) break;
                    ulong largeSize = ((ulong)UInt32At(extended, 0, false) << 32) | UInt32At(extended, 4, false);
                    if (largeSize > long.MaxValue) break;
                    size = (long)largeSize;
                    boxHeader = 16;
                }
                if (size == 0) size = stream.Length - position;
                if (size < boxHeader || size > stream.Length - position) break;
                if (UInt32At(box, 4, false) == 0x75756964 && size >= boxHeader + 48) // uuid
                {
                    long payload = position + boxHeader;
                    byte[] preview = ReadAt(stream, payload, 48);
                    if (preview != null && Matches(preview, CanonPreviewUuid) &&
                        UInt32At(preview, 28, false) == 0x50525657) // PRVW
                    {
                        uint previewSize = UInt32At(preview, 24, false);
                        uint jpegSize = UInt32At(preview, 44, false);
                        if (previewSize >= 24 && previewSize <= size - boxHeader - 24 && jpegSize <= previewSize - 24)
                            return ValidateJpeg(stream, payload + 48, jpegSize);
                    }
                }
                position += size;
            }
            return default(JpegLocation);
        }

        private static readonly byte[] CanonMetadataUuid = {
            0x85, 0xc0, 0xb6, 0x87, 0x82, 0x0f, 0x11, 0xe0, 0x81, 0x11, 0xf4, 0xce, 0x46, 0x2b, 0x6a, 0x48
        };

        // Only moov / Canon UUID / CMT1 contains the main TIFF metadata.
        private static int Cr3Orientation(Stream stream, long pos, long end, int depth)
        {
            for (int i = 0; i < 128 && pos <= end - 8; i++)
            {
                var box = ReadAt(stream, pos, 8);
                if (box == null) break;
                long size = UInt32At(box, 0, false);
                uint kind = UInt32At(box, 4, false);
                long data = pos + 8;
                if (size == 1 && data <= end - 8)
                {
                    var ext = ReadAt(stream, data, 8);
                    if (ext == null) break;
                    size = ((long)UInt32At(ext, 0, false) << 32) | UInt32At(ext, 4, false);
                    data += 8;
                }
                else if (size == 0) size = end - pos;
                if (size < data - pos || size > end - pos) break;
                long next = pos + size;
                if (depth == 0 && kind == 0x6d6f6f76) return Cr3Orientation(stream, data, next, 1);
                if (depth == 1 && kind == 0x75756964 && next - data >= 16)
                {
                    var id = ReadAt(stream, data, 16);
                    if (id != null && Matches(id, CanonMetadataUuid)) return Cr3Orientation(stream, data + 16, next, 2);
                }
                if (depth == 2 && kind == 0x434d5431 && next - data <= 1024 * 1024)
                {
                    var bytes = ReadAt(stream, data, (int)(next - data));
                    if (bytes == null) break;
                    using (var tiff = new MemoryStream(bytes, false)) return ReadTiffInfo(tiff, true).Orientation;
                }
                pos = next;
            }
            return 1;
        }

        private static TiffInfo ReadTiffInfo(Stream stream, bool findPreview)
        {
            byte[] header = ReadAt(stream, 0, 8);
            if (header == null) return default(TiffInfo);
            bool little = header[0] == 'I' && header[1] == 'I';
            if (!little && (header[0] != 'M' || header[1] != 'M')) return default(TiffInfo);
            int magic = UInt16At(header, 2, little);
            bool panasonic = little && magic == 0x55;
            if (magic != 42 && magic != 0x4f52 && magic != 0x5352 && !panasonic) return default(TiffInfo);
            var pending = new Queue<uint>();
            var visited = new HashSet<uint>();
            pending.Enqueue(UInt32At(header, 4, little));
            var info = new TiffInfo();
            uint firstOrientation = 1;
            while (pending.Count != 0 && visited.Count < MaximumIfds)
            {
                uint offset = pending.Dequeue();
                if (offset < 8 || !visited.Add(offset)) continue;
                byte[] entryCount = ReadAt(stream, offset, 2);
                if (entryCount == null) continue;
                int entries = UInt16At(entryCount, 0, little);
                if (entries == 0 || entries > MaximumIfdEntries) continue;
                byte[] directory = ReadAt(stream, (long)offset + 2, entries * 12 + 4);
                if (directory == null) continue;

                uint jpegOffset = 0, jpegSize = 0, stripOffset = 0, stripSize = 0, compression = 0, samples = 0;
                uint width = 0, height = 0, photometric = 0, subfile = 0, orientation = 0;
                bool cfaPattern = false;
                Size crop = Size.Empty;
                for (int i = 0; i < entries * 12; i += 12)
                {
                    int tag = UInt16At(directory, i, little);
                    int type = UInt16At(directory, i + 2, little);
                    uint count = UInt32At(directory, i + 4, little);
                    uint value = UInt32At(directory, i + 8, little);
                    if (findPreview && panasonic && tag == 0x2e && (type == 1 || type == 7))
                        Prefer(ref info.Preview, ValidateJpeg(stream, value, count)); // JpgFromRaw
                    if (!findPreview && tag == 33422 && type == 1 && count > 0) cfaPattern = true;
                    if (!findPreview && tag == 50720 && count == 2) // DNG DefaultCropSize
                        crop = ReadCropSize(stream, directory, i + 8, type, little);
                    if (tag == 330 && (type == 4 || type == 13) && count > 1 && count <= MaximumIfds)
                    {
                        byte[] children = ReadAt(stream, value, (int)count * 4);
                        if (children != null)
                            for (int j = 0; j < children.Length; j += 4) pending.Enqueue(UInt32At(children, j, little));
                    }
                    if (count != 1 || (type != 3 && type != 4 && type != 13)) continue;
                    if (type == 3) value = (uint)UInt16At(directory, i + 8, little);
                    switch (tag)
                    {
                        case 254: subfile = value; break;
                        case 256: width = value; break;
                        case 257: height = value; break;
                        case 259: compression = value; break;
                        case 262: photometric = value; break;
                        case 273: stripOffset = value; break;
                        case 274: orientation = value; break;
                        case 277: samples = value; break;
                        case 279: stripSize = value; break;
                        case 330: case 34665: pending.Enqueue(value); break; // SubIFD / ExifIFD
                        case 513: jpegOffset = value; break; // JPEGInterchangeFormat
                        case 514: jpegSize = value; break;
                    }
                }
                if (visited.Count == 1 && orientation >= 1 && orientation <= 8) firstOrientation = orientation;
                pending.Enqueue(UInt32At(directory, entries * 12, little));
                if (findPreview)
                {
                    Prefer(ref info.Preview, ValidateJpeg(stream, jpegOffset, jpegSize));
                    // DNG and other TIFF-derived containers can store a rendered
                    // color JPEG as a single strip. Skip Bayer/raw one-sample strips.
                    if ((compression == 6 || compression == 7) && samples >= 3)
                        Prefer(ref info.Preview, ValidateJpeg(stream, stripOffset, stripSize));
                }
                else
                {
                    // Ignore preview IFDs even when they contain dimensions.
                    bool realRaw = photometric == 32803 || photometric == 34892 || (cfaPattern && samples == 1);
                    if ((subfile & 1) == 0 && realRaw && width > 0 && height > 0 && width <= int.MaxValue && height <= int.MaxValue)
                    {
                        Size candidate = !crop.IsEmpty && crop.Width <= width && crop.Height <= height
                            ? crop : new Size((int)width, (int)height);
                        uint rotation = orientation >= 1 && orientation <= 8 ? orientation : firstOrientation;
                        if (rotation >= 5) candidate = new Size(candidate.Height, candidate.Width);
                        if ((long)candidate.Width * candidate.Height > (long)info.RawSize.Width * info.RawSize.Height)
                            info.RawSize = candidate;
                    }
                }
            }
            info.Orientation = (int)firstOrientation;
            return info;
        }

        private static Size ReadCropSize(Stream stream, byte[] directory, int field, int type, bool little)
        {
            if (type == 3)
            {
                int w = UInt16At(directory, field, little), h = UInt16At(directory, field + 2, little);
                return w > 0 && h > 0 ? new Size(w, h) : Size.Empty;
            }

            if (type != 4 && type != 5) return Size.Empty;
            uint offset = UInt32At(directory, field, little);
            byte[] values = ReadAt(stream, offset, type == 4 ? 8 : 16);
            if (values == null) return Size.Empty;
            uint width = UInt32At(values, 0, little);
            uint height = UInt32At(values, type == 4 ? 4 : 8, little);
            if (type == 5)
            {
                uint widthDenominator = UInt32At(values, 4, little);
                uint heightDenominator = UInt32At(values, 12, little);
                if (widthDenominator == 0 || heightDenominator == 0) return Size.Empty;
                width = (uint)Math.Round((double)width / widthDenominator);
                height = (uint)Math.Round((double)height / heightDenominator);
            }
            return width > 0 && height > 0 && width <= int.MaxValue && height <= int.MaxValue
                ? new Size((int)width, (int)height) : Size.Empty;
        }

        private static void Prefer(ref JpegLocation best, JpegLocation candidate)
        {
            if (candidate.Length > best.Length) best = candidate;
        }

        private static JpegLocation ValidateJpeg(Stream stream, long offset, uint length)
        {
            if (length < 4 || length > MaximumJpegBytes || offset < 8 || offset > stream.Length - length)
                return default(JpegLocation);
            byte[] start = ReadAt(stream, offset, 3);
            return start != null && start[0] == 0xff && start[1] == 0xd8 && start[2] == 0xff
                ? new JpegLocation { Offset = offset, Length = length } : default(JpegLocation);
        }

        private static byte[] ReadAt(Stream stream, long offset, int count)
        {
            if (offset < 0 || count < 1 || offset > stream.Length - count) return null;
            stream.Position = offset;
            var buffer = new byte[count];
            int done = 0;
            while (done < count)
            {
                int read = stream.Read(buffer, done, count - done);
                if (read == 0) return null;
                done += read;
            }
            return buffer;
        }

        private static bool Matches(byte[] data, byte[] header)
        {
            for (int i = 0; i < header.Length; i++)
                if (data[i] != header[i]) return false;
            return true;
        }

        private static int UInt16At(byte[] data, int offset, bool little)
        {
            return little ? data[offset] | (data[offset + 1] << 8) : (data[offset] << 8) | data[offset + 1];
        }

        private static uint UInt32At(byte[] data, int offset, bool little)
        {
            return little
                ? (uint)(UInt16At(data, offset, true) | (UInt16At(data, offset + 2, true) << 16))
                : (uint)((UInt16At(data, offset, false) << 16) | UInt16At(data, offset + 2, false));
        }
    }
}
