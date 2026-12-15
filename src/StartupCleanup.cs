using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace TrackpadForceClick
{
    internal sealed class CleanupPlan
    {
        internal bool OwnsManual;
        internal readonly List<string> Items = new List<string>();
        internal readonly List<string> Skipped = new List<string>();
        private readonly List<string> identities = new List<string>();
        private readonly List<Action> actions = new List<Action>();

        internal void Add(string label, string identity, Action remove)
        {
            Items.Add(label);
            identities.Add(label + "\0" + identity);
            actions.Add(remove);
        }

        internal void Skip(string reason) { Skipped.Add(reason); }

        internal string Digest()
        {
            using (var sha = SHA256.Create())
            {
                var bytes = Encoding.UTF8.GetBytes(string.Join("\0\0", identities));
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
            }
        }

        internal void Execute(string expected)
        {
            if (expected != Digest()) throw new IOException("检查后项目有变动，请重新检查。");
            var errors = new List<string>();
            for (int i = 0; i < actions.Count; i++)
            {
                try { actions[i](); }
                catch (Exception ex) { errors.Add(Items[i] + "  " + ex.Message); }
            }
            if (errors.Count > 0) throw new IOException(string.Join("\r\n", errors));
        }
    }

    internal sealed class CleanupReview
    {
        internal readonly CleanupPlan User = new CleanupPlan();
        internal CleanupPlan Protected = new CleanupPlan();
        internal bool CanRemove { get { return User.Items.Count + Protected.Items.Count > 0; } }
        internal bool HasWarnings { get { return User.Skipped.Count + Protected.Skipped.Count > 0; } }

        internal string Summary()
        {
            var lines = User.Items.Concat(Protected.Items).Select(s => "•  " + s).ToList();
            if (lines.Count == 0) lines.Add("当前便携包没有可移除的启动项、授权或副本。");
            if (HasWarnings)
            {
                lines.Add("\r\n以下项目将保留");
                lines.AddRange(User.Skipped.Concat(Protected.Skipped));
            }
            return string.Join("\r\n", lines);
        }
    }

    internal static partial class LoginStartup
    {
        private const string ApprovalKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        private const string CleanupArgument = "--remove-startup";

        internal static bool IsOwnedCommand(string package, string command)
        {
            return !string.IsNullOrEmpty(package) &&
                string.Equals(command, "\"" + package + "\" --tray", StringComparison.OrdinalIgnoreCase);
        }

        private static string RegistryIdentity(RegistryValue value)
        {
            var data = value.Value as byte[];
            return value.Kind + "/" + (data == null ? Convert.ToString(value.Value) : Convert.ToBase64String(data));
        }

        private static void IncludeValue(CleanupPlan plan, string text, string key, string name, RegistryValue value)
        {
            string id = RegistryIdentity(value);
            plan.Add(text, key + "/" + name + "/" + id, delegate {
                var now = ReadValue(key, name);
                if (now.Value == null) return;
                if (RegistryIdentity(now) != id || (key == ApprovalKey && ReadValue(RunKey, name).Value != null))
                    throw new IOException("登记已变动，未删除。");
                if (key == SettingsKey && ElevatedLoginTask.HasManualTask(CurrentSid()))
                    throw new IOException("手动任务仍存在，已保留管理员启动偏好。");
                WriteValue(key, name, new RegistryValue());
            });
        }

        internal static CleanupReview Inspect()
        {
            var report = new CleanupReview();
            var plan = report.User;
            try
            {
                var run = ReadValue(RunKey, StartupName);
                if (run.Kind == RegistryValueKind.String && IsOwnedCommand(StartupPackage.Executable, run.Value as string))
                {
                    IncludeValue(plan, "登录启动  " + run.Value, RunKey, StartupName, run);
                    // StartupApproved has no path. Only associate it with a verified Run command.
                    var state = ReadValue(ApprovalKey, StartupName);
                    if (state.Kind == RegistryValueKind.Binary && state.Value is byte[])
                        IncludeValue(plan, "任务管理器中的启动状态", ApprovalKey, StartupName, state);
                    else if (state.Value != null) plan.Skip("启动状态格式无法确认。");
                }
                else if (run.Value != null)
                    plan.Skip("同名启动命令与本包不符，已保留该命令及启动状态。");
            }
            catch (Exception ex) { plan.Skip("无法读取登录启动项，" + ex.Message); }
            report.Protected = ElevatedLoginTask.InspectProtected(CurrentSid());
            try
            {
                // The per-user preference has no path of its own. Never adopt an orphan flag.
                var pref = ReadValue(SettingsKey, AdministratorValue);
                if (pref.Value != null)
                {
                    if (report.Protected.OwnsManual && pref.Kind == RegistryValueKind.DWord && Enabled(pref))
                        IncludeValue(plan, "本包的管理员启动偏好", SettingsKey, AdministratorValue, pref);
                    else plan.Skip("管理员启动偏好无法归属到当前包，请按 README.md 核对。");
                }
            }
            catch (Exception ex) { plan.Skip("无法读取管理员启动偏好，" + ex.Message); }
            return report;
        }

        // The elevated helper accepts only the caller's SID and a digest, never a product selector.
        // It never accepts a file path, task name, registry path or command.
        private static bool RunCleanupHelper(string[] args)
        {
            Environment.ExitCode = WrongAccount;
            if (args.Length != 3 || !MatchesElevatedAccount(args[1]) || args[2].Length != 64) return true;
            try
            {
                var fresh = ElevatedLoginTask.InspectProtected(args[1]);
                if (fresh.Digest() != args[2]) { Environment.ExitCode = 4; return true; }
                fresh.Execute(args[2]);
                Environment.ExitCode = 0;
            }
            catch (Exception e) { Debug.WriteLine(e); Environment.ExitCode = UpdateFailed; }
            return true;
        }

        internal static async Task RemoveAsync(CleanupReview confirmed)
        {
            string expected = confirmed.Protected.Digest();
            var fresh = await Task.Run(() => Inspect());
            if (fresh.Protected.Digest() != expected || fresh.User.Digest() != confirmed.User.Digest())
                throw new IOException("启动项或副本有变动，请重新检查。");
            var failures = new List<string>();
            if (confirmed.Protected.Items.Count > 0)
            {
                if (!IsAdministrator)
                {
                    string args = CleanupArgument + " " + CurrentSid() + " " + expected;
                    using (var process = StartElevated(StartupPackage.Executable, args, true))
                    {
                        await Task.Run(() => process.WaitForExit());
                        if (process.ExitCode == WrongAccount) throw new IOException("请用当前 Windows 账户授权。");
                        if (process.ExitCode == 4) throw new IOException("管理员检查结果有变化，请重新检查。");
                        if (process.ExitCode != 0) failures.Add("部分任务或副本未移除。请先退出占用它们的托盘程序，再重试。");
                    }
                }
                else
                {
                    try { await Task.Run(() => fresh.Protected.Execute(expected)); }
                    catch (Exception ex) { failures.Add(ex.Message); }
                }
            }
            try { await Task.Run(() => fresh.User.Execute(confirmed.User.Digest())); }
            catch (Exception ex) { failures.Add(ex.Message); }
            if (failures.Count > 0) throw new IOException(string.Join("\r\n", failures));
        }
    }
}
