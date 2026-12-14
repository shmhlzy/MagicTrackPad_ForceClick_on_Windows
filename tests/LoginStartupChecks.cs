using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Xml;

namespace TrackpadForceClick
{
    internal static class LoginStartupChecks
    {
        private const string UserSid = "S-1-5-21-31337311-77123092-232119429-1001";
        private const string OtherSid = "S-1-5-21-31337311-77123092-232119429-1002";

        internal static int Run()
        {
            var files = ElevatedLoginTask.RuntimeFiles(typeof(LoginStartupChecks).Assembly.Location);
            if (files.Count < 6 || ElevatedLoginTask.HashPayload(files, true).Length != 64) throw new Exception("CAD payload");
            files[1] = files[2];
            bool rejected = false;
            try { ElevatedLoginTask.HashPayload(files, true); } catch (System.IO.IOException) { rejected = true; }
            if (!rejected) throw new Exception("CAD hash mismatch accepted");
            files[1] = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(files[0]),Guid.NewGuid().ToString("N")+".dll");
            bool missing = false;
            try { ElevatedLoginTask.HashPayload(files,true); }
            catch (System.IO.IOException ex) { missing = ex.Message.Contains("缺少 CAD 组件"); }
            if (!missing) throw new Exception("CAD missing component message");
            var invalidZip = ElevatedLoginTask.RuntimeFiles(typeof(LoginStartupChecks).Assembly.Location);
            if (invalidZip.Count == 6) { invalidZip.Add(invalidZip[0]); invalidZip.Add(invalidZip[0]); }
            else invalidZip[6] = invalidZip[0];
            bool badZip = false;
            try { ElevatedLoginTask.HashPayload(invalidZip,true); } catch (System.IO.IOException ex) { badZip = ex.Message.Contains("7-Zip"); }
            if (!badZip) throw new Exception("7-Zip mismatch not rejected");
            return 4 + CheckOptions() + CheckTransitions() + CheckManualTransitions() +
                CheckTaskDefinition(ElevatedTaskKind.Logon) + CheckTaskDefinition(ElevatedTaskKind.Manual) +
                CheckTaskNames() + CheckTaskPermissions(ElevatedTaskKind.Logon) + CheckTaskPermissions(ElevatedTaskKind.Manual) +
                CheckManualTaskRecognition() + CheckManualTaskPermissionRecognition();
        }

        private static int CheckOptions()
        {
            int count = CheckOptions(new StartupOptions(false, false), false, false, LoginStartupMode.Off);
            count += CheckOptions(new StartupOptions(false, true), false, true, LoginStartupMode.Off);
            count += CheckOptions(new StartupOptions(true, false), true, false, LoginStartupMode.Ordinary);
            count += CheckOptions(new StartupOptions(true, true), true, true, LoginStartupMode.Elevated);
            count += CheckOptions(LoginStartup.ReadOptions(false, false, true), false, true, LoginStartupMode.Off);
            count += CheckOptions(LoginStartup.ReadOptions(false, true, false), true, false, LoginStartupMode.Ordinary);
            count += CheckOptions(LoginStartup.ReadOptions(true, false, true), true, true, LoginStartupMode.Elevated);
            count += CheckOptions(LoginStartup.ReadOptions(true, true, false), true, true, LoginStartupMode.Elevated);
            foreach (bool tray in new[] { false, true })
            foreach (bool elevated in new[] { false, true })
            foreach (bool optedIn in new[] { false, true })
            {
                bool expected = optedIn && !elevated && !tray;
                count += Check(LoginStartup.UseManualElevation(tray, elevated, optedIn) == expected,
                    "Only an opted-in, unelevated manual launch requests an elevated instance.");
            }
            count += Check(LoginStartup.NeedsConfigurationElevation(new StartupOptions(false, false), new StartupOptions(false, true)),
                "Enabling administrator launch alone requires authorization even with login startup off.");
            count += Check(LoginStartup.NeedsConfigurationElevation(new StartupOptions(false, true), new StartupOptions(false, false)),
                "Removing authorization for administrator launch requires permission to remove its task.");
            count += Check(!LoginStartup.NeedsConfigurationElevation(new StartupOptions(false, false), new StartupOptions(true, false)),
                "Ordinary login startup does not require administrator authorization.");
            return count;
        }

