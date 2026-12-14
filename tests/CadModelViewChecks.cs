using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;

namespace TrackpadForceClick
{
    internal static partial class LocalPreviewChecks
    {
        private static BitmapSource ViewSample(string viewport, string entities, out string footer,
            bool paper = false, bool layout = false)
        {
            string file = "0\nSECTION\n2\nHEADER\n9\n$TILEMODE\n70\n"+(paper?"0":"1")+"\n0\nENDSEC\n" +
                "0\nSECTION\n2\nTABLES\n" + viewport + "0\nENDSEC\n0\nSECTION\n2\nENTITIES\n" + entities +
                (layout ? "0\nLINE\n410\nSheet\n67\n1\n10\n0\n20\n0\n11\n20\n21\n30\n" : "") +
                "0\nENDSEC\n" + (layout ?
                    "0\nSECTION\n2\nOBJECTS\n0\nLAYOUT\n100\nAcDbPlotSettings\n44\n210\n45\n297\n100\nAcDbLayout\n1\nSheet\n71\n1\n0\nENDSEC\n" : "") +
                "0\nEOF\n";
            bool partial;
            using (var input = new MemoryStream(Encoding.ASCII.GetBytes(file)))
                return DxfPreviewDrawing.Read(input,new System.Drawing.Size(640,420),CancellationToken.None,out partial,out footer);
        }

