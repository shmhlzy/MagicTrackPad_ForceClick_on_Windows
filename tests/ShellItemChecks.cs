using System;
using System.IO;

namespace TrackpadForceClick
{
    internal static class ShellItemChecks
    {
        private static void Verify(bool value, string name, ref int count)
        {
            if (!value) throw new InvalidOperationException("Shell preview item: " + name);
            ++count;
        }

        internal static int Run()
        {
            int n = 0;
            const string bin = "::{645FF040-5081-101B-9F08-00AA002F954E}";
            var target = new PreviewTarget();
            var recycle = ShellPreviewItem.FromNames("回收站",null,bin);
            Verify(recycle != null && recycle.NativeOnly && recycle.NativeIdentity == bin,"retain a virtual item and parsing identity",ref n);
            Verify(ShellPreviewItem.Bind(target,recycle) == String.Empty && target.ResolvedItem == recycle &&
                target.SelectedDisplayName == "回收站" && !target.AmbiguousDisplayName,"dispatch native without a CLI path",ref n);
            Verify(ShellPreviewItem.FromNames(null,null,null) == null,"reject empty material",ref n);
            Verify(ShellPreviewItem.FromNames("控制面板","shell:ControlPanelFolder","shell:ControlPanelFolder").NativeOnly,
                "a namespace parsing name is not a CLI file",ref n);
            Verify(ShellPreviewItem.FromNames("扩展项",null,null).NativeOnly,"a confirmed named shell item needs no path",ref n);
            var exePath = Path.Combine(Environment.SystemDirectory,"cmd.exe");
            var executable = ShellPreviewItem.FromNames("cmd.exe",exePath,exePath);
            Verify(executable != null && !executable.NativeOnly && !executable.Directory,"actual installed .exe qualifies as a file",ref n);
            Verify(ShellPreviewItem.Bind(target,executable) == exePath && target.ResolvedItem == executable,
                "executable path stays only a Peek argument",ref n);
            Verify(ShellPreviewItem.Bind(target,null) == null && target.ResolvedItem == null && target.SelectedDisplayName == null,
                "an unresolved selection cannot reuse an old native item",ref n);
            return n;
        }
    }
}
