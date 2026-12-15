using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal static class LayoutChecks
    {
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
        internal static void Run(string images)
        {
            Application.EnableVisualStyles();
            var settings = new Preferences();
            using (var form = new SettingsWindow(false, true, settings))
            {
                form.ShowInTaskbar = false; form.Opacity = 0; form.Show();
                var tabs = (TabControl)form.Controls["SettingsTabs"];
                var panel = (TableLayoutPanel)tabs.TabPages["ForceClickTab"].Controls[0].Controls[0];
                var removal = panel.Controls["RemoveStartup"] as Button;
                var notice = panel.Controls["StartupNotice"] as Label;
                if (removal == null || notice == null || !notice.Text.Contains("Program Files") ||
                    !notice.Text.Contains("README.md")) throw new InvalidDataException("Missing startup cleanup or instructions.");
                var login = panel.Controls["LoginAtStartup"] as CheckBox;
                var administrator = panel.Controls["LaunchAsAdministrator"] as CheckBox;
                if (login == null || administrator == null || panel.GetRow(administrator) != panel.GetRow(login) + 1 ||
                    !administrator.Enabled || administrator.Checked)
                    throw new InvalidDataException("The administrator option must be opt-in and appear directly below login startup.");
                CheckInterlock(panel, settings);
                CheckDriverProfileLink(form);
                foreach (int dpi in new[] { 96, 144, 192, 240, 288 })
                {
                    form.ApplyLayoutDpi(dpi, true);
                    form.PerformLayout(); Application.DoEvents();
                    var heights = panel.GetRowHeights();
                    var columns = panel.GetColumnWidths();
                    foreach (Control control in panel.Controls)
                    {
                        int row = panel.GetRow(control);
                        Rectangle bounds = control.Bounds;
                        if (bounds.Height <= 0 || bounds.Height + control.Margin.Vertical > heights[row] + 1 ||
                            bounds.Right > panel.ClientSize.Width - panel.Padding.Right + 1)
                            throw new InvalidDataException("Clipped setting at " + dpi + " dpi: " + control.Text);
                        var label = control as Label;
                        if (label != null)
                        {
                            Size want = TextRenderer.MeasureText(label.Text, label.Font, new Size(Math.Max(1,label.Width),32767),
                                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
                            if (label.Height + 2 < want.Height)
                                throw new InvalidDataException("Clipped text at " + dpi + " dpi: " + label.Text);
                        }
                        if (control is NumericUpDown && bounds.Left < panel.Padding.Left + columns[0] - 1)
                            throw new InvalidDataException("Overlapping numeric editor");
                        if (control is FlowLayoutPanel)
                            foreach (Control b in control.Controls)
                                if (b.Bounds.Right > control.Width || b.Bounds.Bottom > control.Height ||
                                    b.Width < b.GetPreferredSize(Size.Empty).Width)
                                    throw new InvalidDataException("Clipped command at " + dpi + " dpi");
                    }
                    Console.WriteLine("Layout OK @ {0}%: client {1} x {2}, content height {3}", dpi*100/96, form.ClientSize.Width, form.ClientSize.Height, panel.Height);
                    if (!String.IsNullOrEmpty(images) && dpi == 144)
                    {
                        Directory.CreateDirectory(images);
                        using (var bmp = new Bitmap(form.ClientSize.Width,panel.Height))
                        {
                            panel.DrawToBitmap(bmp,new Rectangle(0,0,panel.Width,panel.Height));
                            bmp.Save(Path.Combine(images,"settings-150.png"));
                        }
                    }
                    form.ClientSize = new Size(390 * dpi / 96, 240 * dpi / 96);
                    Application.DoEvents();
                    var viewport = (Panel)panel.Parent;
                    if (!viewport.VerticalScroll.Visible || panel.Width > viewport.ClientSize.Width + 1)
                        throw new InvalidDataException("Narrow viewport cannot scroll the complete form at " + dpi + " dpi");
                    viewport.ScrollControlIntoView(panel.GetControlFromPosition(0,panel.RowCount-1));
                    Application.DoEvents();
                    if (viewport.AutoScrollPosition.Y >= 0) throw new InvalidDataException("Bottom settings are unreachable");
                    viewport.AutoScrollPosition = Point.Empty;
                    CheckDriverLayout(form, tabs, dpi, images);
                }
                form.ApplyLayoutDpi((int)GetDpiForWindow(form.Handle), true);
                foreach (var screen in Screen.AllScreens)
                {
                    var work = screen.WorkingArea;
                    form.Bounds = new Rectangle(work.Left + work.Width / 4, work.Top + work.Height / 4,
                        work.Width / 2, work.Height / 2);
                    Application.DoEvents();
                    uint actual = GetDpiForWindow(form.Handle);
                    if (Math.Abs(form.Font.Size - 9.5f * actual / 72f) > 0.05f)
                        throw new InvalidDataException("Settings did not adopt the monitor DPI");
                    Console.WriteLine("Actual display {0}: {1} dpi", screen.DeviceName, actual);
                }
            }
        }

        private static void CheckDriverLayout(Form form, TabControl tabs, int dpi, string images)
        {
            tabs.SelectedTab = tabs.TabPages["DriverSettingsTab"];
            var driver = (DriverSettingsPage)tabs.SelectedTab.Controls[0];
            var scroller = (Panel)driver.Controls[0];
            var page = (TableLayoutPanel)scroller.Controls[0];
            var apply = DriverControl<Button>(driver, "ApplyDriver");
            var click = DriverControl<ComboBox>(driver, "NativeClick");
            var silent = DriverControl<CheckBox>(driver, "SilentClick");
            var pointer = DriverControl<ComboBox>(driver, "PointerStop");
            var pressure = DriverControl<NumericUpDown>(driver, "StopPressure");
            var size = DriverControl<NumericUpDown>(driver, "StopSize");
            var customFields = new[] { "CustomFirstStrength", "CustomThreshold", "CustomRise", "CustomSecondStrength" }
                .Select(name => DriverControl<NumericUpDown>(driver, name)).ToArray();
            var reference = DriverControl<TableLayoutPanel>(driver, "PresetReference");
            if (dpi == 96)
            {
                if (apply.Enabled || !silent.Enabled || pressure.Enabled || size.Enabled)
                    throw new InvalidDataException("Unexpected initial driver editor state.");
                var details = DriverControl<Label>(driver, "ClickProfileDetails");
                click.SelectedIndex = 0;
                silent.Checked = true;
                if (!details.Text.Contains("148") || !details.Text.Contains("00001C") || !apply.Enabled)
                    throw new InvalidDataException("The quiet preset does not show its unified pressure and feedback.");
                click.SelectedIndex = 3;
                if (silent.Checked || silent.Enabled || !apply.Enabled || !details.Text.Contains("4020FF"))
                    throw new InvalidDataException("Maximum feedback controls were not updated.");
                click.SelectedIndex = 1;
                if (silent.Checked) throw new InvalidDataException("Quiet preference carried over to a different preset.");
                click.SelectedIndex = 0;
                if (!silent.Checked) throw new InvalidDataException("The preset lost its own quiet preference.");
                click.SelectedIndex = 1;
                pointer.SelectedIndex = 2;
                if (pressure.Enabled || !size.Enabled || !apply.Enabled)
                    throw new InvalidDataException("Pointer stop controls were not updated.");
                pointer.SelectedIndex = 0;
                if (apply.Enabled || driver.Controls.Find("ButtonDisabled", true).Length != 0)
                    throw new InvalidDataException("Driver page submitted unchanged settings or can edit the physical button.");
                if (reference.Visible || customFields.Any(control => control.Visible))
                    throw new InvalidDataException("Preset exposes the custom section.");
                click.SelectedIndex = 4;
                if (silent.Enabled || !apply.Enabled || customFields.Any(control => !control.Visible || !control.Enabled))
                    throw new InvalidDataException("Editable custom mode with a matching preset waveform is unavailable.");
                customFields[1].Value = 171;
                customFields[3].Value = 74;
                click.SelectedIndex = 1;
                if (apply.Enabled || reference.Visible || customFields.Any(control => control.Visible))
                    throw new InvalidDataException("A draft custom edit affected the preset or showed its controls.");
                click.SelectedIndex = 4;
                if (customFields[1].Value != 171 || customFields[3].Value != 74)
                    throw new InvalidDataException("Custom draft was lost when switching modes.");
                Console.WriteLine("Driver setting editor and unchanged-value checks passed.");
            }

            click.SelectedIndex = 4;
            Application.DoEvents();
            if (!scroller.VerticalScroll.Visible || page.Width > scroller.ClientSize.Width + 1)
                throw new InvalidDataException("Driver page cannot scroll at " + dpi + " dpi.");
            CheckPresetReference(reference, customFields, dpi);
            scroller.ScrollControlIntoView(apply);
            Application.DoEvents();
            Point applyAt = scroller.PointToClient(apply.PointToScreen(Point.Empty));
            if (applyAt.Y < 0 || applyAt.Y + apply.Height > scroller.ClientSize.Height + 1)
                throw new InvalidDataException("Driver Apply command is unreachable at " + dpi + " dpi.");
            scroller.AutoScrollPosition = Point.Empty;

            if (!String.IsNullOrEmpty(images) && dpi == 144)
            {
                form.ClientSize = new Size(810, 810);
                Application.DoEvents();
                using (var bmp = new Bitmap(page.Width, page.Height))
                {
                    page.DrawToBitmap(bmp, new Rectangle(0, 0, page.Width, page.Height));
                    bmp.Save(Path.Combine(images, "driver-settings-150.png"));
                }
            }
            Console.WriteLine("Driver settings layout OK @ {0}%", dpi * 100 / 96);
            click.SelectedIndex = 1;
            tabs.SelectedTab = tabs.TabPages["ForceClickTab"];
        }

        private static void CheckPresetReference(TableLayoutPanel reference, NumericUpDown[] customFields, int dpi)
        {
            if (!reference.Visible || reference.PointToScreen(Point.Empty).Y <
                customFields.Max(field => field.PointToScreen(new Point(0, field.Height)).Y))
                throw new InvalidDataException("Preset reference must appear below the editable custom fields.");
            var grid = DriverControl<TableLayoutPanel>(reference, "PresetReferenceGrid");
            if (grid.Left < 0 || grid.Right > reference.ClientSize.Width + 1)
                throw new InvalidDataException("The preset reference does not fit at " + dpi + " dpi.");

            for (int i = 0; i < 4; i++)
            {
                var profile = ClickProfile.Preset(i, false);
                if (DriverControl<Label>(grid, "PresetName" + i).Text != profile.DisplayName ||
                    DriverControl<Label>(grid, "PresetThreshold" + i).Text != profile.Threshold.ToString() ||
                    DriverControl<Label>(grid, "PresetRise" + i).Text != profile.Rise.ToString())
                    throw new InvalidDataException("Displayed preset pressure does not match its profile.");
                var first = DriverControl<Label>(grid, "PresetFirstWave" + i).Text;
                var second = DriverControl<Label>(grid, "PresetSecondWave" + i).Text;
                if (!first.Contains(profile.NativePress.ToString("X6")) || !first.Contains(profile.NativeRelease.ToString("X6")) ||
                    !second.Contains(profile.DeepPress.ToString("X6")) || !second.Contains(profile.DeepRelease.ToString("X6")))
                    throw new InvalidDataException("Displayed preset waveforms do not match their profile.");
            }
            foreach (Label label in grid.Controls.OfType<Label>())
            {
                Size desired = label.GetPreferredSize(new Size(label.Width, 0));
                if (!label.Visible || label.Left < 0 || label.Right > grid.ClientSize.Width + 1 || label.Height + 2 < desired.Height)
                    throw new InvalidDataException("Preset reference text is clipped at " + dpi + " dpi: " + label.Text +
                        " (" + label.Bounds + ", grid " + grid.ClientSize + ", expected " + desired + ").");
            }
        }

        private static void CheckDriverProfileLink(SettingsWindow form)
        {
            var medium = ClickProfile.Preset(1, false);
            var quietLight = ClickProfile.Preset(0, true);
            var firm = ClickProfile.Preset(2, false);
            var initial = new DriverSettingsSnapshot(SavedProfile(medium), SavedProfile(medium), "");
            var changed = new DriverSettingsSnapshot(SavedProfile(quietLight), SavedProfile(firm), "");
            form.UpdateDriverProfiles(initial, null);
            form.UpdateDriverProfiles(changed, new DriverApplyResult(true, "test", usbReloaded: true));
            form.UpdateDriverProfiles(changed, null);
            if (form.DriverProfile(false) != quietLight || form.DriverProfile(true) != medium)
                throw new InvalidDataException("Only the reloaded transport should activate its newly saved profile.");
            form.ReconnectDriverProfile(true, changed);
            if (form.DriverProfile(false) != quietLight || form.DriverProfile(true) != firm)
                throw new InvalidDataException("A reconnection should activate the saved profile for that transport.");
            form.UpdateDriverProfiles(initial, null);

            var local = new CustomClickSettings { Threshold = 177, SecondStrength = 78 };
            form.ApplyDriverProfile(initial, new DriverApplyResult(true, "custom selection without native edits"), local, true);
            if (!local.SameValues(form.DriverProfile(false).CustomSettings) || !local.SameValues(form.DriverProfile(true).CustomSettings))
                throw new InvalidDataException("Custom choice sharing a preset waveform was not applied on both transports.");
            form.ApplyDriverProfile(initial, new DriverApplyResult(true, "unrelated driver settings"), null, false);
            if (!local.SameValues(form.DriverProfile(true).CustomSettings))
                throw new InvalidDataException("Unrelated settings discarded an active custom profile.");
            var updated = new CustomClickSettings { FirstStrength = 72, Threshold = 184, Rise = 94, SecondStrength = 65 };
            var partial = new DriverSettingsSnapshot(SavedProfile(ClickProfile.Custom(updated)), initial.Bluetooth, "");
            form.ApplyDriverProfile(partial, new DriverApplyResult(false, "USB written, not yet reloaded", usbWritten: true), updated, true);
            if (!local.SameValues(form.DriverProfile(false).CustomSettings) || !local.SameValues(form.DriverProfile(true).CustomSettings))
                throw new InvalidDataException("Partial success changed the profile before native reload or affected the other transport.");
            form.ReconnectDriverProfile(false, partial);
            if (!updated.SameValues(form.DriverProfile(false).CustomSettings) || !local.SameValues(form.DriverProfile(true).CustomSettings))
                throw new InvalidDataException("Custom calibration did not follow the correct transport on reconnect.");
            form.ApplyDriverProfile(initial, new DriverApplyResult(true, "standard mode", usbReloaded: true), null, true);
            if (form.DriverProfile(false) != medium || form.DriverProfile(true) != medium)
                throw new InvalidDataException("Reselecting a preset did not clear custom calibration from both transports.");
            Console.WriteLine("Unified profiles follow reload status and transport reconnection.");
        }

        private static DriverSettings SavedProfile(ClickProfile profile)
        {
            return new DriverSettings(new Dictionary<DriverSetting, int> {
                { DriverSetting.FeedbackClick, (int)profile.NativePress }, { DriverSetting.FeedbackRelease, (int)profile.NativeRelease }
            }, false);
        }

        private static T DriverControl<T>(Control parent, string name) where T : Control
        {
            var match = parent.Controls.Find(name, true).FirstOrDefault() as T;
            if (match == null) throw new InvalidDataException("Missing driver control " + name);
            return match;
        }

        private static void CheckInterlock(TableLayoutPanel panel, Preferences settings)
        {
            var switches = panel.Controls.OfType<CheckBox>().OrderBy(control => panel.GetRow(control)).Take(3).ToArray();
            if (switches.Length != 3) throw new InvalidDataException("Expected the master, feedback and preview switches.");
            var master = switches[0];
            var feedback = switches[1];
            var preview = switches[2];
            var keep = DriverControl<CheckBox>(panel, "KeepPreviewOpen");
            var closeOnFocusLoss = DriverControl<CheckBox>(panel, "ClosePreviewOnFocusLoss");
            if (panel.GetRow(closeOnFocusLoss) != panel.GetRow(keep) + 1 || closeOnFocusLoss.Checked || closeOnFocusLoss.Enabled)
                throw new InvalidDataException("Focus-loss closing should start off directly below the retention option.");
            Action<bool, bool, bool, string> verify = delegate(bool enabled, bool haptics, bool peek, string action)
            {
                if (master.Checked != enabled || feedback.Checked != haptics || preview.Checked != peek ||
                    settings.Enabled != enabled || settings.GlobalHaptics != haptics || settings.PreviewEnabled != peek)
                    throw new InvalidDataException("Incorrect checkbox or preferences state after " + action + ".");
            };

            verify(true, true, true, "initial load");
            if (keep.Checked || !keep.Enabled) throw new InvalidDataException("Keep-preview should start off and be editable with Preview enabled.");
            keep.Checked = true;
            if (!settings.KeepPreviewOpen) throw new InvalidDataException("Keep-preview checkbox did not update settings.");
            if (!closeOnFocusLoss.Enabled) throw new InvalidDataException("Retained previews cannot opt into focus-loss closing.");
            closeOnFocusLoss.Checked = true;
            if (!settings.ClosePreviewOnFocusLoss) throw new InvalidDataException("Focus-loss checkbox did not update settings.");
            master.Checked = false;
            verify(false, false, false, "clearing the master switch");
            if (keep.Enabled || closeOnFocusLoss.Enabled) throw new InvalidDataException("Retention settings are selectable while Preview is off.");
            preview.Checked = true;
            verify(true, false, true, "enabling preview from the off state");
            if (!keep.Enabled || !keep.Checked || !closeOnFocusLoss.Enabled || !closeOnFocusLoss.Checked)
                throw new InvalidDataException("Retention preferences were not restored.");
            keep.Checked = false;
            if (settings.KeepPreviewOpen || closeOnFocusLoss.Enabled || !settings.ClosePreviewOnFocusLoss)
                throw new InvalidDataException("Close-on-release must disable the focus-loss setting without clearing its value.");
            feedback.Checked = true;
            verify(true, true, true, "enabling feedback while preview is on");
            preview.Checked = false;
            verify(true, true, false, "disabling preview while feedback is on");
            master.Checked = false;
            feedback.Checked = true;
            verify(true, true, false, "enabling feedback from the off state");
            feedback.Checked = false;
            verify(true, false, false, "disabling the remaining feature");
            master.Checked = false;
            master.Checked = true;
            verify(true, false, false, "re-enabling the master switch");

            preview.Checked = true;
            feedback.Checked = true;
            feedback.Checked = false;
            verify(true, false, true, "disabling feedback while preview is on");
            feedback.Checked = true;
            Console.WriteLine("Settings checkbox interlock passed.");
        }
    }
}
