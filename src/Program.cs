using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using System.Xml.Serialization;
using Microsoft.Win32;

[assembly: AssemblyTitle("Trackpad ForceClick")]
[assembly: AssemblyProduct("Trackpad ForceClick")]
[assembly: AssemblyDescription("妙控板两段压感、文件预览与驱动设置")]
[assembly: AssemblyVersion("2.6.5.0")]
[assembly: AssemblyFileVersion("2.6.5.0")]
[assembly: AssemblyInformationalVersion("2.6.5")]

namespace TrackpadForceClick
{
    internal static class Program
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint RegisterWindowMessage(string name);
        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
        internal const string ProductName = "妙控板两段压感";
        private const string TrayMutexName = @"Local\TrackpadForceClick.Tray.v1";
        internal static readonly uint Reveal = RegisterWindowMessage("TrackpadForceClick.ShowSettings.V1");
        internal static readonly uint RevealLegacy = RegisterWindowMessage("TrackpadPeek.ShowSettings.V1");

        [STAThread]
        private static void Main(string[] args)
        {
            StandalonePreview.RememberImage();
            if (DesktopPreviewWorker.RunIfRequested(args) || MetafilePreviewWorker.RunIfRequested(args)) return;
            if (LocalPreviewPdf.RunWorkerIfRequested(args)) return;
            if (LocalPreviewDwg.RunWorkerIfRequested(args)) return;
            if (Haptics.RunHelperIfRequested(args)) return;
            if (DriverSettingsApply.RunHelperIfRequested(args)) return;
            string executable = Application.ExecutablePath;
            try { StartupPackage.Initialize(executable, args); }
            catch (Exception ex)
            {
                if (Array.IndexOf(args, "--tray") < 0)
                    MessageBox.Show("无法确认当前便携包，请按 README.md 核对启动任务。\n" + ex.Message,
                        ProductName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                Environment.ExitCode = 3;
                return;
            }
            if (LoginStartup.RunHelperIfRequested(args, executable)) return;
            if ((args.Length == 1 && args[0] == "--cleanup") ||
                (args.Length == 0 && (Control.ModifierKeys & Keys.Shift) != 0))
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var font = new Font("Microsoft YaHei UI", 10F))
                using (var dialog = new StartupCleanupWindow(font, Screen.PrimaryScreen.WorkingArea, LoginStartup.Inspect))
                {
                    dialog.StartPosition = FormStartPosition.CenterScreen;
                    dialog.ShowInTaskbar = true;
                    Application.Run(dialog);
                }
                return;
            }
            bool manuallyConfirmed = args.Length > 0 && args[0] == LoginStartup.ManualArgument;
            if (manuallyConfirmed &&
                (args.Length != 2 || !LoginStartup.MatchesElevatedAccount(args[1])))
            {
                MessageBox.Show("请用当前 Windows 登录账户确认管理员启动。若要以普通权限打开设置，请在授权窗口选择取消。",
                    ProductName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (args.Length > 0 && args[0] == LoginStartup.ScheduledManualArgument &&
                (args.Length != 1 || !LoginStartup.IsScheduledManualAllowed(executable))) return;
            bool trayOnly = Array.IndexOf(args, "--tray") >= 0;
            if (TrayAlreadyRunning())
            {
                RevealRunningTray(trayOnly);
                return;
            }
            string startupStatus = null;
            if (manuallyConfirmed)
            {
                try { startupStatus = LoginStartup.AuthorizeManualTask(executable); }
                catch (Exception e)
                {
                    startupStatus = "本次已以管理员身份启动。未能保存双击授权：" + e.Message;
                }
            }
            try
            {
                bool preferAdministrator = !trayOnly && !LoginStartup.IsAdministrator && LoginStartup.ReadManualElevation();
                if (LoginStartup.UseManualElevation(trayOnly, LoginStartup.IsAdministrator, preferAdministrator))
                {
                    LoginStartup.StartManual(executable);
                    return;
                }
            }
            catch (Win32Exception e)
            {
                startupStatus = e.NativeErrorCode == LoginStartup.CancelledByUser ?
                    "已取消管理员授权，本次以普通权限启动。" : "管理员启动失败，本次以普通权限启动：" + e.Message;
            }
            catch (InvalidOperationException e)
            {
                startupStatus = "管理员启动失败，本次以普通权限启动：" + e.Message;
            }
            RunTray(trayOnly, startupStatus);
        }

        private static bool TrayAlreadyRunning()
        {
            try { using (Mutex.OpenExisting(TrayMutexName, MutexRights.Synchronize)) return true; }
            catch (WaitHandleCannotBeOpenedException) { return false; }
            catch (UnauthorizedAccessException) { return true; }
        }

        private static void RevealRunningTray(bool trayOnly)
        {
            if (!trayOnly) PostMessage(new IntPtr(0xffff), Reveal, IntPtr.Zero, IntPtr.Zero);
        }

        private static void RunTray(bool trayOnly, string startupStatus)
        {
            bool primary;
            Mutex instance;
            try { instance = new Mutex(true, TrayMutexName, out primary); }
            catch (UnauthorizedAccessException) { RevealRunningTray(trayOnly); return; }
            using (var mutex = instance)
            {
                if (!primary)
                {
                    RevealRunningTray(trayOnly);
                    return;
                }
                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    // The original app uses this lock to register its tray listener.
                    // Share the lock so a single physical press reaches one handler.
                    bool inputAvailable;
                    Mutex inputLock;
                    try { inputLock = new Mutex(true, @"Local\TrackpadPeek.Tray.v1", out inputAvailable); }
                    catch (UnauthorizedAccessException) { inputLock = null; inputAvailable = false; }
                    using (var input = inputLock)
                    {
                        if (!inputAvailable)
                        {
                            if (!trayOnly) MessageBox.Show("妙控板深按预览正在运行。请从原版的托盘菜单退出，再启动妙控板两段压感。",
                                ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                            return;
                        }
                        try
                        {
                            using (var window = new SettingsWindow(trayOnly))
                            {
                                if (startupStatus != null) window.Report(startupStatus);
                                Application.Run(window);
                            }
                        }
                        finally { input.ReleaseMutex(); }
                    }
                }
                finally { mutex.ReleaseMutex(); }
            }
        }
    }

