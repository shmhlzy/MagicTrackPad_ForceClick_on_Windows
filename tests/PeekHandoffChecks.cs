using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Automation;
using Button=System.Windows.Controls.Button;
using Screen=System.Windows.Forms.Screen;

namespace TrackpadForceClick
{
    internal sealed partial class PreviewSession
    {
        internal bool Switching { get { return verifyingHandoff || handoff!=null; } }
        internal bool Switched { get { return handoffVisible; } }
        internal void ExpireHandoffForCheck()
        {
            handoffStarted=elapsed.ElapsedMilliseconds-HandoffTimeoutMs-1;
            ObserveHandoff();
        }
    }

    internal static partial class LocalPreviewChecks
    {
        internal static int FallbackRules()
        {
            int count=0;
            Action<bool,string> verify=(ok,reason)=>{Check(ok,reason);count++;};
            string file=typeof(LocalPreviewChecks).Assembly.Location;
            var item=ShellPreviewItem.FromNames(Path.GetFileName(file),file,file);
            var good=PreviewFileAvailability.Read(file);
            foreach(var mode in new[]{"Trackpad"})
            {
                var target=new PreviewTarget { ResolvedItem=item,KeyboardSelection=mode=="Keyboard" };
                if(mode=="Pen")target.HoverPosition=()=>Point.Empty;
                Func<bool> ready=()=>PeekFallback.Ready(target,file,"peek.exe",good,LocalPreviewIssue.None,false);
                verify(ready()==StandalonePreview.CanUsePeek,"standalone privilege policy");
                verify(!PeekFallback.CanAuto(true,false,LocalPreviewKind.Details,file),"never replace an available details card");
                verify(PeekFallback.CanAuto(true,true,LocalPreviewKind.Details,file),"failed local window");
                verify(!PeekFallback.CanAuto(true,true,LocalPreviewKind.Pdf,file),"cannot skip unverified PDF parser");
                verify(!PeekFallback.CanAuto(true,true,LocalPreviewKind.Details,"sample.jpg"),"cannot skip image limits");
                verify(!PeekFallback.CanOffer(true,false,true) && !PeekFallback.CanOffer(true,true,false) &&
                    PeekFallback.CanOffer(true,true,true),"retention and completion required");
                target.CommonPicker=true;
                verify(!ready(),"picker excluded");
                target.CommonPicker=false;target.Search=SearchSource.Everything;
                verify(!ready(),"search excluded");
                target.Search=SearchSource.None;
                verify(!PeekFallback.Ready(target,file,null,good,LocalPreviewIssue.None,false),"missing executable");
                verify(!PeekFallback.Ready(target,file,"peek.exe",good,LocalPreviewIssue.None,true),"restricted image or metadata");
                foreach(LocalPreviewIssue issue in Enum.GetValues(typeof(LocalPreviewIssue)))
                    if(issue!=LocalPreviewIssue.None)
                        verify(!PeekFallback.Ready(target,file,"peek.exe",good,issue,false),"issue "+issue);
                verify(!PeekFallback.Ready(target,file,"peek.exe",good.WithIssue(LocalPreviewIssue.CloudOnly),
                    LocalPreviewIssue.None,false),"not present on disk");
                var encrypted=new PreviewFileAvailability(CloudAvailability.Available,FileAttributes.Encrypted,100,
                    DateTime.Now,true);
                verify(!PeekFallback.Ready(target,file,"peek.exe",encrypted,LocalPreviewIssue.None,false),"encrypted");
                target.ResolvedItem=null;
                verify(!ready(),"missing resolved item");
            }
            Console.WriteLine("Shared Peek fallback: {0} rule checks passed.",count);
            return count;
        }

