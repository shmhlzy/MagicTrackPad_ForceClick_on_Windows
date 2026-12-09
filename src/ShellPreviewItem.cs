using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace TrackpadForceClick
{
    // A shell item can be a real selected object even when SIGDN_FILESYSPATH
    // is unavailable. Only FilePath may ever be passed to the CLI.
    internal sealed class ShellPreviewItem
    {
        internal readonly string DisplayName, FilePath, NativeIdentity;
        internal readonly bool Directory;
        internal readonly FileAttributes? KnownFileAttributes;
        private bool? ambiguous;
        internal bool NativeOnly { get { return FilePath == null; } }

        private ShellPreviewItem(string display, string path, string nativeIdentity, bool directory, FileAttributes? attributes = null)
        {
            DisplayName = display; FilePath = path; NativeIdentity = nativeIdentity; Directory = directory;
            KnownFileAttributes = attributes;
        }

        internal static ShellPreviewItem FromNames(string displayName, string fileSystemPath, string nativeIdentity)
        {
            FileAttributes attributes;
            if (ShellSelection.TryGetItemAttributes(fileSystemPath, out attributes))
                return new ShellPreviewItem(displayName, fileSystemPath, nativeIdentity,
                    (attributes & FileAttributes.Directory) != 0, attributes);
            return String.IsNullOrEmpty(displayName) ? null : new ShellPreviewItem(displayName, null, nativeIdentity, false);
        }

        // A PIDL / FolderItem already supplies a filesystem identity. Don't stat it
        // again on the shell STA; in particular a sleeping share can outlive the hold.
        internal static ShellPreviewItem FromShellMetadata(string display, string path, string identity, bool? folder)
        {
            if (!String.IsNullOrEmpty(path))
            {
                try
                {
                    string root=Path.GetPathRoot(path);
                    if (root!=null && root.Length>=3)
                    {
                        var item=new ShellPreviewItem(display,path,identity,folder.GetValueOrDefault());
                        // Some shell extensions expose e.g. ZIPs as navigable folders.
                        // A hidden extension in that case cannot be certified from the
                        // apparent folder name; retain its known physical path instead.
                        if (!folder.HasValue || (folder.Value &&
                            !String.Equals(display,Path.GetFileName(path),StringComparison.OrdinalIgnoreCase) &&
                            String.Equals(display,Path.GetFileNameWithoutExtension(path),StringComparison.OrdinalIgnoreCase)))
                            item.ambiguous=true;
                        return item;
                    }
                }
                catch(ArgumentException) { }
                catch(NotSupportedException) { }
            }
            return String.IsNullOrEmpty(display) ? null : new ShellPreviewItem(display,null,identity,false);
        }

        private static object Property(object item,string name)
        {
            try { return item.GetType().InvokeMember(name,BindingFlags.GetProperty,null,item,null); }
            catch (COMException) { return null; }
            catch (TargetInvocationException e)
            {
                if (e.InnerException is COMException) return null;
                throw;
            }
        }

        internal static ShellPreviewItem FromFolderItem(object item)
        {
            if (item == null) return null;
            string display = Property(item,"Name") as string;
            string identity = Property(item,"Path") as string;
            bool fileSystem = Equals(Property(item,"IsFileSystem"), true);
            bool? folder = fileSystem ? Property(item,"IsFolder") as bool? : null;
            return FromShellMetadata(display,fileSystem ? identity : null,identity,folder);
        }

        internal bool NeedsPrivatePreview()
        {
            return NeedsPrivatePreview(ShellSelection.HasAmbiguousDisplayName);
        }

        internal bool NeedsPrivatePreview(PreviewTarget click)
        {
            var last = click.CaptionProbeItem;
            if (last!=null && last.ambiguous.HasValue && last.Directory==Directory &&
                String.Equals(last.FilePath,FilePath,StringComparison.OrdinalIgnoreCase) &&
                String.Equals(last.DisplayName,DisplayName,StringComparison.OrdinalIgnoreCase))
                return last.ambiguous.Value;
            bool result=NeedsPrivatePreview();
            click.CaptionProbeItem=this;
            return result;
        }

        internal bool NeedsPrivatePreview(Func<string,string,bool,bool> readSiblings)
        {
            if (NativeOnly) return false;
            if (ambiguous.HasValue) return ambiguous.Value;
            bool result = String.IsNullOrEmpty(DisplayName) ||
                (ShellSelection.MayHaveAmbiguousName(FilePath,DisplayName,Directory) &&
                    CaptionProbe.Check(delegate { return readSiblings(FilePath,DisplayName,Directory); }));
            ambiguous=result;
            return result;
        }

        // If a sibling lookup stalls, its result can only affect the choice of
        // preview process. The identified file can still open by explicit path.
        private static class CaptionProbe
        {
            private static readonly SemaphoreSlim slots = new SemaphoreSlim(2,2);
            private sealed class Result { internal bool done, ambiguous = true; }

            internal static bool Check(Func<bool> read)
            {
                if (!slots.Wait(0)) return true;
                var result = new Result();
                lock (result)
                {
                    if (!ThreadPool.QueueUserWorkItem(delegate {
                        bool value = true;
                        try { value = read(); }
                        catch (Exception) { /* A provider failure requires the private path. */ }
                        finally
                        {
                            slots.Release();
                            lock (result) { result.ambiguous=value; result.done=true; Monitor.Pulse(result); }
                        }
                    })) { slots.Release(); return true; }
                    Monitor.Wait(result,30);
                    return !result.done || result.ambiguous;
                }
            }
        }

        internal static string Bind(PreviewTarget target, ShellPreviewItem item)
        {
            target.ResolvedItem = item;
            target.SelectedDisplayName = item == null ? null : item.DisplayName;
            target.AmbiguousDisplayName = item != null && item.NeedsPrivatePreview(target);
            // In the established async reader, null means selection is not
            // ready. An empty dispatch argument carries a verified native-only item.
            return item == null ? null : (item.FilePath ?? String.Empty);
        }
    }
}
