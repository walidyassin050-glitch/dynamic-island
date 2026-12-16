using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows.Automation;

namespace MyDynamicIsland
{
    // ToastCatcher — notifications for a PLAIN EXE, no package identity.
    //
    // Windows blocks UserNotificationListener for unregistered apps, but a
    // displayed toast is still UI on screen: it lives in a small top-right
    // island window as Text elements. This reads that same picture the way
    // an assistive tech does — via UI Automation — so the island can mirror
    // notifications no matter how it was launched.
    //
    // Honest limits vs the real listener:
    //  * fires only for toasts actually SHOWN (banner) — notifications that
    //    go straight to the center silently (Do Not Disturb, notification
    //    settings off per app) never paint, so they never arrive;
    //  * logo is unavailable (null);
    //  * the OS may reuse one toast host window: seen-hashes + a debounced
    //    scan handle that without missing a second.
    // When the UserNotificationListener DOES get identity, the real watcher
    // is preferred and this politely goes quiet (Form1 checks access state).
    internal sealed class ToastCatcher : IDisposable
    {
        // app/display-name, title, body
        public event Action<string, string, string>? Captured;

        // The expensive contract of UI Automation: deep walks across other
        // processes' trees are what made the first draft laggy the moment it
        // shipped. So: (a) ask first whether to exist at all (identity took
        // over / feature toggled off), (b) descend only into host windows we
        // have not resolved yet - a steady desktop costs one child listing.
        public static long Scans, Descents;   // perf probe
        public Func<bool>? ShouldSkip;
        readonly Dictionary<string, int> pendingWindows = new();

        System.Threading.Timer? scanTimer;
        readonly HashSet<string> seen = new();
        readonly Queue<string> seenOrder = new();

        static readonly string[] HostClasses =
        {
            "Windows.UI.Core.CoreWindow",      // Win10 + Win11 toast hosts
            "XamlExplorerHostIslandWindow",     // Win11 islands/toasts
        };

        public void Start()
        {
            if (scanTimer != null) return;
            try
            {
                // A calm poll is the reliable contract here: a toast lives
                // ~5 s on screen, so checking every 1.5 s never misses one
                // and costs a window-tree walk at most per beat.
                scanTimer = new System.Threading.Timer(_ => Scan(), null, 4000, 1300);
            }
            catch { scanTimer = null; }
        }

        void Scan()
        {
            try
            {
                if (ShouldSkip?.Invoke() == true) return;
                Scans++;
                var desktop = AutomationElement.RootElement;
                var windows = desktop.FindAll(TreeScope.Children,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window));
                var now = new HashSet<string>();
                bool fired = false;
                foreach (AutomationElement win in windows)
                {
                    if (fired) break;
                    string cls;
                    try { cls = win.Current.ClassName; } catch { continue; }
                    if (Array.IndexOf(HostClasses, cls) < 0) continue;

                    string id;
                    try { id = string.Join(",", win.GetRuntimeId()); } catch { continue; }
                    now.Add(id);
                    pendingWindows.TryGetValue(id, out int tries);
                    if (tries >= 3) continue;                   // gave up on this shell
                    pendingWindows[id] = tries + 1;             // text may land one beat after the window

                    Descents++;
                    var texts = GrabTexts(win);
                    if (texts.Count < 2 || texts.Count > 9) continue;   // >9: that's the
                                                                        // notification PANEL, not a toast
                    string hash = string.Join("|", texts);
                    if (hash.Length < 6) continue;
                    if (seen.Contains(hash)) continue;
                    remember(hash);

                    string app = texts[0];
                    string title = texts.Count >= 3 ? texts[1] : "";
                    string body = texts.Count >= 3
                        ? string.Join(" ", texts.ToArray()[2..])
                        : texts[1];
                    pendingWindows.Remove(id);                 // resolved, never descend again
                    Captured?.Invoke(app, title, body);
                    fired = true;
                }
                foreach (var dead in pendingWindows.Keys.Where(k => !now.Contains(k)).ToList())
                    pendingWindows.Remove(dead);
            }
            catch { }
        }

        static List<string> GrabTexts(AutomationElement win)
        {
            var got = new List<string>();
            try
            {
                var cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text);
                var els = win.FindAll(TreeScope.Descendants, cond);
                foreach (AutomationElement e in els)
                {
                    string n = "";
                    try { n = e.Current.Name?.Trim() ?? ""; } catch { }
                    if (n.Length > 0 && n.Length < 400 && !n.StartsWith("Toast"))
                        got.Add(n);
                    if (got.Count > 12) break;
                }
            }
            catch { }
            return got;
        }

        void remember(string hash)
        {
            seen.Add(hash); seenOrder.Enqueue(hash);
            while (seenOrder.Count > 60) { var old = seenOrder.Dequeue(); seen.Remove(old); }
        }

        public void Dispose()
        {
            scanTimer?.Dispose(); scanTimer = null;
        }
    }
}
