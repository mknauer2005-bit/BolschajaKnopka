using System;
using System.Runtime.InteropServices;

namespace BigButton
{
    static class DesktopFocus
    {
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] static extern bool AttachThreadInput(uint from, uint to, bool attach);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr handle);
        [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr handle);
        [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr handle, int command);
        [DllImport("user32.dll")] static extern IntPtr SetActiveWindow(IntPtr handle);
        [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr handle);

        internal static bool Activate(IntPtr handle)
        {
            if (GetForegroundWindow() == handle) return true;
            if (IsHungAppWindow(handle)) return false;
            ShowWindowAsync(handle, 5);
            SetForegroundWindow(handle);
            if (GetForegroundWindow() == handle) return true;
            uint unused;
            uint current = GetCurrentThreadId();
            uint foreground = GetWindowThreadProcessId(GetForegroundWindow(), out unused);
            uint target = GetWindowThreadProcessId(handle, out unused);
            bool attachedForeground = false, attachedTarget = false;
            try
            {
                if (foreground != 0 && foreground != current)
                    attachedForeground = AttachThreadInput(current, foreground, true);
                if (target != 0 && target != current && target != foreground)
                    attachedTarget = AttachThreadInput(current, target, true);
                BringWindowToTop(handle);
                SetForegroundWindow(handle);
                SetActiveWindow(handle);
                return GetForegroundWindow() == handle;
            }
            finally
            {
                if (attachedTarget) AttachThreadInput(current, target, false);
                if (attachedForeground) AttachThreadInput(current, foreground, false);
            }
        }
    }
}
