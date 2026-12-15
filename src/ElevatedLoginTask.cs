using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Xml;

namespace TrackpadForceClick
{
    internal enum ElevatedTaskKind { Logon, Manual }

    internal static partial class ElevatedLoginTask
    {
        private const string RuntimeFolderName = "TrackpadForceClick Login Startup";
        private const string ExecutableName = "TrackpadForceClick.exe";
        private const string ZipDirectory = @"tools\7-Zip";
        // SHA-256 of the two original 7-Zip 26.06 x64 files in the portable package.
        private const string ZipExeHash = "DC0493429FE28136FCB177A0E77C9875CBB3B0BFF5F2F8EEBA4DF302E98CEF76";
        private const string ZipDllHash = "500DB9EB17F3C21B729BA41DD02ECFE1823DA05028C7E4BA129084CC74CC364E";
        private const string TrayArgument = "--tray";
        internal const string ManualArgument = "--scheduled-manual";
        private const string TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        private const int TaskCreate = 2, TaskUpdate = 4, DontAddPrincipalAce = 16, InteractiveToken = 3;
        private const int UseSessionId = 4, UserSidFlag = 8, OwnerAndDaclInformation = 5;
        private const int FileNotFound = unchecked((int)0x80070002);
        private static readonly SecurityIdentifier Administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        private static readonly SecurityIdentifier SystemAccount = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        private static readonly SecurityIdentifier AuthenticatedUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        private static readonly SecurityIdentifier TrustedInstaller =
            new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

        internal static bool Exists(string userSid, ElevatedTaskKind kind = ElevatedTaskKind.Logon, string package = null)
        {
            VerifyCurrentUser(userSid, false);
            using (var scheduler = new Scheduler())
            {
                string executable;
                object task = scheduler.GetManagedTask(userSid, kind, out executable);
                try
                {
                    return task != null && (bool)((dynamic)task).Enabled &&
                        (package == null || IsCurrentRegistration((string)((dynamic)task).Xml, executable, package, CurrentCopy(userSid)));
                }
                finally { Release(task); }
            }
        }

        internal static void Register(string userSid, string sourceExe, ElevatedTaskKind kind = ElevatedTaskKind.Logon)
        {
            VerifyCurrentUser(userSid, true);
            using (var scheduler = new Scheduler())
            {
                string previousExecutable;
                object previous = scheduler.GetManagedTask(userSid, kind, out previousExecutable);
                try
                {
                    if (previous != null)
                        RequireCurrentRegistration((string)((dynamic)previous).Xml, previousExecutable, userSid);
                    // Publish a complete, protected payload before the scheduler can see it.
                    // An update only switches the task; a running tray can keep its old image.
                    string executable = PrepareRuntime(userSid, sourceExe);
                    int flags = (previous == null ? TaskCreate : TaskUpdate) | DontAddPrincipalAce;
                    object registered = scheduler.Folder.RegisterTask(TaskName(userSid, kind), BuildTaskXml(userSid, executable, kind, StartupPackage.Executable),
                        flags, userSid, null, InteractiveToken, TaskSecurityDescriptor(userSid, kind));
                    if (registered == null) throw new InvalidOperationException("任务计划程序没有返回注册结果。");
                    Release(registered);
                }
                finally { Release(previous); }
            }
        }

        internal static void Remove(string userSid, ElevatedTaskKind kind = ElevatedTaskKind.Logon)
        {
            VerifyCurrentUser(userSid, true);
            using (var scheduler = new Scheduler())
            {
                string executable;
                object task = scheduler.GetManagedTask(userSid, kind, out executable);
                if (task == null) return;
                try
                {
                    RequireCurrentRegistration((string)((dynamic)task).Xml, executable, userSid);
                    scheduler.Folder.DeleteTask(TaskName(userSid, kind), 0);
                }
                finally { Release(task); }
                // A tray launched by the task may still be using its protected payload.
            }
        }

