using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace TrackpadForceClick
{
    internal static class SlowShellChecks
    {
        private static void Verify(bool ok,string reason,ref int n)
        {
            if (!ok) throw new InvalidOperationException(reason);
            n++;
        }
        internal static int Run()
        {
            int n=0;
            string folder=Path.Combine(Path.GetTempPath(),"TrackpadPeek-unmaterialized-"+Guid.NewGuid().ToString("N"));
            var remote=ShellPreviewItem.FromShellMetadata("work",Path.Combine(folder,"work"),"shell-identity",true);
            Verify(remote.FilePath!=null && remote.Directory && !remote.NativeOnly,"Preserve shell-verified path without an extra disk stat",ref n);
            var unknown=ShellPreviewItem.FromShellMetadata("work",remote.FilePath,"shell-identity",null);
            Verify(unknown.NeedsPrivatePreview(),"Unknown item attributes still allow explicit-path preview",ref n);
            var virtualItem=ShellPreviewItem.FromShellMetadata("virtual",null,"::{virtual}",true);
            Verify(virtualItem.NativeOnly && !virtualItem.NeedsPrivatePreview(),"Virtual objects use the resident route",ref n);

            int workers=0;
            using (var permit=new ManualResetEventSlim(false))
            using (var finished=new CountdownEvent(2))
            {
                Func<string,string,bool,bool> stalled=delegate {
                    Interlocked.Increment(ref workers);
                    try { permit.Wait(2000); return false; }
                    finally { finished.Signal(); }
                };
                try
                {
                    var watch=Stopwatch.StartNew();
                    for (int i=0;i<8;i++)
                    {
                        string leaf="held"+i;
                        var target=ShellPreviewItem.FromShellMetadata(leaf,Path.Combine(folder,leaf),null,true);
                        Verify(target.NeedsPrivatePreview(stalled),"Unverified caption must use a private preview",ref n);
                        Verify(target.NeedsPrivatePreview(stalled),"A second lookup of the same item reuses the result",ref n);
                    }
                    Verify(watch.ElapsedMilliseconds<650,"Stalled sibling enumeration monopolized the selection STA",ref n);
                }
                finally { permit.Set(); finished.Wait(2500); }
                Verify(workers==2,"Bound outstanding slow enumerations; do not queue more",ref n);
            }
            int calls=0;
            using (var started = new ManualResetEventSlim(false))
            {
                Func<string,string,bool,bool> duplicate=delegate { Interlocked.Increment(ref calls); started.Set(); return true; };
                Verify(remote.NeedsPrivatePreview(duplicate)&&remote.NeedsPrivatePreview(duplicate),"Do not use a shared caption for a duplicate file name",ref n);
                Verify(started.Wait(1000)&&calls==1,"The parse and bind stages must not enumerate siblings twice",ref n);
            }
            using (var pickerStarted = new ManualResetEventSlim(false))
            using (var finishPicker = new ManualResetEventSlim(false))
            using (var pickerFinished = new ManualResetEventSlim(false))
            using (var explorerFinished = new ManualResetEventSlim(false))
            {
                var pickerTarget = new PreviewTarget { CommonPicker = true };
                var picker = new PreviewPreparation(pickerTarget, false,
                    delegate(PreviewTarget target, System.Windows.Automation.AutomationElement item, out SelectionIssue issue) {
                        issue = SelectionIssue.None;
                        pickerStarted.Set();
                        finishPicker.Wait(3000);
                        return null;
                    }, delegate { return true; });
                var explorerTarget = new PreviewTarget { ExplorerFromPointer = true };
                var explorer = new PreviewPreparation(explorerTarget, false,
                    delegate(PreviewTarget target, System.Windows.Automation.AutomationElement item, out SelectionIssue issue) {
                        issue = SelectionIssue.None;
                        target.Hit = new IntPtr(12345);
                        return null;
                    }, delegate { return true; });
                SelectionResult explorerResult = null;
                try
                {
                    picker.Resolve(pickerTarget, delegate { pickerFinished.Set(); });
                    Verify(pickerStarted.Wait(1000), "Start the picker selection worker", ref n);
                    explorer.Resolve(explorerTarget, result => { explorerResult = result; explorerFinished.Set(); });
                    Verify(explorerFinished.Wait(1000), "A blocked picker must not delay an Explorer preview", ref n);
                    Verify(explorerResult.Target.Hit == new IntPtr(12345) && explorerTarget.Hit == IntPtr.Zero,
                        "The worker returns hit metadata without changing the caller's target", ref n);
                }
                finally
                {
                    finishPicker.Set();
                    pickerFinished.Wait(1500);
                    explorer.Cancel();
                    picker.Cancel();
                }
            }
            using (var stalled = new ManualResetEventSlim(false))
            using (var release = new ManualResetEventSlim(false))
            using (var exited = new ManualResetEventSlim(false))
            using (var resolved = new ManualResetEventSlim(false))
            {
                var target = new PreviewTarget { CommonPicker = true };
                var old = new PreviewPreparation(target, false,
                    delegate(PreviewTarget click, System.Windows.Automation.AutomationElement item, out SelectionIssue issue) {
                        issue = SelectionIssue.None;
                        stalled.Set();
                        try { release.Wait(6000); return null; }
                        finally { exited.Set(); }
                    }, click => true);
                var next = new PreviewPreparation(target, false,
                    delegate(PreviewTarget click, System.Windows.Automation.AutomationElement item, out SelectionIssue issue) {
                        issue = SelectionIssue.None;
                        return "first local preview after a blocked picker";
                    }, click => true);
                try
                {
                    old.Resolve(target, result => { });
                    Verify(stalled.Wait(2000), "the first picker provider is blocked", ref n);
                    Thread.Sleep(SelectionWakeRetry.TimeoutMs + 30);
                    old.Cancel();
                    next.Resolve(target, result => resolved.Set());
                    Verify(resolved.Wait(1000) && !exited.IsSet, "a new picker press gets a replacement STA after a timeout", ref n);
                }
                finally { release.Set(); exited.Wait(2000); old.Cancel(); next.Cancel(); }
            }
            return n;
        }
    }
}
