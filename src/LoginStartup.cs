using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace TrackpadForceClick
{
    internal enum LoginStartupMode { Off, Ordinary, Elevated }

    internal sealed class StartupOptions
    {
        internal readonly bool Logon, Administrator;

        internal StartupOptions(bool logon, bool administrator)
        {
            Logon = logon;
            Administrator = administrator;
        }

        internal LoginStartupMode Mode
        {
            get { return !Logon ? LoginStartupMode.Off : Administrator ? LoginStartupMode.Elevated : LoginStartupMode.Ordinary; }
        }
    }

    internal static partial class LoginStartup
    {
        internal const int CancelledByUser = 1223;
        internal const string ManualArgument = "--elevated-launch";
        internal const string ScheduledManualArgument = ElevatedLoginTask.ManualArgument;
        private const string ConfigureArgument = "--configure-login-startup";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string StartupName = "TrackpadForceClick";
        private const string SettingsKey = @"Software\TrackpadForceClick";
        private const string AdministratorValue = "LaunchAsAdministrator";
        private const int WrongAccount = 2, UpdateFailed = 3;

        internal static readonly bool IsAdministrator = IsAdministratorToken();

        private static bool IsAdministratorToken()
        {
            using (var identity = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        private static string CurrentSid()
        {
            using (var identity = WindowsIdentity.GetCurrent())
                return identity.User.Value;
        }

        internal static bool MatchesElevatedAccount(string sid)
        {
            return IsAdministrator && String.Equals(sid, CurrentSid(), StringComparison.Ordinal);
        }

        internal static bool UseManualElevation(bool trayOnly, bool isAdmin, bool preferAdmin)
        {
            return !trayOnly && !isAdmin && preferAdmin;
        }

        internal static bool ReadManualElevation()
        {
            try
            {
                return Enabled(ReadValue(SettingsKey, AdministratorValue)) &&
                    ElevatedLoginTask.Exists(CurrentSid(), ElevatedTaskKind.Manual, StartupPackage.Executable);
            }
            catch (COMException) { return false; }
            catch (IOException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (System.Security.SecurityException) { return false; }
        }

        internal static void StartManual(string executable)
        {
            string sid = CurrentSid();
            try
            {
                if (ElevatedLoginTask.RunManual(sid, executable)) return;
            }
            catch (COMException e) { Debug.WriteLine(e); }
            catch (UnauthorizedAccessException e) { Debug.WriteLine(e); }
            catch (IOException e) { Debug.WriteLine(e); }
            catch (InvalidOperationException e) { Debug.WriteLine(e); }
            using (StartElevated(executable, ManualArgument + " " + sid, false)) { }
        }

        internal static bool IsScheduledManualAllowed(string executable)
        {
            if (!IsAdministrator || !ReadManualElevation()) return false;
            try { return ElevatedLoginTask.IsProtectedManualLaunchForUser(CurrentSid(), executable); }
            catch (IOException e) { Debug.WriteLine(e); return false; }
            catch (UnauthorizedAccessException e) { Debug.WriteLine(e); return false; }
        }

        internal static string AuthorizeManualTask(string executable)
        {
            if (!ReadManualElevation()) return null;
            string sid = CurrentSid();
            ElevatedLoginTask.VerifyExistingTasks(sid, true);
            ElevatedLoginTask.Register(sid, executable, ElevatedTaskKind.Manual);
            try
            {
                if (ElevatedLoginTask.Exists(sid))
                    ElevatedLoginTask.Register(sid, executable);
            }
            catch (Exception e)
            {
                Debug.WriteLine(e);
                return "已保存双击启动授权。登录启动任务更新失败：" + e.Message;
            }
            return "已保存管理员启动授权，以后双击可直接启动。";
        }

        internal static StartupOptions ReadOptions(bool elevatedTask, bool registryRun, bool manualElevation)
        {
            return new StartupOptions(elevatedTask || registryRun, elevatedTask || manualElevation);
        }

        internal static StartupOptions Read()
        {
            var run = ReadValue(RunKey, StartupName);
            bool manual = ReadManualElevation();
            return ReadOptions(HasElevatedTask(CurrentSid(), manual, StartupPackage.Executable),
                run.Kind == RegistryValueKind.String && IsOwnedCommand(StartupPackage.Executable, run.Value as string), manual);
        }

        private static bool HasElevatedTask(string sid, bool mayHaveElevatedStartup, string package = null)
        {
            try { return ElevatedLoginTask.Exists(sid, ElevatedTaskKind.Logon, package); }
            catch (COMException) { if (mayHaveElevatedStartup) throw; return false; }
            catch (UnauthorizedAccessException) { if (mayHaveElevatedStartup) throw; return false; }
        }

        internal static async Task ApplyAsync(StartupOptions prior, StartupOptions desired, string executable)
        {
            string sid = CurrentSid();
            if (IsAdministrator || !NeedsConfigurationElevation(prior, desired))
            {
                await Task.Run(delegate { Apply(desired, executable, sid); });
                return;
            }

            string command = ConfigureArgument + (desired.Logon ? " 1" : " 0") +
                (desired.Administrator ? " 1 " : " 0 ") + sid;
            using (var process = StartElevated(executable, command, true))
            {
                await Task.Run(delegate { process.WaitForExit(); });
                if (process.ExitCode == WrongAccount)
                    throw new InvalidOperationException("管理员启动只能由当前 Windows 账户授权。");
                if (process.ExitCode != 0)
                    throw new InvalidOperationException("未能更新管理员启动任务。请先按 README.md 核对旧任务、授权和目录权限。");
            }
        }

        internal static bool NeedsConfigurationElevation(StartupOptions prior, StartupOptions desired)
        {
            return prior.Administrator || desired.Administrator;
        }

        private static Process StartElevated(string executable, string arguments, bool helper)
        {
            var process = Process.Start(new ProcessStartInfo(executable, arguments) {
                WorkingDirectory = Environment.SystemDirectory, UseShellExecute = true, Verb = "runas",
                WindowStyle = helper ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal
            });
            if (process == null) throw new InvalidOperationException("Windows 未启动管理员进程。");
            return process;
        }

        internal static bool RunHelperIfRequested(string[] args, string executable)
        {
            if (args.Length > 0 && args[0] == CleanupArgument) return RunCleanupHelper(args);
            if (args.Length == 0 || args[0] != ConfigureArgument) return false;
            if (args.Length != 4 || !MatchesElevatedAccount(args[3]) ||
                (args[1] != "0" && args[1] != "1") || (args[2] != "0" && args[2] != "1"))
            {
                Environment.ExitCode = WrongAccount;
                return true;
            }
            try
            {
                Apply(new StartupOptions(args[1] == "1", args[2] == "1"), executable, args[3]);
                Environment.ExitCode = 0;
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                Environment.ExitCode = UpdateFailed;
            }
            return true;
        }

        private static void Apply(StartupOptions desired, string executable, string sid)
        {
            RegistryValue previousRun = ReadValue(RunKey, StartupName);
            if (previousRun.Value != null && (previousRun.Kind != RegistryValueKind.String ||
                !IsOwnedCommand(StartupPackage.Executable, previousRun.Value as string)))
                throw new IOException("同名启动项不属于当前便携包。请按 README.md 手动核对。");
            RegistryValue previousPreference = ReadValue(SettingsKey, AdministratorValue);
            if (previousPreference.Value != null && (previousPreference.Kind != RegistryValueKind.DWord || !Enabled(previousPreference)))
                throw new IOException("无法核实管理员偏好，请按 README.md 手动核对。");
            StartupOptions prior = ReadOptions(HasElevatedTask(sid, Enabled(previousPreference)),
                previousRun.Value != null, Enabled(previousPreference));
            bool needsElevation = NeedsConfigurationElevation(prior, desired);
            if (!IsAdministrator && needsElevation)
                throw new UnauthorizedAccessException("更新管理员启动任务需要当前账户授权。");
            if (needsElevation) ElevatedLoginTask.VerifyExistingTasks(sid, Enabled(previousPreference));
            bool hadManualTask = needsElevation && ElevatedLoginTask.Exists(sid, ElevatedTaskKind.Manual);

            ApplyManualMode(hadManualTask, desired.Administrator,
                delegate { ElevatedLoginTask.Register(sid, executable, ElevatedTaskKind.Manual); },
                delegate { ElevatedLoginTask.Remove(sid, ElevatedTaskKind.Manual); }, delegate {
                    ApplyMode(prior.Mode, desired.Mode, delegate {
                        WriteValue(SettingsKey, AdministratorValue,
                            desired.Administrator ? new RegistryValue(1, RegistryValueKind.DWord) : new RegistryValue());
                        WriteValue(RunKey, StartupName, desired.Mode == LoginStartupMode.Ordinary ?
                            new RegistryValue("\"" + StartupPackage.Executable + "\" --tray", RegistryValueKind.String) : new RegistryValue());
                    }, delegate {
                        WriteValue(RunKey, StartupName, previousRun);
                        WriteValue(SettingsKey, AdministratorValue, previousPreference);
                    }, delegate { ElevatedLoginTask.Register(sid, executable); }, delegate { ElevatedLoginTask.Remove(sid); });
                });
        }

        internal static void ApplyManualMode(bool hadManualTask, bool wantsAdministrator,
            Action registerManual, Action removeManual, Action applyLogonAndPreference)
        {
            bool add = !hadManualTask && wantsAdministrator;
            bool remove = hadManualTask && !wantsAdministrator;
            if (add) registerManual();
            if (remove) removeManual();
            try { applyLogonAndPreference(); }
            catch (Exception failure)
            {
                if (add) TryRestore(failure, removeManual);
                if (remove) TryRestore(failure, registerManual);
                throw;
            }
        }

        internal static void ApplyMode(LoginStartupMode prior, LoginStartupMode desired, Action writeSettings,
            Action restoreSettings, Action registerTask, Action removeTask)
        {
            bool didRegister = prior != LoginStartupMode.Elevated && desired == LoginStartupMode.Elevated;
            if (didRegister) registerTask();
            try
            {
                writeSettings();
                if (prior == LoginStartupMode.Elevated && desired != LoginStartupMode.Elevated)
                    removeTask();
            }
            catch (Exception failure)
            {
                if (didRegister) TryRestore(failure, removeTask, restoreSettings);
                else TryRestore(failure, restoreSettings);
                throw;
            }
        }

        private static void TryRestore(Exception failure, params Action[] restore)
        {
            var failures = new System.Collections.Generic.List<Exception> { failure };
            foreach (Action action in restore)
            {
                try { action(); }
                catch (Exception rollback) { failures.Add(rollback); }
            }
            if (failures.Count > 1) throw new AggregateException("更新启动设置失败，部分设置恢复失败。", failures);
        }

        private struct RegistryValue
        {
            internal readonly object Value;
            internal readonly RegistryValueKind Kind;

            internal RegistryValue(object value, RegistryValueKind kind) { Value = value; Kind = kind; }
        }

        private static bool Enabled(RegistryValue value) { return value.Value is int && (int)value.Value == 1; }

        private static RegistryValue ReadValue(string path, string name)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(path))
            {
                object value = key == null ? null : key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (value == null && key != null && Array.Exists(key.GetValueNames(),
                        n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("无法识别注册表值 " + name + "。");
                return value == null ? new RegistryValue() : new RegistryValue(value, key.GetValueKind(name));
            }
        }

        private static void WriteValue(string path, string name, RegistryValue value)
        {
            using (var key = value.Value == null ? Registry.CurrentUser.OpenSubKey(path, true) :
                Registry.CurrentUser.CreateSubKey(path))
            {
                if (value.Value != null) key.SetValue(name, value.Value, value.Kind);
                else if (key != null) key.DeleteValue(name, false);
            }
        }
    }
}
