using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Xml;

namespace TrackpadForceClick
{
    internal sealed class PreviewPartBudget
    {
        private int remaining;
        internal bool LimitExceeded { get; private set; }

        internal PreviewPartBudget(int maximumBytes) { remaining = maximumBytes; }

        internal Stream Open(ZipArchiveEntry entry, int partLimit, CancellationToken token)
        {
            if (remaining <= 0 || entry.Length > Math.Min(partLimit, remaining)) throw SizeLimit();
            return OpenStream(entry.Open(), partLimit, token);
        }

        internal Stream OpenStream(Stream input, int partLimit, CancellationToken token)
        {
            return new PartStream(input, this, partLimit, token);
        }

        internal MemoryStream ReadBytes(ZipArchiveEntry entry, int partLimit, CancellationToken token)
        {
            using (Stream input = Open(entry, partLimit, token))
            {
                var output = new MemoryStream();
                try
                {
                    input.CopyTo(output, 16384);
                    output.Position = 0;
                    return output;
                }
                catch { output.Dispose(); throw; }
            }
        }

        private InvalidDataException SizeLimit()
        {
            LimitExceeded = true;
            return new InvalidDataException("文档部件解压后超出预览大小限制。");
        }

        private sealed class PartStream : Stream
        {
            private readonly Stream input;
            private readonly PreviewPartBudget budget;
            private readonly CancellationToken token;
            private int partRemaining;

            internal PartStream(Stream input, PreviewPartBudget budget, int partLimit, CancellationToken token)
            {
                this.input = input;
                this.budget = budget;
                partRemaining = partLimit;
                this.token = token;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                token.ThrowIfCancellationRequested();
                int allowed = Math.Min(partRemaining, budget.remaining);
                if (allowed == 0 && count > 0)
                {
                    if (input.ReadByte() != -1)
                    {
                        if (budget.remaining > 0) budget.remaining--;
                        throw budget.SizeLimit();
                    }
                    return 0;
                }
                int bytes = input.Read(buffer, offset, Math.Min(count, allowed));
                partRemaining -= bytes;
                budget.remaining -= bytes;
                return bytes;
            }

            public override bool CanRead { get { return input.CanRead; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
            protected override void Dispose(bool disposing)
            {
                if (disposing) input.Dispose();
                base.Dispose(disposing);
            }
        }
    }

    internal sealed class PreviewXmlBudget
    {
        private readonly PreviewPartBudget bytes;
        private int nodesRemaining;

        internal PreviewXmlBudget(int maximumBytes, int maximumNodes = 200000)
        {
            bytes = new PreviewPartBudget(maximumBytes);
            nodesRemaining = maximumNodes;
        }

        internal static XmlReader OpenReader(Stream input, int limit)
        {
            try
            {
                return XmlReader.Create(input, new XmlReaderSettings {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = limit,
                    CloseInput = true
                });
            }
            catch { input.Dispose(); throw; }
        }

        internal XmlDocument Read(ZipArchiveEntry entry, int limit, CancellationToken token, string preserveWhitespaceIn = null)
        {
            token.ThrowIfCancellationRequested();
            return ReadBounded(bytes.Open(entry, limit, token), limit, token, preserveWhitespaceIn);
        }

        internal XmlDocument ReadStream(Stream input, int limit, CancellationToken token)
        {
            return ReadBounded(bytes.OpenStream(input, limit, token), limit, token, null);
        }

        // A FixedPage can be large. Only inspect its opening tag, charging the same
        // package budgets as a full read without constructing the rest of the DOM.
        internal XmlElement ReadRoot(ZipArchiveEntry entry, int limit, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using (var reader = OpenReader(bytes.Open(entry, limit, token), limit))
            {
                while (reader.Read())
                {
                    Charge(reader, token);
                    if (reader.NodeType == XmlNodeType.Element)
                        return ReadStartTag(new XmlDocument { XmlResolver = null }, reader, token);
                }
                return null;
            }
        }

        private XmlDocument ReadBounded(Stream input, int limit, CancellationToken token, string preserveWhitespaceIn)
        {
            using (XmlReader reader = OpenReader(input, limit)) return ReadDocument(reader, token, preserveWhitespaceIn);
        }

        internal XmlElement ReadElement(XmlReader reader, CancellationToken token)
        {
            using (XmlReader fragment = reader.ReadSubtree()) return ReadDocument(fragment, token, "t").DocumentElement;
        }

        private void Charge(XmlReader reader, CancellationToken token)
        {
            if ((nodesRemaining & 127) == 0) token.ThrowIfCancellationRequested();
            if (--nodesRemaining < 0 || reader.Depth > 96 || reader.AttributeCount > 128)
                throw new InvalidDataException("文档部件的 XML 结构超出预览限制。");
        }

        private XmlElement ReadStartTag(XmlDocument document, XmlReader reader, CancellationToken token)
        {
            if (reader.AttributeCount > nodesRemaining)
                throw new InvalidDataException("文档部件的 XML 属性超出预览限制。");
            nodesRemaining -= reader.AttributeCount;
            XmlElement element = document.CreateElement(reader.Prefix, reader.LocalName, reader.NamespaceURI);
            while (reader.MoveToNextAttribute())
            {
                token.ThrowIfCancellationRequested();
                XmlAttribute attribute = document.CreateAttribute(reader.Prefix, reader.LocalName, reader.NamespaceURI);
                attribute.Value = reader.Value;
                element.Attributes.Append(attribute);
            }
            reader.MoveToElement();
            return element;
        }

        private XmlDocument ReadDocument(XmlReader reader, CancellationToken token, string preserveWhitespaceIn)
        {
            var document = new XmlDocument { XmlResolver = null };
            XmlNode parent = document;
            while (reader.Read())
            {
                Charge(reader, token);
                if (reader.NodeType == XmlNodeType.Element)
                {
                    XmlElement element = ReadStartTag(document, reader, token);
                    parent.AppendChild(element);
                    if (!reader.IsEmptyElement) parent = element;
                }
                else if (reader.NodeType == XmlNodeType.EndElement) parent = parent.ParentNode;
                else if (parent.NodeType == XmlNodeType.Element &&
                    (reader.NodeType == XmlNodeType.Text || reader.NodeType == XmlNodeType.CDATA ||
                     reader.NodeType == XmlNodeType.SignificantWhitespace ||
                     (reader.NodeType == XmlNodeType.Whitespace && parent.LocalName == preserveWhitespaceIn)))
                    parent.AppendChild(document.CreateTextNode(reader.Value));
            }
            token.ThrowIfCancellationRequested();
            return document;
        }
    }
}
