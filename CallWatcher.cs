using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using NAudio.CoreAudioApi;

namespace MyDynamicIsland
{
    // ── the call detector ───────────────────────────────────────────────
    // Two independent senses, either can ring the call card on its own:
    //
    //  * THE MICROPHONE. While an app holds an ACTIVE session on a default
    //    capture endpoint — Console, Multimedia or the Communications role
    //    real VoIP uses, and excluding our own process — for a solid ~3.5 s,
    //    we read the FOREGROUND app: its process name and window
    //    title. A watch word from Settings ("teams", "meet",
    //    "web.whatsapp"…) hitting either means "you might be in a call" —
    //    desktop apps AND websites are the same trick, because every
    //    browser carries the page's domain right in the tab title.
    //    A hot mic alone is NOT enough: logged-in messengers park permanent
    //    active sessions idle. Firing also requires the RECEIPTS — the
    //    loopback visualizer must have heard real audio within the last
    //    6 s, i.e. someone is actually talking.
    //  * THE RING itself. Windows toast notifications from a VoIP app
    //    arrive a few seconds BEFORE anyone presses answer; wording that
    //    means incoming ("is calling", "incoming call", "wants to talk"…)
    //    fires the card immediately. (Hook in NotificationReceived.)
    //
    // Accept = bring the call window forward; the tape keeps running.
    // Decline = five minutes of silence for that source, card dismissed.
    // The tape also closes itself when the call hangs up: the mic goes
    // quiet for a solid stretch without us being the last user on it.
    // ────────────────────────────────────────────────────────────────────
    public partial class Form1
    {
        static readonly string[] StdCallTokens =
        {
            "teams", "skype", "zoom", "webex", "whatsapp", "discord",
            "telegram", "meet", "messenger", "viber", "signal", "phone",
        };

        static readonly string[] RingPhrases =
        {
            "incoming call", "is calling", "calling you", "wants to call",
            "wants to talk", "wants to chat", "video call", "voice call",
            "audio call", "is ringing", "you have a call", "join the call",
        };

        System.Threading.Timer? callWatchTimer;
        static readonly MMDeviceEnumerator callDevices = new();
        DateTime callMicSince = DateTime.MinValue;
        DateTime callLastHot = DateTime.MinValue;
        DateTime callSuppressUntil = DateTime.MinValue;
        DateTime callCooldownUntil = DateTime.MinValue;

        // GetForegroundWindow already exists in Form1 — reuse it.
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

        public void StartCallWatcher()
        {
            callWatchTimer ??= new System.Threading.Timer(_ => CallWatchTick(), null, 5000, 2200);
        }

        // Count apps (besides us) HOLDING THE MIC RIGHT NOW, across all three
        // default-capture roles. Two distinctions decide everything:
        //  * VoIP binders — WhatsApp desktop, Teams, Zoom — open the mic via
        //    the COMMUNICATIONS role. The old list (Console/Multimedia only)
        //    could not see a real call at all: the card never opened, and the
        //    tape starts with the card, so nothing ever transcribed.
        //  * An app merely HAVING a session is not recording — launch-time
        //    permission pings and idle apps leave INACTIVE sessions behind on
        //    the same endpoint, which is exactly what rang a fake "incoming
        //    call" every time WhatsApp was merely opened. Only Active
        //    sessions count, and the island's own process is excluded by
        //    pid (the old "subtract one" could not cover the tape AND the
        //    lyric-sync capture running together).
        static int CallOtherMicUsers(Form1 f)
        {
            try
            {
                var en = callDevices;   // one cached COM enumerator; per-tick construction was a GC storm
                uint self = (uint)Environment.ProcessId;
                int worst = 0;
                foreach (var role in new[] { Role.Console, Role.Multimedia, Role.Communications })
                {
                    try
                    {
                        var dev = en.GetDefaultAudioEndpoint(DataFlow.Capture, role);
                        var coll = dev.AudioSessionManager.Sessions;
                        int n = 0;
                        for (int i = 0; i < coll.Count; i++)
                        {
                            try
                            {
                                var s = coll[i];
                                // NAudio's own spelling of the WASAPI active/
                                // inactive/expired state enum (interfaces nspace).
                                if (s.State != NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive) continue;
                                if (s.IsSystemSoundsSession) continue;
                                if (s.GetProcessID == self) continue;
                                n++;
                            }
                            catch { }
                        }
                        worst = Math.Max(worst, n);
                    }
                    catch { }
                }
                return worst;
            }
            catch { return 0; }
        }

        static (string proc, string title) CallForegroundApp()
        {
            try
            {
                IntPtr h = GetForegroundWindow();
                if (h == IntPtr.Zero) return ("", "");
                var sb = new StringBuilder(512);
                GetWindowText(h, sb, sb.Capacity);
                uint pid = 0;
                GetWindowThreadProcessId(h, out pid);
                string proc = "";
                try { proc = Process.GetProcessById((int)pid).ProcessName; } catch { }
                return (proc, sb.ToString());
            }
            catch { return ("", ""); }
        }

