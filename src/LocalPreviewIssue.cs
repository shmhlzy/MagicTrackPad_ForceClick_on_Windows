using System.IO;

namespace TrackpadForceClick
{
    internal enum LocalPreviewIssue
    {
        None, PasswordRequired, Damaged, Unreadable, CloudOnly, CloudIncomplete,
        NetworkUnavailable, NetworkTimeout, NetworkUnreadable, NetworkBusy,
        DwgNoThumbnail, DwfNoPreview, DxfNoGeometry, DwgRenderFailed, DwgRenderTimeout, VisioNoPreview, DwgTooLarge,
        DwgRenderRestricted, DwgRuntimeMissing,
        ImageFileTooLarge, ImageTooManyPixels
    }

    internal sealed class LocalPreviewReadException : IOException
    {
        internal LocalPreviewIssue Issue { get; private set; }

        internal LocalPreviewReadException(LocalPreviewIssue issue, string message) : base(message)
        {
            Issue = issue;
        }
    }
}
