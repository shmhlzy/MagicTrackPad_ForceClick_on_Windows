using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace TrackpadForceClick
{
    internal static class StartupCleanupChecks
    {
        private static void Require(bool ok, string detail)
        {
            if (!ok) throw new InvalidDataException("Startup cleanup: " + detail);
        }

        internal static int Run()
        {
            int count = 0;
            const string package = @"C:\portable folder\当前版本\TrackpadForceClick.exe";
            string command = "\"" + package + "\" --tray";
            Require(LoginStartup.IsOwnedCommand(package, command), "exact package");
            Require(LoginStartup.IsOwnedCommand(package, command.ToUpperInvariant()), "Windows path comparison");
            foreach (string invalid in new[] { null, "", command + " --extra", command.Replace(".exe", "2.exe"),
                command.Replace("C:\\", ""), command.Replace("当前版本", "历史版本"), command.Replace("C:", "D:"),
                command.Replace("--tray", "--scheduled-manual"), command.Replace("TrackpadForceClick", "UnifiedPeek"),
                command.Replace("TrackpadForceClick","SurfacePenPeek"), command.Replace("TrackpadForceClick","KeyboardPeek"),
                command.Replace("TrackpadForceClick","TrackpadPeek") })
            {
                Require(!LoginStartup.IsOwnedCommand(package, invalid), "foreign Run command");
                ++count;
            }
            count += 2;
            var plan = new CleanupPlan();
            int attempts = 0;
            plan.Add("changed", "A", delegate { attempts++; throw new IOException("busy"); });
            plan.Add("other", "B", delegate { attempts++; });
            try { plan.Execute(new CleanupPlan().Digest()); } catch (IOException) { }
            Require(attempts == 0, "refuse stale confirmation");
            bool partial = false;
            try { plan.Execute(plan.Digest()); } catch (IOException ex) { partial = ex.Message.Contains("busy"); }
            Require(partial && attempts == 2, "report partial failure");
            const string sid = "S-1-5-21-12345-67890-11111-1001";
            foreach (var kind in new[] { ElevatedTaskKind.Logon, ElevatedTaskKind.Manual })
            {
                string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "TrackpadForceClick Login Startup", sid, new string('a',64), "TrackpadForceClick.exe");
                string xml = ElevatedLoginTask.BuildTaskXml(sid,file,kind,package).Replace("<Enabled>true","<Enabled>false");
                string matched;
                string dir = Path.GetDirectoryName(file);
                Require(ElevatedLoginTask.MatchesTask(xml,sid,kind,out matched), "recognize disabled task");
                Require(ElevatedLoginTask.IsCurrentRegistration(xml,matched,package,dir), "matched current package and runtime");
                Require(!ElevatedLoginTask.IsCurrentRegistration(xml,matched,package.Replace("当前版本","旧版"),dir),
                    "identical program in another portable folder");
                Require(!ElevatedLoginTask.IsCurrentRegistration(xml,matched,package,dir.Replace(new string('a',64),new string('b',64))),
                    "different program with same display version at same path");
                Require(!ElevatedLoginTask.IsCurrentRegistration(ElevatedLoginTask.BuildTaskXml(sid,file,kind),
                    matched,package,dir), "no source, no ownership");
                Require(!ElevatedLoginTask.MatchesTask(xml.Replace("TrackpadForceClick","UnifiedPeek"),sid,kind,out matched),
                    "standalone never managed");
                Require(!ElevatedLoginTask.MatchesTask(xml.Replace("HighestAvailable","LeastPrivilege"),
                    sid,kind,out matched), "foreign task");
                count += 7;
            }
            foreach (bool zip in new[] { false,true })
                count += CheckCopy(zip);
            return count + 2;
        }

        private static int CheckCopy(bool zip)
        {
            // Synthetic files only, in a fresh per-test directory inside the build tree.
            string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "copy-check-" + Guid.NewGuid().ToString("N"));
            string[] names = { "TrackpadForceClick.exe", "ACadSharp.dll",
                "System.Buffers.dll","System.Memory.dll","System.Numerics.Vectors.dll",
                "System.Runtime.CompilerServices.Unsafe.dll",@"tools\7-Zip\7z.exe",@"tools\7-Zip\7z.dll" };
            var selected = names.Take(zip ? 8 : 6).ToArray();
            var hashes = new StringBuilder();
            string dir;
            using (var sha = SHA256.Create())
            {
                foreach (string name in selected)
                    hashes.Append(BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(name))));
                string id = BitConverter.ToString(sha.ComputeHash(Encoding.ASCII.GetBytes(hashes.ToString()))).Replace("-","").ToLowerInvariant();
                dir = Path.Combine(root,id);
            }
            foreach (string name in selected)
            {
                string file = Path.Combine(dir,name);
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllBytes(file, Encoding.UTF8.GetBytes(name));
            }
            Action<string> check = path => Require(path == dir || path.StartsWith(dir + "\\",StringComparison.Ordinal), "outside fixture");
            string otherId = new string('c',64);
            string otherDir = Path.Combine(root,otherId);
            Directory.CreateDirectory(otherDir);
            string untouched = Path.Combine(otherDir,"TrackpadForceClick.exe");
            File.WriteAllText(untouched,"other version");
            bool blocked = false;
            try { ElevatedLoginTask.DeleteCopy(dir,otherId,check,check); } catch (IOException) { blocked = true; }
            Require(blocked && selected.All(name => File.Exists(Path.Combine(dir,name))),"only the selected digest");
            Action delete = () => ElevatedLoginTask.DeleteCopy(dir,Path.GetFileName(dir),check,check);
            Action refuse = () => {
                bool refused = false;
                try { delete(); } catch (IOException) { refused = true; }
                Require(refused && selected.All(name => File.Exists(Path.Combine(dir,name))), "preserve whole set");
            };
            string extra = Path.Combine(dir,"keep.txt");
            File.WriteAllText(extra,"not ours");
            refuse();
            Require(File.ReadAllText(extra) == "not ours","foreign data");
            File.Delete(extra);
            string exe = Path.Combine(dir,selected[0]);
            File.AppendAllText(exe,"changed");
            refuse();
            File.WriteAllBytes(exe,Encoding.UTF8.GetBytes(selected[0]));
            using (File.Open(Path.Combine(dir,selected.Last()),FileMode.Open,FileAccess.Read,FileShare.Read)) refuse();
            delete();
            Require(!Directory.Exists(dir),"fixture removed");
            Require(File.ReadAllText(untouched) == "other version","no siblings removed");
            File.Delete(untouched);
            Directory.Delete(otherDir,false);
            Directory.Delete(root,false);
            return 7;
        }

        internal static void CheckWindow(string folder)
        {
            Application.EnableVisualStyles();
            Control.CheckForIllegalCrossThreadCalls = true;
            int removals = 0;
            bool sample = true;
            foreach (int dpi in new[] {96,144,192,240,288})
            using (var font = new Font("Microsoft YaHei UI", 13f * dpi / 96,GraphicsUnit.Pixel))
            using (var window = new StartupCleanupWindow(font,new Rectangle(0,0,1366*dpi/96,740*dpi/96), () => {
                var r = new CleanupReview();
                if (sample) r.User.Add("本包的管理员启动偏好  LaunchAsAdministrator","test",delegate { removals++; });
                return r;
            }))
            {
                sample = true;
                window.ShowInTaskbar = false;
                window.Opacity = 0;
                window.Show();
                var inventory = (TextBox)window.Controls.Find("StartupInventory",true)[0];
                var package = (TextBox)window.Controls.Find("CleanupPackage",true)[0];
                var refresh = (Button)window.Controls.Find("RefreshStartup",true)[0];
                Require(package.ReadOnly && package.Text == StartupPackage.Executable &&
                    window.Controls.Find("CleanupProgram",true).Length == 0, "one read-only package path");
                var remove = (Button)window.Controls.Find("RemoveReviewed",true)[0];
                Action wait = delegate {
                    for (int i=0; i<300 && !refresh.Enabled; ++i) { Application.DoEvents(); Thread.Sleep(5); }
                    Application.DoEvents();
                    Require(refresh.Enabled && inventory.Height >= font.Height*4 && inventory.Bottom < remove.Parent.Top + remove.Top &&
                        remove.Right <= remove.Parent.ClientSize.Width, "dialog layout " + dpi + " " + inventory.Bounds + " " + remove.Parent.Bounds + " " + remove.Bounds);
                };
                Application.DoEvents();
                wait();
                Require(remove.Enabled && inventory.Text.Contains("LaunchAsAdministrator"),"review");
                if (folder != null && dpi == 144)
                {
                    Directory.CreateDirectory(folder);
                    using (var bitmap = new Bitmap(window.Width,window.Height))
                    {
                        window.DrawToBitmap(bitmap, new Rectangle(Point.Empty,bitmap.Size));
                        bitmap.Save(Path.Combine(folder,"Cleanup.png"));
                    }
                }
                sample = false;
                refresh.PerformClick();
                wait();
                Require(!remove.Enabled && !inventory.Text.Contains("LaunchAsAdministrator") && removals == 0,"read only");
                window.Close();
            }
            Console.WriteLine("Cleanup dialog passed at five font scales.");
        }
    }
}