    public sealed class Preferences
    {
        public int Threshold = 160;
        public int Rise = 18;
        public int Strength = 60;
        public int ReleaseStrength = 25;
        public int QuietProfileMask;
        public bool Enabled = true;
        public bool GlobalHaptics = true;
        public bool PreviewEnabled = true;
        public bool KeepPreviewOpen;
        public bool ClosePreviewOnFocusLoss;
        public bool RecordRecentDeepPresses;
        public CustomClickSettings CustomDraft = new CustomClickSettings();
        public CustomClickSettings UsbCustom, BluetoothCustom;
        private static readonly string AppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        internal static readonly string Folder = Path.Combine(AppData, "TrackpadForceClick");
        private static readonly string SettingsFile = Path.Combine(Folder, "settings.xml");

        internal bool ReceivesDeepPresses { get { return Enabled && (GlobalHaptics || PreviewEnabled); } }

        internal bool PlaysSecondStage(bool previewOpening)
        {
            return Enabled && (previewOpening ? PreviewEnabled && !GlobalHaptics : GlobalHaptics);
        }

        internal static Preferences Read()
        {
            return ReadFile(SettingsFile) ?? ImportCalibration(ReadFile(Path.Combine(AppData, "TrackpadPeek", "settings.xml")));
        }

        internal static Preferences ImportCalibration(Preferences legacy)
        {
            var initial = new Preferences();
            if (legacy != null)
            {
                initial.Threshold = legacy.Threshold;
                initial.Rise = legacy.Rise;
                initial.Strength = legacy.Strength;
                initial.ReleaseStrength = legacy.ReleaseStrength;
            }
            return initial;
        }

