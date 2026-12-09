using System;

namespace TrackpadForceClick
{
    internal static class ExplorerIdentityChecks
    {
        internal static int Run()
        {
            const string oldPath = @"C:\first\same.txt";
            const string hitPath = @"C:\second\same.txt";
            if (ShellSelection.ConfirmedExplorerSelectionChange(oldPath,oldPath,"same","same"))
                throw new InvalidOperationException("Matching names cannot authorize the stale shell selection.");
            if (!ShellSelection.ConfirmedExplorerSelectionChange(oldPath,hitPath,"same","same"))
                throw new InvalidOperationException("The requested row became the new native selection.");
            if (ShellSelection.ConfirmedExplorerSelectionChange(oldPath,hitPath,"different","same"))
                throw new InvalidOperationException("Changed selection does not identify the physical hit.");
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
            return 12;
        }
    }
}
