using System;
using System.Drawing;
using System.IO;
using System.Windows.Automation;
using Button=System.Windows.Controls.Button;
using Screen=System.Windows.Forms.Screen;

namespace TrackpadForceClick
{
    internal sealed partial class PreviewSession
    {
        internal bool RenderedForCheck { get { return contentReadyAt>=0 || imageClearAt>=0; } }
        internal LocalPreviewIssue IssueForCheck { get { return contentIssue; } }
    }

    internal static partial class LocalPreviewChecks
    {
        internal static void PeekMatrix()
        {
            if(!!StandalonePreview.Elevated)
                throw new InvalidOperationException("Run the availability matrix at normal privilege.");
            using(var files=new Fixtures())
            {
                var area=Screen.PrimaryScreen.WorkingArea;
                Point at=new Point(area.Left+70,area.Top+85);
                string jpeg=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".jpg");
                try
                {
                    using(var bitmap=new Bitmap(180,120))bitmap.Save(jpeg,System.Drawing.Imaging.ImageFormat.Jpeg);
                    foreach(string file in new[]{files.Media,files.Binary,files.Text,jpeg,files.Zip,files.Pdf,
                        files.Word,files.Folder,files.InvalidPdf})
                    {
                        foreach(var input in new[]{"Trackpad"})
                        {
                            bool pen=input=="Pen";
                            var target=new PreviewTarget { KeyboardSelection=input=="Keyboard",
                                ImageAnchor=new Rectangle(at,new Size(40,40)),Point=at,
                                ResolvedItem=ShellPreviewItem.FromNames(Path.GetFileName(file),file,file) };
                            if(pen)
                            {
                                target.HoverPosition=()=>at;
                                target.HoverBounds=new System.Windows.Rect(at.X,at.Y,40,40);
                            }
                            var prepared=new PreviewPreparation(target,false,
                                delegate(PreviewTarget item,AutomationElement e,out SelectionIssue issue){
                                    issue=SelectionIssue.None;return file;
                                },delegate{return true;});
                            var session=PreviewSession.Resolve(target,prepared,"unused-preview-command.exe",null,null);
                            try
                            {
                                var window=WaitForLocalWindow(session);
                                PumpUntil(()=>session.RenderedForCheck,7000,"loaded "+Path.GetFileName(file));
                                var button=Find<Button>(Root(window),b=>b.Name=="OpenInPeekButton");
                                Check(button!=null && !button.IsVisible,"hidden while held");
                                if (pen)Check(session.TryKeepAfterHover(delegate{}),"pin hover");
                                else Check(session.KeepAfterRelease(),"pin selection");
                                bool expected=file!=files.InvalidPdf;
                                if(expected)PumpUntil(()=>button.IsVisible,1500,"Peek on "+Path.GetFileName(file)+" "+input);
                                Console.WriteLine("{0,-10} {1,-15} {2}  {3}",input,file==jpeg?"jpeg":Path.GetFileName(file),button.IsVisible,session.IssueForCheck);
                                Check(button.IsVisible==expected,"button eligibility for "+Path.GetFileName(file));
                            }
                            finally { session.Close(); PeekImageWindow.DismissActive(); }
                        }
                    }
                }
                finally { File.Delete(jpeg); }
            }
        }
    }
}
