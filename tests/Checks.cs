using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal static class Checks
    {
        private static int checks;
        private static readonly IntPtr FirstDevice = new IntPtr(11);
        private static readonly IntPtr SecondDevice = new IntPtr(22);

        private static void Assert(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException(name);
            ++checks;
        }

        private static byte[] Report(int pressure, bool pressed)
        {
            var bytes = new byte[112];
            bytes[0] = 5;
            bytes[1] = 3; // Confidence + Tip Switch.
            bytes[2] = 15;
            bytes[6] = 30;
            bytes[8] = 40;
            bytes[14] = (byte)pressure;
            bytes[108] = 1;
            bytes[111] = (byte)(pressed ? 1 : 0);
            return bytes;
        }

        private static void TestParsing()
        {
            var report = Report(110, true);
            var f = RawPadInput.Parse(report, 0, FirstDevice, true);
            Assert(f != null && f.Valid && f.Button && f.Count == 1, "single valid pressed contact");
            Assert(f.Id == 15 && f.X == 30 && f.Y == 40 && f.Pressure == 110, "v2.3 single contact offsets");
            Assert(f.Device == FirstDevice && f.Bluetooth, "device attribution");
            var joined = new byte[224];
            Buffer.BlockCopy(report, 0, joined, 0, 112);
            Buffer.BlockCopy(Report(23, false), 0, joined, 112, 112);
            f = RawPadInput.Parse(joined, 112, SecondDevice, false);
            Assert(f != null && !f.Button && !f.Bluetooth && f.Pressure == 23 && f.Device == SecondDevice, "second report in a batch");
            report[108] = 2; report[1] = 1; report[22] = 3; report[23] = 4; report[35] = 189;
            f = RawPadInput.Parse(report, 0, FirstDevice, true);
            Assert(f.Valid && f.Count == 1 && f.Id == 4 && f.Pressure == 189, "ignore inactive slot before live contact");
            report[1] = 3;
            f = RawPadInput.Parse(report, 0, FirstDevice, true);
            Assert(!f.Valid && f.Count == 2, "reject two simultaneous fingers");
            report[108] = 1; report[20] = 6;
            Assert(!RawPadInput.Parse(report, 0, FirstDevice, true).Valid, "reject palm even if marked confident");
            report[20] = 0; report[1] = 2;
            Assert(!RawPadInput.Parse(report, 0, FirstDevice, true).Valid, "reject low confidence contact");
            report[108] = 6;
            Assert(!RawPadInput.Parse(report, 0, FirstDevice, true).Valid, "reject impossible slot count");
            report[0] = 4;
            Assert(RawPadInput.Parse(report, 0, FirstDevice, true) == null, "ignore unrelated report ID");
            Assert(RawPadInput.Parse(report, 1, FirstDevice, true) == null, "ignore truncated report");
        }

        private static GestureAction Step(Gesture gesture, PadFrame frame, int dx, int dy)
        {
            return gesture.Update(frame, 160, 18, 500 + dx, 200 + dy);
        }

        private static PadFrame Press(int pressure)
        {
            return RawPadInput.Parse(Report(pressure, true), 0, FirstDevice, true);
        }

        private static void TestGestures()
        {
            var g = new Gesture();
            var f = Press(95);
            Assert(Step(g, f, 0, 0) == GestureAction.Down && g.Device == FirstDevice, "normal physical down");
            for (int i = 0; i < 60; ++i)
                if (Step(g, f, 0, 0) != GestureAction.None) throw new InvalidOperationException("long hold alone must not preview");
            f.Pressure = 159;
            Assert(Step(g, f, 0, 0) == GestureAction.None, "below threshold");
            f.Pressure = 161;
            Assert(Step(g, f, 0, 0) == GestureAction.Deep, "threshold and rise reached");
            f.Pressure = 230;
            Assert(Step(g, f, 0, 0) == GestureAction.None, "one actuation per press");
            f.Pressure = 95;
            Assert(Step(g, f, 0, 0) == GestureAction.DeepRelease, "exit deep stage while holding first click");
            var foreign = RawPadInput.Parse(Report(0, false), 0, SecondDevice, false);
            Assert(Step(g, foreign, 0, 0) == GestureAction.None && g.Device == FirstDevice, "unrelated device release");
            f.Button = false;
            Assert(Step(g, f, 0, 0) == GestureAction.Up && g.Device == IntPtr.Zero, "close while finger still touches surface");
            Assert(Step(g, f, 0, 0) == GestureAction.None, "duplicate release ignored");
            f = Press(175);
            Assert(Step(g, f, 0, 0) == GestureAction.Down, "arm on high starting pressure");
            f.Pressure = 185;
            Assert(Step(g, f, 0, 0) == GestureAction.None, "must increase from down pressure");
            f.Pressure = 200;
            Assert(Step(g, f, 0, 0) == GestureAction.Deep, "detect further pressure rise");
            f.Valid = false; f.Count = 0;
            Assert(Step(g, f, 0, 0) == GestureAction.Cancelled, "contact disappears while button remains down");
            Assert(Step(g, Press(220), 0, 0) == GestureAction.None, "no repeat until physical release");

            for (int reason = 0; reason < 4; ++reason)
            {
                g.Reset(); f = Press(100); Step(g, f, 0, 0);
                if (reason == 0) f.X += 260;
                if (reason == 1) f.Count = 2;
                if (reason == 2) ++f.Id;
                f.Pressure = 240;
                int cursorDelta = reason == 3 ? 12 : 0;
                Assert(Step(g, f, cursorDelta, 0) == GestureAction.Cancelled, "cancel drag/contact change " + reason);
                Assert(Step(g, Press(240), 0, 0) == GestureAction.None, "latch rejected gesture " + reason);
            }
            g.Reset();
            f = Press(100); f.Count = 2;
            Assert(Step(g, f, 0, 0) == GestureAction.None, "ignore multifinger press from outset");
            Assert(Step(g, Press(255), 0, 0) == GestureAction.None, "no promotion from multifinger hold");
        }

        private static void TestStrengths()
        {
            Assert(Haptics.EncodeStrength(1) == 0x040415, "official light pulse");
            Assert(Haptics.EncodeStrength(25) == 0x060617, "official medium pulse");
            Assert(Haptics.EncodeStrength(50) == 0x08081e, "official firm pulse");
            var firm = Haptics.EncodeStrength(50);
            var second = Haptics.EncodeStrength(new Preferences().Strength);
            Assert((second & 255) > (firm & 255), "default second pulse uses a higher main strength than Firm");
            uint last = 0;
            for (int i = 1; i <= 100; ++i)
            {
                uint current = Haptics.EncodeStrength(i);
                for (int bit = 0; bit <= 16; bit += 8)
                    if (((current >> bit) & 255) < ((last >> bit) & 255)) throw new InvalidOperationException("pulse strength decreases");
                last = current;
            }
            Assert(Haptics.EncodeStrength(-1) == Haptics.EncodeStrength(1) && Haptics.EncodeStrength(101) == Haptics.EncodeStrength(100),
                "out-of-range strength is bounded");
        }

        private static void TestAnonymousIdentity()
        {
            var match = new RawPadInput.AnonymousMatch();
            Assert(match.Result == IntPtr.Zero, "no anonymous match with no devices");
            match.Observe(SecondDevice, false, false);
            match.Observe(FirstDevice, true, true);
            Assert(match.Result == FirstDevice, "unique A3120 with compatible report");
            match.Observe(SecondDevice, true, false);
            Assert(match.Result == IntPtr.Zero, "non-Apple colliding report blocks attribution");
            match = new RawPadInput.AnonymousMatch();
            match.Observe(FirstDevice, true, true);
            match.Observe(SecondDevice, true, true);
            Assert(match.Result == IntPtr.Zero, "two compatible A3120 devices are ambiguous");
            match = new RawPadInput.AnonymousMatch();
            match.Observe(SecondDevice, true, false);
            match.Observe(FirstDevice, true, true);
            Assert(match.Result == IntPtr.Zero, "unknown PTP descriptor blocks attribution regardless of order");
        }

        private delegate bool EnumWindowCallback(IntPtr hwnd, IntPtr data);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowCallback callback, IntPtr data);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out uint value, int size);

        private static bool Displayed(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd)) return false;
            uint cloaked;
            return DwmGetWindowAttribute(hwnd, 14, out cloaked, sizeof(uint)) != 0 || cloaked == 0;
        }

        private static void ProtectExistingPreview()
        {
            var existing = new HashSet<int>();
            foreach (var process in Process.GetProcessesByName("PowerToys.Peek.UI"))
            {
                using (process) existing.Add(process.Id);
            }
            bool visible = false;
            EnumWindows(delegate(IntPtr hwnd, IntPtr unused) {
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (existing.Contains((int)pid) && Displayed(hwnd)) visible = true;
                return !visible;
            }, IntPtr.Zero);
            if (visible) throw new InvalidOperationException("Another Peek window is visible. The smoke test did not open or close any preview.");
        }

        private static void WaitFor(Func<bool> condition, int timeoutMs, string name)
        {
            var timer = Stopwatch.StartNew();
            do
            {
                Application.DoEvents();
                if (condition()) { ++checks; return; }
                Thread.Sleep(12);
            } while (timer.ElapsedMilliseconds < timeoutMs);
            throw new TimeoutException(name);
        }

        private static void RunPeekCycle(string file, string exe, bool rapidRelease)
        {
            ProtectExistingPreview();
            var opened = Stopwatch.StartNew();
            PreviewSession session = Preview.OpenFileForTest(file, exe, Console.WriteLine);
            Assert(session != null && session.ProcessId > 0, "started private Peek CLI process");
            try
            {
                using (var owned = Process.GetProcessById(session.ProcessId))
                {
                    // Acquire a handle before Close so Process.HasExited also handles a very fast launch/close.
                    IntPtr handle = owned.Handle;
                    if (!rapidRelease)
                    {
                        WaitFor(delegate { return Displayed(session.WindowHandle); }, 18000, "Peek failed to show its uncloaked window.");
                        uint pid;
                        GetWindowThreadProcessId(session.WindowHandle, out pid);
                        Assert(pid == session.ProcessId, "visible preview belongs to this session");
                        Console.WriteLine("Preview visible in {0} ms", opened.ElapsedMilliseconds);
                    }
                    var released = Stopwatch.StartNew();
                    session.Close();
                    WaitFor(delegate { return owned.HasExited; }, 8000, "The released private preview process did not exit.");
                    Console.WriteLine("{0} release closed private PID {1} in {2} ms", rapidRelease ? "Immediate" : "Visible", owned.Id, released.ElapsedMilliseconds);
                }
            }
            finally { session.Close(); }
        }

        private static void PeekSmoke(string exe)
        {
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) throw new FileNotFoundException("Pass a valid PowerToys.Peek.UI.exe path after --peek-smoke.");
            Application.EnableVisualStyles();
            using (var pump = new Control())
            {
                IntPtr handle = pump.Handle;
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                var file = Path.Combine(Path.GetTempPath(), "Trackpad Peek smoke " + Guid.NewGuid().ToString("N") + ".txt");
                try
                {
                    File.WriteAllText(file, "Trackpad Peek file preview smoke test.");
                    RunPeekCycle(file, exe, false);
                    RunPeekCycle(file, exe, true);
                }
                finally { if (File.Exists(file)) File.Delete(file); }
            }
        }

        private static void ExePreviewSmoke()
        {
            string viewer = Preview.PeekPath();
            if (string.IsNullOrEmpty(viewer)) throw new FileNotFoundException("Peek is not installed.");
            ProtectExistingPreview();
            string sample = Path.Combine(Path.GetTempPath(),"Peek-test-" + Guid.NewGuid().ToString("N") + ".exe");
            try
            {
                File.Copy(typeof(Checks).Assembly.Location,sample,false);
                using (var pump = new Control())
                {
                    IntPtr hwnd = pump.Handle;
                    var s = Preview.OpenFileForTest(sample,viewer,Console.WriteLine);
                    try
                    {
                        WaitFor(delegate { return Displayed(s.WindowHandle); },15000,"EXE info preview was not shown");
                        var window = System.Windows.Automation.AutomationElement.FromHandle(s.WindowHandle);
                        string stem = Path.GetFileNameWithoutExtension(sample);
                        WaitFor(delegate {
                            if ((window.Current.Name ?? "").IndexOf(stem,StringComparison.OrdinalIgnoreCase) >= 0) return true;
                            var nodes = window.FindAll(System.Windows.Automation.TreeScope.Descendants,System.Windows.Automation.Condition.TrueCondition);
                            foreach (System.Windows.Automation.AutomationElement node in nodes)
                                if ((node.Current.Name ?? "").IndexOf(stem,StringComparison.OrdinalIgnoreCase) >= 0) return true;
                            return false;
                        },2500,"Peek did not identify the requested executable");
                        using (var owned = Process.GetProcessById(s.ProcessId))
                        {
                            Assert(string.Equals(Path.GetFullPath(owned.MainModule.FileName),Path.GetFullPath(viewer),StringComparison.OrdinalIgnoreCase),"only Peek is the launched preview process");
                            s.Close();
                            WaitFor(delegate { return owned.HasExited; },6000,"EXE preview did not close");
                        }
                    } finally { s.Close(); }
                }
                Console.WriteLine("PASS: actual Peek displayed the temporary EXE and closed on release.");
            }
            finally { if(File.Exists(sample))File.Delete(sample); }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            TrackpadForceClick.StandalonePreview.RememberImage();
            if (args.Length == 1 && args[0].EndsWith(".waitfixture", StringComparison.Ordinal) &&
                System.IO.Path.GetFileName(args[0]).StartsWith("PreviewSync-test-", StringComparison.Ordinal))
            { System.Threading.Thread.Sleep(12000); return 0; }
            if (args.Length == 1 && args[0] == "--sync-preview")
            {
                try
                {
                    TrackpadForceClick.LocalPreviewChecks.FallbackRules();
                    TrackpadForceClick.OfficeFormChecks.Run();
                    TrackpadForceClick.PreviewSyncChecks.Run();
                    TrackpadForceClick.PreviewSyncChecks.Metafile();
                    return 0;
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && (args[0] == "--peek-buttons" || args[0] == "--peek-handoff" || args[0] == "--peek-installed"))
            {
                try
                {
                    System.Windows.Forms.Application.EnableVisualStyles();
                    if (args[0] == "--peek-buttons") TrackpadForceClick.LocalPreviewChecks.PeekMatrix();
                    else TrackpadForceClick.LocalPreviewChecks.HandoffSmoke(args[0] == "--peek-installed");
                    return 0;
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            }
            if (TrackpadForceClick.DesktopPreviewWorker.RunIfRequested(args) ||
                TrackpadForceClick.MetafilePreviewWorker.RunIfRequested(args)) return Environment.ExitCode;
            if (LocalPreviewPdf.RunWorkerIfRequested(args)) return Environment.ExitCode;
            if (LocalPreviewDwg.RunWorkerIfRequested(args)) return Environment.ExitCode;
            if (PeekWindowMask.RunGuardIfRequested(args)) return 0;
            try
            {
                if (args.Length == 4 && args[0] == "--common-picker-fixture")
                {
                    CommonPickerSmoke.ShowFixture(args[1],args[2],args[3]);
                    return 0;
                }
                if (args.Length == 3 && args[0] == "--search-preview-smoke")
                {
                    LocalPreviewChecks.SearchSmoke(args[1],args[2]);
                    return 0;
                }
                if (args.Length == 1 && args[0] == "--common-picker-smoke")
                {
                    CommonPickerSmoke.Run();
                    return 0;
                }
                if (args.Length == 1 && args[0] == "--common-picker-search-smoke")
                {
                    CommonPickerSmoke.RunSearch();
                    return 0;
                }
                if (args.Length == 2 && args[0] == "--image-limit-smoke")
                {
                    LocalPreviewChecks.ImageLimitSmoke(args[1]);
                    return 0;
                }
                if (args.Length == 2 && args[0] == "--cad-preview-smoke")
                {
                    LocalPreviewChecks.RunCadSmoke(args[1]);
                    return 0;
                }
                if (args.Length == 2 && args[0] == "--template-preview-smoke")
                {
                    LocalPreviewChecks.RunTemplateWindow(args[1]);
                    return 0;
                }
                if (args.Length == 2 && args[0] == "--dwg-cancel-smoke")
                {
                    LocalPreviewChecks.RunDwgCancellationSmoke(args[1]);
                    return 0;
                }
                if (args.Length == 2 && args[0] == "--write-network-preview-fixtures")
                {
                    LocalPreviewChecks.WriteNetworkFixtures(args[1]);
                    return 0;
                }
                if ((args.Length == 3 || args.Length == 4) && args[0] == "--network-preview-smoke")
                {
                    LocalPreviewChecks.RunNetworkSmoke(args[1], args[2], args.Length == 4 ? args[3] : null);
                    return 0;
                }
                if (args.Length == 1 && args[0] == "--network-preview-isolation")
                {
                    LocalPreviewChecks.RunNetworkIsolationSmoke();
                    return 0;
                }
                if (args.Length == 2 && args[0] == "--network-slow-read")
                {
                    LocalPreviewChecks.ReadSlowNetworkFixture(args[1]);
                    return 0;
                }
                if (args.Length == 1 && args[0] == "--common-picker-latency")
                {
                    CommonPickerSmoke.RunLatency();
                    return 0;
                }
                if (args.Length == 1 && args[0] == "--common-picker-shortcuts")
                {
                    CommonPickerSmoke.RunShortcuts();
                    return 0;
                }
                if (args.Length == 3 && args[0] == "--common-picker-restored-smoke")
                {
                    CommonPickerSmoke.RunRestored(args[1], args[2]);
                    return 0;
                }
                if (args.Length > 0 && args[0] == "--cleanup-ui")
                {
                    StartupCleanupChecks.CheckWindow(args.Length > 1 ? args[1] : null);
                    return 0;
                }
                if (args.Length > 0 && args[0] == "--layout")
                {
                    LayoutChecks.Run(args.Length > 1 ? args[1] : null);
                    return 0;
                }
                if (args.Length == 1 && args[0] == "--driver-probe")
                {
                    DriverChecks.Probe();
                    return 0;
                }
                if (args.Length == 1 && args[0] == "--driver-write-fixture")
                {
                    DriverChecks.WriteFixture();
                    return 0;
                }
                if (args.Length >= 2 && args.Length <= 3 && args[0] == "--powerpoint-preview-bench")
                {
                    LocalPreviewChecks.BenchmarkPowerPoint(args[1], args.Length == 3 ? args[2] : null);
                    return 0;
                }
                TestParsing();
                TestGestures();
                checks += GlobalFeedbackChecks.Run();
                checks += LoginStartupChecks.Run();
                checks += StartupCleanupChecks.Run();
                checks += ClickProfileChecks.Run();
                checks += CustomClickChecks.Run();
                checks += DriverChecks.Run();
                var oldPrefsXml = new System.IO.StringReader("<Preferences><Threshold>183</Threshold><Strength>55</Strength></Preferences>");
                var migrated = (Preferences)new System.Xml.Serialization.XmlSerializer(typeof(Preferences)).Deserialize(oldPrefsXml);
                Assert(migrated.ReleaseStrength == 25 && migrated.Threshold == 183 && migrated.Strength == 55,
                    "previously saved settings keep existing values and use the new release default");
                Assert(!migrated.KeepPreviewOpen && !migrated.ClosePreviewOnFocusLoss && migrated.CustomDraft != null &&
                    migrated.UsbCustom == null && migrated.BluetoothCustom == null,
                    "older saved settings keep release-to-close and use stock profiles until custom is selected");
                Assert(!migrated.RecordRecentDeepPresses && !new Preferences().RecordRecentDeepPresses,
                    "fresh and previously saved settings keep recent deep press history off");
                checks += RecentDeepPressHistoryChecks.Run();
                checks += ReleaseChecks.Run();
                checks += KeepPreviewChecks.Run();
                checks += ReleaseHapticChecks.Run();
                checks += FolderChecks.Run();
                checks += DesktopPressChecks.Run();
                checks += ExplorerPressChecks.Run();
                checks += ExplorerIdentityChecks.Run();
                checks += CommonPickerSelectionChecks.Run();
                checks += ShellItemChecks.Run();
                checks += SelectionWakeChecks.Run();
                checks += ResidentWakeChecks.Run();
                checks += SlowShellChecks.Run();
                checks += LocalPreviewChecks.RunNetwork();
                checks += LocalPreviewChecks.RunSearchLists();
                checks += LocalPreviewChecks.RunCad();
                checks += LocalPreviewChecks.RunCadViews();
                checks += LifecycleChecks.Run();
                checks += PeekImageChecks.Run();
                checks += PreviewLimitChecks.Run();
                checks += LocalPreviewChecks.Run();
                checks += LocalPreviewChecks.RunLargeOffice();
                checks += LocalPreviewChecks.RunFormattedOffice();
                checks += AddedPreviewChecks.Run();
                checks += LocalPreviewChecks.RunCloudMetadata();
                checks += PreviewDpiChecks.Run();
                checks += LocalPreviewChecks.RunIssues();
                checks += LocalPreviewChecks.RunImageLimits();
                checks += LocalPreviewChecks.RunVisio();
                checks += LocalPreviewChecks.RunTemplates();
                checks += LocalPreviewChecks.RunPowerPoint();
                var origin = new ExplorerActivation(new IntPtr(11),false,new IntPtr(22),new Point(100,100));
                Assert(origin.CanWait(24,new Point(101,100),new IntPtr(11),false,new IntPtr(22),false), "allow Explorer to activate on first press");
                Assert(origin.Accept(new PreviewTarget { Foreground = new IntPtr(11), Point = new Point(101,100) }), "dispatch immediately when original file surface is ready");
                Assert(!origin.CanWait(400,new Point(100,100),new IntPtr(11),false,new IntPtr(22),false), "bound activation retry");
                Assert(!origin.CanWait(40,new Point(120,100),new IntPtr(11),false,new IntPtr(22),false), "cancel activation retry on drag");
                Assert(!origin.CanWait(40,new Point(100,100),new IntPtr(11),false,new IntPtr(33),false), "stop retry when another app takes foreground");
                var pickerOrigin = new ExplorerActivation(new IntPtr(11), false, new IntPtr(22), new Point(100, 100), picker: true);
                Assert(pickerOrigin.CanWait(400, new Point(100, 100), new IntPtr(11), false, IntPtr.Zero, false),
                    "a newly opened picker can wait briefly for its own file view");
                Assert(!pickerOrigin.CanWait(400, new Point(100, 100), new IntPtr(11), false, new IntPtr(33), false) &&
                    !pickerOrigin.CanWait(610, new Point(100, 100), new IntPtr(11), false, IntPtr.Zero, false),
                    "picker activation times out and never follows another foreground window");
                Assert(!pickerOrigin.Accept(new PreviewTarget { Foreground = new IntPtr(11), Point = new Point(100, 100) }) &&
                    pickerOrigin.Accept(new PreviewTarget { Foreground = new IntPtr(11), CommonPicker = true,
                        ShellView = new IntPtr(33), Point = new Point(100, 100) }),
                    "a provisional picker origin can dispatch only a confirmed picker view");
                TestStrengths();
                TestAnonymousIdentity();
                Assert(WarmPeek.IsRunnerCommandLine("\"C:\\PowerToys App\\PowerToys.Peek.UI.exe\" --runner-pid 123"), "recognize resident Peek");
                Assert(!WarmPeek.IsRunnerCommandLine("\"C:\\PowerToys App\\PowerToys.Peek.UI.exe\" \"C:\\Files\\123.pdf\""), "exclude private CLI preview");
                Assert(WarmPeek.TitleMatches("sample.pdf - Peek", "sample.pdf"), "match preview caption");
                Assert(!WarmPeek.TitleMatches("sample.pdf.old - Peek", "sample.pdf"), "do not close a similarly named file");
                int count = RawPadInput.AttachedCount();
                Assert(count >= 0, "Raw Input enumeration failed");
                Console.WriteLine("A3120 devices: {0}", count);
                Console.WriteLine("Unique anonymous HID report source: {0}", RawPadInput.AnonymousSource() != IntPtr.Zero);
                Assert(!RawPadInput.IsSoleOnTransport(new IntPtr(-7), true), "never select another device's haptic endpoint");
                if (args.Length > 0)
                {
                    int runner;
                    if (args.Length == 2 && (args[0] == "--keyboard-bench" || args[0] == "--warm-bench") && int.TryParse(args[1],out runner))
                        WarmChecks.Run(runner,args[0] == "--warm-bench");
                    else if (args.Length == 1 && args[0] == "--held-explorer-smoke")
                        WarmChecks.RunHeldExplorer();
                    else if (args.Length == 1 && args[0] == "--held-rename-smoke")
                        WarmChecks.RunHeldExplorer(true);
                    else if (args.Length == 1 && (args[0] == "--explorer-views-smoke" || args[0] == "--explorer-views-baseline"))
                        WarmChecks.RunExplorerViews(args[0]=="--explorer-views-baseline");
                    else if (args.Length == 2 && args[0] == "--folder-smoke" && int.TryParse(args[1],out runner))
                        WarmChecks.RunFolder(runner);
                    else if ((args.Length == 2 || (args.Length == 3 && args[2] == "control-panel")) &&
                        args[0] == "--shell-smoke" && int.TryParse(args[1],out runner))
                        WarmChecks.RunShellItems(runner,args.Length == 3);
                    else if (args.Length == 2 && args[0] == "--selection-wake-smoke" && int.TryParse(args[1],out runner))
                        WarmChecks.RunWake(runner);
                    else if (args.Length == 1 && args[0] == "--desktop-probe")
                        DesktopPressChecks.Probe();
                    else if (args.Length == 1 && args[0] == "--exe-smoke")
                        ExePreviewSmoke();
                    else if (args.Length == 1 && args[0] == "--release-probe")
                        ReleaseProbe.Run();
                    else if (args[0] == "--peek-smoke" && args.Length <= 2)
                        PeekSmoke(args.Length == 2 ? args[1] : Preview.PeekPath());
                    else if (args.Length == 1 && args[0] == "--peek-image-smoke")
                        PeekImageChecks.Smoke();
                    else if (args.Length == 1 && args[0] == "--local-preview-smoke")
                        LocalPreviewChecks.Smoke();
                    else if (args.Length == 1 && args[0] == "--office-preview-smoke")
                        LocalPreviewChecks.FormattedOfficeWindowSmoke();
                    else if (args.Length == 1 && args[0] == "--preview-replacement-smoke")
                        LocalPreviewChecks.ReplacementSmoke();
                    else if (args.Length == 1 && args[0] == "--preview-covered-explorer")
                        WarmChecks.RunCoveredExplorerPreview();
                    else if (args.Length == 1 && args[0] == "--powerpoint-preview-smoke")
                        LocalPreviewChecks.PowerPointWindowSmoke();
                    else if (args.Length == 2 && args[0] == "--cloud-preview-smoke")
                        LocalPreviewChecks.CloudSmoke(args[1]);
                    else if (args.Length == 1 && args[0] == "--preview-focus-smoke")
                        LocalPreviewChecks.Smoke(checkForeground: true);
                    else if (args.Length == 1 && args[0] == "--preview-dpi-smoke")
                        PreviewDpiChecks.Smoke();
                    else if (args.Length == 2 && args[0] == "--capture-preview-issues")
                        LocalPreviewChecks.CaptureIssues(args[1]);
                    else if (args.Length == 2 && args[0] == "--capture-word-thumbnail")
                        LocalPreviewChecks.CaptureWordThumbnail(args[1]);
                    else if ((args.Length == 2 || args.Length == 3) && args[0] == "--capture-visio-preview")
                        LocalPreviewChecks.CaptureVisio(args[1], args.Length == 3 ? args[2] : null);
                    else if (args.Length == 1 && args[0] == "--peek-transition-smoke")
                        PeekWindowTransitionChecks.Smoke();
                    else if (args.Length == 1 && args[0] == "--peek-transition-fixture")
                        PeekWindowTransitionChecks.RunFixture();
                    else if (args[0] == "--keep-peek-smoke" && args.Length <= 2)
                        KeepPreviewChecks.PrivateSmoke(args.Length == 2 ? args[1] : Preview.PeekPath());
                    else if (args.Length == 2 && args[0] == "--keep-resident-smoke" && int.TryParse(args[1], out runner))
                        WarmChecks.RunKeepResident(runner);
                    else throw new ArgumentException("Expected --peek-smoke [exe], --peek-image-smoke, --local-preview-smoke, --office-preview-smoke, --preview-replacement-smoke, --cloud-preview-smoke <directory>, --preview-focus-smoke, --preview-dpi-smoke, --capture-preview-issues <directory>, --capture-word-thumbnail <directory>, --capture-visio-preview <directory> [file], --peek-transition-smoke, --keyboard-bench / --warm-bench / --folder-smoke <runner pid>, --layout, or --release-probe.");
                }
                Console.WriteLine("PASS ({0} checks)", checks);
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        }
    }
}
