using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

namespace TrackpadForceClick
{
    // The hook is installed only while an opted-in retained window exists.
    // It observes button-down notifications without consuming or storing them.
    internal sealed class RetainedPreviewMouseHook : IDisposable
    {
        private const int LowLevelMouse = 14;
        // MSLLHOOKSTRUCT starts with POINT, mouseData, flags, then the input tick.
        private const int InputTickOffset = 16;
        private readonly Action<Point, int> buttonDown;
        private readonly HookProcedure hook;
        private IntPtr handle;

        internal RetainedPreviewMouseHook(Action<Point, int> buttonDown)
        {
            this.buttonDown = buttonDown;
            hook = OnMouse;
            handle = SetWindowsHookEx(LowLevelMouse, hook, GetModuleHandle(null), 0);
        }

        private IntPtr OnMouse(int code, IntPtr message, IntPtr data)
        {
            int kind = message.ToInt32();
            if (code >= 0 && (kind == 0x0201 || kind == 0x0204 || kind == 0x0207 || kind == 0x020b))
            {
                try
                {
                    buttonDown(new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4)),
                        Marshal.ReadInt32(data, InputTickOffset));
                }
                catch (Exception ex) { Debug.WriteLine(ex); }
            }
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        public void Dispose()
        {
            if (handle == IntPtr.Zero) return;
            UnhookWindowsHookEx(handle);
            handle = IntPtr.Zero;
        }

        private delegate IntPtr HookProcedure(int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int id, HookProcedure callback, IntPtr module, uint thread);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string module);
    }
}
