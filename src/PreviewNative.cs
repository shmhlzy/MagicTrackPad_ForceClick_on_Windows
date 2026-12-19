using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

namespace TrackpadForceClick
{
    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThreadInfo
        {
            internal uint Size, Flags;
            internal IntPtr Active, Focus, Capture, Menu, MoveSize, Caret;
            internal Rect CaretBounds;
        }

        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread,ref GuiThreadInfo info);

        internal static bool HasTextInputFocus(IntPtr root, IntPtr within = default(IntPtr))
        {
            // Match Peek's native focus/caret gate. Explorer's logical UIA
            // editor does not always correspond to a focused Win32 Edit.
            var info = new GuiThreadInfo { Size=(uint)Marshal.SizeOf(typeof(GuiThreadInfo)) };
            if (!GetGUIThreadInfo(0,ref info) || info.Active!=root || info.Focus==IntPtr.Zero)
                return false;
            if (within != IntPtr.Zero && info.Focus != within && !IsChild(within, info.Focus)) return false;
            return IsTextFocusClass(ClassName(info.Focus),(info.Flags & 1)!=0);
        }

        internal static bool IsTextFocusClass(string cls,bool caretBlinking)
        {
            return caretBlinking || (!string.IsNullOrEmpty(cls) &&
                (cls.IndexOf("Edit",StringComparison.OrdinalIgnoreCase)>=0 ||
                 cls.IndexOf("Input",StringComparison.OrdinalIgnoreCase)>=0));
        }
        [StructLayout(LayoutKind.Sequential)] internal struct Rect { internal int Left,Top,Right,Bottom; }
        internal delegate void WinEvent(IntPtr hook,uint evt,IntPtr hwnd,int obj,int child,uint tid,uint time);
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] internal static extern bool GetPhysicalCursorPos(out Point point);
        [DllImport("user32.dll")] internal static extern IntPtr WindowFromPhysicalPoint(Point point);
        [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr hwnd,uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd,uint command);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd,int index);
        [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hwnd,ref Point point);
        [DllImport("user32.dll")] private static extern IntPtr ChildWindowFromPointEx(IntPtr hwnd,Point point,uint flags);
        private delegate bool ChildWindowVisitor(IntPtr window, IntPtr state);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent,ChildWindowVisitor callback,IntPtr state);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd,int attribute,out int value,int size);

        internal static IntPtr TopLevelBelowAt(IntPtr covering, Point point)
        {
            const int extendedStyle = -20;
            const long transparentLayered = 0x00080020;
            IntPtr window = GetWindow(covering, 2); // GW_HWNDNEXT
            for (int i = 0; window != IntPtr.Zero && i < 256; i++, window = GetWindow(window, 2))
            {
                if (!IsWindowVisible(window) || IsIconic(window) ||
                    (GetWindowLongPtr(window, extendedStyle).ToInt64() & transparentLayered) == transparentLayered) continue;
                Rect rect;
                if (!GetWindowRect(window, out rect) || point.X < rect.Left || point.X >= rect.Right ||
                    point.Y < rect.Top || point.Y >= rect.Bottom) continue;
                int cloaked;
                if (DwmGetWindowAttribute(window, 14, out cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
                // Never search behind another visible application's window.
                return window;
            }
            return IntPtr.Zero;
        }

        internal static IntPtr DescendantAt(IntPtr root, Point screenPoint)
        {
            IntPtr child = root;
            for (int depth = 0; child != IntPtr.Zero && depth < 16; depth++)
            {
                Point local = screenPoint;
                if (!ScreenToClient(child, ref local)) break;
                IntPtr next = ChildWindowFromPointEx(child, local, 7); // Skip invisible, disabled and transparent children.
                if (next == IntPtr.Zero || next == child) break;
                child = next;
            }
            return child;
        }

        internal static IntPtr VisibleExplorerViewAt(IntPtr root, Point point)
        {
            return SingleVisibleChild(root, "SHELLDLL_DefView", point);
        }

        internal static IntPtr SingleVisibleChild(IntPtr root, string type, Point? point)
        {
            IntPtr match = IntPtr.Zero;
            EnumChildWindows(root, delegate(IntPtr child, IntPtr state) {
                if (!IsWindowVisible(child) || ClassName(child) != type) return true;
                Rect bounds;
                if (point.HasValue && (!GetWindowRect(child, out bounds) ||
                    point.Value.X < bounds.Left || point.Value.X >= bounds.Right ||
                    point.Value.Y < bounds.Top || point.Value.Y >= bounds.Bottom)) return true;
                if (match == IntPtr.Zero) { match = child; return true; }
                match = IntPtr.Zero;
                return false;
            }, IntPtr.Zero);
            return match;
        }
        [DllImport("user32.dll")] internal static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] internal static extern bool IsChild(IntPtr parent,IntPtr child);
        [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool GetWindowRect(IntPtr hwnd,out Rect rect);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool SetWindowPos(IntPtr hwnd,IntPtr after,int x,int y,int w,int h,uint flags);
        [DllImport("user32.dll")] internal static extern IntPtr SetWinEventHook(uint min,uint max,IntPtr module,WinEvent callback,uint pid,uint thread,uint flags);
        [DllImport("user32.dll")] internal static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")] internal static extern bool PostMessage(IntPtr hwnd,uint msg,IntPtr w,IntPtr l);
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd,StringBuilder text,int capacity);
        internal static bool OwnedBy(IntPtr hwnd,int processId) { uint pid; return GetWindowThreadProcessId(hwnd,out pid) != 0 && pid == processId; }
        internal static string ClassName(IntPtr hwnd) { var s = new StringBuilder(257); GetClassName(hwnd,s,s.Capacity); return s.ToString(); }
    }
}
