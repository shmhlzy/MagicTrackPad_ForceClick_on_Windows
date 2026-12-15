using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;

namespace TrackpadForceClick
{
    internal static partial class ElevatedLoginTask
    {
        // Registration uses the package path and an ordered digest of the EXE and runtime.
        // Derive one exact directory. Never search the account's other versions.
        private static string CurrentCopy(string sid)
        {
            string source = StartupPackage.Executable;
            StartupPackage.VerifyPath(source);
            string id = HashPayload(RuntimeFiles(source), true);
            string dir = Path.Combine(UserRuntimeRoot(sid), id);
            string running;
            if (MatchesProtectedExecutable(typeof(ElevatedLoginTask).Assembly.Location, sid, out running) &&
                !string.Equals(dir, running, StringComparison.OrdinalIgnoreCase))
                throw new IOException("便携包已更新，请退出托盘并从当前目录重新打开。");
            return dir;
        }

        internal static bool IsCurrentRegistration(string xml, string executable, string package, string dir)
        {
            return SamePackage(xml, package) &&
                string.Equals(executable, Path.Combine(dir, ExecutableName), StringComparison.OrdinalIgnoreCase);
        }

        private static void RequireCurrentRegistration(string xml, string executable, string sid)
        {
            if (!IsCurrentRegistration(xml, executable, StartupPackage.Executable, CurrentCopy(sid)))
                throw new InvalidOperationException("同名任务不属于当前便携包。请按 README.md 核对后再设置。");
        }

        private static string TaskSnapshot(string sid, ElevatedTaskKind kind, string expected, out string exe)
        {
            VerifyCurrentUser(sid, expected != null);
            using (var scheduler = new Scheduler())
            {
                object task = scheduler.GetManagedTask(sid, kind, out exe);
                if (task == null) return null;
                try
                {
                    string xml = ((dynamic)task).Xml;
                    if (expected != null)
                    {
                        if (xml != expected) throw new IOException("任务已改变，请重新检查。");
                        RequireCurrentRegistration(xml, exe, sid);
                        scheduler.Folder.DeleteTask(TaskName(sid, kind), 0);
                    }
                    return xml;
                }
                finally { Release(task); }
            }
        }

        internal static bool HasManualTask(string sid)
        {
            string exe;
            return TaskSnapshot(sid, ElevatedTaskKind.Manual, null, out exe) != null;
        }

        internal static void VerifyExistingTasks(string sid, bool hasPreference)
        {
            foreach (var kind in new[] { ElevatedTaskKind.Logon, ElevatedTaskKind.Manual })
            {
                string exe;
                string xml = TaskSnapshot(sid, kind, null, out exe);
                if (xml != null) RequireCurrentRegistration(xml, exe, sid);
                else if (kind == ElevatedTaskKind.Manual && hasPreference)
                    throw new IOException("无法核实已有的管理员偏好，请按 README.md 手动核对。");
            }
        }

        internal static CleanupPlan InspectProtected(string sid)
        {
            VerifyCurrentUser(sid, false);
            var result = new CleanupPlan();
            string dir;
            try { dir = CurrentCopy(sid); }
            catch (Exception e)
            {
                result.Skip("无法核实当前程序和组件，已保留管理员任务与副本。" + e.Message);
                return result;
            }
            bool canRemoveCopy = true;
            foreach (var kind in new[] { ElevatedTaskKind.Logon, ElevatedTaskKind.Manual })
            {
                try
                {
                    string exe;
                    string xml = TaskSnapshot(sid, kind, null, out exe);
                    if (xml == null) continue;
                    if (!IsCurrentRegistration(xml, exe, StartupPackage.Executable, dir))
                    {
                        // A second package can share our content hash. Its task must keep that copy.
                        if (string.Equals(Path.GetDirectoryName(exe), dir, StringComparison.OrdinalIgnoreCase))
                            canRemoveCopy = false;
                        result.Skip("同名任务与当前路径或程序内容不符，已保留。详情见 README.md。");
                        continue;
                    }
                    if (kind == ElevatedTaskKind.Manual) result.OwnsManual = true;
                    result.Add((kind == ElevatedTaskKind.Manual ? "手动管理员授权" : "管理员登录任务") +
                        "  " + TaskName(sid, kind), xml, delegate {
                            string ignored;
                            TaskSnapshot(sid, kind, xml, out ignored);
                        });
                }
                catch (Exception ex)
                {
                    canRemoveCopy = false;
                    result.Skip("无法核实管理员任务，已保留相关副本。" + ex.Message);
                }
            }
            if (!canRemoveCopy) return result;
            string root = UserRuntimeRoot(sid);
            try
            {
                if (!PresentDirectory(dir)) return result;
                VerifyRoot(root);
                string id = Path.GetFileName(dir);
                var files = ReadCopy(dir, id, ValidateDirectory, ValidateProtectedFile);
                if (FileVersionInfo.GetVersionInfo(files[0]).ProductName != "Trackpad ForceClick")
                    throw new IOException("程序名称不匹配。");
                if (string.Equals(files[0], typeof(ElevatedLoginTask).Assembly.Location, StringComparison.OrdinalIgnoreCase))
                {
                    result.Skip("托盘正在使用本包的副本。请退出托盘，按住 Shift 双击本包中的 TrackpadForceClick.exe 再移除。");
                    return result;
                }
                result.Add("当前程序的受保护副本\r\n    " + dir, dir, delegate {
                    VerifyCurrentUser(sid, true);
                    VerifyRoot(root);
                    if (CurrentCopy(sid) != dir) throw new IOException("便携包内容已改变，请重新检查。");
                    foreach (var kind in new[] { ElevatedTaskKind.Logon, ElevatedTaskKind.Manual })
                    {
                        string exe;
                        if (TaskSnapshot(sid, kind, null, out exe) != null &&
                            string.Equals(Path.GetDirectoryName(exe), dir, StringComparison.OrdinalIgnoreCase))
                            throw new IOException("仍有计划任务使用该副本，已保留。");
                    }
                    DeleteCopy(dir, id, ValidateDirectory, ValidateProtectedFile);
                    // Only prune empty containers after removing this exact copy.
                    if (RemoveEmptyDirectory(root)) RemoveEmptyDirectory(Path.GetDirectoryName(root));
                });
            }
            catch (Exception e) { result.Skip("无法确认本包的受保护副本，已保留。" + e.Message); }
            return result;
        }

