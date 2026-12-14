using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal static class SelectionWakeChecks
    {
        private static void Verify(bool result, string label, ref int checks)
        {
            if (!result) throw new InvalidOperationException("Explorer wake: " + label);
            checks++;
        }

        private static void PumpUntil(Func<bool> completed)
        {
            var elapsed = Stopwatch.StartNew();
            do
            {
                Application.DoEvents();
                if (completed()) return;
                Thread.Sleep(3);
            } while (elapsed.ElapsedMilliseconds < 1500);
            throw new TimeoutException("Selection retry did not progress on the WinForms message pump");
        }

        // Use the production STA queue, owner-STA marshaling and WinForms timer.
        // No forms are shown, no shell items queried, and no Peek process launched.
        private static void CheckDispatch(bool releaseBeforeRetry, ref int checks)
        {
            int owner = Thread.CurrentThread.ManagedThreadId;
            int reads = 0, shellThread = 0, opened = 0, dispatchThread = 0, sourceChecks = 0;
            int sourceThread = 0, wrongThread = 0;
            bool ready = !releaseBeforeRetry;
            string result = null;
            var target = new PreviewTarget();
            var prepared = new PreviewPreparation(target,false,
                delegate(PreviewTarget t, AutomationElement unused, out SelectionIssue issue) {
                    shellThread = Thread.CurrentThread.ManagedThreadId;
                    int n = Interlocked.Increment(ref reads);
                    issue = (n >= 3 && Volatile.Read(ref ready)) ? SelectionIssue.None : SelectionIssue.SelectionPending;
                    return issue == SelectionIssue.None ? "selected.txt" : null;
                }, delegate {
                    sourceThread = Thread.CurrentThread.ManagedThreadId;
                    if (sourceThread != owner) Interlocked.Exchange(ref wrongThread,1);
                    Interlocked.Increment(ref sourceChecks);
                    return true;
                });
            var session = new PreviewSession(null,null,null);
            var original = SynchronizationContext.Current;
            try
            {
                // This was a real incoming state after an STA automation call:
                // ordinary SynchronizationContext.Post executes on a pool worker.
                SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
                session.StartSelection(target,prepared,delegate(string path) {
                    result = path;
                    dispatchThread = Thread.CurrentThread.ManagedThreadId;
                    Interlocked.Increment(ref opened);
                });
                if (releaseBeforeRetry)
                {
                    PumpUntil(delegate { return Volatile.Read(ref sourceChecks) > 0; });
                    session.Close();
                    int atRelease = session.SelectionAttempts;
                    Volatile.Write(ref ready,true);
                    var wait = Stopwatch.StartNew();
                    PumpUntil(delegate { return wait.ElapsedMilliseconds >= 150; });
                    Verify(opened == 0 && session.SelectionAttempts == atRelease,"release cancels pending retries",ref checks);
                }
                else
                {
                    PumpUntil(delegate { return Volatile.Read(ref opened) != 0; });
                    Verify(result == "selected.txt" && opened == 1 && reads == 3 && session.SelectionAttempts == 3,
                        "one preview after two transient selection attempts on the original hold",ref checks);
                    Verify(dispatchThread == owner,"successful selection dispatches on original UI STA",ref checks);
                }
                Verify(shellThread != owner && sourceChecks > 0 && wrongThread == 0,
                    "shell work stays off UI, retry validation stays on UI",ref checks);
            }
            finally
            {
                session.Close();
                SynchronizationContext.SetSynchronizationContext(original);
            }
        }

        internal static int Run()
        {
            int checks = 0;
            Verify(SelectionWakeRetry.Delay(SelectionIssue.None,1,0) == 0,"ready result has no delay",ref checks);
            Verify(SelectionWakeRetry.Delay(SelectionIssue.PickerLocationUnresolved, 1, 40) > 0 &&
                SelectionWakeRetry.Delay(SelectionIssue.PickerLocationUnresolved, 2, 80) > 0 &&
                SelectionWakeRetry.Delay(SelectionIssue.PickerLocationUnresolved, 3, 120) == 0 &&
                SelectionWakeRetry.Delay(SelectionIssue.PickerLocationUnresolved, 1, 300) == 0,
                "only retry a missing picker caption briefly during startup", ref checks);
            foreach (var issue in new[] { SelectionIssue.ProviderPending, SelectionIssue.ViewPending,
                                         SelectionIssue.SelectionPending, SelectionIssue.ItemChanged, SelectionIssue.CoveredItemPending })
            {
                int wait = SelectionWakeRetry.Delay(issue,1,0);
                Verify(wait > 0 && wait <= 30,"first retry for " + issue,ref checks);
                int elapsed = 0, attempts = 1;
                while ((wait = SelectionWakeRetry.Delay(issue,attempts,elapsed)) > 0 && attempts < 30)
                { elapsed += wait; attempts++; }
                Verify(attempts > 1 && attempts < 10 && elapsed <= 400,"bounded retries for " + issue,ref checks);
                Verify(SelectionWakeRetry.Delay(issue,1,SelectionWakeRetry.TimeoutMs - 1) == 0,"absolute timeout for " + issue,ref checks);
            }
            foreach (var issue in new[] { SelectionIssue.Editing, SelectionIssue.Blank, SelectionIssue.Multiple,
                                         SelectionIssue.NotFileSystem, SelectionIssue.Missing })
                Verify(SelectionWakeRetry.Delay(issue,1,0) == 0,"excluded target " + issue,ref checks);
            Verify(SelectionWakeRetry.ItemNamesAgree("新建 文档","新建 文档",@"C:\test\新建 文档.txt"),"hidden file extension",ref checks);
            Verify(SelectionWakeRetry.ItemNamesAgree("REPORT.PDF","report",@"C:\test\report.pdf"),"UIA includes extension",ref checks);
            Verify(!SelectionWakeRetry.ItemNamesAgree("第二个","第一个",@"C:\test\第一个.txt"),"stale previous selection rejected",ref checks);
            Verify(SelectionWakeRetry.ItemNamesAgree("资料.v2","资料.v2",@"C:\test\资料.v2"),"dotted folder",ref checks);
            CheckDispatch(false,ref checks);
            CheckDispatch(true,ref checks);
            return checks;
        }
    }
}
