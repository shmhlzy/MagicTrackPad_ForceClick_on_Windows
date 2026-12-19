using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.IO.Packaging;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Xml;
using X = TrackpadForceClick.OfficePreviewXml;

namespace TrackpadForceClick
{
    // A font part lives only for the render. The document cannot supply an OS path or a package URI.
    internal sealed class OfficeEmbeddedFonts : IDisposable
    {
        private readonly ZipArchive archive;
        private readonly string owner;
        private readonly XmlDocument links;
        private readonly XmlElement presentation;
        private readonly CancellationToken token;
        private readonly PreviewPartBudget bytes = new PreviewPartBudget(12*1024*1024);
        private readonly Dictionary<string,GlyphTypeface> loaded = new Dictionary<string,GlyphTypeface>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<Uri,Package> packages = new Dictionary<Uri,Package>();
        private XmlElement table;
        private bool initialized;
        // Set only when a missing local face actually resolves to a font part in this document.
        internal bool NeedsDesktop { get; private set; }
        private int remaining = 4096, attempts = 8;

        internal OfficeEmbeddedFonts(ZipArchive zip, string part, XmlDocument relationships, XmlElement slides, CancellationToken cancel)
        {
            archive=zip; owner=part; links=relationships; presentation=slides; token=cancel;
        }

        private GlyphTypeface Resolve(string name, bool bold, bool italic)
        {
            if (string.IsNullOrEmpty(name)) return null;
            string style = bold ? (italic ? "BoldItalic" : "Bold") : (italic ? "Italic" : "Regular");
            string key = name+"|"+style;
            GlyphTypeface font;
            if (loaded.TryGetValue(key,out font)) return font;
            if (loaded.Count >= 64 || attempts <= 0 || packages.Count >= 4) return null;
            loaded[key]=null;
            token.ThrowIfCancellationRequested();
            try
            {
                bool word = presentation == null;
                string part = word ? LocalPreviewOffice.FindTarget(links,owner,null,"fontTable") ?? "word/fontTable.xml" : owner;
                if (!initialized)
                {
                    initialized = true;
                    if (word)
                    {
                        var doc = LocalPreviewOffice.ReadOptionalMetadata(archive,part,token);
                        table = doc == null ? null : doc.DocumentElement;
                    }
                    else table = X.Child(presentation,"embeddedFontLst");
                }
                if (table == null) return null;
                var record = X.Children(table,word ? "font" : "embeddedFont").Take(512).FirstOrDefault(e =>
                    name.Equals(word ? X.Attribute(e,"name") : X.Attribute(X.Child(e,"font"),"typeface"),
                        StringComparison.OrdinalIgnoreCase));
                if (record == null) return null;
                var embed = X.Child(record,word ? "embed"+style : char.ToLowerInvariant(style[0])+style.Substring(1))
                    ?? X.Child(record,word ? "embedRegular" : "regular");
                if (embed == null) return null;
                string id = LocalPreviewOffice.GetRelationshipId(embed);
                if (string.IsNullOrEmpty(id)) return null;
                attempts--;
                var rels = word ? LocalPreviewOffice.ReadOptionalMetadata(archive,LocalPreviewOffice.RelationshipsPath(part),token) : links;
                string target = LocalPreviewOffice.FindTarget(rels,part,id,"font");
                var entry = LocalPreviewOffice.Part(archive,target);
                if (entry == null || entry.Length < 64) return null;
                if (StandalonePreview.Elevated)
                {
                    NeedsDesktop = true;
                    return null;
                }
                byte[] data;
                using (var stream = bytes.ReadBytes(entry,8*1024*1024,token)) data=stream.ToArray();
                if (!Prepare(data,X.Attribute(embed,"fontKey"),!word,out data)) return null;
                font = OpenFace(data);
                // Reject an unrelated face passed off as another family.
                if (!font.FamilyNames.Values.Any(f => string.Equals(f,name,StringComparison.OrdinalIgnoreCase) ||
                    (f.Length>7 && f[6]=='+' && string.Equals(f.Substring(7),name,StringComparison.OrdinalIgnoreCase)))) return null;
                loaded[key]=font;
                return font;
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException || ex is OutOfMemoryException) throw;
                return null;
            }
        }