        private static bool RemoveEmptyDirectory(string path)
        {
            try { Directory.Delete(path, false); return true; }
            catch (IOException ex)
            {
                if ((ex.HResult & 0xffff) == 145) return false; // ERROR_DIR_NOT_EMPTY
                throw;
            }
        }

        private static void VerifyRoot(string root)
        {
            ValidateProgramFilesAncestors();
            ValidateDirectory(Path.GetDirectoryName(root));
            ValidateDirectory(root);
        }

        private static bool PresentDirectory(string path)
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.Directory) == 0)
                    throw new IOException("应为目录。");
                return true;
            }
            catch (DirectoryNotFoundException) { return false; }
            catch (FileNotFoundException) { return false; }
        }

        private static void ValidateProtectedFile(string path)
        {
            RejectReparsePoint(path);
            CheckProtection(File.GetAccessControl(path, AccessControlSections.Access | AccessControlSections.Owner), path);
        }

        // Only inspect those two nested folders. Never follow links or recursively delete a tree.
        internal static List<string> ReadCopy(string dir, string expectedId, Action<string> checkDir, Action<string> checkFile)
        {
            string id = Path.GetFileName(dir);
            if (!IsPayloadId(id) || id != expectedId) throw new IOException("副本目录名称无效。");
            var files = new List<string>();
            var names = new List<string> { ExecutableName };
            RejectReparsePoint(dir);
            checkDir(dir);
            names.AddRange(CadFiles);
            foreach (string name in names) files.Add(Path.Combine(dir, name));
            string tools = Path.Combine(dir, "tools");
            if (PresentDirectory(tools))
            {
                RejectReparsePoint(tools);
                checkDir(tools);
                names.Add("tools");
                CheckContents(tools, new[] { "7-Zip" });
                string zip = Path.Combine(tools, "7-Zip");
                RejectReparsePoint(zip);
                checkDir(zip);
                CheckContents(zip, new[] { "7z.exe", "7z.dll" });
                files.Add(Path.Combine(zip, "7z.exe"));
                files.Add(Path.Combine(zip, "7z.dll"));
            }
            CheckContents(dir, names);
            using (var sha = SHA256.Create())
            {
                var hashes = new StringBuilder();
                foreach (string file in files)
                {
                    RejectReparsePoint(file);
                    checkFile(file);
                    using (var stream = File.OpenRead(file)) hashes.Append(BitConverter.ToString(sha.ComputeHash(stream)));
                }
                string digest = BitConverter.ToString(sha.ComputeHash(Encoding.ASCII.GetBytes(hashes.ToString())))
                    .Replace("-", "").ToLowerInvariant();
                if (digest != id) throw new IOException("文件与副本目录的哈希不一致。");
            }
            return files;
        }

        private static void CheckContents(string dir, IEnumerable<string> names)
        {
            var actual = Directory.GetFileSystemEntries(dir).Select(Path.GetFileName);
            if (!actual.OrderBy(n => n, StringComparer.Ordinal).SequenceEqual(names.OrderBy(n => n, StringComparer.Ordinal)))
                throw new IOException("目录中存在额外文件或缺少组件。");
        }

        internal static void DeleteCopy(string dir, string expectedId, Action<string> checkDir, Action<string> checkFile)
        {
            var files = ReadCopy(dir, expectedId, checkDir, checkFile);
            if (string.Equals(files[0], typeof(ElevatedLoginTask).Assembly.Location, StringComparison.OrdinalIgnoreCase))
                throw new IOException("当前托盘正在使用这份副本。请从托盘退出，再从便携包打开并重新移除。");
            // Do not start deleting a set if one of its components is already in use.
            foreach (string file in files)
                using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None)) { }
            foreach (string file in files) File.Delete(file);
            if (files.Count == CadFiles.Length + 3)
            {
                Directory.Delete(Path.Combine(dir, ZipDirectory), false);
                Directory.Delete(Path.Combine(dir, "tools"), false);
            }
            Directory.Delete(dir, false);
        }
    }
}
