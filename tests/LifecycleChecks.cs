using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal static class LifecycleChecks
    {
        private static int Check(bool pass,string description)
        {
            if (!pass) throw new InvalidOperationException("Peek presentation: " + description);
            return 1;
        }

        internal static int Run()
        {
            int checks=0;
            foreach (bool resident in new[] {false,true})
            {
                var view = new PreviewPresentation(resident,50);
                checks += Check(view.Describe(52).Contains("尚未确认目标窗口可见"),"dispatch alone is not a visible preview");
                view.Record(PeekAppearance.DifferentTitle,53);
                checks += Check(view.Describe(53).Contains("标题未匹配"),"unrelated caption does not confirm a preview");
                checks += Check(view.Record(PeekAppearance.VisibleTarget,65),"first verified target published");
                checks += Check(!view.Record(PeekAppearance.VisibleTarget,85),"do not flood the status with polling ticks");
                checks += Check(view.Record(PeekAppearance.VisibleWithoutFocus,87),"foreground moved away before disappearance");
                checks += Check(view.Describe(95).Contains("约 30 ms") && view.Describe(95).Contains("当前不在前台"),
                    "focus changes do not reset the visible interval");
                view.Record(PeekAppearance.Hidden,101);
                checks += Check(view.Describe(550).Contains("约 36 ms") && view.Describe(550).Contains("焦点移出"),
                    "held flash duration ends at observed disappearance; focus transition is separately reported");
                view.Record(PeekAppearance.Exited,110);
                checks += Check(view.Describe(690).Contains("进程已退出") && view.Describe(690).Contains("约 36 ms"),
                    "process exit after disappearance retains the earlier visible time");
                var cold = new PreviewPresentation(resident,0);
                cold.Record(PeekAppearance.Unverified,21); cold.Record(PeekAppearance.Exited,33);
                checks += Check(cold.Describe(600).Contains("未确认目标窗口显示"),"exit or an unavailable visibility signal is not a confirmed flash");
            }
            var pending = new PreviewSession(null,null,null);
            pending.Close();
            checks += Check(pending.DescribeAtEnd().Contains("尚未向 Peek 派发"),"release before selection must not claim dispatch");
            checks += Check(WarmPeek.InspectPresentation(IntPtr.Zero,0,"dummy",null)==PeekAppearance.Hidden,
                "no native window cannot be a visible target");
            checks += CheckSelectionFailure(false);
            checks += CheckSelectionFailure(true);
            return checks;
        }

        private static int CheckSelectionFailure(bool providerError)
        {
            var target = new PreviewTarget();
            var prep = new PreviewPreparation(target,false,delegate(PreviewTarget t,AutomationElement e,out SelectionIssue issue) {
                issue = SelectionIssue.Multiple;
                if (providerError) throw new ArgumentException("private-fixture-name");
                return null;
            }, delegate { return true; });
            bool reported = false;
            var session = new PreviewSession(null,delegate { reported = true; },null);
            try
            {
                session.StartSelection(target,prep,delegate { throw new InvalidOperationException("Invalid selection dispatched"); });
                var watch=Stopwatch.StartNew();
                while (!reported && watch.ElapsedMilliseconds < 1500) { Application.DoEvents(); Thread.Sleep(3); }
                if (!reported) throw new TimeoutException("No diagnostic for declined selection");
                string result = session.DescribeAtEnd();
                return Check(result.Contains("选区检查 1 次") && result.Contains(providerError ? "发生错误" : "多个项目") &&
                    !result.Contains("private-fixture-name"),"selection refusal is counted, classified and redacted");
            }
            finally { session.Close(); }
        }
    }
}
