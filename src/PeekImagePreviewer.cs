// Image loading and preview fitting adapted from Microsoft PowerToys Peek.
// Copyright (c) Microsoft Corporation. Licensed under the MIT License.
// See THIRD-PARTY-NOTICES.txt for the license and upstream sources.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TrackpadForceClick
{
    internal struct ImageDecodeResult
    {
        internal readonly BitmapSource Image;
        internal readonly LocalPreviewIssue Issue;
        internal readonly Size SourceSize;
        internal readonly bool EmbeddedOnly;

        internal ImageDecodeResult(BitmapSource image, LocalPreviewIssue issue = LocalPreviewIssue.None,
            Size sourceSize = default(Size), bool embeddedOnly = false)
        {
            Image = image;
            Issue = issue;
            SourceSize = sourceSize;
            EmbeddedOnly = embeddedOnly;
        }
    }

    internal static class PeekImagePreviewer
    {
        internal const long MaxFileBytes = 100000000L, MaxPixels = 256000000L;
        private const long LargePixels = 128000000L, EmbeddedPixels = 80000000L;
        // A stalled network stream must not prevent a local photo from opening.
        private static readonly SemaphoreSlim LargeDecoder = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim LargeNetworkDecoder = new SemaphoreSlim(1, 1);
        private static readonly Guid WicRawContainer = new Guid("fe99ce60-f19c-433c-a3ae-00acefa9ca21");

        // Raster formats from Peek's image previewer that WPF can open with its built-in decoders.
        private static readonly HashSet<string> EmbeddedThumbnailExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jfif", ".jfi", ".jif", ".jpeg", ".jpe", ".tif", ".tiff"
        };

        private static readonly HashSet<string> OtherExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".bmp", ".gif", ".png"
        };

        // Actual decoding depends on the WIC codecs installed by Windows or
        // the user. The same-window file details are available on decode failure.
        private static readonly HashSet<string> OptionalWicExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".avif", ".dds", ".hdp", ".heic", ".heif", ".hif", ".ico", ".jxr", ".wdp", ".webp"
        };

        private static readonly HashSet<string> RawExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".arw", ".cr2", ".cr3", ".crw", ".dng", ".erf", ".iiq", ".mrw", ".nef", ".nrw",
            ".orf", ".ori", ".pef", ".raf", ".raw", ".rw2", ".rwl", ".sr2", ".srf", ".srw", ".x3f"
        };

        internal static bool IsRaw(string path)
        {
            return !string.IsNullOrEmpty(path) && RawExtensions.Contains(Path.GetExtension(path));
        }

        internal static bool Supports(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string extension = Path.GetExtension(path);
            return EmbeddedThumbnailExtensions.Contains(extension) || OtherExtensions.Contains(extension) ||
                OptionalWicExtensions.Contains(extension) || RawExtensions.Contains(extension);
        }

        internal static string ReadFileInformation(string path)
        {
            Size original = Size.Empty;
            long fileBytes = -1;
            if (!string.IsNullOrEmpty(path))
            {
                try
                {
                    using (var stream = PreviewNetwork.OpenRead(path, FileShare.ReadWrite | FileShare.Delete))
                    {
                        fileBytes = stream.Length;
                        bool raw = IsRaw(path);
                        if (raw) original = PeekRawPreview.ReadOriginalSize(stream);
                        else if (fileBytes <= MaxFileBytes && string.Equals(Path.GetExtension(path), ".ico", StringComparison.OrdinalIgnoreCase))
                            original = ReadIconSize(stream);
                        if (original.IsEmpty && fileBytes <= MaxFileBytes)
                        {
                            stream.Position = 0;
                            original = ReadWicSize(stream, raw);
                        }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (NotSupportedException) { }
                catch (FormatException) { }
                catch (ArgumentException) { }
                catch (COMException) { }
                catch (InvalidOperationException) { }
            }

            string dimensions = original.IsEmpty ? "原图尺寸未知" :
                string.Format("{0} × {1} 像素", original.Width, original.Height);
            return dimensions + "  ·  " + FormatImageBytes(fileBytes);
        }

        internal static string FormatImageBytes(long bytes)
        {
            if (bytes < 0) return "文件大小未知";
            // Image limits use decimal MB. Keep the exact byte count at the boundary.
            if (bytes < 1000000) return LocalPreviewContent.FormatSize(bytes);
            return string.Format("{0:0.##} MB ({1:N0} 字节)", bytes / 1000000d, bytes);
        }

        private static Size ReadWicSize(Stream stream, bool raw)
        {
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
            if (decoder.Frames.Count == 0) return Size.Empty;
            // The Microsoft DNG decoder exposes the rendered preview. A
            // standard raster codec opening a RAW extension does likewise.
            if (raw && (decoder.CodecInfo == null || decoder.CodecInfo.ContainerFormat != WicRawContainer))
                return Size.Empty;

            var frame = decoder.Frames[0];
            if (raw)
            {
                var metadata = frame.Metadata as BitmapMetadata;
                if (metadata != null)
                {
                    object subfile = metadata.GetQuery("/ifd/{ushort=254}");
                    if ((subfile is uint && ((uint)subfile & 1) != 0) ||
                        (subfile is ushort && ((ushort)subfile & 1) != 0)) return Size.Empty;
                }
            }
            int width = frame.PixelWidth, height = frame.PixelHeight;
            if (width < 1 || height < 1) return Size.Empty;
            return GetOrientation(frame) >= 5 ? new Size(height, width) : new Size(width, height);
        }

        private static Size ReadIconSize(Stream stream)
        {
            const int entrySize = 16;
            const int headerSize = 6;
            if (stream.Length < headerSize) return Size.Empty;
            // ICO directory dimensions are available even when WIC needs the
            // separate native icon decoder used by the preview.
            using (var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, true))
            {
                if (reader.ReadUInt16() != 0 || reader.ReadUInt16() != 1) return Size.Empty;
                int count = reader.ReadUInt16();
                if (count == 0 || count > 256 || stream.Length < headerSize + count * entrySize) return Size.Empty;
                Size largest = Size.Empty;
                for (int i = 0; i < count; i++)
                {
                    int width = reader.ReadByte(), height = reader.ReadByte();
                    if (width == 0) width = 256;
                    if (height == 0) height = 256;
                    stream.Position += 6;
                    uint length = reader.ReadUInt32(), offset = reader.ReadUInt32();
                    if (length > 0 && offset >= headerSize + count * entrySize && offset <= stream.Length - length &&
                        width * height > largest.Width * largest.Height) largest = new Size(width, height);
                }
                return largest;
            }
        }

        internal static BitmapSource DecodeThumbnail(string path, int pixelSize)
        {
            if (string.IsNullOrEmpty(path) || pixelSize < 1) return null;
            var limit = new Size(pixelSize, pixelSize);
            bool raw = IsRaw(path);
            string extension = Path.GetExtension(path);
            if (!raw && !EmbeddedThumbnailExtensions.Contains(extension) && !OptionalWicExtensions.Contains(extension)) return null;
            if (raw)
            {
                var jpeg = DecodeRawJpeg(path, limit);
                if (jpeg != null) return jpeg;
            }
            return DecodeWic(path, limit, true, raw, CancellationToken.None).Image;
        }

        internal static BitmapSource Decode(string path, Size maxPixels)
        {
            return DecodePreview(path, maxPixels, CancellationToken.None).Image;
        }

        internal static ImageDecodeResult DecodePreview(string path, Size maxPixels, CancellationToken token)
        {
            if (!Supports(path) || maxPixels.Width < 1 || maxPixels.Height < 1) return default(ImageDecodeResult);
            token.ThrowIfCancellationRequested();
            bool raw = IsRaw(path);
            var result = DecodeWic(path, maxPixels, false, raw, token);
            if (result.Image != null) return result;
            token.ThrowIfCancellationRequested();
            if (raw)
            {
                // The bounded JPEG reader follows container offsets only. Never ask WIC
                // to develop an over-limit RAW just to obtain a smaller preview.
                var jpeg = DecodeRawJpeg(path, maxPixels);
                if (jpeg != null) return new ImageDecodeResult(jpeg, embeddedOnly: true);
            }
            if (result.Issue == LocalPreviewIssue.None && string.Equals(Path.GetExtension(path), ".ico", StringComparison.OrdinalIgnoreCase))
                return new ImageDecodeResult(DecodeIcon(path, maxPixels));
            return result;
        }

        private static BitmapSource DecodeIcon(string path, Size limit)
        {
            try
            {
                using (var stream = PreviewNetwork.OpenRead(path, FileShare.Read | FileShare.Delete))
                {
                    if (stream.Length > 8 * 1024 * 1024) return null;
                    using (var icon = new Icon(stream, Math.Min(256, limit.Width), Math.Min(256, limit.Height)))
                    {
                        var image = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, System.Windows.Int32Rect.Empty,
                            BitmapSizeOptions.FromEmptyOptions());
                        return CacheAtSize(image, new Size(image.PixelWidth, image.PixelHeight), limit);
                    }
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (ExternalException) { return null; }
        }

        private static BitmapSource DecodeRawJpeg(string path, Size maxPixels)
        {
            try
            {
                int outer;
                using (var stream = PeekRawPreview.OpenJpeg(path, out outer))
                {
                    if (stream == null) return null;
                    var decoder = new JpegBitmapDecoder(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
                    if (decoder.Frames.Count == 0) return null;
                    var frame = decoder.Frames[0];
                    var size = new Size(frame.PixelWidth, frame.PixelHeight);
                    if ((long)size.Width * size.Height > EmbeddedPixels) return null;
                    int orientation = GetOrientation(frame, outer >= 1 && outer <= 8 ? outer : 1);
                    if (orientation >= 5) maxPixels = new Size(maxPixels.Height, maxPixels.Width);
                    return DecodeAtSize(stream, size, maxPixels, orientation);
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (FormatException) { return null; }
            catch (ArgumentException) { return null; }
            catch (COMException) { return null; }
        }

        internal static bool WithinDecodeBudget(Size size)
        {
            return size.Width > 0 && size.Height > 0 && (long)size.Width * size.Height <= MaxPixels;
        }

        internal static LocalPreviewIssue LimitIssue(long bytes, Size size)
        {
            if (bytes > MaxFileBytes) return LocalPreviewIssue.ImageFileTooLarge;
            return (long)size.Width * size.Height > MaxPixels ? LocalPreviewIssue.ImageTooManyPixels : LocalPreviewIssue.None;
        }

        private static ImageDecodeResult DecodeWic(string path, Size maxPixels, bool thumbnail, bool raw, CancellationToken token)
        {
            try
            {
                using (var stream = PreviewNetwork.OpenRead(path, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length > MaxFileBytes) return new ImageDecodeResult(null, LocalPreviewIssue.ImageFileTooLarge);
                    if (raw)
                    {
                        var original = PeekRawPreview.ReadOriginalSize(stream);
                        if (LimitIssue(stream.Length, original) == LocalPreviewIssue.ImageTooManyPixels)
                            return new ImageDecodeResult(null, LocalPreviewIssue.ImageTooManyPixels, original);
                        stream.Position = 0;
                    }
                    var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
                    if (decoder.Frames.Count == 0) return default(ImageDecodeResult);
                    var frame = decoder.Frames[0];
                    var rawSize = new Size(frame.PixelWidth, frame.PixelHeight);
                    var issue = LimitIssue(stream.Length, rawSize);
                    if (issue != LocalPreviewIssue.None) return new ImageDecodeResult(null, issue, rawSize);
                    if (!WithinDecodeBudget(rawSize)) return default(ImageDecodeResult);
                    int orientation = GetOrientation(frame);
                    if (thumbnail)
                    {
                        // Only use unrotated embedded thumbnails. Never run the full decode twice.
                        return new ImageDecodeResult(orientation == 1 ? ReadEmbeddedThumbnail(frame, rawSize, maxPixels) : null);
                    }
                    if (orientation >= 5) maxPixels = new Size(maxPixels.Height, maxPixels.Width);
                    bool large = (long)rawSize.Width * rawSize.Height > LargePixels;
                    var slot = PreviewNetwork.IsReading ? LargeNetworkDecoder : LargeDecoder;
                    if (large) slot.Wait(token);
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (large && stream.Length > MaxFileBytes) return new ImageDecodeResult(null, LocalPreviewIssue.ImageFileTooLarge);
                        return new ImageDecodeResult(DecodeAtSize(stream, rawSize, maxPixels, orientation));
                    }
                    finally { if (large) slot.Release(); }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (NotSupportedException) { }
            catch (FormatException) { }
            catch (ArgumentException) { }
            catch (COMException) { }
            return default(ImageDecodeResult);
        }

        private static BitmapSource DecodeAtSize(Stream stream, Size rawSize, Size limit, int orientation)
        {
            Size size = Fit(rawSize, new Size(1, 1), limit);
            stream.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            if (size != rawSize)
            {
                bitmap.DecodePixelWidth = size.Width;
                bitmap.DecodePixelHeight = size.Height;
            }
            bitmap.EndInit();
            BitmapSource preview = ApplyOrientation(bitmap, orientation);
            preview.Freeze();
            return preview;
        }

        private static BitmapSource ReadEmbeddedThumbnail(BitmapFrame frame, Size fullSize, Size limit)
        {
            BitmapSource source = frame.Thumbnail;
            if (source == null) return null;
            var rawSize = new Size(source.PixelWidth, source.PixelHeight);
            if (!WithinDecodeBudget(rawSize) || (long)rawSize.Width * rawSize.Height > LargePixels) return null;
            double relativeAspect = (double)rawSize.Width * fullSize.Height / ((double)rawSize.Height * fullSize.Width);
            if (relativeAspect < 0.95 || relativeAspect > 1.05) return null;
            return CacheAtSize(source, rawSize, limit);
        }

        internal static BitmapSource MakeMotionPreview(BitmapSource image)
        {
            var size = new Size(image.PixelWidth, image.PixelHeight);
            const int limit = 256;
            return size.Width > limit || size.Height > limit
                ? CacheAtSize(image, size, new Size(limit, limit)) : image;
        }

        internal static Size DisplayLimit(Size workArea)
        {
            return new Size(Math.Max(1, workArea.Width * 82 / 100), Math.Max(1, workArea.Height * 82 / 100));
        }

        private static BitmapSource CacheAtSize(BitmapSource source, Size rawSize, Size limit)
        {
            Size fitted = Fit(rawSize, new Size(1, 1), limit);
            if (fitted != rawSize) source = new TransformedBitmap(source, new ScaleTransform(
                (double)fitted.Width / rawSize.Width, (double)fitted.Height / rawSize.Height));
            var cached = new CachedBitmap(source, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            cached.Freeze();
            return cached;
        }

        // Port of Peek.UI.Extensions.SizeExtensions.Fit with physical pixel sizes.
        // The maximum preserves the image's aspect ratio. Minimums apply to the containing panel.
        internal static Size Fit(Size image, Size min, Size max)
        {
            if (image.Width < 1 || image.Height < 1 || max.Width < 1 || max.Height < 1) return Size.Empty;

            double ratioWidth = (double)image.Width / max.Width;
            double ratioHeight = (double)image.Height / max.Height;
            double ratio = Math.Max(1, Math.Max(ratioWidth, ratioHeight));
            int fittedWidth = Math.Max(Math.Max(1, min.Width), (int)Math.Round(image.Width / ratio));
            int fittedHeight = Math.Max(Math.Max(1, min.Height), (int)Math.Round(image.Height / ratio));
            return new Size(Math.Min(fittedWidth, max.Width), Math.Min(fittedHeight, max.Height));
        }

        private static int GetOrientation(BitmapFrame frame, int fallback = 1)
        {
            try
            {
                var metadata = frame.Metadata as BitmapMetadata;
                if (metadata == null) return fallback;
                object value = metadata.GetQuery("/app1/ifd/{ushort=274}") ?? metadata.GetQuery("/ifd/{ushort=274}");
                if (value is ushort)
                {
                    ushort orientation = (ushort)value;
                    if (orientation >= 1 && orientation <= 8) return orientation;
                }
            }
            catch (NotSupportedException) { }
            catch (ArgumentException) { }
            catch (COMException) { }
            return fallback;
        }

        private static BitmapSource ApplyOrientation(BitmapSource source, int orientation)
        {
            Matrix matrix;
            switch (orientation)
            {
                case 2: matrix = new Matrix(-1, 0, 0, 1, 0, 0); break;
                case 3: matrix = new Matrix(-1, 0, 0, -1, 0, 0); break;
                case 4: matrix = new Matrix(1, 0, 0, -1, 0, 0); break;
                case 5: matrix = new Matrix(0, 1, 1, 0, 0, 0); break;
                case 6: matrix = new Matrix(0, 1, -1, 0, 0, 0); break;
                case 7: matrix = new Matrix(0, -1, -1, 0, 0, 0); break;
                case 8: matrix = new Matrix(0, -1, 1, 0, 0, 0); break;
                default: return source;
            }

            return new TransformedBitmap(source, new MatrixTransform(matrix));
        }
    }
}