        internal static void HandoffSmoke(bool installed)
        {
            string viewer=installed?Preview.PeekPath():null;
            if(installed && !File.Exists(viewer))throw new InvalidDataException("Peek was not found.");
            var area=Screen.PrimaryScreen.WorkingArea;
            var point=new Point(area.Left+60,area.Top+65);
            foreach(var mode in new[]{"Trackpad"})
            {
                foreach(string scenario in installed ? new[]{"installed"} : new[]{"missing","timeout","changed","cancel"})
                {
                    var name="PreviewSync-test-"+Guid.NewGuid().ToString("N");
                    string path=Path.Combine(Path.GetTempPath(),name+(scenario=="timeout"?".waitfixture":".txt"));
                    File.WriteAllText(path,"Private handoff test.");
                    var target=new PreviewTarget { ImageAnchor=new Rectangle(point,new Size(45,40)),Point=point,
                        ResolvedItem=ShellPreviewItem.FromNames(Path.GetFileName(path),path,path),
                        KeyboardSelection=mode=="Keyboard" };
                    if(mode=="Pen")target.HoverPosition=()=>point;
                    var prep=new PreviewPreparation(target,false,
                        delegate(PreviewTarget t,AutomationElement e,out SelectionIssue issue){issue=SelectionIssue.None;return path;},
                        delegate{return true;});
                    string exe=installed?viewer:scenario=="timeout"?typeof(LocalPreviewChecks).Assembly.Location:path+".missing.exe";
                    var session=PreviewSession.Resolve(target,prep,exe,Console.WriteLine,null);
                    try
                    {
                        var local=WaitForLocalWindow(session);
                        PumpUntil(()=>session.RenderedForCheck,4500,"ready before transfer");
                        Check(mode=="Pen" ? session.TryKeepAfterHover(delegate{},true) : session.KeepAfterRelease(true),"retained");
                        var button=Find<Button>(Root(local),b=>b.Name=="OpenInPeekButton");
                        PumpUntil(()=>button!=null && button.IsVisible && button.IsEnabled,1600,"manual button");
                        if(scenario=="changed")File.AppendAllText(path,"changed");
                        button.RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                        if(scenario=="cancel"){session.Close();Check(session.IsClosed,"canceled pending transfer");continue;}
                        Check(!button.IsEnabled || !button.IsVisible,"immediate click guard");
                        if(installed)
                        {
                            PumpUntil(()=>session.Switched || !session.Switching,11000,"handoff deadline");
                            Check(session.Switched && !session.IsClosed && session.WindowHandle!=local &&
                                Native.IsWindowVisible(session.WindowHandle),"verified exact-path Peek takeover");
                            Check(!Native.IsWindowVisible(local),"local closed on verified takeover");
                        }
                        else
                        {
                            if(scenario=="timeout")
                            {
                                PumpUntil(()=>session.HasPendingChild(),3000,"test child started");
                                Check(session.WindowHandle==local && Native.IsWindowVisible(local),"keep local during launch");
                                session.ExpireHandoffForCheck();
                            }
                            PumpUntil(()=>!session.Switching,2500,"pending launch resolved");
                            Check(!session.IsClosed && session.WindowHandle==local && Native.IsWindowVisible(local),"preserve local");
                            if(scenario=="changed")Check(!button.IsVisible,"changed file rejected");
                            else
                            {
                                Check(button.IsVisible && button.IsEnabled && button.Content.ToString().Contains("重试"),"retry enabled");
                                if(scenario=="missing")
                                {
                                    button.RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                                    PumpUntil(()=>!session.Switching,2500,"retry resolved");
                                    Check(!session.IsClosed && session.WindowHandle==local && button.IsEnabled,"retry preserved local");
                                }
                            }
                        }
                        Console.WriteLine("OK {0} {1}",mode,scenario);
                    }
                    finally
                    {
                        session.Close();
                        PeekImageWindow.DismissActive();
                        File.Delete(path);
                    }
                }
            }
        }
    }

    internal sealed partial class PreviewSession
    {
        internal bool HasPendingChild() {return handoff!=null && !handoffVisible;}
    }
}