        internal static bool RunManual(string userSid, string expectedExecutable)
        {
            VerifyCurrentUser(userSid, false);
            int session;
            using (var current = Process.GetCurrentProcess()) session = current.SessionId;
            if (session <= 0) return false;

            using (var scheduler = new Scheduler())
            {
                string executable;
                object task = scheduler.GetManagedTask(userSid, ElevatedTaskKind.Manual, out executable);
                try
                {
                    if (task == null || !(bool)((dynamic)task).Enabled) return false;
                    if (!SamePackage((string)((dynamic)task).Xml, expectedExecutable)) return false;
                    var files = RuntimeFiles(expectedExecutable);
                    string payloadId = HashPayload(files, true);
                    string destination = Path.Combine(UserRuntimeRoot(userSid), payloadId);
                    if (!string.Equals(Path.Combine(destination, ExecutableName), executable, StringComparison.OrdinalIgnoreCase))
                        return false;

                    ValidateProtectedRuntime(userSid, destination, files.Count == 3 + CadFiles.Length, payloadId);

                    // Only the calling account's interactive session and the registered action.
                    object running = ((dynamic)task).RunEx(null, UseSessionId | UserSidFlag, session, userSid);
                    try { return running != null; }
                    finally { Release(running); }
                }
                finally { Release(task); }
            }
        }

        // Only a registered, protected copy can use this indirection. The task's
        // fixed executable, arguments and working directory stay independent of
        // the portable data path. No caller-provided directory is accepted.
        internal static string PackageForLaunch(string userSid, string executable, ElevatedTaskKind kind)
        {
            string payload;
            if (!MatchesProtectedExecutable(executable, userSid, out payload)) return executable;
            VerifyCurrentUser(userSid, true);
            using (var scheduler = new Scheduler())
            {
                string registered;
                object task = scheduler.GetManagedTask(userSid, kind, out registered);
                try
                {
                    if (task == null || !string.Equals(registered, executable, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("管理员任务与当前版本不一致。");
                    string package = TaskPackage((string)((dynamic)task).Xml);
                    if (package == null || !File.Exists(package))
                        throw new FileNotFoundException("原便携包已移动，请重新设置启动权限。");
                    StartupPackage.VerifyPath(package);
                    if (HashPayload(RuntimeFiles(package), true) != Path.GetFileName(payload))
                        throw new IOException("便携包已更新，请从新目录重新启动并授权。");
                    return package;
                }
                finally { Release(task); }
            }
        }

        internal static string TaskPackage(string taskXml)
        {
            var xml = new XmlDocument { XmlResolver = null };
            xml.LoadXml(taskXml);
            string path = Text(xml, "t:Task/t:RegistrationInfo/t:Source", TaskNamespaces(xml));
            if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path) ||
                !string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(path), ExecutableName, StringComparison.OrdinalIgnoreCase))
                return null;
            return path;
        }

