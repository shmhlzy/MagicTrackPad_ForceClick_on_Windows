using System;
using System.IO;

namespace TrackpadForceClick
{
    // Input devices decide when to retain or dismiss a preview. They do not
    // decide which files can leave the built-in renderer.
    internal static class PeekFallback
    {
        internal static string Executable(PreviewTarget target)
        {
            return ValidSurface(target) ? Preview.PeekPath() : null;
        }

        private static bool ValidSurface(PreviewTarget target)
        {
            return target != null && !target.CommonPicker && target.Search == SearchSource.None;
        }

        internal static bool AllowsContent(LocalPreviewIssue issue)
        {
            return issue == LocalPreviewIssue.None;
        }

        internal static bool Ready(PreviewTarget target, string path, string executable,
            PreviewFileAvailability snapshot, LocalPreviewIssue issue, bool restricted)
        {
            if (!ValidSurface(target) || !StandalonePreview.CanUsePeek ||
                string.IsNullOrEmpty(executable) || string.IsNullOrEmpty(path) || restricted ||
                !AllowsContent(issue) || target.ResolvedItem == null || target.ResolvedItem.NativeOnly ||
                !string.Equals(target.ResolvedItem.FilePath, path, StringComparison.OrdinalIgnoreCase)) return false;
            return EligibleFile(path, snapshot);
        }

        internal static bool EligibleFile(string path, PreviewFileAvailability snapshot)
        {
            if (string.IsNullOrEmpty(path)) return false;
            bool absolute = path.StartsWith(@"\\",StringComparison.Ordinal) ||
                (path.Length>2 && path[1]==':' && (path[2]=='\\' || path[2]=='/'));
            if (!absolute || snapshot == null || snapshot.State != CloudAvailability.Available ||
                snapshot.Issue != LocalPreviewIssue.None || !snapshot.HasMetadata ||
                (snapshot.Attributes & (FileAttributes.Encrypted | FileAttributes.Offline)) != 0) return false;
            if ((snapshot.Attributes & FileAttributes.Directory) != 0) return true;
            return (!PeekImagePreviewer.Supports(path) || snapshot.Length <= PeekImagePreviewer.MaxFileBytes) &&
                   (!LocalPreviewCad.IsDwg(path) || snapshot.Length <= LocalPreviewDwg.MaxBytes);
        }

        internal static bool CanAuto(bool ready, bool windowFailed, LocalPreviewKind kind, string path)
        {
            // There is no reason to replace a working details page. If the
            // window itself failed, never bypass a parser or pending limit check.
            return ready && windowFailed && kind == LocalPreviewKind.Details && !PeekImagePreviewer.Supports(path);
        }

        internal static bool CanOffer(bool ready, bool retained, bool loaded)
        {
            return ready && retained && loaded;
        }

        internal static bool SameItem(PreviewFileAvailability before, PreviewFileAvailability now)
        {
            if (before == null || now == null || !before.HasMetadata || !now.HasMetadata ||
                ((before.Attributes ^ now.Attributes) & FileAttributes.Directory) != 0 ||
                before.CreationTime != now.CreationTime) return false;
            return (now.Attributes & FileAttributes.Directory) != 0 ||
                (before.Length == now.Length && before.LastWriteTime == now.LastWriteTime);
        }
    }
}
