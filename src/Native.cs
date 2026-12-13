using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SecurityWin
{
    internal static class Native
    {
        const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        const int DWMWCP_ROUND = 2;

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        /// <summary>Cantos arredondados e moldura escura do Windows 11 (no 10 não faz nada).</summary>
        public static void StyleWindow(IntPtr hwnd)
        {
            try
            {
                int round = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
                int dark = 1;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            }
            catch { /* Windows antigo */ }
        }

        public static void OpenUri(string uri)
        {
            try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Error(ex); }
        }

        public static void Run(string file, string args)
        {
            try { Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Error(ex); }
        }
    }

    /// <summary>Iniciar com o Windows (HKCU\...\Run). Não se chama "Startup": colide com o evento Application.Startup.</summary>
    internal static class AutoStart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "SecurityWin";

        public static bool IsEnabled()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
                return key?.GetValue(RunName) != null;
            }
            catch { return false; }
        }

        public static void Set(bool enable)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
                if (enable && Environment.ProcessPath != null)
                    key.SetValue(RunName, "\"" + Environment.ProcessPath + "\" --bandeja"); // inicia só na bandeja
                else
                    key.DeleteValue(RunName, false);
            }
            catch (Exception ex) { Log.Error(ex); }
        }
    }
}
