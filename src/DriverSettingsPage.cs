using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal sealed class DriverSettingsPage : UserControl
    {
        private const int MaximumClick = 3;
        private const int CustomClick = 4;
        private const int ExternalClick = 5;
        private const int StopByPressure = 1;
        private const int StopBySize = 2;
        private const int CustomPointerStop = 3;
        private static readonly DriverSetting[] Settings = {
            DriverSetting.FeedbackClick, DriverSetting.FeedbackRelease, DriverSetting.StopPressure, DriverSetting.StopSize,
            DriverSetting.IgnoreNearFingers, DriverSetting.IgnoreButtonFinger, DriverSetting.PalmRejection,
            DriverSetting.InvertMovement, DriverSetting.AllowNonAdminAccess
        };

        private readonly Func<bool?> preferredBluetooth;
        private readonly Func<bool?, DriverBattery> readBattery;
        private readonly Func<bool?, DriverBattery> readBatteryWithAuthorization;
        private readonly Func<IDictionary<DriverSetting, int>, DriverApplyResult> apply;
        private readonly Action<DriverSettingsSnapshot, DriverApplyResult> profileRead;
        private readonly Action<int> quietProfilesSaved;
        private readonly Func<bool, CustomClickSettings> activeCustom;
        private readonly Action<DriverSettingsSnapshot, DriverApplyResult, CustomClickSettings, bool> applyProfile;
        private readonly bool layoutOnly;
        private readonly Panel scroller = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        private readonly TableLayoutPanel page = new TableLayoutPanel {
            Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, GrowStyle = TableLayoutPanelGrowStyle.AddRows
        };
        private readonly TableLayoutPanel editor = new TableLayoutPanel {
            AutoSize = true, ColumnCount = 1, GrowStyle = TableLayoutPanelGrowStyle.AddRows
        };
        private readonly TableLayoutPanel customEditor = new TableLayoutPanel {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2,
            GrowStyle = TableLayoutPanelGrowStyle.AddRows, Visible = false
        };
        private readonly TableLayoutPanel presetReference = new TableLayoutPanel {
            Name = "PresetReference", AccessibleName = "预设档位参考", AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Visible = false
        };
        private readonly TableLayoutPanel presetGrid = new TableLayoutPanel {
            Name = "PresetReferenceGrid", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 5
        };
        private readonly Label presetNote = new Label { AutoSize = true, Name = "PresetReferenceNote",
            ForeColor = SystemColors.GrayText, Text = "最低压力和加力均用于第二段。波形上排为按下或进入，下排为松开或回落。轻、中、重档静音时只保留波形的最低字节，压力参数照旧。" };
        private readonly Label battery = new Label { AutoSize = true, Name = "DriverBattery", Text = "电量 —" };
        private readonly Label profile = new Label { AutoSize = true, Name = "DriverProfile", Text = "正在读取驱动配置…" };
        private readonly Label buttonDisabled = new Label { AutoSize = true, Visible = false, Name = "PhysicalButtonState", ForeColor = SystemColors.GrayText };
        private readonly Label status = new Label { AutoSize = true, Name = "DriverStatus", ForeColor = SystemColors.GrayText };
        private readonly Label clickDetails = new Label { AutoSize = true, Name = "ClickProfileDetails", ForeColor = SystemColors.GrayText };
        private readonly ComboBox clickMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Name = "NativeClick", AccessibleName = "两段点击档位" };
        private readonly ComboBox pointerMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Name = "PointerStop", AccessibleName = "抬手时防止光标移动" };
        private readonly NumericUpDown pressure = new NumericUpDown { Maximum = int.MaxValue, Name = "StopPressure", AccessibleName = "停止光标的压力阈值" };
        private readonly NumericUpDown size = new NumericUpDown { Maximum = int.MaxValue, Name = "StopSize", AccessibleName = "停止光标的接触面积阈值" };
        private readonly NumericUpDown customFirstStrength = CustomNumber("CustomFirstStrength", "第一段振动强度", CustomClickSettings.MaxStrength);
        private readonly NumericUpDown customThreshold = CustomNumber("CustomThreshold", "第二段最低压力", CustomClickSettings.MaxPressure);
        private readonly NumericUpDown customRise = CustomNumber("CustomRise", "第二段最小加力", CustomClickSettings.MaxRise);
        private readonly NumericUpDown customSecondStrength = CustomNumber("CustomSecondStrength", "第二段振动强度", CustomClickSettings.MaxStrength);
        private readonly CheckBox silent = new CheckBox { AutoSize = true, Name = "SilentClick", Text = "两段使用静音点击" };
        private readonly Dictionary<DriverSetting, CheckBox> switches = new Dictionary<DriverSetting, CheckBox>();
        private readonly Button refresh = new Button { AutoSize = true, Name = "RefreshBattery", Text = "刷新电量" };
        private readonly Button applyButton = new Button { AutoSize = true, Name = "ApplyDriver", Text = "应用档位和驱动设置" };
        private Dictionary<DriverSetting, int> baseline;
        private DriverSettings otherTransport;
        private CustomClickSettings baselineCustom;
        private int baselineClick;
        private bool? displayedBluetooth;
        private bool busy;
        private bool loadingFields;
        private int draftQuietMask;
        private bool batteryNeedsAuthorization;

        internal DriverSettingsPage(Func<bool?> preferredBluetooth, Func<bool?, DriverBattery> readBattery,
            Func<bool?, DriverBattery> readBatteryWithAuthorization,
            Func<IDictionary<DriverSetting, int>, DriverApplyResult> apply, bool layoutOnly,
            Action<DriverSettingsSnapshot, DriverApplyResult> profileRead, int quietProfileMask, Action<int> quietProfilesSaved,
            Func<CustomClickSettings> loadCustomDraft, Func<bool, CustomClickSettings> activeCustom,
            Action<DriverSettingsSnapshot, DriverApplyResult, CustomClickSettings, bool> applyProfile)
        {
            this.preferredBluetooth = preferredBluetooth;
            this.readBattery = readBattery;
            this.readBatteryWithAuthorization = readBatteryWithAuthorization;
            this.apply = apply;
            this.profileRead = profileRead;
            this.quietProfilesSaved = quietProfilesSaved;
            this.activeCustom = activeCustom;
            this.applyProfile = applyProfile;
            draftQuietMask = quietProfileMask;
            this.layoutOnly = layoutOnly;
            Dock = DockStyle.Fill;
            AutoScaleMode = AutoScaleMode.None;
            Controls.Add(scroller);
            scroller.Controls.Add(page);
            page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            editor.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            AddRow(page, Line(battery, refresh));
            AddRow(page, profile);
            AddRow(page, buttonDisabled);
            AddRow(page, editor);
            for (int index = 0; index <= MaximumClick; index++)
                clickMode.Items.Add(ClickProfile.Preset(index, false).DisplayName);
            clickMode.Items.Add("自定义");
            AddRow(editor, Caption("两段点击档位"));
            AddRow(editor, clickMode);
            AddRow(editor, silent);
            AddRow(editor, clickDetails);
            AddRow(editor, customEditor);
            customEditor.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            customEditor.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (var field in CustomFields())
            {
                int row = customEditor.RowCount++;
                customEditor.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                customEditor.Controls.Add(Caption(field.AccessibleName), 0, row);
                customEditor.Controls.Add(field, 1, row);
                field.ValueChanged += delegate { RefreshEditors(); };
            }
            BuildPresetReference();
            AddRow(editor, presetReference);
            LoadCustomDraft(loadCustomDraft == null ? null : loadCustomDraft());
            pointerMode.Items.AddRange(new object[] { "不处理", "按压力阈值停止", "按接触面积阈值停止", "自定义（保留当前值）" });
            AddRow(editor, Caption("抬手时防止光标移动"));
            AddRow(editor, pointerMode);
            AddRow(editor, Line(Caption("压力阈值"), pressure, Caption("接触面积阈值"), size));
            AddSwitch(DriverSetting.IgnoreNearFingers, "忽略未接触板面的手指");
            AddSwitch(DriverSetting.IgnoreButtonFinger, "按住点击时忽略按下手指的移动");
            AddSwitch(DriverSetting.PalmRejection, "开启手掌防误触");
            AddSwitch(DriverSetting.InvertMovement, "反转水平和垂直方向（倒置使用）");
            AddSwitch(DriverSetting.AllowNonAdminAccess, "允许普通权限应用与驱动通信");
            var windowsSettings = new Button { AutoSize = true, Name = "OpenWindowsTouchpadSettings", Text = "Windows 触摸板设置" };
            windowsSettings.Click += delegate { OpenLink("ms-settings:devices-touchpad"); };
            var project = new LinkLabel { AutoSize = true, Name = "DriverProject", Text = "驱动项目" };
            project.LinkClicked += delegate { OpenLink("https://github.com/vitoplantamura/MagicTrackpad2ForWindows"); };
            AddRow(page, Line(applyButton, windowsSettings, project));
            AddRow(page, status);

            clickMode.SelectedIndexChanged += delegate { RefreshClickMode(); };
            pointerMode.SelectedIndexChanged += delegate { RefreshEditors(); };
            silent.CheckedChanged += delegate {
                if (loadingFields) return;
                if (SupportsQuiet()) RememberQuiet(clickMode.SelectedIndex, silent.Checked);
                RefreshEditors();
            };
            pressure.ValueChanged += delegate { RefreshEditors(); };
            size.ValueChanged += delegate { RefreshEditors(); };
            refresh.Click += delegate { RefreshBattery(); };
            applyButton.Click += delegate { ApplyEdits(); };
            scroller.ClientSizeChanged += delegate { FitLabels(); };

            if (layoutOnly)
            {
                battery.Text = "蓝牙电量 82%";
                profile.Text = "蓝牙配置。已安装的 USB 和蓝牙驱动将共用本次改动。";
                var sample = ClickProfile.Preset(1, false);
                SetValues(new Dictionary<DriverSetting, int> {
                    { DriverSetting.FeedbackClick, (int)sample.NativePress }, { DriverSetting.FeedbackRelease, (int)sample.NativeRelease },
                    { DriverSetting.StopPressure, -1 }, { DriverSetting.StopSize, -1 }, { DriverSetting.IgnoreNearFingers, 1 },
                    { DriverSetting.IgnoreButtonFinger, 0 }, { DriverSetting.PalmRejection, 1 },
                    { DriverSetting.InvertMovement, 0 }, { DriverSetting.AllowNonAdminAccess, 0 }
                }, null);
            }
            SetDpi(96);
            RefreshEditors();
        }

        private static Label Caption(string text) { return new Label { AutoSize = true, Text = text }; }

        private void BuildPresetReference()
        {
            presetReference.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            AddRow(presetReference, Caption("预设档位参考"));
            AddRow(presetReference, presetGrid);
            AddRow(presetReference, presetNote);
            for (int column = 0; column < presetGrid.ColumnCount; column++)
                presetGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            AddPresetReferenceRow(-1, new[] { "档位", "最低压力", "加力", "一段", "二段" });
            for (int index = 0; index <= MaximumClick; index++)
            {
                var preset = ClickProfile.Preset(index, false);
                AddPresetReferenceRow(index, new[] { preset.DisplayName, preset.Threshold.ToString(), preset.Rise.ToString(),
                    string.Format("{0:X6}\n{1:X6}", preset.NativePress, preset.NativeRelease),
                    string.Format("{0:X6}\n{1:X6}", preset.DeepPress, preset.DeepRelease) });
            }
        }

        private void AddPresetReferenceRow(int index, string[] cells)
        {
            var names = new[] { "PresetName", "PresetThreshold", "PresetRise", "PresetFirstWave", "PresetSecondWave" };
            int row = presetGrid.RowCount++;
            presetGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            for (int column = 0; column < cells.Length; column++)
            {
                var label = Caption(cells[column]);
                if (index < 0) label.ForeColor = SystemColors.GrayText;
                else label.Name = names[column] + index;
                presetGrid.Controls.Add(label, column, row);
            }
        }

        private static NumericUpDown CustomNumber(string name, string label, int max)
        {
            return new NumericUpDown { Name = name, AccessibleName = label, Minimum = 1, Maximum = max, Value = 1 };
        }

        private NumericUpDown[] CustomFields()
        {
            return new[] { customFirstStrength, customThreshold, customRise, customSecondStrength };
        }

        private void LoadCustomDraft(CustomClickSettings saved)
        {
            var safe = (saved ?? new CustomClickSettings()).Sanitize();
            customFirstStrength.Value = safe.FirstStrength;
            customThreshold.Value = safe.Threshold;
            customRise.Value = safe.Rise;
            customSecondStrength.Value = safe.SecondStrength;
        }

        private static FlowLayoutPanel Line(params Control[] controls)
        {
            var line = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
            line.Controls.AddRange(controls);
            return line;
        }

        private static void AddRow(TableLayoutPanel table, Control control)
        {
            int row = table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            control.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            table.Controls.Add(control, 0, row);
        }

        private void AddSwitch(DriverSetting setting, string text)
        {
            var box = new CheckBox { AutoSize = true, Name = setting.ToString(), Text = text };
            box.CheckedChanged += delegate { RefreshEditors(); };
            switches.Add(setting, box);
            AddRow(editor, box);
        }

        internal void SetDpi(int dpi)
        {
            if (dpi < 96) dpi = 96;
            int inset = (18 * dpi + 48) / 96;
            int spacing = (5 * dpi + 48) / 96;
            page.Padding = new Padding(inset, spacing * 2, inset, spacing * 2);
            foreach (Control control in page.Controls) control.Margin = new Padding(0, spacing, 0, spacing);
            foreach (Control control in editor.Controls) control.Margin = new Padding(0, spacing, 0, spacing);
            foreach (Control control in customEditor.Controls)
            {
                control.Anchor = AnchorStyles.Left;
                control.Margin = new Padding(0, spacing / 2, spacing, spacing / 2);
            }
            foreach (Control control in presetReference.Controls) control.Margin = new Padding(0, spacing / 2, 0, spacing / 2);
            foreach (Control control in presetGrid.Controls) control.Margin = new Padding(0, spacing / 2, spacing / 2, spacing / 2);
            pressure.Width = size.Width = (84 * dpi + 48) / 96;
            foreach (var field in CustomFields()) field.Width = pressure.Width;
            foreach (Button button in new[] { refresh, applyButton }) button.Padding = new Padding(spacing, 0, spacing, 0);
            FitLabels();
        }

        private void FitLabels()
        {
            var limit = new Size(Math.Max(1, scroller.ClientSize.Width - page.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth), 0);
            foreach (Label label in new[] { battery, profile, buttonDisabled, clickDetails, status, presetNote }) label.MaximumSize = limit;
        }

        internal async void Open()
        {
            if (layoutOnly || busy) return;
            SetBusy(true);
            try
            {
                bool? preferred = preferredBluetooth() ?? await Task.Run(() => DriverDevice.DetectTransport());
                if (IsDisposed || Disposing) return;
                var custom = SelectedCustom();
                bool loadFields = baseline == null || (GetEdits(custom).Count == 0 && !ClickProfileChanged(custom));
                if (loadFields) profile.Text = "正在读取驱动配置…";
                var snapshot = await Task.Run(() => DriverSettingsStore.Read());
                if (IsDisposed || Disposing) return;
                if (profileRead != null) profileRead(snapshot, null);
                if (loadFields) status.Text = ShowSnapshot(snapshot, preferred);
                await UpdateBattery(preferred);
            }
            catch (Exception ex)
            {
                if (IsDisposed || Disposing) return;
                profile.Text = baseline == null ? "驱动配置暂不可用。" : "显示最近读取的驱动配置。";
                status.Text = "无法读取驱动设置。" + ex.Message;
            }
            finally { if (!IsDisposed && !Disposing) SetBusy(false); }
        }

        private string ShowSnapshot(DriverSettingsSnapshot snapshot, bool? preferred)
        {
            var usb = snapshot.Usb;
            var bluetooth = snapshot.Bluetooth;
            var selected = preferred == false ? usb ?? bluetooth : bluetooth ?? usb;
            if (selected == null)
            {
                baseline = null;
                otherTransport = null;
                baselineCustom = null;
                displayedBluetooth = null;
                profile.Text = "未找到可读取的 MagicTrackpad2ForWindows 驱动配置。";
                clickDetails.Text = "";
                buttonDisabled.Text = "";
                buttonDisabled.Visible = false;
                return snapshot.Error ?? "";
            }

            bool differs = usb != null && bluetooth != null && ProfilesDiffer(usb, bluetooth);
            displayedBluetooth = selected == bluetooth;
            otherTransport = displayedBluetooth.Value ? usb : bluetooth;
            profile.Text = (displayedBluetooth.Value ? "蓝牙配置。" : "USB 配置。") + (differs ? "蓝牙和 USB 配置有差异。" : "") +
                (usb != null && bluetooth != null ? "本次改动将应用到两种连接。" : "");
            buttonDisabled.Text = selected.ButtonDisabled ? "此配置关闭了物理按键。两段压感与深按预览需要物理按键。" : "";
            buttonDisabled.Visible = selected.ButtonDisabled;
            var values = new Dictionary<DriverSetting, int>();
            foreach (DriverSetting setting in Settings) values.Add(setting, selected.Get(setting));
            var customized = activeCustom == null ? null : activeCustom(displayedBluetooth.Value);
            SetValues(values, customized != null && customized.Matches(selected) ? customized : null);
            return snapshot.Error ?? "";
        }

        private static bool ProfilesDiffer(DriverSettings usb, DriverSettings bluetooth)
        {
            if (usb.ButtonDisabled != bluetooth.ButtonDisabled) return true;
            foreach (DriverSetting setting in Settings)
                if (usb.Get(setting) != bluetooth.Get(setting)) return true;
            return false;
        }

        private void SetValues(Dictionary<DriverSetting, int> values, CustomClickSettings customized)
        {
            loadingFields = true;
            try
            {
                baseline = values;
                baselineCustom = customized == null ? null : customized.Sanitize();
                var savedClick = ClickProfile.Match(unchecked((uint)values[DriverSetting.FeedbackClick]),
                    unchecked((uint)values[DriverSetting.FeedbackRelease]));
                bool external = baselineCustom == null && savedClick == null;
                if (external && clickMode.Items.Count == ExternalClick)
                    clickMode.Items.Add("驱动自定义（保留当前值）");
                else if (!external && clickMode.Items.Count > ExternalClick)
                    clickMode.Items.RemoveAt(ExternalClick);
                baselineClick = baselineCustom != null ? CustomClick : external ? ExternalClick : savedClick.Index;
                clickMode.SelectedIndex = baselineClick;
                if (baselineCustom != null) LoadCustomDraft(baselineCustom);
                if (SupportsQuiet()) RememberQuiet(savedClick.Index, savedClick.Quiet);
                silent.Checked = SupportsQuiet() && savedClick.Quiet;

                int savedPressure = values[DriverSetting.StopPressure];
                int savedSize = values[DriverSetting.StopSize];
                pointerMode.SelectedIndex = savedPressure == -1 && savedSize == -1 ? 0 :
                    savedPressure >= 0 && savedSize == -1 ? StopByPressure :
                    savedSize >= 0 && savedPressure == -1 ? StopBySize : CustomPointerStop;
                pressure.Value = Math.Max(0, savedPressure);
                size.Value = savedSize >= 0 ? savedSize : 7;
                foreach (var option in switches) option.Value.Checked = values[option.Key] != 0;
            }
            finally { loadingFields = false; }
            RefreshEditors();
        }

        private Dictionary<DriverSetting, int> GetEdits(CustomClickSettings custom)
        {
            var edits = new Dictionary<DriverSetting, int>();
            if (baseline == null) return edits;
            var click = SelectedClick();
            if (click != null || custom != null)
            {
                int down = (int)(custom != null ? custom.NativePress : click.NativePress);
                int up = (int)(custom != null ? custom.NativeRelease : click.NativeRelease);
                bool changedNative = clickMode.SelectedIndex != baselineClick ||
                    (custom != null && baselineCustom != null && custom.FirstStrength != baselineCustom.FirstStrength);
                bool otherDiffers = changedNative && otherTransport != null &&
                    (otherTransport.Get(DriverSetting.FeedbackClick) != down || otherTransport.Get(DriverSetting.FeedbackRelease) != up);
                if (otherDiffers)
                {
                    edits.Add(DriverSetting.FeedbackClick, down);
                    edits.Add(DriverSetting.FeedbackRelease, up);
                }
                else AddPair(edits, DriverSetting.FeedbackClick, down, DriverSetting.FeedbackRelease, up);
            }
            int pointer = pointerMode.SelectedIndex;
            if (pointer >= 0 && pointer < CustomPointerStop)
            {
                AddPair(edits, DriverSetting.StopPressure, pointer == StopByPressure ? (int)pressure.Value : -1,
                    DriverSetting.StopSize, pointer == StopBySize ? (int)size.Value : -1);
            }
            foreach (var option in switches)
            {
                if (option.Value.Checked != (baseline[option.Key] != 0)) edits.Add(option.Key, option.Value.Checked ? 1 : 0);
            }
            return edits;
        }

        private bool ClickProfileChanged(CustomClickSettings custom)
        {
            if (baseline == null) return false;
            if (clickMode.SelectedIndex != baselineClick) return true;
            if (custom != null) return !custom.SameValues(baselineCustom);
            var click = SelectedClick();
            return click != null && (baseline[DriverSetting.FeedbackClick] != (int)click.NativePress ||
                baseline[DriverSetting.FeedbackRelease] != (int)click.NativeRelease);
        }

        private void AddPair(Dictionary<DriverSetting, int> edits, DriverSetting first, int firstValue, DriverSetting second, int secondValue)
        {
            if (baseline[first] == firstValue && baseline[second] == secondValue) return;
            edits.Add(first, firstValue);
            edits.Add(second, secondValue);
        }

        private void RefreshEditors()
        {
            if (loadingFields) return;
            editor.Enabled = baseline != null && !busy;
            silent.Enabled = SupportsQuiet();
            var custom = SelectedCustom();
            customEditor.Visible = custom != null;
            presetReference.Visible = custom != null;
            var click = baseline == null ? null : SelectedClick();
            clickDetails.Text = click != null
                ? string.Format("第一段随实体点击，第二段最低 {0}，另需加力 {1}。\n第二段{2}反馈（按下／回落）0x{3:X6}／0x{4:X6}",
                    click.Threshold, click.Rise, click.Quiet ? "静音" : "", click.DeepPress, click.DeepRelease)
                : custom != null ? "第一段触发阈值由设备决定，当前驱动只支持调整第一段振动。"
                : baseline != null && clickMode.SelectedIndex == ExternalClick
                    ? "保留当前驱动波形，第二段使用既有校准。" : "";
            pressure.Enabled = pointerMode.SelectedIndex == StopByPressure;
            size.Enabled = pointerMode.SelectedIndex == StopBySize;
            refresh.Enabled = !busy;
            applyButton.Enabled = !busy && (ClickProfileChanged(custom) || GetEdits(custom).Count != 0);
        }

        private bool SupportsQuiet()
        {
            return clickMode.SelectedIndex >= 0 && clickMode.SelectedIndex < MaximumClick;
        }

        private ClickProfile SelectedClick()
        {
            int index = clickMode.SelectedIndex;
            return index < 0 || index >= CustomClick ? null : ClickProfile.Preset(index, silent.Checked);
        }

        private CustomClickSettings SelectedCustom()
        {
            if (baseline == null || clickMode.SelectedIndex != CustomClick) return null;
            return new CustomClickSettings {
                FirstStrength = (int)customFirstStrength.Value, Threshold = (int)customThreshold.Value,
                Rise = (int)customRise.Value, SecondStrength = (int)customSecondStrength.Value
            };
        }

        private void RefreshClickMode()
        {
            if (loadingFields) return;
            loadingFields = true;
            try { silent.Checked = SupportsQuiet() && (draftQuietMask & (1 << clickMode.SelectedIndex)) != 0; }
            finally { loadingFields = false; }
            RefreshEditors();
        }

        private void RememberQuiet(int index, bool quiet)
        {
            int bit = 1 << index;
            draftQuietMask = quiet ? draftQuietMask | bit : draftQuietMask & ~bit;
        }

        private void SetBusy(bool value)
        {
            busy = value;
            RefreshEditors();
        }

        private async void RefreshBattery()
        {
            if (layoutOnly || busy) return;
            SetBusy(true);
            try { await UpdateBattery(preferredBluetooth() ?? displayedBluetooth, batteryNeedsAuthorization); }
            catch (Exception ex) { if (!IsDisposed && !Disposing) battery.Text = "无法读取电量。" + ex.Message; }
            finally { if (!IsDisposed && !Disposing) SetBusy(false); }
        }

        private async Task UpdateBattery(bool? preferred, bool authorize = false)
        {
            try
            {
                var reading = await Task.Run(() => (authorize ? readBatteryWithAuthorization : readBattery)(preferred));
                if (IsDisposed || Disposing) return;
                batteryNeedsAuthorization = reading.NeedsAuthorization;
                refresh.Text = batteryNeedsAuthorization ? "授权读取电量…" : "刷新电量";
                string connection = reading.Bluetooth ? "蓝牙" : "USB";
                battery.Text = reading.Percent >= 0 ? connection + "电量 " + reading.Percent + "%" : "电量暂不可用";
                if (!String.IsNullOrEmpty(reading.Detail)) battery.Text += " · " + reading.Detail;
            }
            catch (Exception ex) { if (!IsDisposed && !Disposing) battery.Text = "无法读取电量。" + ex.Message; }
        }

        private async void ApplyEdits()
        {
            if (layoutOnly || busy) return;
            var custom = SelectedCustom();
            var edits = GetEdits(custom);
            bool profileChanged = ClickProfileChanged(custom);
            if (edits.Count == 0 && !profileChanged) return;
            SetBusy(true);
            status.Text = "正在应用档位和驱动设置…";
            try
            {
                var result = edits.Count == 0 ? new DriverApplyResult(true, "已保存手感档位。") : await Task.Run(() => apply(edits));
                if (IsDisposed || Disposing) return;
                status.Text = result.Message;
                var snapshot = await Task.Run(() => DriverSettingsStore.Read());
                if (IsDisposed || Disposing) return;
                if (applyProfile != null) applyProfile(snapshot, result, custom, profileChanged);
                if (result.Saved && quietProfilesSaved != null) quietProfilesSaved(draftQuietMask);
                string readError = result.Saved ? ShowSnapshot(snapshot, preferredBluetooth() ?? displayedBluetooth) : snapshot.Error;
                if (!String.IsNullOrEmpty(readError)) status.Text += Environment.NewLine + readError;
            }
            catch (Exception ex) { if (!IsDisposed && !Disposing) status.Text = "应用驱动设置失败。" + ex.Message; }
            finally { if (!IsDisposed && !Disposing) SetBusy(false); }
        }

        private void OpenLink(string target)
        {
            try { using (Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })) { } }
            catch (Exception ex) { status.Text = "无法打开链接。" + ex.Message; }
        }
    }
}