        internal static bool Prepare(byte[] input, string fontKey, bool allowWrapper, out byte[] data)
        {
            data=input;
            if (data.Length < 64) return false;
            if (!string.IsNullOrEmpty(fontKey))
            {
                Guid guid;
                if (!Guid.TryParse(fontKey,out guid)) return false;
                string key = guid.ToString("N");
                for (int i=0; i<32; i++)
                    data[i] ^= byte.Parse(key.Substring((15-i%16)*2,2),NumberStyles.HexNumber,CultureInfo.InvariantCulture);
            }
            // Uncompressed EOT stores the original SFNT at the end of the part.
            if (allowWrapper && data.Length>=82 && BitConverter.ToUInt32(data,0)==data.Length && BitConverter.ToUInt16(data,34)==0x504c)
            {
                int size=BitConverter.ToInt32(data,4);
                if (size<64 || size>data.Length-82 || (BitConverter.ToUInt32(data,12) & 0x10000004)!=0) return false;
                data=new byte[size]; Buffer.BlockCopy(input,input.Length-size,data,0,size);
            }
            uint magic=Big(data,0);
            if (magic != 0x00010000 && magic != 0x4f54544f && magic != 0x74727565) return false;
            int count=data[4]*256 + data[5];
            if (count==0 || count>256 || data.Length<12+16*count) return false;
            bool cmap=false, head=false;
            for (int i=12; i<12+16*count; i+=16)
            {
                uint offset=Big(data,i+8), length=Big(data,i+12);
                if (offset<12+16*count || (long)offset+length>data.Length) return false;
                if (Big(data,i)==0x636d6170) cmap=true;
                if (Big(data,i)==0x68656164) head=true;
            }
            return head && cmap;
        }

        private static uint Big(byte[] b,int at)
        {
            return (uint)((b[at]<<24)|(b[at+1]<<16)|(b[at+2]<<8)|b[at+3]);
        }

        private GlyphTypeface OpenFace(byte[] data)
        {
            var uri = new Uri("file:///TrackpadForceClick-"+Guid.NewGuid().ToString("N")+".xps");
            var path = new Uri("/preview.ttf",UriKind.Relative);
            var package = Package.Open(new MemoryStream(),FileMode.Create,FileAccess.ReadWrite);
            try
            {
                var part = package.CreatePart(path,"application/vnd.ms-opentype");
                using (var output = part.GetStream()) output.Write(data,0,data.Length);
                package.Flush();
                PackageStore.AddPackage(uri,package);
                packages.Add(uri,package);
                return new GlyphTypeface(PackUriHelper.Create(uri,path));
            }
            finally { if (!packages.ContainsKey(uri)) package.Close(); }
        }

        // Render short, unshaped text as vector outlines. Complex scripts stay on WPF's shaping path.
        internal DrawingImage Draw(string name, string text, double size, bool bold, bool italic, Brush brush, out double baseline)
        {
            baseline=0;
            if (text.Length==0 || text.Length>512 || text.Length>remaining) return null;
            var font=Resolve(name,bold,italic);
            if (font==null) return null;
            remaining-=text.Length;
            try
            {
                double height = font.Height*size;
                baseline=font.Baseline*size;
                if (!(height>0 && height<=4*size && baseline>0 && baseline<=height)) return null;
                var group=new DrawingGroup();
                double x=0;
                using (var dc=group.Open())
                {
                    foreach(char c in text)
                    {
                        token.ThrowIfCancellationRequested();
                        if (char.IsControl(c) || char.IsSurrogate(c) || (c>=0x300 && c<=0x36f) ||
                            (c>=0x590 && c<=0x0fff)) return null;
                        ushort code;
                        if (!font.CharacterToGlyphMap.TryGetValue(c,out code) || code==0) return null;
                        double advance=font.AdvanceWidths[code]*size;
                        if (!(advance>=0 && advance<8*size) || x+advance > 16384) return null;
                        dc.PushTransform(new TranslateTransform(x,baseline));
                        dc.DrawGeometry(brush,null,font.GetGlyphOutline(code,size,size));
                        dc.Pop(); x+=advance;
                    }
                    if (x<=0) return null;
                    dc.DrawRectangle(Brushes.Transparent,null,new Rect(0,0,x,height));
                }
                group.Freeze();
                var image = new DrawingImage(group); image.Freeze();
                return image;
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException || ex is OutOfMemoryException) throw;
                return null;
            }
        }

        public void Dispose()
        {
            foreach (var pair in packages)
            {
                PackageStore.RemovePackage(pair.Key);
                pair.Value.Close();
            }
            packages.Clear();
            loaded.Clear();
        }
    }
}
