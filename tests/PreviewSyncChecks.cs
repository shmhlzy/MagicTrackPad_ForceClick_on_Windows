using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;


namespace TrackpadForceClick
{
    internal static class PreviewSyncChecks
    {
        private static int checks;
        private static void Check(bool value, string detail)
        {
            if(!value)throw new InvalidDataException("Review check failed: "+detail);
            checks++;
        }

        internal static int Run()
        {
            checks=0;
            Check(PreviewJob.ReadStart(new MemoryStream(new byte[]{1})), "binary start");
            Check(PreviewJob.ReadStart(new MemoryStream(new byte[]{0xef,0xbb,0xbf,1})), "UTF-8 console start");
            Check(!PreviewJob.ReadStart(new MemoryStream(new byte[]{0xef,0xbb,1})), "truncated preamble");
            Check(!PreviewJob.ReadStart(new MemoryStream(new byte[]{0xef,0xbb,0xbf,0})), "missing start signal");
            Check(PowerPointDrawing.DecodeSize(1,96000000,32,16384)==new Size(1,2048),"portrait limit");
            Check(PowerPointDrawing.DecodeSize(96000000,1,32,16384)==new Size(2048,1),"landscape limit");
            Check(PowerPointDrawing.DecodeSize(96000001,1,32,16384).IsEmpty,"input ceiling");
            Check(PowerPointDrawing.DecodeSize(100,100,64,79999).IsEmpty,"high bit depth");
            Check(PowerPointDrawing.DecodeSize(2048,2048,32,16777216)==new Size(2048,2048),"exact fit");
            int pictures=0;
            for(long left=PowerPointDrawing.ImageCacheBytes; !PowerPointDrawing.DecodeSize(2048,2048,32,left).IsEmpty; left-=16777216)
                pictures++;
            Check(pictures==4,"bounded image cache");
            using(var input=new MemoryStream())
            using(var slim=new Bitmap(1,8192))
            {
                slim.Save(input,ImageFormat.Png);
                input.Position=0;
                long budget=8192;
                var image=PowerPointDrawing.DecodeBitmap(input,ref budget);
                Check(image!=null && image.PixelWidth==1 && image.PixelHeight==2048 && budget==0,"real narrow PNG");
                input.Position=0;
                Check(PowerPointDrawing.DecodeBitmap(input,ref budget)==null,"exhausted bitmap budget");
            }
            using(var unknown=new MemoryStream(new byte[48]))
            {
                unknown.Position=5;
                Check(!PreviewRaster.Embedded(unknown) && unknown.Position==5,"unsupported image data");
            }
            using (var wic = new MemoryStream())
            {
                // JPEG XR is supported by WIC but was absent from the raster format list.
                var encoder = new WmpBitmapEncoder();
                var source = BitmapSource.Create(32,24,96,96,System.Windows.Media.PixelFormats.Bgr24,null,new byte[32*24*3],32*3);
                encoder.Frames.Add(BitmapFrame.Create(source));
                encoder.Save(wic);
                wic.Position=0;
                long budget=65536;
                var result=PowerPointDrawing.DecodeBitmap(wic,ref budget);
                Check(result!=null && result.PixelWidth==32 && result.PixelHeight==24, "embedded JPEG XR");
            }
            using (var vector = new MemoryStream(Drawing()))
                Check(!PreviewRaster.Embedded(vector), "EMF is not decoded as a bitmap");
            var scan=new LegacyExcelPreview.RecordBudget();
            Check(scan.Take(32*1024*1024) && scan.Take(32*1024*1024) && !scan.Take(1),"one budget across sheets");
            Check(SelectionWakeRetry.Remaining(2499)==1 && SelectionWakeRetry.Remaining(2500)==0 &&
                SelectionWakeRetry.Remaining(long.MaxValue)==0, "shared search budget");
            foreach(string path in new[]{@"\\.\UNC\example\share", @"\\?\GLOBALROOT\Device\Mup\host\share",
                "//example/share", "//?/UNC/host/share", @"\\?\GLOBALROOT\Device\LanmanRedirector\host\share"})
                Check(PreviewNetwork.IsRemote(path),"remote path "+path);
            Check(!PreviewNetwork.IsRemote(@"\\.\pipe\example"),"device pipe");
            Check(PreviewNetwork.IsRemote("Z:/dir")==PreviewNetwork.IsRemote(@"Z:\dir"),"slash normalization");
            Check(PreviewWindowLayout.FitThumbnail(Size.Empty,Size.Empty)==new Size(1,1),"empty thumbnail");
            var size=PreviewWindowLayout.ImageSize(Size.Empty,Size.Empty,0,double.NaN,false);
            Check(size.Width>0 && size.Height>0,"bad DIP measurements");
            Check(PeekImageWindow.FrameStep(300)<30 && PeekImageWindow.FrameStep(0)==0,"stalled frame guard");
            foreach(var hz in new[]{15,24,30,48,60,120,144})
                Check(Math.Abs(hz*PeekImageWindow.FrameStep(1000d/hz)-1000)<.001,"frame rate "+hz);
            var a=new System.Windows.Rect(1,2,16,16);
            var b=new System.Windows.Rect(50,90,480,640);
            var mid=PeekImageWindow.Interpolate(a,b,.5);
            Check(mid.Left==25.5 && PeekImageWindow.Interpolate(mid,a,0)==mid &&
                PeekImageWindow.Interpolate(a,b,1)==b,"fractional bounds and reversal");
            CheckPickerCancellation();
            var meta=new byte[24];
            meta[0]=1;meta[2]=9;meta[6]=12;meta[18]=3;
            Check(LocalPreviewCad.CanReadMetafile(meta),"standard WMF");
            meta[22]=0x26;meta[23]=6;
            Check(!LocalPreviewCad.CanReadMetafile(meta),"escape record");
            meta[22]=meta[23]=0;
            var placeable=new byte[46];Array.Copy(meta,0,placeable,22,24);
            Array.Copy(BitConverter.GetBytes(0x9ac6cdd7u),placeable,4);
            Check(!LocalPreviewCad.CanReadMetafile(placeable),"bad placeable checksum");
            Array.Copy(BitConverter.GetBytes((ushort)(0x9ac6^0xcdd7)),0,placeable,20,2);
            Check(LocalPreviewCad.CanReadMetafile(placeable),"placeable checksum");
            Console.WriteLine("Review regressions: {0} checks passed.",checks);
            return checks;
        }