        private static int CheckOptions(StartupOptions options, bool logon, bool administrator, LoginStartupMode mode)
        {
            return Check(options.Logon == logon && options.Administrator == administrator && options.Mode == mode,
                "The administrator preference is independent of automatic startup.");
        }

        private static int CheckTransitions()
        {
            var off = LoginStartupMode.Off;
            var ordinary = LoginStartupMode.Ordinary;
            var elevated = LoginStartupMode.Elevated;
            int count = CheckTransition(off, off, "write");
            count += CheckTransition(off, ordinary, "write");
            count += CheckTransition(ordinary, off, "write");
            count += CheckTransition(ordinary, ordinary, "write");
            count += CheckTransition(off, elevated, "register,write");
            count += CheckTransition(ordinary, elevated, "register,write");
            count += CheckTransition(elevated, ordinary, "write,remove");
            count += CheckTransition(elevated, off, "write,remove");
            count += CheckTransition(elevated, elevated, "write");
            count += CheckTransition(ordinary, elevated, "register", "register");
            count += CheckTransition(ordinary, elevated, "register,write,remove,restore", "write");
            count += CheckTransition(elevated, ordinary, "write,remove,restore", "remove");
            count += CheckTransition(ordinary, off, "write,restore", "write");
            return count;
        }

        private static int CheckTransition(LoginStartupMode previous, LoginStartupMode desired, string expected,
            string failAt = null)
        {
            var calls = new List<string>();
            Action<string> call = delegate(string step) {
                calls.Add(step);
                if (step == failAt) throw new IOException("Synthetic startup failure for " + step);
            };
            bool failed = false;
            try
            {
                LoginStartup.ApplyMode(previous, desired,
                    () => call("write"), () => call("restore"), () => call("register"), () => call("remove"));
            }
            catch (IOException) { failed = true; }
            return Check(failed == (failAt != null) && String.Join(",", calls) == expected,
                String.Format("Startup transition {0} → {1}, failure at {2}: observed {3}.",
                    previous, desired, failAt ?? "no step", String.Join(",", calls)));
        }

        private static int CheckManualTransitions()
        {
            int count = CheckManualTransition(false, false, "apply");
            count += CheckManualTransition(false, true, "register,apply");
            count += CheckManualTransition(true, false, "remove,apply");
            count += CheckManualTransition(true, true, "apply");
            count += CheckManualTransition(false, true, "register", "register");
            count += CheckManualTransition(true, false, "remove", "remove");
            count += CheckManualTransition(false, true, "register,apply,remove", "apply");
            count += CheckManualTransition(true, false, "remove,apply,register", "apply");
            return count;
        }

        private static int CheckManualTransition(bool previous, bool desired, string expected, string failAt = null)
        {
            var calls = new List<string>();
            Action<string> call = delegate(string step) {
                calls.Add(step);
                if (step == failAt) throw new IOException("Synthetic administrator startup failure for " + step);
            };
            bool failed = false;
            try
            {
                LoginStartup.ApplyManualMode(previous, desired, () => call("register"), () => call("remove"), () => call("apply"));
            }
            catch (IOException) { failed = true; }
            return Check(failed == (failAt != null) && String.Join(",", calls) == expected,
                String.Format("Manual task transition {0} → {1}, failure at {2}: observed {3}.",
                    previous, desired, failAt ?? "no step", String.Join(",", calls)));
        }

