using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace MyDynamicIsland
{
    // Lets the island see OTHER apps' downloads — Chrome, Edge, Brave,
    // Firefox and anything that names a temp file — WITHOUT being told where
    // the file goes. Three cooperating signals:
    //
    //  1. FOLDER WATCHERS on the common landing zones (Downloads, Videos,
    //     Desktop). These give instant, event-driven follow for the usual
    //     case and for browsers' temp→final renames.
    //  2. THE BROWSERS' OWN LEDGER. Chromium writes every in-flight download
    //     — its live temp path, its final target anywhere on disk, its total
    //     size, its state — into the downloads table of its History DB. A
    //     shared read there is how we catch "Save video as… → D:\Movies":
    //     the row tells us exactly where the file is, and we watch THAT.
    //  3. GROW-THEN-STABLE POLLING for files any other app writes directly
    //     under its final name (no temp marker at all).
    //
    // Completion is believed in this order: the browser row flips to COMPLETE
    // (strongest), a real rename event, or the size holding still for a
    // couple of heartbeats. Cancellation: the file vanishes and the row does
    // not say complete.
    //
    // Honest boundary: uploads never touch the filesystem in a way outsiders
    // can see — browsers don't journal them — so they're not trackable and we
    // never pretend otherwise.
    //
    // Privacy unchanged: names, sizes and completion facts from the user's
    // own folders and browser downloads table. No file contents, no network.
    internal static class BrowserDownloads
    {
        static readonly List<FileSystemWatcher> watchers = new();
        static System.Threading.Timer? poll;
        static string tempPath = "";
        static DateTime watchSince;
        static string lastLandedName = "";
        static DateTime lastLandedAt = DateTime.MinValue;
        static DateTime lastProbeAt = DateTime.MinValue;
        static DateTime lastIdleScanAt = DateTime.MinValue;
        static long lastRaiseDone = -1;
        static long stableSize = -1;
        static int stableTicks;

        record struct HistRow(string Current, string Target, long Total, int State);

        static IEnumerable<string> LandingDirs()
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            yield return Path.Combine(profile, "Downloads");
            yield return Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            yield return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        }

        public static void Start()
        {
            if (watchers.Count > 0 || poll != null) return;
            foreach (var dir in LandingDirs())
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    var w = new FileSystemWatcher(dir)
                    {
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size |
                                       NotifyFilters.LastWrite,
                        IncludeSubdirectories = false,
                        EnableRaisingEvents = true,
                    };
                    w.Created += (_, e) => OnFileEvent(e.Name, e.FullPath);
                    w.Changed += (_, e) => OnFileEvent(e.Name, e.FullPath);
                    w.Deleted += (_, e) => OnDeleted(e.Name, e.FullPath);
                    w.Renamed += (_, e) => OnRenamed(e.OldFullPath, e.Name, e.FullPath);
                    watchers.Add(w);
                }
                catch { }
            }
            if (watchers.Count == 0 && poll == null)
            {
                // No watched folder exists yet — the idle history scan in
                // Tick still finds downloads wherever the browser hides
                // them, so keep the poll alive regardless.
            }
            poll ??= new System.Threading.Timer(Tick, null, 900, 700);
        }

        static bool IsTempName(string? name) =>
            name != null && (name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase)
                           || name.EndsWith(".part", StringComparison.OrdinalIgnoreCase));

        // Obvious junk that must not chase phantom "downloads".
        static bool IgnoreNoise(string? name) =>
            name == null || name.Length == 0 || name[0] == '.' || name[0] == '~' ||
            name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase);

        // ── event capture ─────────────────────────────────────────────────
        static void OnFileEvent(string? name, string fullPath)
        {
            if (name == null) return;
            if (IsTempName(name))
            {
                var cur = IslandDownloads.Current;
                if (cur is { Active: true } && string.Equals(cur.WatchPath, fullPath,
                        StringComparison.OrdinalIgnoreCase)) return;   // already following
                if (IgnoreNoise(name)) return;
                if (cur is { Active: true }) return;  // two at once: keep the first
                Begin(fullPath, totalHint: -1, finalName: null);
                return;
            }
            if (IsTrackedPath(fullPath)) return;                       // our own file
            if (IgnoreNoise(name) || string.Equals(name, lastLandedName,
                    StringComparison.OrdinalIgnoreCase) &&
                (DateTime.Now - lastLandedAt).TotalSeconds < 3) return; // our rename tail

            // A brand-new NON-temp file appearing while nothing is tracked:
            // some app saving directly under its final name. Watch it grow;
            // two quiet heartbeats and it is done.
            var live = IslandDownloads.Current;
            if (live is { Active: true }) return;
            if (File.Exists(fullPath) && new FileInfo(fullPath).Length > 0)
                Begin(fullPath, totalHint: -1, finalName: Path.GetFileName(fullPath));
        }

        static bool IsTrackedPath(string p)
        {
            var cur = IslandDownloads.Current;
            return cur is { Active: true } &&
                   string.Equals(cur.WatchPath, p, StringComparison.OrdinalIgnoreCase);
        }

        static void Begin(string path, long totalHint, string? finalName)
        {
            tempPath = path;
            watchSince = DateTime.Now;
            lastLandedName = ""; lastLandedAt = DateTime.MinValue;
            stableSize = -1; stableTicks = 0;

            long len = 0;
            try { len = new FileInfo(path).Length; } catch { }
            var d = new IslandDownload
            {
                Title = finalName ?? NominalName(path),
                WatchPath = path,
                Total = totalHint,
            };
            d.Seed(len);
            IslandDownloads.Track(d);

            ProbeInto(d);
            IslandDownloads.Raise();
        }

        static string NominalName(string path)
        {
            string n = Path.GetFileName(path);
            if (n.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase)) n = n[..^11];
            else if (n.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) n = n[..^5];
            if (n.StartsWith("Unconfirmed", StringComparison.OrdinalIgnoreCase)) return "download";
            return n.Length > 0 ? n : "download";
        }

        // ── rename chain ──────────────────────────────────────────────────
        static void OnRenamed(string oldFull, string? newName, string newFull)
        {
            var d = IslandDownloads.Current;
            if (d == null || !d.Active || d.WatchPath.Length == 0) return;
            if (!string.Equals(d.WatchPath, oldFull, StringComparison.OrdinalIgnoreCase)) return;

            if (IsTempName(newName))
            {
                // unconfirmed-123.crdownload -> realname.zip.crdownload
                d.WatchPath = newFull;
                tempPath = newFull;
                string shown = NominalName(newName!);
                if (shown != "download" || d.Title == "download") d.Title = shown;
                IslandDownloads.Raise();
                ProbeInto(d);
                return;
            }

            d.Title = Path.GetFileName(newFull);
            lastLandedName = Path.GetFileName(newFull);
            lastLandedAt = DateTime.Now;
            long size = d.Done;
            try { size = Math.Max(size, new FileInfo(newFull).Length); } catch { }
            d.Seed(size);
            d.Total = size;
            d.Finished = true;
            d.Active = false;
            tempPath = "";
            IslandDownloads.Raise();
        }

        static void OnDeleted(string? name, string full)
        {
            var d = IslandDownloads.Current;
            if (d == null || !d.Active || d.WatchPath.Length == 0) return;
            if (!string.Equals(d.WatchPath, full, StringComparison.OrdinalIgnoreCase)) return;
            ResolveGone(d);
        }

        // ── polling: growth, ledger, stability, and "find downloads in
        //    folders nobody thought to watch" ──────────────────────────────
        static void Tick(object? _)
        {
            try
            {
                var d = IslandDownloads.Current;
                if (d != null && d.Active && d.WatchPath.Length > 0)
                {
                    long len;
                    try { len = new FileInfo(d.WatchPath).Length; }
                    catch { ResolveGone(d); return; }

                    bool moved = len != d.Done;
                    if (moved) { d.Add(len - d.Done); stableTicks = 0; }
                    else if (len == stableSize) stableTicks++;
                    else { stableSize = len; stableTicks = 1; }

                    if (d.Total <= 0 || (DateTime.Now - lastProbeAt).TotalSeconds > 2.4)
                        ProbeInto(d);

                    // Direct-final saves end by patience: nothing moved for
                    // two heartbeats and the ledger doesn't disagree.
                    if (!IsTempName(Path.GetFileName(d.WatchPath)) &&
                        !d.Finished && stableTicks >= 2 && len > 0 &&
                        (DateTime.Now - watchSince).TotalSeconds > 4)
                    {
                        d.Title = Path.GetFileName(d.WatchPath);
                        d.Seed(len); d.Total = len;
                        d.Finished = true; d.Active = false;
                        lastLandedName = d.Title; lastLandedAt = DateTime.Now;
                        tempPath = "";
                    }

                    if (moved || d.Finished || (d.Total > 0 && lastRaiseDone == -1))
                    {
                        lastRaiseDone = d.Done;
                        IslandDownloads.Raise();
                    }
                    return;
                }

                // Idle: the browsers know better than any folder list. If a
                // download is in flight anywhere on this machine, its row is
                // state 1 (IN_PROGRESS) with the live temp path — follow it.
                if ((DateTime.Now - lastIdleScanAt).TotalSeconds < 1.8) return;
                lastIdleScanAt = DateTime.Now;
                var row = NewestActiveRow();
                if (row == null) return;
                string cur = row.Value.Current;
                string tgt = row.Value.Target;
                string path = cur.Length > 0 && File.Exists(cur) ? cur
                            : tgt.Length > 0 && File.Exists(tgt) ? tgt : "";
                if (path.Length == 0) return;
                Begin(path, row.Value.Total,
                      tgt.Length > 0 ? Path.GetFileName(tgt) : null);
            }
            catch { }
        }

        // ── Chromium ledger: shared, snapshot, never blocks the browser ───
        // (ISSUE #13 fix — the state mapping was inverted. Chromium persists
        // 1 = IN_PROGRESS and 2 = COMPLETE; the old code adopted state-2 rows
        // as live (the phantom that pinned the page count forever) and landed
        // on state-1. NewestActiveRow now demands an in-progress row whose
        // temp path is a real download marker.)
        static HistRow? NewestActiveRow()
        {
            foreach (var hist in HistoryCandidates())
                foreach (var r in QueryHist(hist))
                {
                    if (r.State != 1) continue;             // 1 = IN_PROGRESS
                    string cur = r.Current;
                    if (cur.Length == 0) continue;
                    // an in-progress row must still LOOK alive: temp marker or
                    // an unfinished target on disk — never the completed row
                    // of last week, which is exactly the phantom that kept
                    // PageCount() stuck at five
                    if (!IsTempName(System.IO.Path.GetFileName(cur)) &&
                        (r.Target.Length == 0 ||
                         string.Equals(r.Target, cur, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    if (!File.Exists(cur) &&
                        !(r.Target.Length > 0 && File.Exists(r.Target))) continue;
                    return r;
                }
            return null;
        }

        // ── ISSUE #5: idle machines no longer churn the History database ──
        // Each candidate DB is fingerprinted (lastWrite + size + WAL stamp);
        // a byte-identical snapshot replays cached rows instead of doing the
        // expensive copy → open → query → delete for a file that has not
        // moved since last time.
        sealed class Snap
        {
            public DateTime Written; public long Len; public DateTime WalWritten; public long WalLen;
            public List<HistRow> Rows = new();
        }
        static readonly Dictionary<string, Snap> snaps = new();

        static List<HistRow> QueryHist(string historyPath)
        {
            try
            {
                var fi = new FileInfo(historyPath);
                if (!fi.Exists) return new List<HistRow>();
                string walPath = historyPath + "-wal";
                var wi = new FileInfo(walPath);
                if (snaps.TryGetValue(historyPath, out var hit) &&
                    hit.Written == fi.LastWriteTimeUtc && hit.Len == fi.Length &&
                    hit.WalWritten == (wi.Exists ? wi.LastWriteTimeUtc : DateTime.MinValue) &&
                    hit.WalLen == (wi.Exists ? wi.Length : 0L))
                    return hit.Rows;                    // file untouched → zero copies
                var rows = ReadHistFromCopy(historyPath);
                snaps[historyPath] = new Snap
                {
                    Written = fi.LastWriteTimeUtc, Len = fi.Length,
                    WalWritten = wi.Exists ? wi.LastWriteTimeUtc : DateTime.MinValue,
                    WalLen = wi.Exists ? wi.Length : 0L,
                    Rows = rows,
                };
                return rows;
            }
            catch { return new List<HistRow>(); }
        }

        static List<HistRow> ReadHistFromCopy(string historyPath)
        {
            string tmp = Path.Combine(Path.GetTempPath(),
                $"mdis_histsnap_{Environment.ProcessId}_{Guid.NewGuid():N}.sqlite");
            var rows = new List<HistRow>();
            try
            {
                CopyShared(historyPath, tmp);
                string wal = historyPath + "-wal";
                if (File.Exists(wal)) CopyShared(wal, tmp + "-wal");
                if (File.Exists(historyPath + "-shm"))
                { try { File.WriteAllBytes(tmp + "-shm", Array.Empty<byte>()); } catch { } }

                using var conn = new SqliteConnection($"Data Source={tmp}");
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "SELECT current_path, target_path, total_bytes, state FROM downloads " +
                    "ORDER BY start_time DESC LIMIT 32";
                using var rd = cmd.ExecuteReader();
                while (rd.Read())
                {
                    try
                    {
                        rows.Add(new HistRow(
                            rd.IsDBNull(0) ? "" : rd.GetString(0),
                            rd.IsDBNull(1) ? "" : rd.GetString(1),
                            rd.IsDBNull(2) ? 0 : rd.GetInt64(2),
                            rd.IsDBNull(3) ? 0 : rd.GetInt32(3)));
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                TryDelete(tmp); TryDelete(tmp + "-wal"); TryDelete(tmp + "-shm");
            }
            return rows;
        }

        // A tracked transfer deserves the browser's own arithmetic: total
        // size and final name from its ledger row, the completion flip read
        // honestly (2 = COMPLETE since the #13 mapping fix).
        static void ProbeInto(IslandDownload d)
        {
            lastProbeAt = DateTime.Now;
            foreach (var hist in HistoryCandidates())
            {
                foreach (var r in QueryHist(hist))
                {
                    if (!RowMatches(d.WatchPath, r)) continue;
                    if (r.Total > 0 && d.Total <= 0) d.Total = r.Total;
                    if (d.Title == "download" || d.Title.StartsWith("Unconfirmed",
                            StringComparison.OrdinalIgnoreCase))
                        if (r.Target.Length > 0) d.Title = Path.GetFileName(r.Target);
                    if (r.State == 2 && r.Target.Length > 0 && File.Exists(r.Target) &&
                        !d.Finished)                       // 2 = COMPLETE (#13)
                        Land(d, r.Target);
                    return;
                }
            }
        }

        static bool RowMatches(string watching, HistRow r)
        {
            if (r.Current.Length > 0 && string.Equals(r.Current, watching,
                    StringComparison.OrdinalIgnoreCase)) return true;
            if (r.Target.Length > 0 && string.Equals(r.Target, watching,
                    StringComparison.OrdinalIgnoreCase)) return true;
            string watchStem = Path.GetFileNameWithoutExtension(watching);
            return watchStem.Length > 1 && r.Target.Length > 0 && string.Equals(watchStem,
                Path.GetFileName(r.Target), StringComparison.OrdinalIgnoreCase);
        }

        static IEnumerable<string> HistoryCandidates()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (var browser in new[]
            {
                @"Google\Chrome\User Data", @"Microsoft\Edge\User Data",
                @"BraveSoftware\Brave-Browser\User Data",
            })
            {
                string root = Path.Combine(local, browser);
                if (!Directory.Exists(root)) continue;
                foreach (var profile in new[] { "Default", "Profile 1", "Profile 2", "Profile 3" })
                {
                    string h = Path.Combine(root, profile, "History");
                    if (File.Exists(h)) yield return h;
                }
            }
        }

        // The temp vanished without a rename: decide landed vs cancelled from
        // every scrap of evidence — the ledger first, then the folders.
        static void ResolveGone(IslandDownload d)
        {
            ProbeInto(d);                       // a COMPLETE row may have just landed us
            if (d.Finished) return;

            string guess = Path.ChangeExtension(d.WatchPath, null);
            if (File.Exists(guess)) { Land(d, guess); return; }

            if (lastLandedName.Length > 0 && lastLandedAt >= watchSince)
                foreach (var dir in LandingDirs())
                    if (File.Exists(Path.Combine(dir, lastLandedName)))
                    { Land(d, Path.Combine(dir, lastLandedName)); return; }

            try
            {
                foreach (var dir in LandingDirs())
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (var f in Directory.GetFiles(dir))
                    {
                        string n = Path.GetFileName(f);
                        if (IsTempName(n) || IgnoreNoise(n)) continue;
                        if (File.GetLastWriteTime(f) >= watchSince.AddSeconds(-2))
                        { Land(d, f); return; }
                    }
                }
            }
            catch { }

            d.Cancelled = true;
            d.Active = false;
            tempPath = "";
            IslandDownloads.Raise();
        }

        static void Land(IslandDownload d, string finalPath)
        {
            d.Title = Path.GetFileName(finalPath);
            long size = d.Done;
            try { size = Math.Max(size, new FileInfo(finalPath).Length); } catch { }
            d.Seed(size); d.Total = size;
            d.Finished = true; d.Active = false;
            lastLandedName = d.Title; lastLandedAt = DateTime.Now;
            tempPath = "";
            IslandDownloads.Raise();
        }

        static void CopyShared(string src, string dst)
        {
            using var s = new FileStream(src, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var d2 = new FileStream(dst, FileMode.Create);
            s.CopyTo(d2);
        }

        static void TryDelete(string p)
        { try { if (File.Exists(p)) File.Delete(p); } catch { } }
    }
}