        internal static Preferences ReadFile(string path)
        {
            try
            {
                VerifySettingsPath(path);
                using (var input = File.OpenRead(path))
                using (var reader = XmlReader.Create(input, new XmlReaderSettings {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null
                }))
                {
                    var p = (Preferences)new XmlSerializer(typeof(Preferences)).Deserialize(reader);
                    p.Threshold = Math.Min(255, Math.Max(1, p.Threshold));
                    p.Rise = Math.Min(100, Math.Max(1, p.Rise));
                    p.Strength = Math.Min(100, Math.Max(1, p.Strength));
                    p.ReleaseStrength = Math.Min(100, Math.Max(0, p.ReleaseStrength));
                    p.QuietProfileMask &= 0x07;
                    p.CustomDraft = (p.CustomDraft ?? new CustomClickSettings()).Sanitize();
                    if (p.UsbCustom != null) p.UsbCustom = p.UsbCustom.Sanitize();
                    if (p.BluetoothCustom != null) p.BluetoothCustom = p.BluetoothCustom.Sanitize();
                    if (!p.Enabled) p.GlobalHaptics = p.PreviewEnabled = false;
                    return p;
                }
            }
            catch (IOException) { }
            catch (InvalidOperationException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }
        internal void Save()
        {
            VerifySettingsPath(SettingsFile);
            Directory.CreateDirectory(Folder);
            string pending = Path.Combine(Folder, "settings-" + Guid.NewGuid().ToString("N") + ".tmp");
            bool created = false;
            try
            {
                using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    new XmlSerializer(typeof(Preferences)).Serialize(output, this);
                }
                VerifySettingsPath(SettingsFile);
                if (File.Exists(SettingsFile)) File.Replace(pending, SettingsFile, null);
                else File.Move(pending, SettingsFile);
            }
            finally
            {
                if (created)
                {
                    try { VerifySettingsPath(pending); File.Delete(pending); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        private static void VerifySettingsPath(string path)
        {
            if (!LoginStartup.IsAdministrator) return;
            for (string part = Path.GetFullPath(path); !String.IsNullOrEmpty(part); part = Path.GetDirectoryName(part))
            {
                try
                {
                    if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                        throw new UnauthorizedAccessException("管理员实例无法使用重定向的设置文件路径。");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }
    }

    internal sealed partial class SettingsWindow : Form
    {
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] private static extern bool ChangeWindowMessageFilterEx(IntPtr window, uint message, uint action, IntPtr details);
        private readonly Preferences prefs;
        private readonly ClickProfile fallbackProfile;
        private readonly ClickProfile[] driverProfiles = new ClickProfile[2];
        private readonly DriverSettings[] appliedDriverSettings = new DriverSettings[2];
        private readonly bool[] profilePendingReconnect = new bool[2];
        private readonly Gesture gesture = new Gesture();
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly System.Windows.Forms.Timer refresh = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer saveTimer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer activationRetry = new System.Windows.Forms.Timer { Interval = 32 };
        private readonly System.Windows.Forms.Timer contactWatch = new System.Windows.Forms.Timer { Interval = 120 };
        private readonly Label device = new Label(), live = new Label(), access = new Label(), status = new Label();
        private readonly ProgressBar pressureBar = new ProgressBar();
        private readonly CheckBox enabled = new CheckBox();
        private readonly CheckBox startup = new CheckBox { Name = "LoginAtStartup", Text = "登录 Windows 后在托盘启动", AutoSize = true };
        private readonly CheckBox startAsAdministrator = new CheckBox {
            Name = "LaunchAsAdministrator", Text = "以管理员身份启动", AutoSize = true
        };
        private readonly CheckBox globalHaptics = new CheckBox(), previewEnabled = new CheckBox();
        private readonly CheckBox keepPreviewOpen = new CheckBox();
        private readonly Button authorize = new Button();
        private readonly Haptics haptics;
        private PreviewSession session, retainedPreview, pendingRetainedPreview;
        private PreviewPreparation prepared;
        private IntPtr lastDevice;
        private IntPtr pickerForegroundHook;
        private Native.WinEvent pickerForegroundHandler;
        private ExplorerActivation origin;
        private PadFrame pendingDeep;
        private ClickProfile pressProfile;
        private int deepAt;
        private int pressBaseline;
        private int previousPressTick;
        private bool crossedDeep, firstAfterPause;
        private readonly RecentDeepPressHistory pressHistory;
        private bool lastBluetooth, hasFrame, exit, startHidden, ready, registered, previewSurfacePrepared;
        private readonly bool layoutOnly;
        private int pressure, maxPressure, contacts, cycle, lastProbeTick, lastAttached;
        private int lastInputTick;
        private string permission = "";
        private bool button, updatingFeatures;
        private readonly Button removeStartup = new Button {
            AutoSize = true, Name = "RemoveStartup", Text = "移除启动项与管理员授权…"
        };
        private StartupOptions appliedStartup;

        internal SettingsWindow(bool hidden, bool layoutOnly = false, Preferences settings = null)
        {
            startHidden = hidden;
            this.layoutOnly = layoutOnly;
            prefs = settings ?? Preferences.Read();
            pressHistory = new RecentDeepPressHistory(prefs.RecordRecentDeepPresses);
            fallbackProfile = ClickProfile.Fallback(prefs);
            driverProfiles[0] = driverProfiles[1] = fallbackProfile;
            Text = Program.ProductName;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(area.Left + area.Width / 2 - Width / 2, area.Top + area.Height / 2 - Height / 2);
            FormBorderStyle = FormBorderStyle.Sizable;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            haptics = new Haptics(Report);

            enabled.Text = "启用妙控板两段压感"; enabled.Checked = prefs.Enabled;
            globalHaptics.Text = "在所有应用中启用两段反馈"; globalHaptics.Checked = prefs.GlobalHaptics;
            previewEnabled.Text = "启用文件深按预览"; previewEnabled.Checked = prefs.PreviewEnabled;
            foreach (var option in new[] { enabled, globalHaptics, previewEnabled })
            {
                option.AutoSize = true;
                option.CheckedChanged += UpdateFeatures;
            }
            keepPreviewOpen.Name = "KeepPreviewOpen";
            keepPreviewOpen.Text = "松手后保留预览";
            keepPreviewOpen.AutoSize = true;
            keepPreviewOpen.Checked = prefs.KeepPreviewOpen;
            closePreviewOnFocusLoss.Checked = prefs.ClosePreviewOnFocusLoss;
            UpdatePreviewRetentionOptions();
            keepPreviewOpen.CheckedChanged += delegate {
                prefs.KeepPreviewOpen = keepPreviewOpen.Checked;
                UpdatePreviewRetentionOptions();
                if (!prefs.KeepPreviewOpen)
                {
                    CancelPendingRetainedPreview();
                    CloseRetainedPreview();
                }
                QueueSave();
            };
            closePreviewOnFocusLoss.CheckedChanged += delegate {
                prefs.ClosePreviewOnFocusLoss = closePreviewOnFocusLoss.Checked;
                if (retainedPreview != null) retainedPreview.SetCloseOnFocusLoss(prefs.ClosePreviewOnFocusLoss);
                if (pendingRetainedPreview != null) pendingRetainedPreview.SetCloseOnFocusLoss(prefs.ClosePreviewOnFocusLoss);
                QueueSave();
            };
            authorize.Text = "授权本次振动…"; authorize.AutoSize = true;
            authorize.Click += delegate { haptics.EnableSessionAccess(); };
            recordRecentDeepPresses.Checked = pressHistory.Enabled;
            recentPresses.Enabled = pressHistory.Enabled;
            recordRecentDeepPresses.CheckedChanged += delegate {
                prefs.RecordRecentDeepPresses = pressHistory.Enabled = recordRecentDeepPresses.Checked;
                recentPresses.Enabled = pressHistory.Enabled;
                QueueSave();
            };
            recentPresses.Click += delegate { ShowRecentPresses(); };
            testPulse.Click += delegate {
                if (!hasFrame) { Report("请先用妙控板移动一下指针，再试振。"); return; }
                var profile = DriverProfile(lastBluetooth);
                if (profile.CustomSettings != null) haptics.Fire(profile.CustomSettings.SecondStrength, lastBluetooth, lastDevice);
                else if (profile.Index < 0) haptics.Fire(prefs.Strength, lastBluetooth, lastDevice);
                else haptics.FireWave(profile.DeepPress, lastBluetooth, lastDevice);
            };
            removeStartup.Click += delegate {
                if (layoutOnly) return;
                using (var dialog = new StartupCleanupWindow(Font, Screen.FromControl(this).WorkingArea, LoginStartup.Inspect))
                    dialog.ShowDialog(this);
                if (!IsDisposed && !Disposing) ReadStartup();
            };
            if (!layoutOnly) ReadStartup();
            startup.Click += delegate { SetStartup(); };
            startAsAdministrator.Click += delegate { SetStartup(); };
            BuildSettingsLayout();
            if (layoutOnly)
            {
                driverProfiles[1] = ClickProfile.Preset(1, false);
                UpdateProfileLabel(true);
                device.Text = "已检测到妙控板 · 蓝牙";
                live.Text = "当前压力 255     最近按压峰值 255     触点 1     按压 第二段";
                access.Text = "蓝牙振动可用";
                status.Text = "可以在此按压观察数值。关闭设置窗口后，程序会继续在托盘运行。";
                ApplyLayoutDpi((int)GetDpiForWindow(Handle), true);
                return;
            }

            var menu = new ContextMenuStrip();
            menu.Items.Add("设置…", null, delegate { ShowSettings(); });
            var toggle = new ToolStripMenuItem("启用两段压感") { Checked = enabled.Checked };
            toggle.Click += delegate { enabled.Checked = !enabled.Checked; };
            menu.Opening += delegate { toggle.Checked = enabled.Checked; };
            menu.Items.Add(toggle);
            menu.Items.Add("授权本次振动…", null, delegate { haptics.EnableSessionAccess(); });
            menu.Items.Add("退出", null, delegate { exit = true; Close(); });
            tray.Icon = Icon; tray.Text = Text; tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { ShowSettings(); };
            tray.Visible = true;
            refresh.Interval = 180; refresh.Tick += delegate { RefreshDisplay(); };
            activationRetry.Tick += delegate { DispatchHeldDeep(); };
            contactWatch.Tick += delegate {
                if (!gesture.WaitingForHeldContact) { contactWatch.Stop(); return; }
                if (gesture.ExpireHeldContact(Environment.TickCount))
                {
                    EndPress("物理键仍按下，原手指触点持续缺失");
                }
            };
            saveTimer.Interval = 350; saveTimer.Tick += delegate { SaveNow(); };
            SystemEvents.PowerModeChanged += OnPowerChange;
            SystemEvents.SessionSwitch += OnSwitch;
            ready = true;
            var hwnd = Handle;
            pickerForegroundHandler = delegate(IntPtr hook, uint kind, IntPtr window, int obj, int child, uint thread, uint time) {
                if (!exit && prefs.Enabled && prefs.PreviewEnabled) Preview.WarmPickerDialog(window);
            };
            pickerForegroundHook = Native.SetWinEventHook(0x0003, 0x0003, IntPtr.Zero, pickerForegroundHandler, 0, 0, 0x0002);
            UpdateDriverProfiles(DriverSettingsStore.Read(), null);
            if (!registered) RegisterPad();
            lastProbeTick = unchecked(Environment.TickCount - 7000);
            refresh.Start(); RefreshDisplay();
            if (registered) RefreshFeatureStatus();
            ApplyLayoutDpi((int)GetDpiForWindow(hwnd), true);
        }
        protected override bool ShowWithoutActivation { get { return layoutOnly || base.ShowWithoutActivation; } }
        protected override void SetVisibleCore(bool value)
        {
            if (startHidden && value) { startHidden = false; value = false; }
            base.SetVisibleCore(value);
        }
        private void QueueSave() { if (ready) { saveTimer.Stop(); saveTimer.Start(); } }

        private void UpdatePreviewRetentionOptions()
        {
            keepPreviewOpen.Enabled = prefs.PreviewEnabled;
            closePreviewOnFocusLoss.Enabled = prefs.PreviewEnabled && prefs.KeepPreviewOpen;
        }

        private void UpdateFeatures(object sender, EventArgs e)
        {
            if (updatingFeatures) return;
            updatingFeatures = true;
            try
            {
                if (sender == enabled && !enabled.Checked)
                {
                    globalHaptics.Checked = false;
                    previewEnabled.Checked = false;
                }
                else if (globalHaptics.Checked || previewEnabled.Checked)
                    enabled.Checked = true;
            }
            finally { updatingFeatures = false; }

            gesture.Reset(button ? lastDevice : IntPtr.Zero);
            EndPress();
            CancelPendingRetainedPreview();
            prefs.Enabled = enabled.Checked;
            prefs.GlobalHaptics = globalHaptics.Checked;
            prefs.PreviewEnabled = previewEnabled.Checked;
            UpdatePreviewRetentionOptions();
            if (!prefs.PreviewEnabled) CloseRetainedPreview();
            if (registered) RefreshFeatureStatus();
            QueueSave();
        }

        private void RefreshFeatureStatus()
        {
            if (!prefs.ReceivesDeepPresses) { Report("两段压感与深按预览已暂停。"); return; }
            if (prefs.PreviewEnabled)
            {
                if (!previewSurfacePrepared)
                {
                    Application.Idle -= PreparePreviewSurface;
                    Application.Idle += PreparePreviewSurface;
                }
                string peekPath = Preview.PeekPath();
                if (peekPath == null) { Report("可使用内置文件预览。需要更多格式时可安装并启用 PowerToys Peek。"); return; }
                WarmPeek.Prepare(peekPath);
            }
            Report("可以在此按压观察数值。关闭设置窗口后，程序会继续在托盘运行。");
        }

        private void PreparePreviewSurface(object sender, EventArgs e)
        {
            Application.Idle -= PreparePreviewSurface;
            if (exit || !prefs.ReceivesDeepPresses || !prefs.PreviewEnabled) return;
            previewSurfacePrepared = true;
            PeekImageWindow.Prepare();
        }

        private void SaveNow()
        {
            saveTimer.Stop();
            try { prefs.Save(); } catch (Exception e) { Report("设置保存失败：" + e.Message); }
        }
        private void ReadStartup()
        {
            try { appliedStartup = LoginStartup.Read(); }
            catch (Exception e) { appliedStartup = null; status.Text = "无法读取启动设置：" + e.Message; }
            SyncStartupOptions();
        }

        private void SyncStartupOptions()
        {
            startup.Enabled = startAsAdministrator.Enabled = appliedStartup != null;
            if (appliedStartup == null) return;
            startup.Checked = appliedStartup.Logon;
            startAsAdministrator.Checked = appliedStartup.Administrator;
        }

        private async void SetStartup()
        {
            if (appliedStartup == null) return;
            var desired = new StartupOptions(startup.Checked, startAsAdministrator.Checked);
            if ((!appliedStartup.Logon && desired.Logon) || (!appliedStartup.Administrator && desired.Administrator))
            {
                string info = desired.Administrator ?
                    "管理员启动会登记计划任务，并在 Program Files 存放受保护的程序副本。覆盖升级前请先移除本包的授权。" :
                    "登录自启会在当前账户的注册表 Run 项中记录程序路径。";
                if (MessageBox.Show(this, info + "\n\n直接移动或删除会留下这些项目。请先移除启动项与管理员授权，再退出托盘。\n\n继续启用吗？",
                        "启动与权限", MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                {
                    SyncStartupOptions();
                    return;
                }
            }
            removeStartup.Enabled = startup.Enabled = startAsAdministrator.Enabled = false;
            try
            {
                var change = LoginStartup.ApplyAsync(appliedStartup, desired, Application.ExecutablePath);
                using (var notice = new CancellationTokenSource())
                {
                    bool stillWorking = await Task.WhenAny(change, Task.Delay(20000, notice.Token)) != change;
                    notice.Cancel();
                    if (stillWorking && !IsDisposed && !Disposing) Report("Windows 仍在更新启动设置，预览功能可以继续使用。");
                }
                await change;
                appliedStartup = desired;
                Report("启动设置已更新，下次启动时生效。");
            }
            catch (Win32Exception e)
            {
                Report(e.NativeErrorCode == LoginStartup.CancelledByUser ? "已取消授权，启动设置仍使用原值。" :
                    "启动设置更新失败：" + e.Message);
            }
            catch (Exception e) { Report("启动设置更新失败：" + e.Message); }
            finally { if (!IsDisposed && !Disposing) { removeStartup.Enabled = true; SyncStartupOptions(); } }
        }
        private void ShowSettings() { Show(); WindowState = FormWindowState.Normal; Activate(); }
        internal void Report(string message)
        {
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<string>(Report), message); } catch (InvalidOperationException) { }
                return;
            }
            status.Text = message;
        }
        private void RefreshDisplay()
        {
            if (!Visible && permission.Length != 0) return;
            if (unchecked(Environment.TickCount - lastProbeTick) >= 5000)
            {
                lastProbeTick = Environment.TickCount;
                permission = Haptics.Probe();
                lastAttached = RawPadInput.AttachedCount();
            }
            device.Text = !registered ? "压力监听未启动" : lastAttached == 0 && !hasFrame ? "等待连接妙控板" :
                "已检测到妙控板" + (hasFrame ? (lastBluetooth ? " · 蓝牙" : " · USB") +
                string.Format(" · 最近输入 {0} 秒前", unchecked((uint)(Environment.TickCount-lastInputTick))/1000) : "");
            string stage = gesture.IsDeep ? "第二段" : button ? "第一段" : "未按下";
            live.Text = string.Format("当前压力 {0}     最近按压峰值 {1}     触点 {2}     按压 {3}", pressure, maxPressure, contacts, stage);
            UpdateProfileLabel(lastBluetooth || !hasFrame);
            pressureBar.Value = Math.Max(0, Math.Min(255, pressure));
            access.Text = haptics.SessionAccessActive ? "本次会话已授权振动" : permission;
            authorize.Enabled = !haptics.SessionAccessActive && (!lastBluetooth || permission != "蓝牙振动可用");
        }

        internal ClickProfile DriverProfile(bool bluetooth) { return driverProfiles[bluetooth ? 1 : 0]; }

        private CustomClickSettings SavedCustom(bool bluetooth) { return bluetooth ? prefs.BluetoothCustom : prefs.UsbCustom; }

        private void UpdateProfileLabel(bool bluetooth)
        {
            var profile = pressProfile ?? DriverProfile(bluetooth);
            clickProfileStatus.Text = string.Format("{0}{1} · 二段门槛 {2}，加力 {3}", profile.DisplayName,
                profile.Quiet ? " · 静音" : "", profile.Threshold, profile.Rise);
            if (profilePendingReconnect[bluetooth ? 1 : 0]) clickProfileStatus.Text += " · 重连后换档";
        }

        internal void UpdateDriverProfiles(DriverSettingsSnapshot snapshot, DriverApplyResult result)
        {
            UpdateTransportProfile(0, snapshot.Usb, result, result != null && result.UsbReloaded);
            UpdateTransportProfile(1, snapshot.Bluetooth, result, result != null && result.BluetoothReloaded);
            UpdateProfileLabel(lastBluetooth || !hasFrame);
        }

        internal void ApplyDriverProfile(DriverSettingsSnapshot snapshot, DriverApplyResult result, CustomClickSettings custom, bool changed)
        {
            if (changed)
            {
                var settings = custom == null ? null : custom.Sanitize();
                bool usb = snapshot.Usb != null && (result.Saved || result.UsbWritten) && (settings == null || settings.Matches(snapshot.Usb));
                bool bluetooth = snapshot.Bluetooth != null && (result.Saved || result.BluetoothWritten) && (settings == null || settings.Matches(snapshot.Bluetooth));
                if (usb || bluetooth)
                {
                    if (usb) prefs.UsbCustom = settings;
                    if (bluetooth) prefs.BluetoothCustom = settings;
                    if (settings != null) prefs.CustomDraft = settings;
                    QueueSave();
                }
            }
            UpdateDriverProfiles(snapshot, result);
        }

        internal void ReconnectDriverProfile(bool bluetooth, DriverSettingsSnapshot snapshot)
        {
            profilePendingReconnect[bluetooth ? 1 : 0] = false;
            UpdateDriverProfiles(snapshot, null);
        }

        private void UpdateTransportProfile(int index, DriverSettings saved, DriverApplyResult result, bool reloaded)
        {
            if (saved == null) return;
            var custom = SavedCustom(index == 1);
            var selected = custom != null && custom.Matches(saved) ? ClickProfile.Custom(custom) :
                ClickProfile.Match(unchecked((uint)saved.Get(DriverSetting.FeedbackClick)),
                    unchecked((uint)saved.Get(DriverSetting.FeedbackRelease))) ?? fallbackProfile;
            var applied = appliedDriverSettings[index];
            bool waveformUnchanged = applied != null && applied.Get(DriverSetting.FeedbackClick) == saved.Get(DriverSetting.FeedbackClick)
                && applied.Get(DriverSetting.FeedbackRelease) == saved.Get(DriverSetting.FeedbackRelease);
            if (reloaded || waveformUnchanged) profilePendingReconnect[index] = false;
            else if (result != null) profilePendingReconnect[index] = true;
            if (!profilePendingReconnect[index])
            {
                driverProfiles[index] = selected;
                appliedDriverSettings[index] = saved;
            }
        }

        private void FireDeepPress(ClickProfile profile, PadFrame frame)
        {
            if (profile.CustomSettings != null) haptics.FirePress(profile.CustomSettings.SecondStrength, frame.Bluetooth, frame.Device);
            else if (profile.Index < 0) haptics.FirePress(prefs.Strength, frame.Bluetooth, frame.Device);
            else haptics.FirePressWave(profile.DeepPress, frame.Bluetooth, frame.Device);
        }
        private void RegisterPad()
        {
            try { RawPadInput.Register(Handle); registered = true; }
            catch (Exception e) { registered = false; Report("压力监听启动失败：" + e.Message); }
        }
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Accept only the settings-reveal notification from a normal double-click.
            if (!layoutOnly && LoginStartup.IsAdministrator && Program.Reveal != 0)
                ChangeWindowMessageFilterEx(Handle, Program.Reveal, 1, IntPtr.Zero);
            if (ready) RegisterPad();
        }
        private void OnPowerChange(object sender, PowerModeChangedEventArgs e)
        {
            DispatchReset(e.Mode == PowerModes.Resume);
        }
        private void OnSwitch(object sender, SessionSwitchEventArgs e) { DispatchReset(false); }
        private void DispatchReset(bool register)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(new Action(delegate { ResetCycle(); if (register) RegisterPad(); })); } catch (InvalidOperationException) { }
        }
        private void CloseRetainedPreview()
        {
            var old = retainedPreview;
            retainedPreview = null;
            if (old != null) old.Close();
        }

        private void CancelPendingRetainedPreview()
        {
            var old = pendingRetainedPreview;
            pendingRetainedPreview = null;
            if (old != null) old.Close();
        }

        private void PromoteRetainedPreview(PreviewSession next)
        {
            CloseRetainedPreview();
            retainedPreview = next;
        }

        private void EndPress(string endReason = "开始下一次按压或输入状态已重置", bool preservePreview = false)
        {
            int endedAt = pressHistory.HasPending ? Environment.TickCount : 0;
            contactWatch.Stop();
            StopActivationWait();
            cycle++; haptics.Cancel();
            if (prepared != null) { prepared.Cancel(); prepared = null; }
            var old = session; session = null;
            bool retained = preservePreview && old != null && old.KeepAfterRelease(prefs.ClosePreviewOnFocusLoss);
            if (retained)
            {
                if (old.AwaitingRetainedPresentation) pendingRetainedPreview = old;
                else PromoteRetainedPreview(old);
            }
            else if (old != null) old.Close();
            if (pressHistory.HasPending)
            {
                string result = old != null ? old.DescribeAtEnd() : origin == null ? "无预览请求" : "尚未提交给 Peek";
                if (retained) result += " 已保留此预览。";
                string where = !prefs.PreviewEnabled ? "两段反馈" : origin == null ? "其他窗口" :
                    origin.IsDesktopSurface ? "桌面" : origin.IsPickerSurface ? "系统文件对话框" :
                    origin.Search != SearchSource.None ? origin.Search.ToString() : "资源管理器";
                pressHistory.Complete(endedAt, where, maxPressure, endReason, result);
            }
            else pressHistory.CancelPending();
            origin = null;
            pressProfile = null;
        }
        private void ResetCycle()
        {
            gesture.Reset(); EndPress(); CancelPendingRetainedPreview();
        }
        private void StopActivationWait() { activationRetry.Stop(); pendingDeep = null; }

        private void DispatchHeldDeep()
        {
            PadFrame frame = pendingDeep;
            int elapsed = unchecked(Environment.TickCount - deepAt);
            if (frame == null || origin == null || !prefs.Enabled || !prefs.PreviewEnabled || !gesture.IsDeep || gesture.Device != frame.Device ||
                Control.ModifierKeys != Keys.None || (GetAsyncKeyState(2) & 0x8000) != 0)
            {
                StopActivationWait(); return;
            }
            if ((uint)elapsed >= origin.WaitLimitMs)
            {
                StopActivationWait(); Report("已识别重按，未能及时确认按下位置所在的文件列表。"); return;
            }
            if (gesture.WaitingForHeldContact) return;
            var target = origin.CaptureTarget();
            if (target != null)
            {
                StopActivationWait();
                int ticket = ++cycle;
                var profile = pressProfile ?? DriverProfile(frame.Bluetooth);
                PreviewSession previous = retainedPreview;
                PreviewSession opening = null;
                Action replacePrevious = previous == null ? null : (Action)delegate {
                    if (retainedPreview == previous) CloseRetainedPreview();
                };
                opening = Preview.TryOpen(target, prepared, Report, delegate {
                    if (opening != null && pendingRetainedPreview == opening && !opening.AwaitingRetainedPresentation)
                    {
                        pendingRetainedPreview = null;
                        PromoteRetainedPreview(opening);
                    }
                    if (cycle == ticket && prefs.Enabled && prefs.PreviewEnabled)
                    {
                        gesture.HoldThroughContactGap();
                        if (gesture.IsDeep && !gesture.WaitingForHeldContact && prefs.PlaysSecondStage(true))
                            FireDeepPress(profile, frame);
                    }
                }, replacePrevious);
                session = opening;
                if (session != null) prepared = null;
            }
            else if (origin.StillWaitingForActivation(elapsed))
            {
                if (!activationRetry.Enabled) activationRetry.Start();
            }
            else
            {
                StopActivationWait();
                Report("已识别重按，指针或活动视图已离开开始按压的位置。");
            }
        }
        private void OnFrame(PadFrame f)
        {
            if (prefs.ReceivesDeepPresses && gesture.Device != IntPtr.Zero && gesture.Device != f.Device) return;
            bool before = button;
            hasFrame = true; lastDevice = f.Device; lastBluetooth = f.Bluetooth;
            lastInputTick = Environment.TickCount;
            pressure = f.Pressure; contacts = f.Count; button = f.Button;
            if (button) maxPressure = before ? Math.Max(maxPressure, pressure) : pressure;
            if (!prefs.ReceivesDeepPresses) return;
            Point pt = Cursor.Position;
            var profile = pressProfile ?? DriverProfile(f.Bluetooth);
            var a = gesture.Update(f, profile.Threshold, profile.Rise, pt.X, pt.Y, profile.PressureCeiling, profile.CustomSettings != null);
            if (gesture.WaitingForHeldContact) { if (!contactWatch.Enabled) contactWatch.Start(); }
            else if (contactWatch.Enabled) contactWatch.Stop();
            if (a == GestureAction.Down)
            {
                EndPress();
                CancelPendingRetainedPreview();
                pressProfile = profile;
                int now = Environment.TickCount;
                firstAfterPause = previousPressTick == 0 || unchecked((uint)(now-previousPressTick)) >= 15000;
                previousPressTick = now;
                pressHistory.Begin(now);
                pressBaseline = f.Pressure; crossedDeep = false;
                if (prefs.PreviewEnabled)
                {
                    origin = ExplorerActivation.CaptureDown(retainedPreview == null ?
                        IntPtr.Zero : retainedPreview.RetainedLocalWindowHandle);
                    if (origin != null) prepared = Preview.Prepare(origin.CaptureTarget());
                }
            }
            else if (a == GestureAction.DeepRelease)
            {
                StopActivationWait();
                // Keep Peek open at stage 1. FireRelease pairs only with an accepted
                // deep press on this device; the physical button-up has its own haptic.
                if (profile.CustomSettings != null) haptics.FireRelease(profile.CustomSettings.DeepReleaseStrength, f.Bluetooth, f.Device);
                else if (profile.Index < 0) haptics.FireRelease(prefs.ReleaseStrength, f.Bluetooth, f.Device);
                else haptics.FireReleaseWave(profile.DeepRelease, f.Bluetooth, f.Device);
            }
            else if (a == GestureAction.Up || a == GestureAction.Cancelled)
            {
                if (a == GestureAction.Up && origin != null && !crossedDeep && (firstAfterPause || maxPressure >= profile.Threshold))
                    Report(string.Format("本次为普通点按。起始压力 {0}，峰值 {1}，重按阈值 {2}，要求增量 {3}。", pressBaseline,maxPressure,profile.Threshold,profile.Rise));
                EndPress(a == GestureAction.Up ? "收到物理松键" : "触点失效或操作已取消",
                    a == GestureAction.Up && prefs.KeepPreviewOpen);
            }
            else if (a == GestureAction.Deep)
            {
                crossedDeep = true;
                if (prefs.PlaysSecondStage(false))
                {
                    gesture.HoldThroughContactGap();
                    FireDeepPress(profile, f);
                }
                else if (origin == null)
                {
                    if (Visible) Report("已识别重按。两段反馈仅随文件预览启用。");
                    return;
                }
                deepAt = Environment.TickCount;
                pressHistory.Recognize(deepAt);
                if (origin != null)
                {
                    pendingDeep = f;
                    DispatchHeldDeep();
                }
            }
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x02E0 && layoutDpi != 0)
            {
                var position = (Native.Rect)Marshal.PtrToStructure(m.LParam, typeof(Native.Rect));
                ApplyLayoutDpi((int)(m.WParam.ToInt64() & 0xffff), false);
                Rectangle recommended = Rectangle.FromLTRB(position.Left, position.Top, position.Right, position.Bottom);
                if (WindowState == FormWindowState.Normal)
                {
                    var area = Screen.FromRectangle(recommended).WorkingArea;
                    recommended.Width = Math.Min(recommended.Width, area.Width);
                    recommended.Height = Math.Min(recommended.Height, area.Height);
                    recommended.X = Math.Max(area.Left, Math.Min(area.Right - recommended.Width, recommended.X));
                    recommended.Y = Math.Max(area.Top, Math.Min(area.Bottom - recommended.Height, recommended.Y));
                }
                Bounds = recommended;
                m.Result = IntPtr.Zero;
                return;
            }
            if (ready && !exit)
            {
                try
                {
                    if ((uint)m.Msg == Program.Reveal) ShowSettings();
                    else if ((uint)m.Msg == Program.RevealLegacy)
                    {
                        ShowSettings();
                        Report("当前由妙控板两段压感处理输入。退出后可启动妙控板深按预览。");
                    }
                    else if (m.Msg == 0xFF)
                    {
                        for (var f = RawPadInput.Read(m.LParam); f != null; f = f.Next) OnFrame(f);
                    }
                    else if (m.Msg == 0xFE)
                    {
                        if (gesture.Device != IntPtr.Zero) ResetCycle();
                        if (m.WParam.ToInt32() == 2 && lastDevice == m.LParam)
                        {
                            hasFrame = button = false; contacts = pressure = 0; lastDevice = IntPtr.Zero;
                        }
                        RawPadInput.Forget(m.LParam);
                        if (m.WParam.ToInt32() == 1)
                        {
                            bool? bluetooth = RawPadInput.TransportOf(m.LParam);
                            if (bluetooth.HasValue) ReconnectDriverProfile(bluetooth.Value, DriverSettingsStore.Read());
                        }
                        lastProbeTick = unchecked(Environment.TickCount - 7000);
                    }
                }
                catch (Exception e) { ResetCycle(); Report("设备或预览暂不可用：" + e.Message); }
            }
            base.WndProc(ref m);
        }
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exit && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
            exit = true;
            if (saveTimer.Enabled) SaveNow();
            Application.Idle -= PreparePreviewSurface;
            if (pickerForegroundHook != IntPtr.Zero)
            {
                Native.UnhookWinEvent(pickerForegroundHook);
                pickerForegroundHook = IntPtr.Zero;
            }
            pickerForegroundHandler = null;
            SystemEvents.PowerModeChanged -= OnPowerChange;
            SystemEvents.SessionSwitch -= OnSwitch;
            ResetCycle(); CloseRetainedPreview(); PeekImageWindow.Shutdown(); refresh.Stop(); tray.Visible = false;
            haptics.Dispose(); tray.Dispose(); saveTimer.Dispose(); refresh.Dispose(); activationRetry.Dispose(); contactWatch.Dispose();
            base.OnFormClosing(e);
        }
    }
}
