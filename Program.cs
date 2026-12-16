using System;
using System.IO;
using System.Windows.Forms;

namespace MyDynamicIsland
{
    internal static class Program
    {
        // Crash trail: %LocalAppData%\MyDynamicIsland\crashlog.txt
        static readonly object LogGate = new();
        static string LogPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MyDynamicIsland", "crashlog.txt");

        static void CrashLog(string where, Exception ex)
        {
            try
            {
                lock (LogGate)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                    if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 180_000)
                        File.Delete(LogPath);
                    File.AppendAllText(LogPath,
                        $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {where}\r\n" +
                        (ex == null ? "(no exception object)" : ex.ToString()) + "\r\n\r\n");
                }
            }
            catch { }
            if (where == "UI thread")
            {
                try
                {
                    MessageBox.Show(
                        "MyDynamicIsland recovered from an error and keeps running.\n\n" +
                        "Details were written to crashlog.txt in\n%LocalAppData%\\MyDynamicIsland",
                        "Island hiccup (already fixed)",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch { }
            }
        }

        [STAThread]
        private static void Main()
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => CrashLog("UI thread", e.Exception);
            AppDomain.CurrentDomain.UnhandledException +=
                (s, e) => CrashLog("background thread", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "unknown"));

            ApplicationConfiguration.Initialize();

            using var island = new Form1();

            // Settings is an ordinary app window now: its own taskbar entry,
            // Alt+Tab, no always-on-top — and one window at a time. A second
            // tray click focuses the first instead of doubling up. "Save"
            // applies through ApplyRequested; the old modal-OK handshake is
            // gone, so the island stays live and clickable while you tune.
            SettingsForm? openSettings = null;
            island.SettingsRequested += () =>
            {
                if (openSettings is { IsDisposed: false })
                {
                    if (openSettings.WindowState == FormWindowState.Minimized)
                        openSettings.WindowState = FormWindowState.Normal;
                    openSettings.Activate();
                    return;
                }
                var dlg = new SettingsForm(
                    island.Settings, island.NotificationAccessText, island.SpotifyStatusText);
                // An exception escaping ApplyNewSettings used to abort the Save
                // click mid-way: settings un-persisted, window stuck open, no
                // trace. Route through the same crash logger the app uses, so
                // a bad apply is visible where it actually happened.
                dlg.ApplyRequested = a =>
                {
                    try { island.ApplyNewSettings(a); }
                    catch (Exception ex) { CrashLog("ApplyNewSettings", ex); }
                };
                dlg.GeminiProbe = (k, m) => island.GeminiProbeAsync(k, m);
                dlg.GeminiAdopted = (k, m) => island.GeminiAdopt(k, m);
                dlg.FormClosed += (_, _) => { openSettings = null; dlg.Dispose(); };
                openSettings = dlg;
                dlg.Show();
            };

            Application.Run(island);
        }
    }
}