        internal static int RunCadViews()
        {
            int count = 0;
            Action<bool,string> test = (ok,message) => { Check(ok,message); count++; };
            const string view = "0\nVPORT\n2\n*Active\n12\n50\n22\n25\n45\n100\n41\n2\n";
            const string model = "0\nLINE\n10\n0\n20\n25\n11\n100\n21\n25\n62\n1\n";
            const string distant = "0\nLINE\n10\n9000\n20\n5000\n11\n9002\n21\n5000\n";
            string footer;
            var bmp = ViewSample(view,model+distant,out footer,false,true);
            test(footer == "保存视图 · 1 页" && bmp.PixelWidth==640 && bmp.PixelHeight==320 &&
                HasRedMidline(bmp,0.5) && !HasRedMidline(bmp,0.1), "preserve active viewport margins ahead of paper layouts");
            bmp = ViewSample(view.Replace("45\n100","40\n100"),model+distant,out footer);
            test(footer == "保存视图" && HasRedMidline(bmp,0.5),"older VPORT view height");
            bmp = ViewSample(view+"17\n200\n27\n100\n51\n90\n","0\nLINE\n10\n175\n20\n100\n11\n175\n21\n200\n62\n1\n",out footer);
            test(footer == "保存视图" && HasRedMidline(bmp,0.3) && HasRedMidline(bmp,0.7),"translate target before applying view twist");
            bmp = ViewSample(view,model,out footer,true,true);
            test(footer == "1 页 · 210 × 297 mm" && bmp.PixelHeight>bmp.PixelWidth,"active paper space preserves a real layout");
            foreach (var invalid in new[] { view.Replace("45\n100","45\n0"), view.Replace("41\n2","41\nNaN"),
                view+"71\n1\n", view+"16\n1\n", view.Replace("12\n50","12\n8000"), view+view })
            {
                bmp = ViewSample(invalid,model,out footer,false,true);
                test(footer == "1 页 · 210 × 297 mm" && HasCadLines(bmp), "unsupported or empty view tries paper first");
            }
            bmp = ViewSample(view,"0\nCIRCLE\n10\n50\n20\n25\n40\n300\n",out footer,false,true);
            test(footer == "1 页 · 210 × 297 mm" && HasCadLines(bmp),"overlapping bounds with no visible pixels are not a view");

            var dense = new StringBuilder();
            for (int i=0; i<200; i++) dense.Append("0\nLINE\n10\n0\n20\n"+i+"\n11\n400\n21\n"+i+"\n");
            bmp = ViewSample("",dense.ToString()+distant+distant+distant+distant,out footer);
            test(footer == "主体范围" && bmp.PixelWidth==640 && bmp.PixelHeight<350 && HasCadLines(bmp),
                "four distant marks do not shrink the main drawing");
            bmp = ViewSample("",dense.ToString()+distant.Replace("9002","9400"),out footer);
            test(footer == null && HasCadLines(bmp),"keep a second large feature");
            bmp = ViewSample("",model+distant,out footer);
            test(footer == null && bmp!=null,"do not infer a dominant region from a sparse drawing");
            var two = Enumerable.Range(0,120).Select(i=>new Rect(i%2*9000,i,10,10)).ToArray();
            test(CadModelView.MainBounds(two,CancellationToken.None).IsEmpty,"keep two substantial clusters");

            test(CadModelView.Create(50,25,100,2,0,0,1e-8,0,1e5,0,0)!=null &&
                CadModelView.Create(50,25,100,2,0,0,1e-10,0,1e-12,0,0)==null, "top view direction is scale invariant");
            test(!CadModelView.IsTopView(0,0,0) && !CadModelView.IsTopView(0,0,-1) &&
                !CadModelView.IsTopView(double.NaN,0,1), "reject degenerate view directions");
            const string paperViewport = "0\nVIEWPORT\n410\nSheet\n67\n1\n69\n2\n68\n1\n40\n100\n41\n50\n45\n50\n12\n50\n22\n25\n";
            var large = ViewSample("",model+paperViewport+"16\n1e-8\n36\n1e5\n",out footer,true,true);
            var tilted = ViewSample("",model+paperViewport+"16\n1e-10\n36\n1e-12\n",out footer,true,true);
            test(large.PixelWidth>large.PixelHeight && tilted.PixelWidth<tilted.PixelHeight, "paper viewport shares the direction test");
            const string blocks = "0\nSECTION\n2\nBLOCKS\n0\nBLOCK\n2\nB\n0\nLINE\n60\n1\n0\nENDBLK\n0\nENDSEC\n";
            const string array = "0\nSECTION\n2\nENTITIES\n"+model+"0\nINSERT\n2\nB\n70\n";
            foreach (int copies in new[] { 29999, 30000 })
            {
                // Two records plus two visits per copy hit the budget at exactly 29,999 copies.
                string data = blocks+array+copies+"\n0\nENDSEC\n0\nEOF\n";
                bool partial;
                using (var stream = new MemoryStream(Encoding.ASCII.GetBytes(data)))
                    DxfPreviewDrawing.Read(stream, new System.Drawing.Size(300,200),CancellationToken.None,out partial,out footer);
                test(partial == (copies==30000),"INSERT reports only actually skipped copies");
            }
            test(LocalPreviewCad.DwgFailureReason(LocalPreviewIssue.NetworkTimeout)=="网络读取超时" &&
                LocalPreviewCad.DwgFailureReason(LocalPreviewIssue.NetworkUnavailable)=="网络位置不可用", "DWG network reasons");

            // Write a real DWG with an authored model-space view and an outlying object.
            // No original customer file is used by the automated tests.
            string path = Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".dwg");
            try
            {
                var doc = new ACadSharp.CadDocument(ACadSharp.ACadVersion.AC1032);
                var active = doc.VPorts.First();
                active.Center = new CSMath.XY(50,25);
                active.ViewHeight = 100;
                active.AspectRatio = 2;
                doc.Header.ShowModelSpace = true;
                doc.Entities.Add(new ACadSharp.Entities.Line(new CSMath.XYZ(0,0,0),new CSMath.XYZ(100,50,0)));
                doc.Entities.Add(new ACadSharp.Entities.Line(new CSMath.XYZ(9000,5000,0),new CSMath.XYZ(9002,5000,0)));
                ACadSharp.IO.DwgWriter.Write(path,doc);
                var loaded=ReadCad(path);
                test(loaded.CadFooter!=null && loaded.CadFooter.StartsWith("保存视图") && HasCadLines(loaded.PageImage) &&
                    loaded.PageImage.PixelWidth==1800 && loaded.PageImage.PixelHeight==900,"DWG worker uses the saved model view");
            }
            finally { if (File.Exists(path)) File.Delete(path); }
            return count;
        }
    }
}
