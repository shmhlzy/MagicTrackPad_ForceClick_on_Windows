using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace TrackpadForceClick
{
    internal enum PickerCaptionSource { Navigation, FolderBreadcrumb, DesktopRoot }

    internal sealed class PickerCloudEntry
    {
        internal readonly string Name;
        internal readonly DateTime Modified;

        internal PickerCloudEntry(string name, DateTime modified)
        {
            Name = name;
            Modified = modified;
        }
    }

    internal static class PickerShellLocation
    {
        internal const string DesktopNamespace = "shell:Desktop";

        private const uint NormalDisplayName = 0, AddressDisplayName = 0x8007c001, FileSystemPath = 0x80058000;
        private const uint FolderAttribute = 0x20000000;
        private const int EnumerationBudgetMs = 850;
        private const int DesktopFolder = 0;
        private const string QuickAccess = "shell:::{679F85CB-0220-4080-B29B-5540CC05AAB6}";
        private const string RegisteredDesktop = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace";
        private const string OneDriveAccounts = @"Software\Microsoft\OneDrive\Accounts";
        private const string RegisteredSyncRoots = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager";
        private static readonly Guid DesktopId = new Guid("B4BFCC3A-DB2C-424C-B029-7FE99A87C641");
        private static readonly Guid ShellDesktopId = new Guid("00021400-0000-0000-C000-000000000046");
        private static readonly Guid OneDrivePersonal = new Guid("018D5C66-4533-4307-9B53-224DE2ED1FE6");
        private static readonly Guid ShellFolderShortcut = new Guid("0E5AAE11-A475-4C5B-AB00-C66DE400274E");
        private static readonly Guid EnumItemsHandler = new Guid("94f60519-2850-4924-aa5a-d15e84868039");
        private static readonly Guid PublicDocuments = new Guid("ED4824AF-DCE4-45A8-81E2-FC7965083634");
        private static readonly Guid[] KnownLocations = {
            DesktopId,
            new Guid("374DE290-123F-4565-9164-39C4925E467B"), // Downloads
            new Guid("FDD39AD0-238F-46AF-ADB4-6C85480369C7"), // Documents
            new Guid("33E28130-4E1E-4676-835A-98395C3BC3BB"), // Pictures
            new Guid("4BD8D571-6D19-48D3-BE97-422220080E43"), // Music
            new Guid("18989B1D-99B5-455B-841C-AB7C74E4DDFC"), // Videos
            new Guid("5E6C858F-0E22-4760-9AFE-EA3317B67173"), // Profile
            PublicDocuments,
            new Guid("A52BBA46-E9E1-435F-B3D9-28DAA648C0F6")  // OneDrive
        };
        private static readonly string[] KnownParsingNames = {
            DesktopNamespace, "shell:Downloads", "shell:Personal", "shell:My Pictures",
            "shell:My Music", "shell:My Video", "shell:Profile", "shell:Common Documents", "shell:OneDrive"
        };

        // The caller only passes a parsing name read from the picker's own address controls.
        // In particular, do not send arbitrary display captions to the Shell parser.
        internal static string ResolveParsingName(string parsingName)
        {
            if (String.IsNullOrWhiteSpace(parsingName)) return null;
            parsingName = parsingName.Trim();
            Guid folderId;
            if (!IsSingleNamespaceId(parsingName, out folderId))
            {
                int index = Array.FindIndex(KnownParsingNames,
                    name => String.Equals(name, parsingName, StringComparison.OrdinalIgnoreCase));
                if (index < 0) return null;
                folderId = KnownLocations[index];
            }
            if (folderId == DesktopId || folderId == ShellDesktopId) return DesktopNamespace;
            if (folderId == OneDrivePersonal) folderId = KnownLocations[KnownLocations.Length - 1];

            IShellItem item = null;
            try
            {
                if (Array.IndexOf(KnownLocations, folderId) >= 0)
                {
                    item = OpenKnownFolder(folderId);
                    return BackingFolder(item);
                }
                string expected;
                using (var registration = Registry.CurrentUser.OpenSubKey(RegisteredDesktop + "\\" + folderId.ToString("B")))
                    if (registration == null || !TryGetFolderShortcut(folderId, out expected) || expected == null)
                        return null;
                item = FromParsingName("::" + folderId.ToString("B"));
                string actual = BackingFolder(item);
                return String.Equals(actual, expected, StringComparison.OrdinalIgnoreCase) ? actual : null;
            }
            finally { Release(item); }
        }

        // A caption is useful only when the picker independently corroborates
        // that this is a top-level navigation location. Compare with captions
        // obtained live from the Shell, including the user's redirected roots.
        internal static string ResolveCaption(string caption, PickerCaptionSource source = PickerCaptionSource.Navigation)
        {
            if (String.IsNullOrWhiteSpace(caption)) return null;
            string matched = null, desktopPath = null;
            bool matchedVirtual = false;
            foreach (Guid id in KnownLocations)
            {
                IShellItem item = null;
                try
                {
                    item = OpenKnownFolder(id);
                    if (item == null) continue;
                    bool isDesktop = id == DesktopId;
                    if (isDesktop) desktopPath = BackingFolder(item);
                    if (!FolderCaptionMatches(item, caption, id == PublicDocuments)) continue;
                    string candidate = isDesktop ? DesktopNamespace : BackingFolder(item);
                    if (!AddCandidate(ref matched, ref matchedVirtual, candidate, desktopPath)) return null;
                }
                finally { Release(item); }
            }

            // With no matching navigation item, a display caption alone must
            // never select an arbitrary pin. Require a matching Windows known folder.
            if (source != PickerCaptionSource.Navigation && matched == null) return null;
            if (source == PickerCaptionSource.DesktopRoot && matched != DesktopNamespace) return null;

            // Quick Access supplies the actual registered/pinned target, including
            // arbitrary directories. The Shell desktop contributes registered
            // provider roots (for example, separate OneDrive accounts).
            var elapsed = Stopwatch.StartNew();
            IShellItem roots = null;
            try
            {
                roots = FromParsingName(QuickAccess);
                if (!CollectCaption(roots, caption, desktopPath, elapsed, ref matched, ref matchedVirtual)) return null;
            }
            finally { Release(roots); }
            roots = null;
            try
            {
                roots = OpenDesktop();
                if (!CollectCaption(roots, caption, desktopPath, elapsed, ref matched, ref matchedVirtual)) return null;
            }
            finally { Release(roots); }
            if (!CollectRegisteredCaptions(caption, desktopPath, elapsed, ref matched, ref matchedVirtual)) return null;
            // A restored Desktop directory excludes public Desktop items. Only
            // the namespace root merges personal, public and virtual entries.
            return source == PickerCaptionSource.FolderBreadcrumb && matched == DesktopNamespace ? desktopPath : matched;
        }

        // Windows may label cloud roots with a personalized account name. The
        // caller verifies independent cloud UI and navigation evidence first.
        // Here require the active user's registered sync root and independent
        // name/time corroboration from multiple direct items before using it.
        internal static string ResolveOneDriveFromRows(string caption, IList<PickerCloudEntry> rows)
        {
            if (String.IsNullOrEmpty(caption) || rows == null || rows.Count < 2) return null;
            int separator = caption.LastIndexOf(" - ", StringComparison.Ordinal);
            if (separator <= 0 || separator + 3 == caption.Length) return null;
            string label = caption.Substring(separator + 3);
            bool personal = label == "Personal" || label == "个人" || label == "個人";
            string verified = personal ? ResolveParsingName("shell:OneDrive") : ResolveCaption("OneDrive - " + label);
            if (!personal && verified == null) return null;

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string sid;
                using (var identity = WindowsIdentity.GetCurrent()) sid = identity.User.Value;
                string prefix = "OneDrive!" + sid + "!";
                using (var roots = Registry.LocalMachine.OpenSubKey(RegisteredSyncRoots))
                {
                    if (roots == null) return null;
                    foreach (string registration in roots.GetSubKeyNames())
                    {
                        if (!registration.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                        string account = registration.Substring(prefix.Length);
                        bool matchesAccount = personal ?
                            String.Equals(account, "Personal", StringComparison.OrdinalIgnoreCase) : IsBusinessAccount(account);
                        if (!matchesAccount) continue;
                        using (var users = roots.OpenSubKey(registration + @"\UserSyncRoots"))
                        {
                            if (users == null) continue;
                            string path = CommonPickerSelection.CanonicalPath(users.GetValue(sid) as string);
                            if (path == null || path.StartsWith(@"\\", StringComparison.Ordinal) ||
                                (verified != null && !String.Equals(verified, path, StringComparison.OrdinalIgnoreCase)) ||
                                !AgreesWithRegisteredAccount(account, path) || !IsDirectoryPath(path)) continue;
                            paths.Add(path);
                        }
                    }
                }
            }
            catch (UnauthorizedAccessException) { return null; }
            catch (System.Security.SecurityException) { return null; }

            string match = null;
            var elapsed = Stopwatch.StartNew();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
                if (row == null || String.IsNullOrWhiteSpace(row.Name) || !names.Add(row.Name)) return null;
            foreach (string path in paths)
            {
                var items = ReadNamedCloudItems(path, names, elapsed);
                if (items == null) return null;
                var distinctPaths = new HashSet<string>(StringComparer.Ordinal);
                bool agrees;
                try
                {
                    agrees = MatchesCloudEntries(rows, delegate(string name) {
                        FileSystemInfo item;
                        if (!items.TryGetValue(name, out item) || !distinctPaths.Add(item.FullName)) return null;
                        return item.LastWriteTime;
                    });
                }
                catch (IOException) { return null; }
                catch (UnauthorizedAccessException) { return null; }
                if (!agrees) continue;
                if (match != null) return null;
                match = path;
            }
            return match;
        }

        private static Dictionary<string, FileSystemInfo> ReadNamedCloudItems(string path,
            HashSet<string> names, Stopwatch elapsed)
        {
            var result = new Dictionary<string, FileSystemInfo>(StringComparer.OrdinalIgnoreCase);
            try
            {
                // Directory enumeration supplies the timestamp metadata and
                // checks all sibling names without opening any cloud file body.
                foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos())
                {
                    if (elapsed.ElapsedMilliseconds >= EnumerationBudgetMs) return null;
                    if (names.Contains(item.Name) && !AddCloudItem(result, item.Name, item)) return null;
                    if (item is DirectoryInfo) continue;
                    string stem = Path.GetFileNameWithoutExtension(item.Name);
                    if (stem == item.Name || !names.Contains(stem)) continue;
                    IShellItem shellItem = null;
                    try
                    {
                        // A matching stem alone is insufficient: the extension
                        // must actually be hidden in this file's Shell caption.
                        shellItem = FromParsingName(item.FullName);
                        if (shellItem == null) return null;
                        if (String.Equals(stem, ReadDisplayName(shellItem, NormalDisplayName), StringComparison.OrdinalIgnoreCase) &&
                            !AddCloudItem(result, stem, item)) return null;
                    }
                    finally { Release(shellItem); }
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            return result;
        }

        private static bool AddCloudItem(Dictionary<string, FileSystemInfo> result, string name, FileSystemInfo item)
        {
            FileSystemInfo prior;
            if (result.TryGetValue(name, out prior))
                return String.Equals(prior.FullName, item.FullName, StringComparison.Ordinal);
            result.Add(name, item);
            return true;
        }

        internal static bool MatchesCloudEntries(IList<PickerCloudEntry> rows, Func<string, DateTime?> readModified)
        {
            if (rows == null || readModified == null || rows.Count < 2) return false;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                if (row == null || String.IsNullOrWhiteSpace(row.Name) || row.Modified == DateTime.MinValue ||
                    !seen.Add(row.Name)) return false;
                var actual = readModified(row.Name);
                if (!actual.HasValue || MinuteAsDisplayed(actual.Value) != MinuteAsDisplayed(row.Modified)) return false;
            }
            return seen.Count >= 2;
        }

        private static long MinuteAsDisplayed(DateTime value)
        {
            return (value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value).Ticks / TimeSpan.TicksPerMinute;
        }

        private static bool IsBusinessAccount(string key)
        {
            int number;
            return key.StartsWith("Business", StringComparison.OrdinalIgnoreCase) &&
                Int32.TryParse(key.Substring("Business".Length), out number) && number > 0;
        }

        private static bool AgreesWithRegisteredAccount(string account, string path)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(OneDriveAccounts + "\\" + account))
                {
                    if (key == null) return true;
                    var registeredPath = key.GetValue("UserFolder") as string;
                    return registeredPath == null || String.Equals(path, CommonPickerSelection.CanonicalPath(registeredPath),
                        StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (UnauthorizedAccessException) { return true; }
            catch (System.Security.SecurityException) { return true; }
        }

        internal static ShellPreviewItem FindNamespaceItem(string location, string rowName, string nameColumn,
            out SelectionIssue issue)
        {
            issue = SelectionIssue.NotFileSystem;
            if (location != DesktopNamespace || (String.IsNullOrEmpty(rowName) && String.IsNullOrEmpty(nameColumn)))
                return null;

            IShellItem desktop = null;
            IEnumShellItems children = null;
            string matchedPath = null, matchedDisplay = null;
            bool matchedVirtual = false;
            var elapsed = Stopwatch.StartNew();
            try
            {
                issue = SelectionIssue.ViewPending;
                desktop = OpenDesktop();
                children = OpenChildren(desktop);
                if (children == null) return null;

                while (elapsed.ElapsedMilliseconds < EnumerationBudgetMs)
                {
                    IShellItem child = null;
                    try
                    {
                        uint read;
                        int result = children.Next(1, out child, out read);
                        if (result == 1 && read == 0) break;
                        if (result != 0 || read != 1 || child == null) return null;
                        string display = ReadDisplayName(child, NormalDisplayName);
                        if (String.IsNullOrEmpty(display)) return null;
                        string path = CommonPickerSelection.CanonicalPath(ReadDisplayName(child, FileSystemPath));
                        if (!MatchesRow(display, rowName, nameColumn) &&
                            (path == null || !MatchesRow(Path.GetFileName(path), rowName, nameColumn))) continue;
                        if (!AddCandidate(ref matchedPath, ref matchedVirtual, path, null))
                        { issue = SelectionIssue.AmbiguousPickerItem; return null; }
                        if (path != null) matchedDisplay = display;
                    }
                    finally { Release(child); }
                }
                if (elapsed.ElapsedMilliseconds >= EnumerationBudgetMs) return null;
                if (matchedPath == null)
                {
                    issue = matchedVirtual ? SelectionIssue.NotFileSystem : SelectionIssue.Missing;
                    return null;
                }
                // Attribute reads leave placeholder hydration decisions to the usual preview route.
                var item = ShellPreviewItem.FromNames(matchedDisplay, matchedPath, matchedPath);
                if (item == null || item.NativeOnly) { issue = SelectionIssue.Missing; return null; }
                issue = SelectionIssue.None;
                return item;
            }
            finally
            {
                Release(children);
                Release(desktop);
            }
        }

        private static bool CollectCaption(IShellItem root, string caption, string desktopPath, Stopwatch elapsed,
            ref string matched, ref bool matchedVirtual)
        {
            if (root == null) return true;
            IEnumShellItems children = null;
            try
            {
                children = OpenChildren(root);
                if (children == null) return true;
                while (elapsed.ElapsedMilliseconds < EnumerationBudgetMs)
                {
                    IShellItem child = null;
                    try
                    {
                        uint read;
                        int result = children.Next(1, out child, out read);
                        if (result == 1 && read == 0) return true;
                        if (result != 0 || read != 1 || child == null) return false;
                        uint attributes;
                        if (FolderCaptionMatches(child, caption) &&
                            child.GetAttributes(FolderAttribute, out attributes) >= 0 && (attributes & FolderAttribute) != 0 &&
                            !AddCandidate(ref matched, ref matchedVirtual, BackingFolder(child), desktopPath)) return false;
                    }
                    finally { Release(child); }
                }
                return false;
            }
            finally { Release(children); }
        }

        private static bool CollectRegisteredCaptions(string caption, string desktopPath, Stopwatch elapsed,
            ref string matched, ref bool matchedVirtual)
        {
            try
            {
                // Providers such as OneDrive Business publish Desktop namespace
                // aliases. Limit this supplemental lookup to the built-in Shell
                // folder shortcut and validate that its native path matches the
                // registered target, rather than opening arbitrary CLSIDs.
                using (var registrations = Registry.CurrentUser.OpenSubKey(RegisteredDesktop))
                {
                    if (registrations == null) return true;
                    foreach (string name in registrations.GetSubKeyNames())
                    {
                        if (elapsed.ElapsedMilliseconds >= EnumerationBudgetMs) return false;
                        Guid id;
                        string expected;
                        if (!Guid.TryParseExact(name, "B", out id) || !TryGetFolderShortcut(id, out expected)) continue;
                        IShellItem item = null;
                        try
                        {
                            item = FromParsingName("::" + id.ToString("B"));
                            if (item == null) continue;
                            bool nativeMatch = FolderCaptionMatches(item, caption);
                            if (!nativeMatch && (expected == null || !caption.Contains(" - "))) continue;
                            string path = BackingFolder(item);
                            if (!nativeMatch &&
                                (!String.Equals(expected, path, StringComparison.OrdinalIgnoreCase) ||
                                !MatchesOneDriveBusinessCaption(caption, path, ReadDisplayName(item, NormalDisplayName)))) continue;
                            if (expected != null && !String.Equals(expected, path, StringComparison.OrdinalIgnoreCase))
                                path = null;
                            if (!AddCandidate(ref matched, ref matchedVirtual, path, desktopPath)) return false;
                        }
                        finally { Release(item); }
                    }
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            return true;
        }

        private static bool MatchesOneDriveBusinessCaption(string caption, string path, string shellCaption)
        {
            const string oneDrivePrefix = "OneDrive - ";
            if (shellCaption == null || !shellCaption.StartsWith(oneDrivePrefix, StringComparison.Ordinal)) return false;
            string tenant = shellCaption.Substring(oneDrivePrefix.Length);
            string suffix = " - " + tenant;
            if (tenant.Length == 0 || !caption.EndsWith(suffix, StringComparison.Ordinal)) return false;
            string owner = caption.Substring(0, caption.Length - suffix.Length);
            if (owner.Length == 0) return false;
            try
            {
                using (var accounts = Registry.CurrentUser.OpenSubKey(OneDriveAccounts))
                {
                    if (accounts == null) return false;
                    foreach (string key in accounts.GetSubKeyNames())
                    {
                        if (!IsBusinessAccount(key)) continue;
                        using (var account = accounts.OpenSubKey(key))
                        {
                            if (account == null) continue;
                            string root = CommonPickerSelection.CanonicalPath(account.GetValue("UserFolder") as string);
                            if (String.Equals(root, path, StringComparison.OrdinalIgnoreCase) &&
                                (String.Equals(owner, account.GetValue("DisplayName") as string, StringComparison.Ordinal) ||
                                String.Equals(owner, account.GetValue("UserName") as string, StringComparison.Ordinal) ||
                                String.Equals(owner, account.GetValue("FirstName") as string, StringComparison.Ordinal)))
                                return true;
                        }
                    }
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            return false;
        }

        private static bool TryGetFolderShortcut(Guid id, out string target)
        {
            target = null;
            string path = @"CLSID\" + id.ToString("B");
            using (var server = Registry.ClassesRoot.OpenSubKey(path + @"\InProcServer32"))
            using (var instance = Registry.ClassesRoot.OpenSubKey(path + @"\Instance"))
            {
                Guid delegateId;
                if (server == null || instance == null ||
                    !String.Equals(server.GetValue(null) as string, Path.Combine(Environment.SystemDirectory, "shell32.dll"),
                        StringComparison.OrdinalIgnoreCase) ||
                    !Guid.TryParse(instance.GetValue("CLSID") as string, out delegateId) || delegateId != ShellFolderShortcut)
                    return false;
            }
            using (var bag = Registry.ClassesRoot.OpenSubKey(path + @"\Instance\InitPropertyBag"))
                if (bag != null) target = CommonPickerSelection.CanonicalPath(bag.GetValue("TargetFolderPath") as string);
            return target != null || id == OneDrivePersonal;
        }

        private static bool AddCandidate(ref string matched, ref bool matchedVirtual, string candidate, string desktopPath)
        {
            if (candidate == null)
            {
                matchedVirtual = true;
                return matched == null;
            }
            if (String.Equals(candidate, desktopPath, StringComparison.OrdinalIgnoreCase)) candidate = DesktopNamespace;
            if (matchedVirtual || (matched != null && !String.Equals(matched, candidate, StringComparison.OrdinalIgnoreCase)))
                return false;
            matched = candidate;
            return true;
        }

        private static bool FolderCaptionMatches(IShellItem item, string caption, bool publicDocuments = false)
        {
            string normal = ReadDisplayName(item, NormalDisplayName);
            if (string.Equals(normal, caption, StringComparison.Ordinal)) return true;
            string address = ReadDisplayName(item, AddressDisplayName);
            if (!AddressMatches(caption, publicDocuments, address)) return false;
            // Quick Access may enumerate the same physical folder a second time.
            if (address != "Documents") return true;
            string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments, Environment.SpecialFolderOption.DoNotVerify);
            return string.IsNullOrEmpty(common) || !string.Equals(BackingFolder(item), common, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool AddressMatches(string caption, bool publicDocuments, string address)
        {
            // The shared folder has its own display name but its address can simply be Documents.
            return !publicDocuments && string.Equals(address, caption, StringComparison.Ordinal);
        }

        private static bool MatchesRow(string candidate, string rowName, string nameColumn)
        {
            return !String.IsNullOrEmpty(candidate) && (String.Equals(candidate, rowName, StringComparison.OrdinalIgnoreCase) ||
                String.Equals(candidate, nameColumn, StringComparison.OrdinalIgnoreCase));
        }

        // System.ItemPathDisplay is the Shell's localized path for a physical folder.
        internal static string DirectoryDisplayPath(string directory)
        {
            const uint fastPropertiesOnly = 8;
            Guid iid = typeof(IPropertyStore).GUID;
            IPropertyStore store;
            if (SHGetPropertyStoreFromParsingName(directory, IntPtr.Zero, fastPropertiesOnly, ref iid, out store) != 0 || store == null)
                return null;
            var key = new PropertyKey { Format = new Guid("E3E0584C-B788-4A5A-BB20-7F5A44C9ACDD"), Id = 7 };
            var value = new PropertyValue();
            try
            {
                int status = store.GetValue(ref key, out value);
                if (status != 0 || value.Pointer == IntPtr.Zero) return null;
                if (value.Type == 31) return Marshal.PtrToStringUni(value.Pointer); // VT_LPWSTR
                return value.Type == 8 ? Marshal.PtrToStringBSTR(value.Pointer) : null;
            }
            finally
            {
                PropVariantClear(ref value);
                Release(store);
            }
        }

        internal static string DirectoryDisplayName(string directory)
        {
            IShellItem item = FromParsingName(directory);
            if (item == null) return null;
            try { return ReadDisplayName(item, NormalDisplayName); }
            finally { Release(item); }
        }

        private static bool IsSingleNamespaceId(string value, out Guid id)
        {
            if (value.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) value = value.Substring(6);
            id = Guid.Empty;
            return value.StartsWith("::", StringComparison.Ordinal) && Guid.TryParseExact(value.Substring(2), "B", out id);
        }

        private static string BackingFolder(IShellItem item)
        {
            if (item == null) return null;
            string path = CommonPickerSelection.CanonicalPath(ReadDisplayName(item, FileSystemPath));
            return IsDirectoryPath(path) ? path : null;
        }

        private static bool IsDirectoryPath(string path)
        {
            FileAttributes attributes;
            return path != null && ShellSelection.TryGetItemAttributes(path, out attributes) &&
                (attributes & FileAttributes.Directory) != 0;
        }

        private static IShellItem OpenDesktop()
        {
            IntPtr pidl;
            if (SHGetSpecialFolderLocation(IntPtr.Zero, DesktopFolder, out pidl) != 0 || pidl == IntPtr.Zero) return null;
            try
            {
                IShellItem desktop;
                Guid iid = typeof(IShellItem).GUID;
                return SHCreateItemFromIDList(pidl, ref iid, out desktop) == 0 ? desktop : null;
            }
            finally { Marshal.FreeCoTaskMem(pidl); }
        }

        private static IShellItem FromParsingName(string name)
        {
            Guid iid = typeof(IShellItem).GUID;
            IShellItem item;
            return SHCreateItemFromParsingName(name, IntPtr.Zero, ref iid, out item) == 0 ? item : null;
        }

        private static IShellItem OpenKnownFolder(Guid location)
        {
            Guid iid = typeof(IShellItem).GUID;
            IShellItem item;
            return SHGetKnownFolderItem(ref location, 0, IntPtr.Zero, ref iid, out item) == 0 ? item : null;
        }

        private static IEnumShellItems OpenChildren(IShellItem root)
        {
            if (root == null) return null;
            Guid handler = EnumItemsHandler, iid = typeof(IEnumShellItems).GUID;
            IEnumShellItems children;
            return root.BindToHandler(IntPtr.Zero, ref handler, ref iid, out children) == 0 ? children : null;
        }

        private static string ReadDisplayName(IShellItem item, uint kind)
        {
            IntPtr text = IntPtr.Zero;
            try { return item.GetDisplayName(kind, out text) == 0 && text != IntPtr.Zero ? Marshal.PtrToStringUni(text) : null; }
            finally { if (text != IntPtr.Zero) Marshal.FreeCoTaskMem(text); }
        }

        private static void Release(object instance)
        {
            if (instance != null) Marshal.ReleaseComObject(instance);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            [PreserveSig] int BindToHandler(IntPtr context, ref Guid handler, ref Guid iid,
                [MarshalAs(UnmanagedType.Interface)] out IEnumShellItems enumerator);
            void GetParent();
            [PreserveSig] int GetDisplayName(uint kind, out IntPtr name);
            [PreserveSig] int GetAttributes(uint mask, out uint attributes);
        }

        [ComImport, Guid("70629033-E363-4A28-A567-0DB78006E6D7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IEnumShellItems
        {
            [PreserveSig] int Next(uint requested, [MarshalAs(UnmanagedType.Interface)] out IShellItem item, out uint read);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey { internal Guid Format; internal uint Id; }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropertyValue
        {
            [FieldOffset(0)] internal ushort Type;
            [FieldOffset(8)] internal IntPtr Pointer;
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            void GetCount();
            void GetAt();
            [PreserveSig] int GetValue(ref PropertyKey key, out PropertyValue value);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr context, uint flags, ref Guid iid,
            [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);
        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int PropVariantClear(ref PropertyValue value);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem item);
        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderItem(ref Guid location, uint flags, IntPtr token, ref Guid iid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem item);
        [DllImport("shell32.dll")]
        private static extern int SHGetSpecialFolderLocation(IntPtr owner, int folder, out IntPtr pidl);
        [DllImport("shell32.dll")]
        private static extern int SHCreateItemFromIDList(IntPtr pidl, ref Guid iid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem item);
    }
}
