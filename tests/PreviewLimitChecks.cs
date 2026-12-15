using System;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;

namespace TrackpadForceClick
{
    internal static class PreviewLimitChecks
    {
        internal static int Run()
        {
            int count = 0;
            var bytes = new PreviewPartBudget(7);
            using (Stream part = bytes.OpenStream(new MemoryStream(new byte[5]), 3, CancellationToken.None))
            {
                Check(part.Read(new byte[8], 0, 8) == 3, "Reading an individual part stops at its byte limit.", ref count);
                Check(Rejected(() => part.ReadByte()), "The reader detects more data beyond the part limit.", ref count);
            }
            using (Stream part = bytes.OpenStream(new MemoryStream(new byte[3]), 4, CancellationToken.None))
            {
                Check(part.Read(new byte[4], 0, 4) == 3 && part.ReadByte() == -1,
                    "Reading exactly the remaining package budget still reaches EOF correctly.", ref count);
            }
            using (Stream part = bytes.OpenStream(new MemoryStream(new byte[1]), 4, CancellationToken.None))
                Check(Rejected(() => part.ReadByte()), "The next part cannot exceed the shared budget.", ref count);

            using (var memory = new MemoryStream())
            {
                using (var writer = new ZipArchive(memory, ZipArchiveMode.Create, true))
                {
                    WritePart(writer, "normal.xml", "<a:root xmlns:a='urn:preview'><a:t xml:space='preserve'> text </a:t></a:root>");
                    var nested = new StringBuilder();
                    for (int i = 0; i < 100; i++) nested.Append("<r>");
                    for (int i = 0; i < 100; i++) nested.Append("</r>");
                    WritePart(writer, "nested.xml", nested.ToString());
                }
                memory.Position = 0;
                using (var archive = new ZipArchive(memory, ZipArchiveMode.Read))
                {
                    var xml = new PreviewXmlBudget(4096);
                    var document = xml.Read(archive.GetEntry("normal.xml"), 2048, CancellationToken.None);
                    Check(document.DocumentElement.NamespaceURI == "urn:preview" && document.DocumentElement.InnerText == " text ",
                        "Bounded XML keeps namespace and significant text.", ref count);
                    Check(Rejected(() => xml.Read(archive.GetEntry("nested.xml"), 2048, CancellationToken.None)),
                        "XML depth is checked before further nodes are built.", ref count);
                    Check(Rejected(() => new PreviewXmlBudget(4096, 2).Read(archive.GetEntry("normal.xml"), 2048, CancellationToken.None)),
                        "The XML reader stops at its node budget.", ref count);
                    Check(Rejected(() => new PreviewXmlBudget(4096).ReadStream(archive.GetEntry("nested.xml").Open(),
                        2048, CancellationToken.None)), "XML read from a stream uses the same depth limit.", ref count);
                }
            }

            const string xmlText = "<descriptor xmlns='urn:preview-test'><method>password</method></descriptor>";
            var xmlStream = new MemoryStream(Encoding.UTF8.GetBytes(xmlText));
            var parsedStream = new PreviewXmlBudget(2048).ReadStream(xmlStream, 2048, CancellationToken.None);
            Check(parsedStream.DocumentElement.NamespaceURI == "urn:preview-test" &&
                parsedStream.DocumentElement.InnerText == "password" && !xmlStream.CanRead,
                "XML from a stream preserves namespaced data and releases the input.", ref count);

            Check(PeekImagePreviewer.WithinDecodeBudget(new Size(16000, 16000)) &&
                !PeekImagePreviewer.WithinDecodeBudget(new Size(16000, 16001)),
                "The image dimension limit uses pixel area before decoding.", ref count);
            Check(PeekImagePreviewer.WithinDecodeBudget(new Size(16320, 12240)) &&
                PeekImagePreviewer.WithinDecodeBudget(new Size(14204, 10652)) &&
                !PeekImagePreviewer.WithinDecodeBudget(new Size(int.MaxValue, int.MaxValue)),
                "Allow 200 MP phones and 151 MP cameras without integer overflow.", ref count);
            Check(PeekImagePreviewer.LimitIssue(100000000, new Size(16000,16000)) == LocalPreviewIssue.None &&
                PeekImagePreviewer.LimitIssue(100000001, new Size(1,1)) == LocalPreviewIssue.ImageFileTooLarge &&
                PeekImagePreviewer.LimitIssue(42, new Size(16001,16000)) == LocalPreviewIssue.ImageTooManyPixels,
                "Both limits are inclusive; either excess explains the refusal.", ref count);
            Check(PreviewFileAvailability.IsShareRoot(@"\\host\share\") &&
                PreviewFileAvailability.IsShareRoot(@"\\?\UNC\host\share"), "Both UNC forms identify a share root.", ref count);
            Check(!PreviewFileAvailability.IsShareRoot(@"\\host\share\folder") &&
                !PreviewFileAvailability.IsShareRoot(@"\\.\pipe\"), "UNC descendants and device namespaces are not share roots.", ref count);
            return count;
        }

        private static void WritePart(ZipArchive zip, string name, string text)
        {
            using (var writer = new StreamWriter(zip.CreateEntry(name).Open())) writer.Write(text);
        }

        private static bool Rejected(Action read)
        {
            try { read(); return false; }
            catch (InvalidDataException) { return true; }
        }

        private static void Check(bool supported, string message, ref int count)
        {
            if (!supported) throw new InvalidOperationException(message);
            count++;
        }
    }
}
