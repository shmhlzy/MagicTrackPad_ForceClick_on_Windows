using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using UiaRect = System.Windows.Rect;

namespace TrackpadForceClick
{
    internal static partial class LocalPreviewChecks
    {
        internal static int RunSearchLists()
        {
            int total = 0;
            Action<bool,string> test = (ok, reason) => { Check(ok,reason); total++; };
            test(SearchResultSelection.Identify(@"C:\Tools\Everything.exe","EVERYTHING") == SearchSource.Everything, "standard Everything");
            test(SearchResultSelection.Identify("Everything.exe","EVERYTHING_(1.5a)") == SearchSource.Everything, "named instance");
            test(SearchResultSelection.Identify("Everything.exe","#32770") == SearchSource.None, "ordinary dialog");
            test(SearchResultSelection.Identify("OtherSearch.exe","EVERYTHING") == SearchSource.None, "same window class from another process");
            test(!SearchResultSelection.IsList("CUSTOM_LISTVIEW"), "reject unrelated list controls");
            test(SearchResultSelection.Identify("OtherEverything.exe","EVERYTHING") == SearchSource.None, "unrelated list");
            test(SearchResultSelection.IsList("EVERYTHING_LISTVIEW") && SearchResultSelection.IsList("SysListView32") &&
                !SearchResultSelection.IsList("SysHeader32") && !SearchResultSelection.IsList("Edit"), "only the list is a target");
            var mappedColumns = new[] { "名称", "路径", "类型", "大小", "修改时间" };
            var mappedRow = new[] { "sample.txt", @"X:\Demo\One", ".txt", "1 KB", "2025-01-01 12:00" };
            test(SearchResultSelection.FromColumns("sample.txt", mappedColumns, mappedRow) == @"X:\Demo\One\sample.txt", "mapped drive");
            mappedRow[1] = @"X:\Demo\Two";
            test(SearchResultSelection.FromColumns("sample.txt", mappedColumns, mappedRow) == @"X:\Demo\Two\sample.txt", "duplicate name in another folder");
            mappedRow[1] = @"X:\Demo\…";
            test(SearchResultSelection.FromColumns("sample.txt", mappedColumns, mappedRow) == null, "truncated path");
            string[] columns = { "名称", "大小", "路径" };
            string[] cells = { "同名 1.txt", "4 KB", @"D:\测试 文件" };
            test(SearchResultSelection.FromColumns(cells[0],columns,cells) == @"D:\测试 文件\同名 1.txt", "reordered Chinese columns");
            test(SearchResultSelection.FromColumns("old.txt",columns,cells) == null, "stale row name");
            test(SearchResultSelection.FromColumns("x.doc",new[] {"Name","Path"},new[] {"x.doc",@"C:\"}) == @"C:\x.doc", "root folder");
            test(SearchResultSelection.FromColumns("x.doc",new[] {"Name","Path"},new[] {"x.doc",@"\\server\share"}) == @"\\server\share\x.doc", "share path");
            test(SearchResultSelection.FromColumns("x.doc",new[] {"Name","Size"},new[] {"x.doc","1 KB"}) == null, "hidden path");
            test(SearchResultSelection.FromColumns("x.doc",new[] {"Name","完整路径"},new[] {"x.doc",@"D:\docs\x.doc"}) == @"D:\docs\x.doc", "explicit full path");
            test(SearchResultSelection.FromColumns("x.doc",new[] {"Name","Path","Full Path"},new[] {"x.doc",@"C:\A",@"C:\B\x.doc"}) == null, "conflicting columns");
            test(SearchResultSelection.FromColumns("x.doc",new[] {"Name","Path","Path"},new[] {"x.doc",@"C:\A",@"C:\B"}) == null, "ambiguous path columns");
            foreach (string bad in new[] { "file.txt", @"C:relative", @"\rooted", @"C:\a\..\file.txt", @"\\?\C:\file.txt",
                @"\\.\pipe\file.txt", @"C:\file.txt:ads", @"C:\a\file*.txt", @"C:\a\NUL.txt", @"C:\a\file.txt.", @"C:\…\file.txt" })
                test(SearchResultSelection.CheckedFullPath(bad,bad) == null,"unsafe or ambiguous path " + bad);
            test(SearchResultSelection.CheckedFullPath(@"C:\same.txt","other.txt")==null,"status filename mismatch");
            bool conflict;
            test(SearchResultSelection.FromColumns("a.txt", new[] {"Name","Pfad","Target"},
                new[] {"a.txt",@"C:\Docs",@"C:\link.txt"}, out conflict) == null && !conflict,
                "unknown path and shortcut target permit a separately verified status path");
            test(SearchResultSelection.FromColumns("a.txt", new[] {"Name","Path","Full Path"},
                new[] {"a.txt",@"C:\Docs",@"D:\Docs\a.txt"}, out conflict) == null && conflict,
                "conflicting recognized paths suppress fallback");
            test(SearchResultSelection.FromColumns("a.txt", new[] {"Name","Path","Path"},
                new[] {"a.txt",@"C:\Docs",@"C:\Docs"}, out conflict) == null && conflict, "duplicate path column");
            test(SearchResultSelection.FromColumns("a.txt", new[] {"Name","Location"},
                new[] {"b.txt",@"C:\Docs"}, out conflict) == null && conflict, "conflicting row name");
            foreach (string label in new[] { "完整路径和名称", "完整路径和文件名", "Full Path and File Name" })
                test(SearchResultSelection.FromColumns("a.txt", new[] {label}, new[] {@"C:\Docs\a.txt"}) == @"C:\Docs\a.txt", label);
            foreach (string label in new[] { "Folder", "Location" })
                test(SearchResultSelection.FromColumns("a.txt", new[] {label}, new[] {@"C:\Docs"}) == @"C:\Docs\a.txt", label);
            test(SearchResultSelection.CheckedFullPath(@"C:\A…B\稿…件.txt", "稿…件.txt") != null, "embedded ellipsis");
            test(SearchResultSelection.CheckedFullPath(@"C:\A…\file.txt", "file.txt") == null, "truncated parent");
            System.Windows.Rect ignored;
            test(SearchResultSelection.Children(null, out ignored) == null && SearchResultSelection.StatusText(null,"a") == null,
                "missing UI Automation elements are harmless");
            bool denied = false;
            SearchResultSelection.CheckAccess(0);
            try { SearchResultSelection.CheckAccess(5); } catch (UnauthorizedAccessException) { denied = true; }
            test(denied && SelectionWakeRetry.Delay(SelectionIssue.SearchAccessDenied,1,0)==0 &&
                SelectionWakeRetry.Describe(SelectionIssue.SearchAccessDenied).Contains("权限"), "permission failure is not retried");
            var list = new UiaRect(50,50,300,200);
            var item = new UiaRect(50,74,500,24);
            test(SearchResultSelection.AtPoint(list,item,new Point(68,80)), "visible part of a row");
            test(!SearchResultSelection.AtPoint(list,item,new Point(68,98)) &&
                !SearchResultSelection.AtPoint(list,item,new Point(400,80)), "next row and clipped columns");
            var origin = new ExplorerActivation(new IntPtr(11), false, new IntPtr(11), new Point(68,80),
                new IntPtr(12), search: SearchSource.Everything);
            var target = new PreviewTarget { Foreground = new IntPtr(11), ShellView = new IntPtr(12),
                Point = new Point(68,80), Search = SearchSource.Everything };
            test(origin.Accept(target), "recognize same search window");
            target.Search = SearchSource.None;
            test(!origin.Accept(target),"never switch to a generic explorer surface");
            test(SelectionWakeRetry.Delay(SelectionIssue.SearchRowChanged,1,1) == 0, "do not follow changing results");
            return total;
        }

        // The caller supplies an isolated portable EXE and a test mode.
        // Only a named instance and generated EFU records are used.
        internal static void SearchSmoke(string executable, string mode)
        {
            bool physical = mode.StartsWith("pointer-", StringComparison.Ordinal);
            if (physical) mode = mode.Substring(8);
            string id = "TfcTest" + Guid.NewGuid().ToString("N").Substring(0,10);
            string folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(executable)),id);
            Directory.CreateDirectory(folder);
            string ini = Path.Combine(folder,"test.ini"), efu = Path.Combine(folder,"test.efu");
            bool status = mode == "status" || mode == "hidden" || mode == "size";
            File.WriteAllLines(ini,new[] { "[Everything]", "app_data=0", "language=2052", "run_as_admin=0",
                "run_in_background=0", "show_tray_icon=0", "check_for_updates_on_startup=0",
                "auto_include_fixed_volumes=0","auto_include_fixed_refs_volumes=0","auto_include_removable_volumes=0",
                "auto_include_removable_refs_volumes=0","show_install_service_prompt=0","hide_on_close=0",
                "window_wide=1350","window_high=780","name_column_width=320","size_column_width=120",
                "path_column_width=310","path_column_pos=2","size_column_pos=1","view=0","full_row_select=0",
                "path_column_visible="+(mode=="hidden"||mode=="focus"||mode=="size"?"0":"1"),
                "statusbar_selected_item_format="+(mode=="hidden"?"$f":""),
                "show_selected_item_in_statusbar="+(status?"1":"0") }, Encoding.ASCII);
            var data = new StringBuilder("Filename,Size,Date Modified,Date Created,Attributes\r\n");
            var expected = new Dictionary<string,string>();
            foreach (var relative in new[] { @"A\same.txt",@"B\same.txt",@"B\预览 03.txt" })
            {
                string path = Path.Combine(folder,relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string contents = "Verified search row " + relative;
                File.WriteAllText(path,contents,new UTF8Encoding(true));
                expected.Add(path,contents);
                data.AppendLine("\""+path+"\",42,,,32");
            }
            File.WriteAllText(efu,data.ToString(),new UTF8Encoding(true));
            var start = new ProcessStartInfo(Path.GetFullPath(executable),"-instance "+id+" -config \""+ini+
                "\" -no-db \""+efu+"\" -search \"file:\"") { UseShellExecute=false,
                WorkingDirectory=folder, WindowStyle=ProcessWindowStyle.Hidden };
            using (var process = Process.Start(start))
            {
                try
                {
                    IntPtr root = IntPtr.Zero;
                    AutomationElement list = null;
                    PumpUntil(delegate {
                        process.Refresh();
                        root = process.MainWindowHandle;
                        if (root==IntPtr.Zero) return false;
                        list = AutomationElement.FromHandle(root).FindFirst(TreeScope.Descendants,
                            new OrCondition(new PropertyCondition(AutomationElement.ClassNameProperty,"SysListView32"),
                                new PropertyCondition(AutomationElement.ClassNameProperty,"EVERYTHING_LISTVIEW")));
                        return list!=null;
                    },5000,"isolated search list");
                    var items = new PropertyCondition(AutomationElement.IsSelectionItemPatternAvailableProperty,true);
                    AutomationElementCollection rows = null;
                    PumpUntil(delegate {
                        rows = list.FindAll(TreeScope.Children,items);
                        return rows.Count == expected.Count;
                    },3500,"fixture rows");
                    IntPtr handle = new IntPtr(list.Current.NativeWindowHandle);
                    Console.WriteLine("Testing {0} {1} {2} {3}", Path.GetFileName(executable),
                        FileVersionInfo.GetVersionInfo(executable).FileVersion, Native.ClassName(handle), mode);
                    string pinned = null;
                    PreviewTarget last = null;
                    foreach (AutomationElement row in rows)
                    {
                        var select = (SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern);
                        select.Select();
                        PumpUntil(() => select.Current.IsSelected, 1200, "single row selected");
                        var r = row.Current.BoundingRectangle;
                        var point = new Point((int)r.Left+16,(int)(r.Top+r.Height/2));
                        var hit = Native.DescendantAt(root,point);
                        var target = SearchResultSelection.Surface(point,hit,root,root);
                        Check(target!=null && target.ShellView==handle,"identify the actual result list");
                        SelectionIssue issue;
                        if (last != null)
                            Check(SearchResultSelection.Read(last.Snapshot(),out issue)==null, "old selected row cannot follow another position");
                        last=target;
                        string file = SearchResultSelection.Read(target,out issue);
                        if (mode=="reject" || mode=="size")
                        {
                            Check(file==null && issue==SelectionIssue.SearchPathUnavailable, "reject bare name");
                            continue;
                        }
                        Check(file!=null && expected.ContainsKey(file),"read distinct fixture path: "+issue);
                        if (pinned!=null)
                        {
                            var changed = target.Snapshot();
                            changed.SearchPath = pinned;
                            Check(SearchResultSelection.Read(changed,out issue)==null &&
                                issue==SelectionIssue.SearchRowChanged,"reject replacement even with same name");
                        }
                        pinned=file;
                        string marker=expected[file];
                        expected.Remove(file);
                        // Hold a synthetic point fixed so this test never moves the user's cursor.
                        PreviewPreparation prep;
                        if (physical)
                        {
                            // Align only the disposable fixture under the current pointer.
                            // Exercise physical hit testing without simulating clicks or moving the mouse.
                            Native.Rect win;
                            Point cursor;
                            if (!Native.GetWindowRect(root,out win) || !Native.GetPhysicalCursorPos(out cursor))
                                throw new InvalidOperationException("Could not locate the search fixture");
                            Check(Native.SetWindowPos(root, IntPtr.Zero, win.Left+cursor.X-point.X,
                                win.Top+cursor.Y-point.Y,0,0,1),"place search fixture");
                            Native.SetForegroundWindow(root);
                            PumpUntil(()=> Native.GetForegroundWindow()==root && Native.WindowFromPhysicalPoint(cursor)==handle,
                                1300,"foreground fixture beneath pointer");
                            var origin=ExplorerActivation.CaptureDown();
                            Check(origin!=null && origin.Search==target.Search,"recognize list at physical down");
                            prep=Preview.Prepare(origin.CaptureTarget());
                            PumpFocusEvents(65);
                            target=origin.CaptureTarget();
                            Check(prep!=null && target!=null && ShellSelection.SameSource(target),"hold over original result");
                        }
                        else prep = new PreviewPreparation(target,true,ShellSelection.Read,
                            t => Native.DescendantAt(root,t.Point)==t.ShellView && Native.OwnedBy(t.ShellView,process.Id));
                        var session = Preview.TryOpen(target,prep,Console.WriteLine,null,null);
                        try
                        {
                            var window = WaitForLocalWindow(session);
                            PumpUntil(() => Find<System.Windows.Controls.TextBox>(Root(window),
                                box=>box.Text.Contains(marker))!=null,4000,"preview the correct file body");
                            Check(session.KeepAfterRelease(),"retain a search preview");
                            Console.WriteLine(marker);
                        }
                        finally { session.Close(); }
                        if (physical) return;
                    }
                    if(mode!="reject" && mode!="size") Check(expected.Count==0,"all search rows previewed");
                    if (Native.ClassName(handle)=="SysListView32")
                    {
                        ((SelectionItemPattern)rows[0].GetCurrentPattern(SelectionItemPattern.Pattern)).AddToSelection();
                        SelectionIssue multiple;
                        Check(SearchResultSelection.Read(last,out multiple)==null && multiple==SelectionIssue.Multiple,
                            "never preview a multiple selection");
                    }
                    var header=list.FindFirst(TreeScope.Children,new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Header));
                    var headerBox=header.Current.BoundingRectangle;
                    var headerPoint=new Point((int)headerBox.Left+18,(int)headerBox.Top+6);
                    Check(SearchResultSelection.Surface(headerPoint,Native.DescendantAt(root,headerPoint),root,root)==null,
                        "ignore the column headers");
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        process.CloseMainWindow();
                        if (!process.WaitForExit(900))
                        {
                            start.Arguments="-instance "+id+" -exit";
                            using (var exit = Process.Start(start)) exit.WaitForExit(2000);
                            process.WaitForExit(2000);
                        }
                    }
                }
            }
        }
    }
}
