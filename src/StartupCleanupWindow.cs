using System;
using System.ComponentModel;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal sealed class StartupCleanupWindow : Form
    {
        private readonly TextBox package = new TextBox { Name = "CleanupPackage", Dock = DockStyle.Top,
            AccessibleName = "当前便携包路径", ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical,
            WordWrap = true, TabStop = false, Text = StartupPackage.Executable };
        private readonly TextBox inventory = new TextBox { Name = "StartupInventory", Dock = DockStyle.Fill,
            ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, AccessibleName = "当前账户检查结果" };
        private readonly Button remove = new Button { Name = "RemoveReviewed", AutoSize = true, ForeColor = Color.Firebrick,
            Text = "移除所列项目", Enabled = false };
        private readonly Button refresh = new Button { AutoSize = true, Name = "RefreshStartup", Text = "重新检查" };
        private readonly Button close = new Button { AutoSize = true, DialogResult = DialogResult.Cancel, Text = "关闭" };
        private readonly Label status = new Label { AutoSize = true, Dock = DockStyle.Fill };
        private CleanupReview review;
        private bool working;
        private readonly Func<CleanupReview> inspect;

        internal StartupCleanupWindow(Font font, Rectangle area, Func<CleanupReview> inspect)
        {
            this.inspect = inspect;
            Text = "移除当前便携包的启动项与管理员授权";
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            AutoScaleMode = AutoScaleMode.None;
            Font = font;
            MinimizeBox = MaximizeBox = false;
            BackColor = SystemColors.Window;
            ForeColor = SystemColors.WindowText;
            int unit = Font.Height;
            MinimumSize = new Size(Math.Min(area.Width,unit * 23),Math.Min(area.Height,unit * 18));
            ClientSize = new Size(Math.Min(area.Width - 2*unit, unit*34),Math.Min(area.Height - 4*unit,unit*23));
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6,
                AutoScroll = true, Padding = new Padding(unit) };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            for (int i=0; i<6; ++i) grid.RowStyles.Add(i == 3 ?
                new RowStyle(SizeType.Percent,100) : new RowStyle(SizeType.AutoSize));
            var note = new Label { AutoSize = true, Dock = DockStyle.Fill, Text =
                "只移除当前账户下这个便携包的启动项、授权和受保护副本。其他设置、驱动和蓝牙振动授权都会保留。" };
            var help = new Label { AutoSize = true, Dock = DockStyle.Fill, ForeColor = SystemColors.GrayText, Text =
                "副本被占用时，请退出托盘，按住 Shift 双击本包的 TrackpadForceClick.exe 再试。清理旧版本或已删除的便携包，请看 README.md 中的手动清理步骤。" };
            inventory.MinimumSize = new Size(0,unit*4);
            inventory.Margin = new Padding(0,unit/3,0,unit/2);
            package.Height = unit * 2 + unit / 2;
            package.Margin = new Padding(0,unit/2,0,unit/2);
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true,
                Margin = new Padding(0,unit/2,0,0), FlowDirection = FlowDirection.RightToLeft, WrapContents = true };
            buttons.Controls.AddRange(new Control[] { close, remove, refresh });
            grid.Controls.Add(note,0,0);
            grid.Controls.Add(package,0,1);
            grid.Controls.Add(status,0,2);
            grid.Controls.Add(inventory,0,3);
            grid.Controls.Add(help,0,4);
            grid.Controls.Add(buttons,0,5);
            Controls.Add(grid);
            CancelButton = close;
            refresh.Click += delegate { Check(false); };
            Shown += delegate { Check(false); };
            remove.Click += delegate {
                if (working || review == null || !review.CanRemove) return;
                string prompt = "确认移除当前便携包的所列项目？\n\n" + StartupPackage.Executable +
                    "\n\n以后需要自启或管理员启动时，可以在本包中重新开启。";
                if (MessageBox.Show(this,prompt,Text,MessageBoxButtons.YesNo,MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) == DialogResult.Yes) Check(true);
            };
            FormClosing += delegate(object sender, FormClosingEventArgs args) {
                if (working && args.CloseReason == CloseReason.UserClosing) args.Cancel = true;
            };
            foreach (Button button in buttons.Controls)
                button.Padding = new Padding(unit/2,unit/6,unit/2,unit/6);
        }

        private void Check(bool apply)
        {
            if (working) return;
            // The host may be pumping messages without an installed WinForms dispatcher.
            var previous = System.Threading.SynchronizationContext.Current;
            if (previous is WindowsFormsSynchronizationContext) { UpdateList(apply); return; }
            System.Threading.SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            try { UpdateList(apply); }
            finally { System.Threading.SynchronizationContext.SetSynchronizationContext(previous); }
        }

        private async void UpdateList(bool apply)
        {
            working = true;
            remove.Enabled = refresh.Enabled = close.Enabled = false;
            status.Text = apply ? "正在移除并复查…" : "正在检查，尚未更改任何项目…";
            string error = null;
            if (apply)
            {
                try { await LoginStartup.RemoveAsync(review); }
                catch (Win32Exception e) { error = e.NativeErrorCode == LoginStartup.CancelledByUser ?
                    "已取消授权，未移除任何项目。" : e.Message; }
                catch (Exception e) { error = e.Message; }
            }
            review = null;
            try
            {
                review = await Task.Run(inspect);
                if (IsDisposed || Disposing) return;
                bool incomplete = review.CanRemove || review.HasWarnings;
                status.Text = error != null ? "操作未完成，请查看下方复查结果。" :
                    apply ? (incomplete ? "已复查，请核对下方保留的项目。" : "已移除并复查。可以从托盘退出了。") :
                    review.CanRemove ? "确认后将移除以下项目" : "检查完成";
                status.ForeColor = error != null || review.HasWarnings ? Color.Firebrick : SystemColors.WindowText;
                inventory.Text = (error == null ? "" : error + "\r\n\r\n") + review.Summary();
                inventory.Select(0,0);
                inventory.ScrollToCaret();
            }
            catch (Exception e)
            {
                if (IsDisposed || Disposing) return;
                status.Text = "检查未完成";
                inventory.Text = (error == null ? "" : error + "\r\n") + e.Message;
            }
            finally
            {
                working = false;
                if (!IsDisposed && !Disposing)
                {
                    refresh.Enabled = close.Enabled = true;
                    remove.Enabled = review != null && review.CanRemove;
                }
            }
        }
    }
}
