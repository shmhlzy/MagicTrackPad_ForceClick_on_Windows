using System.IO;

namespace TrackpadForceClick
{
    internal enum LocalPreviewIssue { None, PasswordRequired, Damaged, Unreadable, CloudOnly, CloudIncomplete }

    internal sealed class LocalPreviewReadException : IOException
    {
        internal LocalPreviewIssue Issue { get; private set; }

        internal LocalPreviewReadException(LocalPreviewIssue issue, string message) : base(message)
        {
            Issue = issue;
        }
    }
}