        private static void CheckPickerCancellation()
        {
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var target = new PreviewTarget { CommonPicker = true };
            var preparation = new PreviewPreparation(target, false,
                delegate(PreviewTarget row, System.Windows.Automation.AutomationElement cached, out SelectionIssue issue)
                {
                    CommonPickerSelection.ReadNetworkItem(token => {
                        started.TrySetResult(true);
                        var canceled = token.WaitHandle.WaitOne(2500);
                        stopped.TrySetResult(canceled);
                        token.ThrowIfCancellationRequested();
                        return Tuple.Create((ShellPreviewItem)null, SelectionIssue.Missing);
                    }, out issue);
                    return null;
                }, row => true);
            preparation.Resolve(target, result => stopped.TrySetResult(false));
            try { Check(started.Task.Wait(2000), "network query on picker STA started"); }
            finally { preparation.Cancel(); }
            Check(stopped.Task.Wait(900) && stopped.Task.Result, "cancel picker before network lookup timeout");
        }

        internal static byte[] Drawing(EmfType type = EmfType.EmfPlusDual)
        {
            using(var stream=new MemoryStream())
            using(var desktop=new Bitmap(32,32))
            using(var context=Graphics.FromImage(desktop))
            {
                var hdc=context.GetHdc();
                try
                {
                    using(var meta=new Metafile(stream,hdc,new Rectangle(0,0,80,48),MetafileFrameUnit.Pixel,type))
                    using(var g=Graphics.FromImage(meta))
                    {
                        g.Clear(Color.White);
                        g.FillRectangle(Brushes.Blue,4,4,50,30);
                    }
                }
                finally { context.ReleaseHdc(hdc); }
                return stream.ToArray();
            }
        }

        private static bool BluePixel(byte[] pixels)
        {
            return Enumerable.Range(0, pixels.Length / 4).Any(i => pixels[4*i] > 190 && pixels[4*i+2] < 50);
        }

        internal static void Metafile()
        {
            StandalonePreview.RememberImage();
            var bytes = Drawing();
            bool extended;
            Check(VisioTemplatePreview.ValidateEmf(bytes,out extended) && extended,"genuine extended EMF");
            var clock=Stopwatch.StartNew();
            var preview=VisioTemplatePreview.ReadEmf(bytes,new Size(160,96),CancellationToken.None);
            // An elevated Windows runner may have no ordinary Explorer desktop.
            // Verify the refusal and ordinary EMF rendering independently. Ordinary
            // builds must always get the EMF+ pixels from the separate worker.
            Console.WriteLine("Elevated: {0}, EMF+ worker: {1}", StandalonePreview.Elevated,
                preview != null ? "rendered" : MetafilePreviewWorker.LastIssue);
            if (StandalonePreview.Elevated && preview == null)
            {
                string issue = MetafilePreviewWorker.LastIssue ?? "";
                Check(clock.ElapsedMilliseconds < 8000 &&
                    (issue.StartsWith("TimeoutException ") || issue.StartsWith("COMException ")),
                    "bounded desktop handoff failure: " + issue);
                int previous = Environment.ExitCode;
                try
                {
                    Check(MetafilePreviewWorker.RunIfRequested(new[] { MetafilePreviewWorker.Argument }) &&
                        Environment.ExitCode == 2, "elevated worker must reject EMF+ playback");
                }
                finally { Environment.ExitCode = previous; }
            }
            else VerifyDrawing(preview);
            VerifyDrawing(VisioTemplatePreview.ReadEmf(Drawing(EmfType.EmfOnly),new Size(160,96),CancellationToken.None));
            Console.WriteLine("Verified drawing checks in {0} ms.",clock.ElapsedMilliseconds);
            Array.Resize(ref bytes,bytes.Length-1);
            Check(!VisioTemplatePreview.ValidateEmf(bytes,out extended),"truncated metafile");
        }

        private static void VerifyDrawing(BitmapSource preview)
        {
            Check(preview!=null && preview.PixelWidth<=160 && preview.PixelHeight<=96 && preview.IsFrozen,"limited EMF worker "+MetafilePreviewWorker.LastIssue);
            var pixels=new byte[preview.PixelWidth*preview.PixelHeight*4];
            preview.CopyPixels(pixels,preview.PixelWidth*4,0);
            Check(BluePixel(pixels),"worker painted the source drawing");
        }
    }
}