        private static int CheckTaskDefinition(ElevatedTaskKind kind)
        {
            bool manual = kind == ElevatedTaskKind.Manual;
            string executable = @"C:\Program Files\TrackpadForceClick\登录托盘 & 文件预览\TrackpadForceClick.exe";
            var task = new XmlDocument();
            task.LoadXml(ElevatedLoginTask.BuildTaskXml(UserSid, executable, kind));
            var ns = new XmlNamespaceManager(task.NameTable);
            ns.AddNamespace("t", "http://schemas.microsoft.com/windows/2004/02/mit/task");

            int count = Check(Value(task, ns, "/t:Task/t:RegistrationInfo/t:URI") ==
                @"\" + ElevatedLoginTask.TaskName(UserSid, kind), "The task XML has its own SID-scoped registration name.");
            var triggers = task.SelectNodes("/t:Task/t:Triggers/*", ns);
            count += manual
                ? Check(triggers.Count == 0, "The manual task has no automatic triggers.")
                : Check(triggers.Count == 1 && Value(task, ns, "/t:Task/t:Triggers/t:LogonTrigger/t:UserId") == UserSid,
                    "Elevated login startup is triggered by the same user's login only.");
            count += Check(Value(task, ns, "/t:Task/t:Principals/t:Principal/t:UserId") == UserSid &&
                Value(task, ns, "/t:Task/t:Principals/t:Principal/t:LogonType") == "InteractiveToken" &&
                Value(task, ns, "/t:Task/t:Principals/t:Principal/t:RunLevel") == "HighestAvailable",
                "The task uses the current user's interactive elevated token without saved credentials.");
            count += Check(task.SelectNodes("/t:Task/t:Actions/*", ns).Count == 1 &&
                Value(task, ns, "/t:Task/t:Actions/t:Exec/t:Command") == executable &&
                Value(task, ns, "/t:Task/t:Actions/t:Exec/t:Arguments") == (manual ? "--scheduled-manual" : "--tray") &&
                Value(task, ns, "/t:Task/t:Actions/t:Exec/t:WorkingDirectory") == Path.GetDirectoryName(executable),
                "The executable and working directory are fixed, with a literal launch argument.");
            count += Check(Value(task, ns, "/t:Task/t:Settings/t:MultipleInstancesPolicy") == "IgnoreNew" &&
                Value(task, ns, "/t:Task/t:Settings/t:DisallowStartIfOnBatteries") == "false" &&
                Value(task, ns, "/t:Task/t:Settings/t:StopIfGoingOnBatteries") == "false" &&
                Value(task, ns, "/t:Task/t:Settings/t:ExecutionTimeLimit") == "PT0S",
                "The tray instance can persist on battery and overlapping requests do not start duplicates.");
            count += Check(Value(task, ns, "/t:Task/t:Settings/t:AllowStartOnDemand") == (manual ? "true" : "false"),
                "Only the manual task can be started on demand.");
            return count;
        }

        private static int CheckTaskNames()
        {
            int count = Check(ElevatedLoginTask.TaskName(UserSid) == "TrackpadForceClick-" + UserSid &&
                ElevatedLoginTask.TaskName(UserSid) != ElevatedLoginTask.TaskName(OtherSid),
                "Existing login tasks retain their original SID-scoped names.");
            count += Check(ElevatedLoginTask.TaskName(UserSid, ElevatedTaskKind.Manual) != ElevatedLoginTask.TaskName(UserSid) &&
                ElevatedLoginTask.TaskName(UserSid, ElevatedTaskKind.Manual) != ElevatedLoginTask.TaskName(OtherSid, ElevatedTaskKind.Manual),
                "Manual tasks have distinct fixed names for each user.");
            foreach (var kind in new[] { ElevatedTaskKind.Logon, ElevatedTaskKind.Manual })
            {
                bool rejected = false;
                try { ElevatedLoginTask.TaskName(@"..\TrackpadForceClick", kind); }
                catch (ArgumentException) { rejected = true; }
                count += Check(rejected, "Reject task paths supplied in place of a SID.");
            }
            return count;
        }

        private static int CheckTaskPermissions(ElevatedTaskKind kind)
        {
            var descriptor = new RawSecurityDescriptor(ElevatedLoginTask.TaskSecurityDescriptor(UserSid, kind));
            var user = new SecurityIdentifier(UserSid);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            int count = Check(admins.Equals(descriptor.Owner) &&
                (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0,
                "The elevated task is owned by administrators and uses its explicit access list.");

            // Only the manual task grants execution to the filtered user.
            const int execute = 0x20000000 | (int)FileSystemRights.ExecuteFile;
            const int disallowedUserAccess = 0x50000000 | (int)(FileSystemRights.Write |
                FileSystemRights.Delete | FileSystemRights.ChangePermissions |
                FileSystemRights.TakeOwnership);
            int readGrants = 0;
            bool administratorsGranted = false, systemGranted = false;
            foreach (GenericAce entry in descriptor.DiscretionaryAcl)
            {
                var ace = entry as CommonAce;
                if (ace == null || ace.AceQualifier != AceQualifier.AccessAllowed) continue;
                if (ace.SecurityIdentifier.Equals(admins)) { administratorsGranted = true; continue; }
                if (ace.SecurityIdentifier.Equals(system)) { systemGranted = true; continue; }
                count += Check(ace.SecurityIdentifier.Equals(user) && (ace.AccessMask & disallowedUserAccess) == 0 &&
                    (ace.AccessMask & (unchecked((int)0x80000000) | (int)FileSystemRights.ReadData)) != 0 &&
                    ((ace.AccessMask & execute) != 0) == (kind == ElevatedTaskKind.Manual),
                    "Only the initiating user gets limited access: read for login, and read/execute for manual.");
                readGrants++;
            }
            return count + Check(administratorsGranted && systemGranted && readGrants == 1,
                "The task access list identifies only the initiating user, administrators and the scheduler's system account.");
        }

        private static int CheckManualTaskRecognition()
        {
            var kind = ElevatedTaskKind.Manual;
            string executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "TrackpadForceClick Login Startup", UserSid, new string('a', 64), "TrackpadForceClick.exe");
            string genuine = ElevatedLoginTask.BuildTaskXml(UserSid, executable, kind);
            string matchedPath;
            int count = Check(ElevatedLoginTask.MatchesTask(genuine, UserSid, kind, out matchedPath) &&
                String.Equals(executable, matchedPath, StringComparison.OrdinalIgnoreCase),
                "The manual task must resolve only to the protected per-user payload.");
            count += Check(!ElevatedLoginTask.IsProtectedManualLaunchForUser(UserSid, executable),
                "Calling the scheduled entry point with a foreign SID does not authorize it.");
            count += Check(!ElevatedLoginTask.MatchesTask(genuine, OtherSid, kind, out matchedPath) &&
                !ElevatedLoginTask.MatchesTask(genuine, UserSid, ElevatedTaskKind.Logon, out matchedPath),
                "Manual tasks cannot substitute for another account or the login task.");
            foreach (string unauthorized in new[] {
                genuine.Replace("--scheduled-manual", "--scheduled-manual $(Arg0)"),
                genuine.Replace("<AllowStartOnDemand>true</AllowStartOnDemand>", "<AllowStartOnDemand>false</AllowStartOnDemand>"),
                genuine.Replace("HighestAvailable", "LeastPrivilege"),
                ElevatedLoginTask.BuildTaskXml(UserSid, Path.Combine(Path.GetTempPath(), "TrackpadForceClick.exe"), kind)
            })
            {
                count += Check(!ElevatedLoginTask.MatchesTask(unauthorized, UserSid, kind, out matchedPath),
                    "Reject manual task actions with different parameters, rights, or an unprotected path.");
            }
            return count;
        }

        private static int CheckManualTaskPermissionRecognition()
        {
            string manual = ElevatedLoginTask.TaskSecurityDescriptor(UserSid, ElevatedTaskKind.Manual);
            int count = Check(ElevatedLoginTask.MatchesManualTaskSecurity(manual, UserSid),
                "The current user's read-and-execute descriptor is valid for the manual task.");
            foreach (string unauthorized in new[] {
                ElevatedLoginTask.TaskSecurityDescriptor(UserSid, ElevatedTaskKind.Logon),
                manual.Replace("FRFX", "FA"),
                manual + "(A;;FRFX;;;BU)",
                manual.Replace("O:BA", "O:" + UserSid),
                manual.Replace("D:P", "D:")
            })
            {
                count += Check(!ElevatedLoginTask.MatchesManualTaskSecurity(unauthorized, UserSid),
                    "Refuse to run a manual task with unexpected ownership or execution permissions.");
            }
            return count;
        }

        private static string Value(XmlDocument task, XmlNamespaceManager ns, string path)
        {
            var element = task.SelectSingleNode(path, ns);
            return element == null ? null : element.InnerText;
        }

        private static int Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            return 1;
        }
    }
}
