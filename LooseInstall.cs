using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Diagnostics;

namespace MyDynamicIsland
{
    // LooseInstall — "make the island a real Windows app" in one click, from
    // inside the app itself. No PowerShell, no makeappx.exe, no .msix zip:
    // Windows' PackageManager can register a LOOSE package (a folder holding
    // AppxManifest.xml + the exe + assets) directly. That restores exactly
    // what identity buys: the Start menu app entry, and the real
    // UserNotificationListener (restricted capability in your own manifest),
    // and it re-installs in place every time, so there is no frozen
    // package-version to skip upgrades.
    //
    // It also carries the two fixes for the 0x80073CF9 "manifest not in the
    // package root" gremlin encountered by hand: rewrite the manifest as
    // clean UTF-8 (no BOM gremlins), and if the project path itself is the
    // problem (spaces confuse old deployment code paths), mirror the folder
    // to D:\mdi-pkg and retry from there.
    internal static class LooseInstall
    {
        const string MirrorRoot = @"D:\mdi-pkg";

        public static async Task<string> InstallAsync()
        {
            try
            {
                string exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? "";
                string? staged = FindStaging(exeDir);
                if (staged == null)
                    return "No package folder found. Keep 'msix-package\\staging' next to the project and try again.";

                // fresh payload whenever we can find one (Published beside a
                // dev run, or right where we live)
                string fresh = FirstExisting(
                    Path.Combine(exeDir, "MyDynamicIsland.exe"),
                    Path.Combine(exeDir, @"Published\MyDynamicIsland.exe"),
                    Path.Combine(exeDir, @"..\Published\MyDynamicIsland.exe"));
                try
                {
                    if (fresh.Length > 0 && !string.Equals(
                        Path.GetFullPath(fresh), Path.Combine(staged, "MyDynamicIsland.exe"),
                        StringComparison.OrdinalIgnoreCase))
                        File.Copy(fresh, Path.Combine(staged, "MyDynamicIsland.exe"), true);
                }
                catch { }

                var (ok, msg) = await RegisterCleanManifestAsync(staged).ConfigureAwait(false);
                if (ok) return Done(staged);

                // the deployment gremlin: retry from a boring path. That path
                // is D:\ — which does not exist on a single-volume machine,
                // and MirrorTree used to throw DirectoryNotFoundException
                // there and lose the real error message from the first
                // attempt. Skip (and say so) when the drive isn't mounted.
                try
                {
                    if (Directory.Exists(Path.GetPathRoot(MirrorRoot)))
                    {
                        MirrorTree(staged, MirrorRoot);
                        var (ok2, msg2) = await RegisterCleanManifestAsync(MirrorRoot).ConfigureAwait(false);
                        if (ok2) return Done(MirrorRoot);
                        if (msg2.Length > 0) msg = msg2;
                    }
                    else
                    {
                        msg += " | no " + Path.GetPathRoot(MirrorRoot) +
                               " drive on this machine, mirror retry skipped";
                    }
                }
                catch (Exception mx) { msg += " | mirror failed: " + mx.Message; }

                string hint = msg.Contains("0x80073CF9")
                    ? " (both locations were refused — paste me this whole line)"
                    : msg.Contains("develop", StringComparison.OrdinalIgnoreCase) ||
                      msg.Contains("0x80073CF6", StringComparison.OrdinalIgnoreCase) ||
                      msg.Contains("0x80073CFF", StringComparison.OrdinalIgnoreCase)
                        ? " (turn on Settings > System > For developers > Developer mode, then press again)"
                    : msg.Contains("signature", StringComparison.OrdinalIgnoreCase) ||
                      msg.Contains("hash", StringComparison.OrdinalIgnoreCase)
                        ? " (unsigned loose registration needs Developer mode ON here too)"
                        : "";
                return "Could not register: " + msg + hint;
            }
            catch (Exception ex)
            {
                return "Could not register: " + ex.Message;
            }
        }

        static string Done(string where) =>
            "Installed from " + where + " — restart the island once (notch > Exit, open it from " +
            "the Start menu). Tile + system notification access included.";

        static async Task<(bool ok, string error)> RegisterCleanManifestAsync(string root)
        {
            string man = Path.Combine(root, "AppxManifest.xml");
            try { File.WriteAllText(man, File.ReadAllText(man), new System.Text.UTF8Encoding(false)); }
            catch { }

            // Developer mode (Settings > System > For developers) covers the
            // loose/unsigned case; running this inside the app costs the
            // user zero typing — that was the whole point.
            //
            // The manifest path used to be pasted into a single-quoted
            // PowerShell literal. A folder name containing an apostrophe
            // ("C:\dev\mi'app\msix-package\staging") closed the quote and
            // turned the rest of the path into PowerShell SCRIPT running with
            // this user's rights. The path now travels out-of-band through an
            // environment variable, and the command references only
            // $env:MDI_MANIFEST — no interpolation, no quoting to get wrong.
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                // Capture BOTH streams: the old code threw the error text
                // away and reported a bare "exit 1" — Windows almost always
                // says exactly what it wants (Developer mode off, manifest
                // issue, missing dependency) in that discarded output.
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(
                "Add-AppxPackage -Register $env:MDI_MANIFEST; if ($?) { exit 0 } else { exit 1 }");
            psi.Environment["MDI_MANIFEST"] = Path.GetFullPath(man);   // variable, not text
            try
            {
                using var p = Process.Start(psi)!;
                var soRead = p.StandardOutput.ReadToEndAsync();
                var seRead = p.StandardError.ReadToEndAsync();
                await p.WaitForExitAsync().ConfigureAwait(false);
                if (p.ExitCode == 0) return (true, "");
                string text = "";
                try { text = (seRead.Result + " " + soRead.Result).Trim(); } catch { }
                string keep = "", plain = "";
                foreach (var raw in text.Split(new[] { '\r', '\n' },
                             StringSplitOptions.RemoveEmptyEntries))
                {
                    string ln = raw.Trim();
                    if (plain.Length == 0) plain = ln;
                    if (keep.Length == 0 && (ln.Contains("0x", StringComparison.OrdinalIgnoreCase) ||
                        ln.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                        ln.Contains("develop", StringComparison.OrdinalIgnoreCase))) keep = ln;
                }
                string msg = keep.Length > 0 ? keep : plain;
                if (msg.Length > 260) msg = msg[..260] + "...";
                if (msg.Length == 0) msg = "no message";
                return (false, $"Add-AppxPackage refused (exit {p.ExitCode}): {msg}");
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        static string? FindStaging(string exeDir)
        {
            foreach (var cand in new[]
            {
                Path.Combine(exeDir, @"msix-package\staging"),
                Path.Combine(exeDir, @"..\msix-package\staging"),
                Path.Combine(exeDir, @"..\..\msix-package\staging"),
                Path.Combine(MirrorRoot),
            })
                try
                {
                    if (File.Exists(Path.Combine(cand, "AppxManifest.xml")))
                        return Path.GetFullPath(cand);
                }
                catch { }
            return null;
        }

        static string FirstExisting(params string[] paths)
        {
            foreach (var p in paths)
                try { if (File.Exists(p)) return Path.GetFullPath(p); } catch { }
            return "";
        }

        static void MirrorTree(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string f in Directory.GetFiles(src))
                File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
            foreach (string d in Directory.GetDirectories(src))
                MirrorTree(d, Path.Combine(dst, Path.GetFileName(d)));
        }
    }
}
