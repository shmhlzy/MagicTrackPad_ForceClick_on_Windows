using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal sealed partial class SettingsWindow
    {
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
        private readonly TabControl settingsTabs = new TabControl { Dock = DockStyle.Fill, Name = "SettingsTabs" };
        private readonly TabPage forceTab = new TabPage("两段压感与预览") { Name = "ForceClickTab" };
        private readonly TabPage driverTab = new TabPage("驱动设置") { Name = "DriverSettingsTab" };
        private DriverSettingsPage driverPage;
        private readonly Panel viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        private readonly TableLayoutPanel grid = new TableLayoutPanel {
            Dock = DockStyle.Top, ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            GrowStyle = TableLayoutPanelGrowStyle.AddRows
        };
        private readonly Label heading = new Label { Text = "两段压感" };
        private readonly Label hint = new Label { Text = "单指按下后继续加力，即可进入第二段。" };
        private readonly Label clickProfileStatus = new Label { Name = "ActiveClickProfile" };
        private readonly FlowLayoutPanel commands = new FlowLayoutPanel {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = Padding.Empty
        };
        private readonly Button testPulse = new Button { Text = "试振第二段", AutoSize = true };
        private readonly CheckBox closePreviewOnFocusLoss = new CheckBox {
            Name = "ClosePreviewOnFocusLoss", Text = "预览窗口失去焦点时关闭", AutoSize = true
        };
        private readonly CheckBox recordRecentDeepPresses = new CheckBox {
            Name = "RecordRecentDeepPresses", Text = "记录最近深按", AutoSize = true
        };
        private readonly Button recentPresses = new Button {
            Name = "RecentDeepPresses", Text = "最近深按记录", AutoSize = true
        };
        private int layoutDpi;
        private Font bodyFont, headingFont;

        private void ShowRecentPresses()
        {
            if (!pressHistory.Enabled) return;
            var work = Screen.FromControl(this).WorkingArea;
            using (var dialog = new Form { Text="最近深按记录", StartPosition=FormStartPosition.CenterParent,
                ShowInTaskbar=false, MinimizeBox=false, AutoScaleMode=AutoScaleMode.None, Font=Font,
                ClientSize=new Size(Math.Min(Dip(580),work.Width*4/5),Math.Min(Dip(340),work.Height*3/4)) })
            {
                var details = new TextBox { Dock=DockStyle.Fill, ReadOnly=true, Multiline=true,
                    ScrollBars=ScrollBars.Vertical, BackColor=SystemColors.Window,
                    Text=pressHistory.Count==0 ? "目前没有深按记录。" :
                        string.Join(Environment.NewLine + Environment.NewLine,pressHistory.ToArray()) };
                dialog.Controls.Add(details);
                details.SelectionStart=details.TextLength;
                dialog.Shown += delegate { details.SelectionLength=0; details.ScrollToCaret(); };
                dialog.ShowDialog(this);
            }
        }

        private void BuildSettingsLayout()
        {
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Controls.Add(settingsTabs);
            settingsTabs.TabPages.Add(forceTab);
            settingsTabs.TabPages.Add(driverTab);
            forceTab.Controls.Add(viewport);
            viewport.Controls.Add(grid);
            driverPage = new DriverSettingsPage(delegate { return hasFrame ? (bool?)lastBluetooth : null; },
                DriverDevice.ReadBattery, DriverSettingsApply.ReadBattery, DriverSettingsApply.Apply, layoutOnly, UpdateDriverProfiles,
                prefs.QuietProfileMask, delegate(int mask) { prefs.QuietProfileMask = mask; QueueSave(); },
                delegate { return prefs.CustomDraft; }, SavedCustom, ApplyDriverProfile);
            driverTab.Controls.Add(driverPage);
            settingsTabs.SelectedIndexChanged += delegate {
                if (settingsTabs.SelectedTab == driverTab) driverPage.Open();
            };
            AddSettingRow(heading);
            hint.ForeColor = SystemColors.GrayText;
            AddSettingRow(hint);
            AddSettingRow(enabled);
            AddSettingRow(globalHaptics);
            AddSettingRow(previewEnabled);
            AddSettingRow(keepPreviewOpen);
            AddSettingRow(closePreviewOnFocusLoss);
            AddSettingRow(clickProfileStatus);
            AddSettingRow(device);
            AddSettingRow(live);
            pressureBar.Maximum = 255;
            AddSettingRow(pressureBar);
            AddSettingRow(access);
            AddSettingRow(recordRecentDeepPresses);
            commands.Controls.Add(authorize); commands.Controls.Add(testPulse); commands.Controls.Add(recentPresses);
            AddSettingRow(commands);
            AddSettingRow(startup);
            AddSettingRow(startAsAdministrator);
            AddSettingRow(new Label { Name = "StartupNotice", ForeColor = SystemColors.GrayText,
                Text = "自启和管理员授权会留下启动项、计划任务或 Program Files 副本。移动或删除前请先移除。旧版清理见 README.md。" });
            AddSettingRow(removeStartup);
            removeStartup.Anchor = AnchorStyles.Left;
            status.ForeColor = SystemColors.GrayText;
            AddSettingRow(status);
        }

        private void AddSettingRow(Control control)
        {
            int index = grid.RowCount++;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var label = control as Label;
            if (label != null) { label.AutoSize = true; label.TextAlign = ContentAlignment.MiddleLeft; }
            control.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            grid.Controls.Add(control, 0, index);
        }

        private int Dip(int n) { return Math.Max(0, (n * layoutDpi + 48) / 96); }

        // Use a single DIP baseline on startup and monitor changes. Fixed pixel row
        // heights truncate native edits and Chinese text at 150% or larger.
        internal void ApplyLayoutDpi(int dpi, bool fitWindow)
        {
            dpi = dpi > 0 ? dpi : 96;
            var oldBody = bodyFont; var oldHeading = headingFont;
            layoutDpi = dpi;
            SuspendLayout(); grid.SuspendLayout();
            bodyFont = new Font("Microsoft YaHei UI", 9.5f * dpi / 72f, FontStyle.Regular, GraphicsUnit.Pixel);
            headingFont = new Font("Microsoft YaHei UI", 16f * dpi / 72f, FontStyle.Bold, GraphicsUnit.Pixel);
            Font = bodyFont; heading.Font = headingFont;
            settingsTabs.Padding = new Point(Dip(12), Dip(4));
            driverPage.SetDpi(dpi);
            grid.Padding = new Padding(Dip(22), Dip(14), Dip(22), Dip(14));
            foreach (Control c in grid.Controls)
            {
                int gap = c == heading ? 1 : c == hint || c == pressureBar || c == commands ? 12 : 6;
                int indent = c == closePreviewOnFocusLoss ? Dip(18) : 0;
                c.Margin = new Padding(indent, Dip(2), 0, Dip(gap));
            }
            removeStartup.Padding = new Padding(Dip(10), Dip(3), Dip(10), Dip(3));
            pressureBar.Height = Dip(10);
            foreach (Button b in commands.Controls)
            {
                b.AutoSizeMode = AutoSizeMode.GrowAndShrink;
                b.Padding = new Padding(Dip(10), Dip(3), Dip(10), Dip(3));
                b.Margin = new Padding(0, 0, Dip(8), Dip(2));
            }
            if (fitWindow)
            {
                var work = Screen.FromHandle(Handle).WorkingArea;
                MinimumSize = new Size(Math.Min(Dip(385), work.Width), Math.Min(Dip(240), work.Height));
                ClientSize = new Size(Math.Min(Dip(540), Math.Max(1, work.Width - Dip(32))),
                    Math.Min(Dip(570), Math.Max(1, work.Height - Dip(70))));
            }
            else MinimumSize = new Size(Dip(385), Dip(240));
            grid.ResumeLayout(true); ResumeLayout(true);
            if (fitWindow)
            {
                var area = Screen.FromHandle(Handle).WorkingArea;
                int maxHeight = area.Height - (Height - ClientSize.Height) - Dip(16);
                int tabStripHeight = settingsTabs.Height - settingsTabs.DisplayRectangle.Height;
                ClientSize = new Size(ClientSize.Width, Math.Min(Math.Max(Dip(240), maxHeight), grid.PreferredSize.Height + tabStripHeight + Dip(23)));
                Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
            }
            if (oldHeading != null) oldHeading.Dispose();
            if (oldBody != null) oldBody.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                if (headingFont != null) headingFont.Dispose();
                if (bodyFont != null) bodyFont.Dispose();
            }
        }
    }
}
