using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

internal static class CodexDesktop
{
    // This installation's Start menu application ID is stable across package updates.
    private const string AppId = "OpenAI.Codex_2p2nqsd0c76g0!App";
    private delegate bool WindowVisitor(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor visitor, IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetLastActivePopup(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll", EntryPoint="GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern int GetApplicationUserModelId(IntPtr process, ref uint length, StringBuilder appId);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

    internal static List<IntPtr> MainWindows(bool includeHidden)
    {
        var result = new List<IntPtr>();
        EnumWindows(delegate(IntPtr window, IntPtr unused) {
            // Z order puts the most recently used ordinary app window first.
            if ((!includeHidden && !IsWindowVisible(window)) || GetWindow(window, 4) != IntPtr.Zero ||
                (GetWindowLong(window, -20) & 0x80) != 0 ||
                (GetWindowLong(window, -16) & 0x00C00000) != 0x00C00000) return true;
            int cloaked;
            if (!includeHidden && DwmGetWindowAttribute(window, 14, out cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            uint pid;
            GetWindowThreadProcessId(window, out pid);
            IntPtr process = OpenProcess(0x1000, false, pid);
            if (process == IntPtr.Zero) return true;
            try
            {
                var id = new StringBuilder(256);
                uint length = (uint)id.Capacity;
                if (GetApplicationUserModelId(process, ref length, id) != 0 ||
                    !String.Equals(id.ToString(), AppId, StringComparison.OrdinalIgnoreCase)) return true;
                result.Add(window);
                return includeHidden;
            }
            finally { CloseHandle(process); }
        }, IntPtr.Zero);
        return result;
    }

    internal static void Activate()
    {
        var windows = MainWindows(false);
        IntPtr window = windows.Count != 0 ? windows[0] : IntPtr.Zero;
        if (window != IntPtr.Zero)
        {
            if (IsIconic(window)) ShowWindowAsync(window, 9); // SW_RESTORE preserves maximized state.
            IntPtr popup = GetLastActivePopup(window);
            if (popup != IntPtr.Zero && IsWindowVisible(popup)) window = popup;
            if (GetForegroundWindow() == window || SetForegroundWindow(window)) return;
        }
        // The shell's registered launch also reopens a window hidden by the desktop app.
        string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        using (Process.Start(new ProcessStartInfo(explorer, @"shell:AppsFolder\" + AppId) { UseShellExecute = true })) { }
    }
}

internal static class Program
{
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [STAThread]
    private static void Main()
    {
        bool first;
        using (var single = new Mutex(true, @"Local\CodexTrayOrb.1", out first))
        {
            if (!first) return;
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch (EntryPointNotFoundException) { }
            string home = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (String.IsNullOrWhiteSpace(home))
                home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            using (var window = new PetWindow(Path.Combine(home, "sessions"))) Application.Run(window);
        }
    }
}