        internal static bool SamePackage(string xml, string path)
        {
            return string.Equals(TaskPackage(xml), path, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsProtectedManualLaunchForUser(string userSid, string executable)
        {
            try
            {
                VerifyCurrentUser(userSid, true);
                string payload;
                if (!MatchesProtectedExecutable(executable, userSid, out payload)) return false;
                ValidateProtectedRuntime(userSid, payload, RuntimeFiles(executable).Count == 3 + CadFiles.Length, Path.GetFileName(payload));
                return true;
            }
            catch (UnauthorizedAccessException) { return false; }
            catch (IOException) { return false; }
            catch (ArgumentException) { return false; }
        }

        internal static bool IsTrustedArchiveRuntime(string executable)
        {
            using (var identity = WindowsIdentity.GetCurrent())
            {
                string userSid = identity.User.Value;
                try
                {
                    string payload;
                    if (!MatchesProtectedExecutable(executable, userSid, out payload)) return false;
                    ValidateProtectedRuntime(userSid, payload, true, Path.GetFileName(payload));
                    return true;
                }
                catch (UnauthorizedAccessException) { return false; }
                catch (IOException) { return false; }
                catch (ArgumentException) { return false; }
            }
        }

        internal static string TaskName(string userSid, ElevatedTaskKind kind = ElevatedTaskKind.Logon)
        {
            string prefix = kind == ElevatedTaskKind.Manual ? "TrackpadForceClick-Manual-" : "TrackpadForceClick-";
            return prefix + new SecurityIdentifier(userSid).Value;
        }

        internal static string TaskSecurityDescriptor(string userSid, ElevatedTaskKind kind = ElevatedTaskKind.Logon)
        {
            string permissions = kind == ElevatedTaskKind.Manual ? "FRFX" : "FR";
            return "O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;" + permissions + ";;;" + new SecurityIdentifier(userSid).Value + ")";
        }

        internal static string BuildTaskXml(string userSid, string executablePath, ElevatedTaskKind kind = ElevatedTaskKind.Logon,
            string package = null)
        {
            userSid = new SecurityIdentifier(userSid).Value;
            if (!Path.IsPathRooted(executablePath) ||
                !string.Equals(executablePath, Path.GetFullPath(executablePath), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("需要完整的登录启动路径。", "executablePath");
            var xml = new XmlDocument { XmlResolver = null };
            xml.LoadXml(@"<Task xmlns='http://schemas.microsoft.com/windows/2004/02/mit/task' version='1.2'>
  <RegistrationInfo>
    <Description>TrackpadForceClick 在当前用户登录后以管理员身份启动托盘。</Description>
    <URI />
  </RegistrationInfo>
  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId /></LogonTrigger></Triggers>
  <Principals><Principal id='Tray'><UserId /><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowStartOnDemand>false</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
  </Settings>
  <Actions Context='Tray'><Exec><Command /><Arguments /><WorkingDirectory /></Exec></Actions>
</Task>");
            var ns = TaskNamespaces(xml);
            bool manual = kind == ElevatedTaskKind.Manual;
            if (package != null)
            {
                var source = xml.CreateElement("Source", TaskNamespace);
                source.InnerText = Path.GetFullPath(package);
                xml.SelectSingleNode("t:Task/t:RegistrationInfo", ns).AppendChild(source);
            }
            xml.SelectSingleNode("t:Task/t:RegistrationInfo/t:URI", ns).InnerText = @"\" + TaskName(userSid, kind);
            if (manual)
            {
                xml.SelectSingleNode("t:Task/t:RegistrationInfo/t:Description", ns).InnerText =
                    "TrackpadForceClick 当前用户的按需管理员启动。";
                xml.DocumentElement.RemoveChild(xml.SelectSingleNode("t:Task/t:Triggers", ns));
                xml.SelectSingleNode("t:Task/t:Settings/t:AllowStartOnDemand", ns).InnerText = "true";
            }
            else xml.SelectSingleNode("t:Task/t:Triggers/t:LogonTrigger/t:UserId", ns).InnerText = userSid;
            xml.SelectSingleNode("t:Task/t:Principals/t:Principal/t:UserId", ns).InnerText = userSid;
            xml.SelectSingleNode("t:Task/t:Actions/t:Exec/t:Command", ns).InnerText = executablePath;
            xml.SelectSingleNode("t:Task/t:Actions/t:Exec/t:Arguments", ns).InnerText = manual ? ManualArgument : TrayArgument;
            xml.SelectSingleNode("t:Task/t:Actions/t:Exec/t:WorkingDirectory", ns).InnerText = Path.GetDirectoryName(executablePath);
            return xml.OuterXml;
        }

        private sealed class Scheduler : IDisposable
        {
            private readonly object service;
            internal dynamic Folder { get; private set; }

            internal Scheduler()
            {
                service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
                try
                {
                    dynamic connection = service;
                    connection.Connect();
                    Folder = connection.GetFolder(@"\");
                }
                catch
                {
                    Release(service);
                    throw;
                }
            }

            internal object GetManagedTask(string userSid, ElevatedTaskKind kind, out string executable)
            {
                executable = null;
                object task;
                try { task = Folder.GetTask(TaskName(userSid, kind)); }
                catch (FileNotFoundException) { return null; }
                catch (COMException e) { if (e.ErrorCode == FileNotFound) return null; throw; }
                try
                {
                    if (!MatchesTask((string)((dynamic)task).Xml, userSid, kind, out executable) ||
                        (kind == ElevatedTaskKind.Manual && !MatchesManualTaskSecurity(
                            (string)((dynamic)task).GetSecurityDescriptor(OwnerAndDaclInformation), userSid)))
                        throw new InvalidOperationException("发现同名的启动任务，无法确认任务的内容和权限。");
                    return task;
                }
                catch
                {
                    Release(task);
                    throw;
                }
            }

            public void Dispose()
            {
                Release((object)Folder);
                Release(service);
            }
        }

        private static XmlNamespaceManager TaskNamespaces(XmlDocument xml)
        {
            var ns = new XmlNamespaceManager(xml.NameTable);
            ns.AddNamespace("t", TaskNamespace);
            return ns;
        }

        internal static bool MatchesManualTaskSecurity(string securityDescriptor, string userSid)
        {
            var security = new RawSecurityDescriptor(securityDescriptor);
            if (!Administrators.Equals(security.Owner) && !SystemAccount.Equals(security.Owner)) return false;
            if (security.DiscretionaryAcl == null ||
                (security.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0) return false;

            var user = new SecurityIdentifier(userSid);
            const int readAndExecute = (int)(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize);
            const int genericReadAndExecute = unchecked((int)0xA0000000);
            int userRights = 0;
            foreach (GenericAce entry in security.DiscretionaryAcl)
            {
                var ace = entry as CommonAce;
                if (ace == null || ace.AceQualifier != AceQualifier.AccessAllowed || ace.AceFlags != AceFlags.None) return false;
                if (Administrators.Equals(ace.SecurityIdentifier) || SystemAccount.Equals(ace.SecurityIdentifier)) continue;
                if (!user.Equals(ace.SecurityIdentifier) ||
                    (ace.AccessMask & ~(readAndExecute | genericReadAndExecute)) != 0)
                    return false;
                userRights |= ace.AccessMask;
            }
            return (userRights & readAndExecute) == readAndExecute ||
                (userRights & genericReadAndExecute) == genericReadAndExecute;
        }

        internal static bool MatchesTask(string taskXml, string userSid, ElevatedTaskKind kind, out string executablePath)
        {
            executablePath = null;
            var xml = new XmlDocument { XmlResolver = null };
            xml.LoadXml(taskXml);
            var ns = TaskNamespaces(xml);
            var principal = xml.SelectSingleNode("t:Task/t:Principals/t:Principal", ns);
            var logon = xml.SelectSingleNode("t:Task/t:Triggers/t:LogonTrigger", ns);
            var exec = xml.SelectSingleNode("t:Task/t:Actions/t:Exec", ns);
            bool manual = kind == ElevatedTaskKind.Manual;
            string demands = Text(xml, "t:Task/t:Settings/t:AllowStartOnDemand", ns);
            bool allowsDemand = demands == null || demands == "true" || demands == "1";
            if (principal == null || exec == null ||
                xml.SelectNodes("t:Task/t:Actions/*", ns).Count != 1 ||
                xml.SelectNodes("t:Task/t:Principals/*", ns).Count != 1 ||
                xml.SelectNodes("t:Task/t:Triggers/*", ns).Count != (manual ? 0 : 1) ||
                (manual ? !allowsDemand : logon == null || !MatchesSid(Text(logon, "t:UserId", ns), userSid)) ||
                !MatchesSid(Text(principal, "t:UserId", ns), userSid) ||
                Text(principal, "t:LogonType", ns) != "InteractiveToken" ||
                Text(principal, "t:RunLevel", ns) != "HighestAvailable" ||
                Text(exec, "t:Arguments", ns) != (manual ? ManualArgument : TrayArgument))
                return false;
            string path = Text(exec, "t:Command", ns);
            string payload;
            if (!MatchesProtectedExecutable(path, userSid, out payload) ||
                !string.Equals(Text(exec, "t:WorkingDirectory", ns), payload, StringComparison.OrdinalIgnoreCase))
                return false;
            executablePath = path;
            return true;
        }

        private static bool MatchesProtectedExecutable(string executable, string userSid, out string payload)
        {
            payload = null;
            if (string.IsNullOrEmpty(executable) || !Path.IsPathRooted(executable) ||
                !string.Equals(executable, Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(executable), ExecutableName, StringComparison.OrdinalIgnoreCase))
                return false;
            payload = Path.GetDirectoryName(executable);
            return IsPayloadId(Path.GetFileName(payload)) &&
                string.Equals(Path.GetDirectoryName(payload), UserRuntimeRoot(userSid), StringComparison.OrdinalIgnoreCase);
        }

        private static string Text(XmlNode node, string path, XmlNamespaceManager ns)
        {
            var value = node.SelectSingleNode(path, ns);
            return value == null ? null : value.InnerText;
        }

        private static bool MatchesSid(string account, string sid)
        {
            if (string.Equals(account, sid, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.IsNullOrEmpty(account)) return false;
            try { return new NTAccount(account).Translate(typeof(SecurityIdentifier)).Value == sid; }
            catch (IdentityNotMappedException) { return false; }
        }

        private static void VerifyCurrentUser(string userSid, bool requireAdministrator)
        {
            var sid = new SecurityIdentifier(userSid);
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                if (!sid.Equals(identity.User))
                    throw new UnauthorizedAccessException("登录任务只能为当前 Windows 账户设置。");
                if (requireAdministrator && !new WindowsPrincipal(identity).IsInRole(Administrators))
                    throw new UnauthorizedAccessException("需要当前账户的管理员授权才能修改登录任务。");
            }
        }

        private static string UserRuntimeRoot(string userSid)
        {
            return Path.Combine(ProgramFilesRoot(), RuntimeFolderName, new SecurityIdentifier(userSid).Value);
        }

        private static string ProgramFilesRoot()
        {
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (string.IsNullOrEmpty(programFiles))
                throw new DirectoryNotFoundException("找不到 Windows 的 Program Files 目录。");
            return programFiles;
        }

        private static readonly string[] CadFiles = {
            "ACadSharp.dll",
            "System.Buffers.dll",
            "System.Memory.dll",
            "System.Numerics.Vectors.dll",
            "System.Runtime.CompilerServices.Unsafe.dll",
        };
        private static readonly string[] CadHashes = {
            "C18883F545C98BAE51249CCA6B14F8F540474754C6A7F118095632BD80CCFAF9",
            "2D78D770C9CB997199154AE8C018B9F1D1EFBC86729F7264DDE6DBAD2A12CAC3",
            "D5E8E4866F9CFA66F7765660F84B210198893E55335487AFE5EBDA342C0E913D",
            "20C2FA81B8C70D651099D762954F285FD4F942E63B2D7217C145DAB8D4B2F4C9",
            "08CBD7278B66F1E68425A82D4B97181A4130D93E3DD91831407ABA7212CCDACF",
        };

        internal static List<string> RuntimeFiles(string sourceExe)
        {
            var files = new List<string> { Path.GetFullPath(sourceExe) };
            foreach (string dll in CadFiles) files.Add(Path.Combine(Path.GetDirectoryName(files[0]), dll));
            string sourceZip = Path.Combine(Path.GetDirectoryName(files[0]), ZipDirectory);
            string zipExe = Path.Combine(sourceZip, "7z.exe");
            string zipDll = Path.Combine(sourceZip, "7z.dll");
            if (File.Exists(zipExe) && File.Exists(zipDll))
            {
                files.Add(zipExe);
                files.Add(zipDll);
            }
            return files;
        }

        private static string PrepareRuntime(string userSid, string sourceExe)
        {
            ValidateProgramFilesAncestors();
            var files = RuntimeFiles(sourceExe);
            string payloadId = HashPayload(files, true);
            string userRoot = UserRuntimeRoot(userSid);
            string applicationRoot = Path.GetDirectoryName(userRoot);
            EnsureProtectedDirectory(applicationRoot);
            EnsureProtectedDirectory(userRoot);
            string destination = Path.Combine(userRoot, payloadId);
            if (!Directory.Exists(destination))
                PublishRuntime(userRoot, destination, files, payloadId);
            ValidateRuntime(destination, files.Count == 3 + CadFiles.Length, payloadId);
            return Path.Combine(destination, ExecutableName);
        }

        private static void PublishRuntime(string userRoot, string destination, IList<string> sources, string payloadId)
        {
            string staging = Path.Combine(userRoot, "staging-" + Guid.NewGuid().ToString("N"));
            EnsureProtectedDirectory(staging);
            bool hasZip = sources.Count == 3 + CadFiles.Length;
            try
            {
                CopyProtectedFile(sources[0], Path.Combine(staging, ExecutableName));
                for (int i = 0; i < CadFiles.Length; i++)
                    CopyProtectedFile(sources[i + 1], Path.Combine(staging, CadFiles[i]));
                if (hasZip)
                {
                    EnsureProtectedDirectory(Path.Combine(staging, "tools"));
                    EnsureProtectedDirectory(Path.Combine(staging, ZipDirectory));
                    CopyProtectedFile(sources[CadFiles.Length + 1], Path.Combine(staging, ZipDirectory, "7z.exe"));
                    CopyProtectedFile(sources[CadFiles.Length + 2], Path.Combine(staging, ZipDirectory, "7z.dll"));
                }
                ValidateRuntime(staging, hasZip, payloadId);
                try { Directory.Move(staging, destination); }
                catch (IOException) { if (!Directory.Exists(destination)) throw; }
            }
            finally { TryDeleteStaging(staging); }
        }

        private static void ValidateRuntime(string directory, bool hasZip, string payloadId)
        {
            ValidateDirectory(directory);
            var files = new List<string> { Path.Combine(directory, ExecutableName) };
            foreach (string dll in CadFiles) files.Add(Path.Combine(directory, dll));
            if (hasZip)
            {
                ValidateDirectory(Path.Combine(directory, "tools"));
                string zip = Path.Combine(directory, ZipDirectory);
                ValidateDirectory(zip);
                files.Add(Path.Combine(zip, "7z.exe"));
                files.Add(Path.Combine(zip, "7z.dll"));
            }
            foreach (string file in files)
            {
                RejectReparsePoint(file);
                CheckProtection(File.GetAccessControl(file, AccessControlSections.Access | AccessControlSections.Owner), file);
            }
            if (HashPayload(files, hasZip) != payloadId)
                throw new IOException("管理员登录启动文件与当前版本不一致。");
        }

        private static void ValidateProtectedRuntime(string userSid, string directory, bool hasZip, string payloadId)
        {
            ValidateProgramFilesAncestors();
            string userRoot = UserRuntimeRoot(userSid);
            string applicationRoot = Path.GetDirectoryName(userRoot);
            ValidateDirectory(applicationRoot);
            ValidateDirectory(userRoot);
            ValidateRuntime(directory, hasZip, payloadId);
        }

        internal static void ValidateProgramFilesAncestors()
        {
            // Even a locked-down executable can be replaced if a parent can be
            // renamed, made writable, or redirected by a caller allowed to run it.
            // The Windows drive root can allow creating directories without
            // permitting replacement of an existing protected child.
            const FileSystemRights replaceRights = FileSystemRights.WriteData |
                FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes | FileSystemRights.Delete |
                FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership |
                (FileSystemRights)0x50000000; // GENERIC_ALL or GENERIC_WRITE
            for (var directory = new DirectoryInfo(ProgramFilesRoot()); directory != null; directory = directory.Parent)
            {
                RejectReparsePoint(directory.FullName);
                var protection = directory.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
                var owner = (SecurityIdentifier)protection.GetOwner(typeof(SecurityIdentifier));
                if (!IsSystemDirectoryPrincipal(owner))
                    throw new UnauthorizedAccessException("管理员启动目录的上级目录所有者不受信任：" + directory.FullName);
                foreach (FileSystemAccessRule rule in protection.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                    if (rule.AccessControlType == AccessControlType.Allow &&
                        (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                        (rule.FileSystemRights & replaceRights) != 0 && !IsSystemDirectoryPrincipal(rule.IdentityReference))
                        throw new UnauthorizedAccessException("管理员启动目录的上级目录允许普通权限替换现有内容：" + directory.FullName);
            }
        }

        private static bool IsSystemDirectoryPrincipal(IdentityReference identity)
        {
            return Administrators.Equals(identity) || SystemAccount.Equals(identity) || TrustedInstaller.Equals(identity);
        }

        private static bool IsPayloadId(string name)
        {
            if (name == null || name.Length != 64) return false;
            foreach (char c in name)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            return true;
        }

        internal static string HashPayload(IList<string> files, bool verifyBundledSevenZip)
        {
            using (var sha = SHA256.Create())
            {
                var hashes = new StringBuilder();
                for (int i = 0; i < files.Count; i++)
                {
                    string hash;
                    try
                    {
                        using (var stream = File.OpenRead(files[i])) hash = BitConverter.ToString(sha.ComputeHash(stream));
                    }
                    catch (FileNotFoundException ex)
                    {
                        if (i == 0 || i > CadFiles.Length) throw;
                        throw new IOException("缺少 CAD 组件 " + CadFiles[i - 1] + "，请重新解压完整的便携包。", ex);
                    }
                    if (i > 0 && i <= CadFiles.Length && hash.Replace("-", "") != CadHashes[i - 1])
                        throw new IOException("CAD 组件与本版本不一致，请重新解压完整的便携包。");
                    if (verifyBundledSevenZip && i > CadFiles.Length && hash.Replace("-", "") != (i == CadFiles.Length + 1 ? ZipExeHash : ZipDllHash))
                        throw new IOException("附带的 7-Zip 文件与本版本发布包不一致，请重新解压完整的便携包。");
                    hashes.Append(hash);
                }
                return BitConverter.ToString(sha.ComputeHash(Encoding.ASCII.GetBytes(hashes.ToString())))
                    .Replace("-", "").ToLowerInvariant();
            }
        }

        private static void EnsureProtectedDirectory(string path)
        {
            if (!Directory.Exists(path))
            {
                var policy = new DirectorySecurity();
                Protect(policy, true);
                Directory.CreateDirectory(path, policy);
            }
            ValidateDirectory(path);
        }

        private static void ValidateDirectory(string path)
        {
            RejectReparsePoint(path);
            CheckProtection(Directory.GetAccessControl(path, AccessControlSections.Access | AccessControlSections.Owner), path);
        }

        private static void RejectReparsePoint(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("管理员登录启动路径包含重解析点：" + path);
        }

        private static void CopyProtectedFile(string source, string destination)
        {
            var policy = new FileSecurity();
            Protect(policy, false);
            using (var input = File.OpenRead(source))
            using (var output = new FileStream(destination, FileMode.CreateNew, FileSystemRights.Write,
                FileShare.None, 8192, FileOptions.None, policy))
                input.CopyTo(output);
        }

        private static void Protect(FileSystemSecurity policy, bool directory)
        {
            policy.SetOwner(Administrators);
            policy.SetAccessRuleProtection(true, false);
            InheritanceFlags inheritance = directory ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
            policy.AddAccessRule(new FileSystemAccessRule(SystemAccount, FileSystemRights.FullControl, inheritance,
                PropagationFlags.None, AccessControlType.Allow));
            policy.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, inheritance,
                PropagationFlags.None, AccessControlType.Allow));
            policy.AddAccessRule(new FileSystemAccessRule(AuthenticatedUsers, FileSystemRights.ReadAndExecute, inheritance,
                PropagationFlags.None, AccessControlType.Allow));
        }

        private static void CheckProtection(FileSystemSecurity policy, string path)
        {
            var owner = (SecurityIdentifier)policy.GetOwner(typeof(SecurityIdentifier));
            if (!Administrators.Equals(owner) && !SystemAccount.Equals(owner))
                throw new UnauthorizedAccessException("管理员登录启动文件的所有者不受信任：" + path);
            if (!policy.AreAccessRulesProtected)
                throw new UnauthorizedAccessException("管理员登录启动路径仍继承上级访问权限：" + path);
            const FileSystemRights mutableRights = FileSystemRights.WriteData | FileSystemRights.AppendData |
                FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes | FileSystemRights.Delete |
                FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership |
                (FileSystemRights)0x50000000; // GENERIC_ALL or GENERIC_WRITE, if present on an existing ACL.
            foreach (FileSystemAccessRule rule in policy.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & mutableRights) != 0 &&
                    !Administrators.Equals(rule.IdentityReference) && !SystemAccount.Equals(rule.IdentityReference))
                    throw new UnauthorizedAccessException("管理员登录启动路径允许普通权限写入：" + path);
        }

        private static void TryDeleteStaging(string directory)
        {
            try
            {
                if (!Directory.Exists(directory)) return;
                string zip = Path.Combine(directory, ZipDirectory);
                if (Directory.Exists(zip))
                {
                    File.Delete(Path.Combine(zip, "7z.exe"));
                    File.Delete(Path.Combine(zip, "7z.dll"));
                    Directory.Delete(zip);
                }
                string tools = Path.Combine(directory, "tools");
                if (Directory.Exists(tools)) Directory.Delete(tools);
                foreach (string dll in CadFiles) File.Delete(Path.Combine(directory, dll));
                File.Delete(Path.Combine(directory, ExecutableName));
                Directory.Delete(directory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void Release(object value)
        {
            if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }
    }
}
