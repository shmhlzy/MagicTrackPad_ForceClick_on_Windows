using System;
using System.Runtime.InteropServices;

namespace TrackpadForceClick
{
    internal static class ExplorerIdentityChecks
    {
        private sealed class FaultingNamespace
        {
            public object Folder { get { return this; } }
            public object Self { get { throw new COMException("Optional namespace path is unavailable."); } }
        }

        internal static int Run()
        {
            const string oldPath = @"C:\first\same.txt";
            const string hitPath = @"C:\second\same.txt";
            if (ShellSelection.ConfirmsExplorerHit(1,false,true,"same","same",oldPath) ||
                ShellSelection.ConfirmsExplorerHit(1,true,false,"same","same",oldPath))
                throw new InvalidOperationException("Selection must cover the physical row throughout the native lookup.");
            if (!ShellSelection.ConfirmsExplorerHit(1,true,true,"same","same",hitPath) ||
                !ShellSelection.ConfirmsExplorerHit(1,true,true,"same.txt","same",hitPath))
                throw new InvalidOperationException("An already-selected result is usable on a repeat press.");
            if (ShellSelection.ConfirmsExplorerHit(2,true,true,"same","same",oldPath) ||
                ShellSelection.ConfirmsExplorerHit(1,true,true,"different","same",hitPath) ||
                ShellSelection.ConfirmsExplorerHit(1,true,true,"same","same",null))
                throw new InvalidOperationException("A unique matching native selection must accompany the hit.");
            if (ShellSelection.IsExplorerFileSystemFolder("search-ms:query=same") ||
                ShellSelection.IsExplorerFileSystemFolder("::{1234}") ||
                !ShellSelection.IsExplorerFileSystemFolder(@"C:\first") ||
                !ShellSelection.IsExplorerFileSystemFolder(@"\\server\share"))
                throw new InvalidOperationException("Virtual result rows cannot be mapped by their display index.");
            if (ShellSelection.ExplorerFolderPath(new FaultingNamespace()) != null ||
                ShellSelection.ExplorerFolderPath(new object()) != null)
                throw new InvalidOperationException("A provider may omit Folder.Self without invalidating its native selection.");
            var file = ShellPreviewItem.FromShellMetadata("same",oldPath,oldPath,false);
            if (!ShellSelection.CanPreviewUnchangedRename("same",file) ||
                ShellSelection.CanPreviewUnchangedRename("Same",file) ||
                ShellSelection.CanPreviewUnchangedRename("same.txt",file) ||
                ShellSelection.CanPreviewUnchangedRename("",file) ||
                ShellSelection.CanPreviewUnchangedRename("same",ShellPreviewItem.FromNames("same",null,"shell:Desktop")))
                throw new InvalidOperationException("A rename can only use its exact original display name and verified path.");
            if (Native.IsTextFocusClass("DirectUIHWND",false) || !Native.IsTextFocusClass("DirectUIHWND",true) ||
                !Native.IsTextFocusClass("Edit",false) || !Native.IsTextFocusClass("Windows.UI.Input.InputSite.WindowClass",false))
                throw new InvalidOperationException("The accessibility Edit node alone must not stand in for actual text focus.");
            return 22;
        }
    }
}
