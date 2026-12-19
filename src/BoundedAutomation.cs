using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Automation;

namespace TrackpadForceClick
{
    internal static class BoundedAutomation
    {
        // Walk the same filtered UIA tree, including nested matches. A truncated
        // search cannot establish uniqueness, so callers must not use a prefix.
        internal static List<AutomationElement> Matches(AutomationElement root, Condition condition,
            CacheRequest cache, int maximum)
        {
            var watch=Stopwatch.StartNew();
            // A filtered walker can otherwise treat matches outside this HWND as
            // siblings of the last match when the root itself fails the filter.
            var anchor = new PropertyCondition(AutomationElement.RuntimeIdProperty,root.GetRuntimeId());
            var walker=new TreeWalker(new OrCondition(anchor,condition));
            var items=new List<AutomationElement>();
            if (!Visit(walker,root,cache,items,maximum,watch,0)) return null;
            return items;
        }

        private static bool Visit(TreeWalker walker,AutomationElement parent,CacheRequest cache,
            List<AutomationElement> items,int maximum,Stopwatch watch,int depth)
        {
            if (depth>24 || watch.ElapsedMilliseconds>=CommonPickerSelection.EnumerationBudgetMs) return false;
            PreviewNetwork.CheckSelectionCancellation();
            var child=walker.GetFirstChild(parent,cache);
            while (child!=null)
            {
                if (items.Count>=maximum || watch.ElapsedMilliseconds>=CommonPickerSelection.EnumerationBudgetMs) return false;
                items.Add(child);
                if (!Visit(walker,child,cache,items,maximum,watch,depth+1)) return false;
                child=walker.GetNextSibling(child,cache);
            }
            return watch.ElapsedMilliseconds<CommonPickerSelection.EnumerationBudgetMs;
        }
    }
}