        bool CallTargetHit(Form1 f)
        {
            var (proc, title) = CallForegroundApp();
            if (proc.Length == 0 && title.Length == 0) return false;
            List<string> rules = f.appSettings.CallRules;
            IEnumerable<string> tokens = rules is { Count: > 0 } ? rules : StdCallTokens;
            foreach (var t in tokens)
            {
                if (string.IsNullOrWhiteSpace(t)) continue;
                if (proc.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                    title.Contains(t, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        void CallWatchTick()
        {
            // Runs on the timer thread. Windows' audio/foreground APIs are
            // cross-process RPC - they must NEVER sit on the UI thread's
            // pump path, or every beat steals animation frames. Only the
            // verdict travels back via ShowIncomingCall's own marshaling.
            try
            {
                if (!appSettings.CallsAutoDetect) return;
                DateTime now = DateTime.Now;
                if (overlay == OverlayKind.Call)
                {
                    int still = CallOtherMicUsers(this);
                    if (still > 0) callLastHot = now;
                    else if (txActive && callLastHot != DateTime.MinValue &&
                             (now - callLastHot).TotalSeconds > 12)
                    {
                        BeginInvoke(new Action(() =>
                        {
                            DismissOverlay();
                            callMicSince = DateTime.MinValue;
                        }));
                    }
                    return;
                }
                if (now < callSuppressUntil || now < callCooldownUntil) return;


                DbgCallProbes++;                       // real RPCs, counted
                int others = CallOtherMicUsers(this);
                if (others == 0) { callMicSince = DateTime.MinValue; return; }
                if (callMicSince == DateTime.MinValue) callMicSince = now;
                if ((now - callMicSince).TotalMilliseconds < 3500) return;

                var (proc, title) = CallForegroundApp();
                string pl = proc.ToLowerInvariant(), tl = title.ToLowerInvariant();
                bool hit = false;
                System.Collections.Generic.List<string> rules = appSettings.CallRules;
                System.Collections.Generic.IEnumerable<string> tokens =
                    rules is { Count: > 0 } ? rules : StdCallTokens;
                foreach (var tk in tokens)
                {
                    if (string.IsNullOrWhiteSpace(tk)) continue;
                    if (pl.Contains(tk, StringComparison.OrdinalIgnoreCase) ||
                        tl.Contains(tk, StringComparison.OrdinalIgnoreCase)) { hit = true; break; }
                }
                if (!hit) return;

                // Third sense — THE RECEIPTS. A permanently-held hot mic
                // session (logged-in WhatsApp keeps exactly that) is only a
                // CALL when something is actually audible on the speakers:
                // the loopback capture the island already runs for its
                // visualizer stamps every stretch of real sound. No sound
                // in the last 6 s ⇒ nobody is talking on a call right now,
                // no matter what the session table says. The ring-
                // notification sense is untouched: an incoming RING carries
                // its own audible evidence.
                long sat = Interlocked.Read(ref lastSpeakerAudioTicks);
                if (sat == 0 || (now.Ticks - sat) > 6 * TimeSpan.TicksPerSecond) return;

                if (string.Equals(lastFiredLabel, (proc + "|" + title),
                        StringComparison.OrdinalIgnoreCase) &&
                    (now - lastFiredAt).TotalMinutes < 10) return;   // same call, re-announced? no
                callCooldownUntil = now.AddSeconds(60);

                // Identity, not a debug string: the window title IS the
                // caller context on web calls ("WhatsApp - Personal —Chrome")
                // and the process name is the app on desktop calls.
                string who = title.Length > 0 ? TruncCall(title, 40) : proc;
                string appHint = title.Length > 0 ? TruncCall(proc, 20) : "Call detected";
                lastFiredLabel = proc + "|" + title; lastFiredAt = now;
                IntPtr fgWnd = GetForegroundWindow();   // the call window, caught while deciding
                ShowIncomingCall(who, null,
                    onAccept: () => { try { SetForegroundWindow(fgWnd); } catch { } },
                    onDecline: () => callSuppressUntil = DateTime.Now.AddMinutes(5),
                    provider: appHint);
            }
            catch { }
        }
        string lastFiredLabel = "";
        DateTime lastFiredAt = DateTime.MinValue;

        // Words that mean the ring is PAST — nothing is ringing NOW. Without
        // this filter a launch-time flush of unread notifications ("Missed
        // voice call from …") made the island ring for calls that ended
        // hours ago. Checked BEFORE the phrase list on purpose: a missed-call
        // toast also contains the phrase "voice call".
        static readonly string[] RingPastTense =
        {
            "missed", "call ended", "ended call", "declined", "rejected",
            "no answer", "returned your call", "cancelled call", "canceled call",
        };

        public static bool IsRingNotification(string app, string message)
        {
            string m = (message ?? "").ToLowerInvariant();
            foreach (var x in RingPastTense)
                if (m.Contains(x)) return false;
            foreach (var p in RingPhrases)
                if (m.Contains(p)) return true;
            string a = (app ?? "").ToLowerInvariant();
            // Used to be the bare word "call": ordinary chat text ("I'll call
            // you tonight") fired a fake incoming-call card with the ring
            // sound. Only a present-continuous phrasing may announce a ring.
            foreach (var t in StdCallTokens)
                if (a.Contains(t) && m.Contains("calling")) return true;
            return false;
        }

        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);

        static string TruncCall(string s, int n) => s.Length <= n ? s : s[..n] + "…";
    }
}
