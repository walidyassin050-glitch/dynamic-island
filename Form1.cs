using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MyDynamicIsland
{
    public partial class Form1 : Form
    {
        private readonly AppSettings appSettings;
        private bool mediaEventsEnabled;
        private bool networkEventsEnabled;
        private bool notificationEventsEnabled;
        private bool brightnessEventsEnabled;
        public event Action? SettingsRequested;

        // Your existing fields...
        private readonly Font fullTitleFont = new Font("Segoe UI", 10F, FontStyle.Bold);
        private readonly Font fullArtistFont = new Font("Segoe UI", 9F, FontStyle.Regular);
        private readonly Font fullTimeFont = new Font("Segoe UI", 7.5F, FontStyle.Regular);
        private readonly Font fullOutputFont = new Font("Segoe UI", 8F, FontStyle.Regular);

        // The MMDevice the UI thread would create is exactly what blocks the
        // pump when audiosrv is busy — the device and every read/write on it
        // now live on the audio worker (ComWorker.cs). These caches are the
        // ONLY audio truth the paint/tween path touches.
        private MMDevice? device;                  // owner thread: ComWorker
        volatile float audioLevelCache = -1f;      // -1 = not heard yet
        volatile bool audioMuteCache;
        // One-in-flight guards: a slow audio service must never turn the
        // 250 ms / 2 s / 5 s beats into a backlog — a tick that finds its
        // previous probe still running skips quietly; the next beat re-probes.
        int volPollBusy, audioDefBusy, netCheckBusy, netNlaBusy;
        private readonly LyricService lyrics = new();

        // ═══ LYRICS: DORMANT BY DESIGN ═══ every field and renderer
        // below is kept intact but nothing calls it — the island paint path
        // simply never draws a lyric row. Revive by re-wiring a caller when
        // the presentation gets redesigned; nothing else needs touching.
        private readonly WordAligner voice = new();

        // The lyric slot sits in the text column between the artist row (ends
        // y=74) and the timeline (y=108): one line, marquee-scrolled if it is
        // longer than the column, because a clipped word out of a lyric is worse
        // than a late one and nothing else may be moved to make room.
        private const int LyricRowTop = 78;
        private const int LyricRowHeight = 20;
        // Half the old pace: a scrolling lyric should be followable at
        // reading speed, not at speed-reading speed. (The active word glows
        // in sync regardless of scroll — see DrawKaraokeLyric.)
        private const float LyricMarqueeSpeed = 0.55f;
        private const double LyricTransitionMs = 420d;
        private DateTime lyricTransitionStartedAt = DateTime.MinValue;
        // the line-level engine's only state: 0 = words showing, 1 = note
        private MediaWatcher mediaWatcher = new MediaWatcher();
        private System.Windows.Forms.Timer animationTimer = new();
        // 11/16. THE FRAME CLOCK — WinForms' timer is serviced by the message
        // queue and was measurably coalescing to 26-39 Hz (perf.log). The
        // Windows multimedia timer fires on the clock itself; it marshals at
        // most ONE frame onto the UI at a time so a busy thread queues zero.
        [DllImport("winmm.dll")] static extern uint timeSetEvent(uint ms, uint res, TimerProc cb, UIntPtr user, uint flags);
        [DllImport("winmm.dll")] static extern uint timeKillEvent(uint id);
        delegate void TimerProc(uint id, uint msg, UIntPtr user, uint c1, uint c2);
        TimerProc? pumpCb; uint pumpId; int pumpPending;

        private NotifyIcon trayIcon = new NotifyIcon();
        private ContextMenuStrip? islandMenu;
        private ContextMenuStrip? quickMenu;             // notch right-click: two items, nothing more
        // (the old "Ask with..." agent submenu is retired — Gemini answers in-island)
        private Screen anchorScreen = Screen.PrimaryScreen ?? Screen.AllScreens[0];

        // *** SIZE TUNING *** — logical pixel sizes for each island state.
        // WinForms auto-scaling is disabled in the designer so these values
        // remain stable regardless of the Windows display scaling setting.
        // Rest and hover share one width. PeekTopRowHeight preserves the compact
        // media row while hover grows downward to reveal the title.
        private const int PeekTopRowHeight = 32;
        // ═ EDIT ME — the top of the shape, in ABSOLUTE PIXELS (what you
        // see is what you set; cards no longer saturate silent clamps).
        // Pill and card values are INDEPENDENT, so tuning one leaves the
        // other exactly as it is.
        //   Shoulder = how far the sides flare sideways at the screen edge
        //   ShoulderY = how deep that curve runs down before straight sides
        //   Set both to 0 for a shape that meets the edge with square corners.
        // Chosen in the Top-shape lab: zero flare everywhere — the island
        // meets the screen edge as a clean-cut rectangle, no notch wings.
        // ── TOP-EDGE SHOULDERS: now Settings-driven (option B default) ──
        // PillShoulder = how far the MAIN BODY sits in from each side, while the
        // connection at the very top edge keeps the FULL window width. 0 = the
        // old straight-sided box. PillShoulderY = how deep that curve runs.
        // PillShoulderSlim = how much of the narrowing is done by half depth
        // (0 bold, 100 slim). Read every frame, so the steppers reshape the
        // island live and the morph springs animate the change.
        private float PillShoulder  => AppSettings.ClampShoulder(appSettings.IslandShoulderPx);
        private float PillShoulderY => AppSettings.ClampShoulderDepth(appSettings.IslandShoulderDepthPx);
        private float PillShoulderSlim => AppSettings.ClampShoulderSlim(appSettings.IslandShoulderSlimPct);
        // Inward curvature: how far down the shoulder is still bowing before it
        // settles onto the body side. Control HEIGHT only - the control X order
        // (no dent, no reversal) is untouched at any value.
        private float PillShoulderCurve => AppSettings.ClampShoulderCurve(appSettings.IslandShoulderCurvePct);
        private float CardShoulder  => AppSettings.ClampShoulder(appSettings.IslandShoulderExpandedPx);
        private const float CardShoulderY = 18f;
        // The card band's own depth: its own option if given, else the pill's.
        private float CardShoulderYLive => AppSettings.ClampShoulderDepth(appSettings.IslandShoulderDepthPx);

        // ══════════════════════════════════════════════════════════════
        // SCREEN ATTACHMENT STYLE
        //   notch    : welded to the top edge + the shoulder flare (dials).
        //   island   : welded, straight seam - sides run up into the edge,
        //              no flare at all.
        //   floating : detached capsule, clear of the edge on all four sides,
        //              fully rounded, with its own soft shadow.
        // The WINDOW keeps the same rectangle in every style, so band
        // measurements, hit rects and the morph animations keep working
        // untouched: the glass is simply drawn inside it (GlassRect), and the
        // whole window hangs a little lower while floating.
        // ══════════════════════════════════════════════════════════════
        private string IslandStyleNow => AppSettings.ClampStyle(appSettings.IslandStyle);
        private bool Floating => IslandStyleNow == "floating";
        private bool FlareOn => IslandStyleNow == "notch";
        // The saved FloatOffsetPx is the capsule's gap below the screen edge;
        // the user-verified look sits 2 px TIGHTER than that number, applied
        // here at the single source so the glass rect, GlassTop, the window's
        // extra height and the reposition hang all shift up together. The
        // window's bottom (and every card below the fold) is untouched: the
        // capsule simply begins 2 px higher inside its own transparent band.
        private int FloatGap => Math.Max(0, AppSettings.ClampFloatOffset(appSettings.FloatOffsetPx) - 2);
        private int FloatSide => (int)Math.Round(9 * Sc);   // capsule inset in the window
        // window width MINUS the floating capsule inset: any silhouette built
        // from the full window has to use this, or the clip and the glass part
        // company when the style is floating.
        private int BodyW => Math.Max(1, PillWidth - (Floating ? 2 * FloatSide : 0));

        private Rectangle GlassRect(Rectangle bounds) => Floating
            ? new Rectangle(FloatSide, FloatGap, Math.Max(1, bounds.Width - 2 * FloatSide),
                            Math.Max(1, bounds.Height - FloatGap - 1))
            : new Rectangle(bounds.X, bounds.Y, Math.Max(1, bounds.Width - 1),
                            Math.Max(1, bounds.Height - 1));

        // ONE anchor for everything: where the visible glass actually starts and
        // how tall it is. In the welded styles this is the window (0, Height),
        // in floating it begins FloatGap below the edge. Painters must use these
        // instead of Height, or content drifts outside a shape that moved.
        private int GlassTop => Floating ? FloatGap : 0;
        private int GlassInnerH => Math.Max(1, Height - GlassTop - 1);
        private int GlassRight => Math.Max(1, PillWidth - (Floating ? FloatSide : 0) - 1);

        // Curve tension between the flat top and the straight sides:
        // ~0.2 = boxy stepped shoulder, 1 = current smooth sweep, ~2 = winged
        // swoop that overshoots before settling. Safe 0.2..2.2.
        // (inert while the shoulders are 0 — kept live for whenever they're not)
        private const float NotchSmooth = 0.2f;

        // ═ EDIT ME — the single knob for every expanded card's bottom-corner
        // roundness (weather, music, ask, download and the popups that mimic
        // them). 28 was the old fixed value; smaller = squarer. The sky wash
        // clip follows it automatically, so corners never leak a mismatch.
        private int CardCorner => AppSettings.ClampCornerExpanded(appSettings.IslandCornerExpanded);
        // expanded-card bottom radius — now editable in Settings

        // Pill-family corner (resting pill, peek, mini strip) — the progress
        // timeline outline derives its arc radius from THIS, so the line can
        // never drift off the silhouette again.
        private int PillCorner => AppSettings.ClampCornerCollapsed(appSettings.IslandCornerCollapsed);
        // resting-pill bottom radius — also editable

        private Size restingSize => new Size(CollapsedW, CollapsedH);
        // The peek's band under the pinned media row was 72-60 = 12 px —
        // enough for a Latin marquee (cap-height sits inside 12) but Arabic
        // script needs the FULL line: tall ascenders plus deep descenders and
        // kashida, ~21-24 px at 9.8 pt. TextRenderer clips hard to its rect,
        // so the bottom third of the title was sliced off by the window edge
        // (the reported cut). The row above stays pinned exactly where it
        // was; only the band grows, so the text gains room without climbing
        // out of the island.
        private Size peekSize => new Size(CollapsedW, 86);
        private readonly Size fullSize = new(478, 172);
        private Size targetSize;
        private Size sizeAnimationStart;
        private DateTime sizeAnimationStartedAt = DateTime.MinValue;

        // Motion preferences (Settings → Motion): Off makes every morph a
        // one-frame snap; the speed percentage scales the classic timed tween.
        internal static float MotionSpeed = 1f;    // >1 = longer, slower morphs
        internal static bool MotionOn = true;

        // 14. REDUCED MOTION — Windows' own animation preference is a signal
        // we must obey even when the in-app toggle says yes: slides and
        // springs become single-frame snaps; cues/sound stay (non-vestibular).
        static bool SysMotionReduced = ReadSysMotion();
        [StructLayout(LayoutKind.Sequential)] struct ANIMINFO { public int cbSize; public int bMinAnimate; }
        [DllImport("user32.dll")] static extern bool SystemParametersInfo(int action, int param, ref ANIMINFO pv, int winini);
        static bool ReadSysMotion()
        {
            try
            {
                var ai = new ANIMINFO(); ai.cbSize = Marshal.SizeOf<ANIMINFO>();
                return SystemParametersInfo(0x0048 /*SPI_GETANIMATION*/, 0, ref ai, 0) && ai.bMinAnimate == 0;
            }
            catch { return false; }
        }

        // 15. DYNAMIC TYPE — honour Windows' text-size accessibility slider
        // (capped so hand-placed island geometry still survives).
        static readonly double FontScale = ReadTextScale();
        static double ReadTextScale()
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Accessibility");
                int v = (k?.GetValue("TextScaleFactor") as int?) ?? 100;
                return Math.Clamp(v / 100d, 1d, 1.25d);
            }
            catch { return 1d; }
        }
        [DllImport("gdi32.dll")] static extern int SetTextCharacterExtra(IntPtr hdc, int nExtra);

        // perf probe (lag hunt)
        internal static long DbgAnimTicks, DbgCallProbes;
        static double DbgTickMs;
        static DateTime DbgPerfLast = DateTime.MinValue;

        // One wall clock for the whole island. The winmm pump fires every 8 ms
        // and BeginInvoke-coalesces, so AnimationTick's real cadence drifts
        // between ~8 and ~30 ms per tick. Anything that advanced a fixed
        // amount "per tick" (marquees, HUD tweens) therefore paced differently
        // from the spring morphs — the second half of the desync complaint.
        double uiTickStampMs;
        float TickFrameScale()
        {
            double nowMs = Environment.TickCount64;
            double d = uiTickStampMs == 0 ? 16.7 : nowMs - uiTickStampMs;
            uiTickStampMs = nowMs;
            return (float)Math.Clamp(d / 16.7, 0.0, 6.0);   // 1.0 == a 60 fps frame
        }
        // Per-frame ease coefficient k re-expressed over tf frames — identical
        // to the old `v += (goal - v) * k` at exactly tf = 1, honest at any tf.
        static float EasePerFrames(float k, float tf) => (float)(1.0 - Math.Pow(1.0 - k, tf));
        // Content paced by frames (marquees, HUD tweens) reads at the dial too:
        // 50% floats longer, 200% reads faster, matching the springs — a mix
        // of dial-scaled motion and fixed-rate motion is exactly what made
        // the extremes look "wrong at different animation speeds".
        static float DialFrames(float tf) => tf / Math.Max(0.15f, MotionSpeed);

        // Saved glass numbers -> Theme (a static palette plus a few dials).
        private void ApplyMaterialSettings()
        {
            Theme.GlassStop = AppSettings.ClampGlassStop(appSettings.GlassTint);
            Theme.WashStrength = AppSettings.ClampWashPct(appSettings.WashStrength);
            Theme.WashThick = AppSettings.ClampWashPct(appSettings.WashThick);
            Theme.Hairline = AppSettings.ClampWashPct(appSettings.HairlinePct);
        }

        private void ApplyMotionSettings()
        {
            SysMotionReduced = ReadSysMotion();
            MotionOn = appSettings.AnimationsEnabled && !SysMotionReduced;
            CueSounds.Enabled = appSettings.SoundCues;
            Theme.Set(AppSettings.ClampTheme(appSettings.IslandTheme));   // material, live
            ApplyMaterialSettings();
            MotionSpeed = 100f / AppSettings.ClampMotionSpeedPct(appSettings.AnimationSpeedPct);
        }
        Spring artState = null!;                 // paused-artwork dim, unchanged
        double artTickMs;

        private sealed class Spring
        {
            readonly float kw, cw, lo, hi;
            float x, v, target;
            public Spring(float response, float damping, float from, float lo = 40f, float hi = 1600f)
            {
                float w = 2f * MathF.PI / response;
                // Critical damping is c = 2·zeta·w — the old 4f made every
                // spring TWICE overdamped despite the header comment calling
                // damping 1.0 critical: the motion crept in with a long slow
                // tail that read as "response is a bit slow". At 2f, ζ=1
                // arrives as fast as physics allows without overshooting,
                // and the sub-8 ms StepSub keeps Euler stable at that stiffness.
                kw = w * w; cw = 2f * damping * w; x = target = from; this.lo = lo; this.hi = hi;
            }
            public float X => x; public float V => v;
            // ── velocity handoff seam ──
            // A gesture that let go assigns the pointer's measured px/s here,
            // so the spring's first frame continues the finger's motion instead
            // of starting from rest — no seam, no brick wall.
            public void Impart(float pxPerSec) => v = pxPerSec;
            // While the finger owns the value, the springs are parked, not
            // solved: exact position, zero velocity, ready for Impart.
            public void Place(float at) { x = Math.Clamp(at, lo, hi); v = 0f; }
            public bool Settled => v == 0f && Math.Abs(x - target) < 0.05f;
            public void Step(float to, float dt)
            {
                target = to;
                if (!MotionOn) { x = to; v = 0f; return; }      // reduce-motion: snap
                if (v == 0f && Math.Abs(x - to) < 0.05f) { x = to; return; }
                float a = (target - x) * kw - cw * v;
                v += a * dt; x += v * dt;
                if (x < lo) { x = lo; v = 0f; } else if (x > hi) { x = hi; v = 0f; }
                float eps = Math.Max(0.03f, Math.Abs(target) * 0.0006f);
                if (Math.Abs(v) < 14f && Math.Abs(target - x) < eps) { v = 0f; x = target; }
            }
            // Sub-stepped integration. Step's damping term flips sign once dt
            // crosses ~1/(2·damping·ω); at Animation speed 200% on 60 Hz frames
            // a single frame's dt crossed it and the spring visibly oscillated
            // — flicker precisely on the fast end of the dial. Splitting every
            // frame into <=8 ms physics steps keeps the SAME wall-clock speed
            // at every setting while staying inside the stable region.
            public void StepSub(float to, float dt)
            {
                while (dt > 0.0005f)
                {
                    float h = dt > 0.008f ? 0.008f : dt;
                    Step(to, h);
                    dt -= h;
                }
            }
        }
        private bool sizeAnimationRunning;
        private Size lastAppliedWindowSize = Size.Empty;
        private bool syncingWindowSize;

        // Tracks whether the plain collapsed timeline was visible last tick,
        // so we can detect the moment it reappears and kick off the reveal
        // sweep in DrawProgressOutline.
        private bool progressBarWasVisible = false;

        private DateTime holdUntil = DateTime.MinValue;
        private bool holding = false;
        private enum TransientKind { Volume, Notification, Network, Battery, Device, Brightness, DeviceAudio, Download }
        private TransientKind transientKind = TransientKind.Volume;
        private string transientTitle = "";
        private string transientDetail = "";
        private DateTime transientStartedAt = DateTime.MinValue;
        private DateTime volumeStripUntil = DateTime.MinValue;
        private bool volumeStripWasShowing;
        private bool volumeStripClosing;
        // A default-output change legitimately moves the master level (each
        // endpoint owns a different volume) - without this window, plugging in
        // earbuds makes the volume tile instantly overwrite the earbud card.
        private DateTime volumeSuppressUntil = DateTime.MinValue;
        private bool ShowVolumeStrip => DateTime.Now < volumeStripUntil;

        // --- Volume HUD state ---
        // The endpoint-volume notification (NAudio's OnVolumeNotification) only
        // reliably fires for mute toggles on many devices, which is why plain
        // slider changes never showed the popup. A light 250ms poll of the
        // real master volume catches every change (mixer, hotkeys, hardware).
        private WindowsNotificationWatcher.AccessState notificationAccess
            = WindowsNotificationWatcher.AccessState.Unknown;
        private string notificationAccessDetail = "";

        // Windows quietly demotes topmost layered windows after fullscreen
        // apps/games open and close. Counter drives a gentle re-pin about
        // once a second (see AnimationTick) - no focus stealing, no cost.
        private int topmostReassertTick = 0;
        // ISSUE #4: clock for the first-session no-hide grace
        DateTime firstRunGraceUntil = DateTime.MinValue;
        // ISSUE #2: a global summon hotkey (Ctrl+Alt+Space, the idiom every
        // competing island uses). Registration failure is logged, the app
        // carries on, and the tray menu names the hotkey as unavailable.
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
        const int HotkeySummonId = 0x4D49;
        public bool HotkeyAvailable { get; private set; }

        void SummonIsland()
        {
            welcomeUntil = DateTime.MinValue;       // a summon beats the greeting
            notchLastActive = DateTime.Now;
            GlideNotchTo(0f);                       // undo any auto-hide sliver
            if (holding)
                holding = false;                    // a summoned island is for reading, not chips
            if (!clicked && overlay == OverlayKind.None)
            {
                clicked = true;                     // last page, expanded
                collapseAt = null;
            }
            try { Activate(); Focus(); } catch { }
            RefreshVisual();
        }

        void ShowWelcomeTour()
        {
            ShowSystemActivity("Welcome to your island",
                HotkeyAvailable
                    ? "Hover the sliver or press Ctrl+Alt+Space to wake it · Settings live in the tray icon"
                    : "Hover the sliver at the top edge to wake it · Settings live in the tray icon",
                TransientKind.Device, 14000);
        }

        private readonly System.Windows.Forms.Timer volumePollTimer = new();
        private float lastPolledVolume = -1f;   // -1 = no baseline yet
        private bool lastPolledMute = false;

        // Earbud truth: WM_DEVICECHANGE is hit-or-miss for bluetooth, but the
        // DEFAULT RENDER ENDPOINT swaps the instant buds connect or die - so
        // poll that every 2s and announce real transitions.
        private readonly System.Windows.Forms.Timer audioPollTimer = new();
        private string? lastDefaultRenderId;

        // NLA's NetworkAvailabilityChanged only fires when internet-as-a-whole
        // flips; toggling wifi while another adapter breathes sends nothing.
        // A state check riding the 5s battery timer catches the toggle the
        // user actually performed.
        private bool? knownNetworkUp;
        // Tweened bar fill — chases the real level so the bar "moves
        // according to the change" instead of snapping.
        private float volumeShownLevel = 0f;
        private const int VolumeHudMs = 1800;

        // Brightness HUD state - the same icon+bar control, sun variant.
        private float brightnessTargetLevel = -1f;
        private float brightnessShownLevel = -1f;
        private bool BrightnessHudActive => holding && transientKind == TransientKind.Brightness;

        private bool VolumeHudActive =>
            (holding && transientKind == TransientKind.Volume) || ShowVolumeStrip;

        // --- "Hello" welcome shown on launch (laptop boot) ---
        private DateTime welcomeStartAt = DateTime.MinValue;
        private DateTime welcomeUntil = DateTime.MinValue;
        private bool ShowWelcome => DateTime.Now < welcomeUntil;
        // Card springs open (~0.65s) -> white ink is written on with a soft
        // pen edge from ~0.3s to ~1.7s (the video's timing) -> held ~1s as
        // requested -> 0.5s fade -> the spring collapses it.
        private const double WelcomeTotalMs = 3200;
        // The greeting uses the exact same silhouette as the fully expanded
        // media card - iPhone-boot moment, big quiet card, one logo, no extras.
        // NOTE: values mirror fullSize below - C# forbids field initializers
        // referencing other instance fields, so if you ever resize the card,
        // resize this to match.
        private readonly Size welcomeSize = new Size(478, 172);

        private bool hovering = false;
        // A field, not a constructor local: it is now stopped and disposed in
        // Form1_FormClosing like every other timer. A local timer could never
        // be stopped and kept ticking into a half-destroyed form on close.
        private System.Windows.Forms.Timer? hoverTimer;
        private bool clicked = false;

        // Auto-collapse
        private DateTime? collapseAt = null;
        private const double CollapseDelaySeconds = 0.32;

        // --- Auto-hide ---
        // Once the island has been ignored for the configured stretch, it
        // glides up past the top of the screen, leaving a 2px sliver of glass
        // as an anchor. Reaching the edge above its slot — or any event that
        // wants the stage (popup, announcement, welcome) — glides it back.
        private float autoHideOffset = 0f;        // px raised, 0 = fully shown
        private int appliedHideOffset = 0;        // last offset actually on screen
        private DateTime notchLastActive = DateTime.Now;
        private const int AutoHideSliverPx = 2;

        // Anything that means "someone is using it / it has something to say".
        private bool NotchBusy =>
            hovering || clicked || holding || draggingProgress ||
            ShowWelcome || ShowVolumeStrip || BrightnessHudActive || ShowAnnouncement ||
            (islandMenu != null && islandMenu.Visible) ||
            (quickMenu != null && quickMenu.Visible);

        // A generous catch zone at the screen edge over the notch's slot, so
        // the pointer can summon the island before it can possibly touch the
        // sliver itself.
        private Rectangle GetWakeRect()
        {
            Rectangle screen = anchorScreen.WorkingArea;
            int x = screen.Left + (screen.Width - Width) / 2;
            return new Rectangle(x - 14, screen.Top - 12, Width + 28, 26);
        }

        private void UpdateAutoHide()
        {
            // ISSUE #4: first-run grace — a brand-new user has to FIND the
            // island before any hide countdown may engage.
            if (DateTime.Now < firstRunGraceUntil)
            {
                GlideNotchTo(0f);
                return;
            }
            if (!appSettings.AutoHide || Floating)
            {
                // FLOATING NEVER HIDES — a detached capsule leaving a 2 px
                // sliver welded to the screen edge would betray the whole
                // style, and the ask is explicit: chosen, it stays there.
                // The Glide below back to 0 still runs, so switching away from
                // a floating shape mid-hide completes honestly.
                GlideNotchTo(0f);
                return;
            }

            if (NotchBusy || GetWakeRect().Contains(Cursor.Position))
                notchLastActive = DateTime.Now;

            int seconds = Math.Clamp(appSettings.AutoHideSeconds, 1, 600);
            bool idle = (DateTime.Now - notchLastActive).TotalSeconds >= seconds;

            // The expanded card and every popup are user-visible commitments:
            // hiding only ever engages while the island sits at its resting
            // pill — and it leaves a clickable sliver behind, never a ghost.
            float target = (idle && !NotchBusy)
                ? Math.Max(0, Height - AutoHideSliverPx)
                : 0f;
            GlideNotchTo(target);
        }

        // Wall-clock driven glide. The old version advanced a flat 20% of the
        // remaining distance EVERY call, and calls come from both the frame
        // pump and every RefreshVisual — so event bursts ran this glide at
        // 2-3x the springs' speed (one more flavor of "not synced"). The
        // exponential below is pixel-identical at a steady 16.7 ms/frame and
        // honest at any other real frame time.
        private double glideStampMs;

        private void GlideNotchTo(float targetOffset)
        {
            double nowMs = Environment.TickCount64;
            double dms = glideStampMs == 0 ? 16.7 : nowMs - glideStampMs;
            glideStampMs = nowMs;
            if (dms > 0)
            {
                float ease = (float)(1.0 - Math.Pow(0.8, Math.Min(dms, 100.0) / 16.7));
                autoHideOffset += (targetOffset - autoHideOffset) * ease;
            }
            if (Math.Abs(targetOffset - autoHideOffset) < 0.6f) autoHideOffset = targetOffset;
            if (autoHideOffset < 0f) autoHideOffset = 0f;

            int want = (int)Math.Round(autoHideOffset);
            if (want == appliedHideOffset) return;

            appliedHideOffset = want;
            RepositionWindow();
        }

        // Controls
        private Label statusLabel = new Label();
        private Label textLabel = new Label();
        private PictureBox albumArtBox = new PictureBox();
        private PictureBox appIconBadge = new PictureBox();

        // Media info
        private string mediaText = "";
        private Color albumAccentColor = Color.FromArgb(104, 182, 211);
        private string mediaArtist = "";
        private Rectangle mediaTextRect = Rectangle.Empty;
        private Rectangle artistRect = Rectangle.Empty;
        private Rectangle outputRect = Rectangle.Empty;
        private Rectangle timeRect = Rectangle.Empty;
        private float peekMarqueeOffset = 0f;
        private float fullMarqueeOffset = 0f;
        // (ISSUE #13: seven unreferenced constants — MarqueeSpeed, MarqueeGap,
        // MaxPeekTextWidth, Spacing, FullArtSize, FullBottomRowHeight,
        // FullControlGap — deleted; the review's dead-code sweep.)

        // Progress bar
        private bool draggingProgress = false;
        private bool suppressClickToggle = false;
        // House rule: springs for anything the user can touch — the value IS
        // the state, so new input just moves the target and the motion stays
        // continuous. Apple's two knobs, used as the table says:
        //   damping 1.0 = critically damped (graceful, no overshoot) — the
        //     default for everything that isn't thrown at the screen;
        //   response 0.4 s = how fast it arrives, NOT a fixed duration.
        // If a flick/throw gesture ever lands (drag-to-dismiss with velocity),
        // that interaction gets its OWN spring at damping ~0.8 — bounce is
        // earned by momentum, never scripted.
        // Why this cannot regrow the old flicker: critically damped motion
        // never crosses the target, so the 0.75 px finish gate below is the
        // ENTIRE settle tail (~0.4 s) — after it the window is truly silent.
        Spring morphW = null!, morphH = null!;

        // ── pull-to-open: finger drives the morph 1:1, release hands its
        //    velocity to the springs (see Impart) so drag→animate is seamless ──
        bool pillPendingPress;                        // pressed, awaiting drag-intent vs tap
        DateTime pillPendingAt = DateTime.MinValue, pillDragStamp = DateTime.MinValue;
        Point pillDragAnchor, pillDragPrev;
        float pillDragVel;                            // EMA pointer speed, px/s (+ = down)
        bool draggingPill;
        bool pillDragStartedOpen;                     // which snap-path the drag is on (7.)
        const double PendingPressMs = 110;            // no motion by now → press-expand fires
        const int DragIntentPx = 10, PillPullPx = 150;
        // 6. RUBBER-BAND past full-open: resistance grows with the overshoot,
        // so past the card there are inches, never a brick wall.
        const float RubDim = 55f, RubC = 0.55f;                       // px cap, constant
        static float Rubberband(float overPx) =>
            overPx <= 0f ? 0f : overPx * RubDim * RubC / (RubDim + RubC * overPx);
        const double PullDecelRate = 0.998;           // 6.: 0.998 = scroll-grade throw; 0.99 = snappier
        private DateTime pillPressFlashAt = DateTime.MinValue;   // pressed-pill veil stamp
        private bool draggingVolumeStrip;                        // 1:1 volume drag
        private const double RestOpacity = 0.55;
        private Button prevButton = new Button();
        private Button playPauseButton = new Button();
        private Button nextButton = new Button();
        private Button shuffleButton = new Button();
        private Button repeatButton = new Button();
        private Button favoriteButton = new Button();
        private string audioOutputName = "";

        // --- "Playing Next" queue panel (replaces the like button) ---
        // Windows' GlobalSystemMediaTransportControlsSession API (what
        // MediaWatcher is built on) doesn't expose a source app's real
        // playback queue for arbitrary apps, so there's no OS-level "next up"
        // list to read the way the reference video's macOS widget can. This
        // keeps the same open/close card behavior and layout, backed by a
        // simple in-memory list you can wire up to a real source later
        // (e.g. Spotify's Web API) via SetQueue()/OnQueueItemRemoved.
        private sealed class QueueItem
        {
            public string Title = "";
            public string Subtitle = "";
            public Bitmap? Art;

            // Carried through from Spotify so a tap can start exactly this
            // track; empty for rows fed by SetQueue's display-only overload.
            public string Uri = "";
        }

        // Whether the "Playing Next" extension is open under the media card
        // — driven by the card's queue button, as it always was. The
        // closing flag keeps the panel painted while the card shrinks back.
        private bool queueOpen = false;
        private bool queuePanelClosing;
        private readonly List<QueueItem> queueItems = new();
        // The old drawer's window height; the queue PAGE fits five rows
        // (QueueMaxCardRows) and this floor now only anchors the empty-state
        // scroll math.
        // Geometry the real list uses at this width: a 40px cover, the title and
        // artist breathing to the left of a right-aligned duration.
        private const int QueueRowHeight = 54;
        private const int QueueHeaderHeight = 42;
        private const int QueueMaxVisibleRows = 3;
        private const int QueueArtSize = 40;
        private const int QueueRightWidth = 46;

        // Lyrics extension (the mic slot): mirrors every rule of the queue
        // extension — grows the card downward, paints through its own
        // collapse frames, one extension on screen at a time.
        private bool lyricsOpen = false;
        // auto-sizing feedback from the painters (rest pill + lyric card)
        private int lyricPillNeededPx;      // full width the current line would like
        private int lyricWantedPx;          // capped, with hysteresis
        private int lyricPillTextW;         // measured line px
        private float lyricPillMarq;        // pill-line scroll offset
        private bool lyricPillOverflow;     // line wider than even the cap
        public static string PlannerProbe = "no calendar paint or tap recorded yet";
        public static int PlannerTaps;
        bool pillLyricLine;                 // last row painted a fitting lyric line
        int pillLyricShown = int.MinValue;  // manually chosen collapsed line
        DateTime pillLyricTapAt = DateTime.MinValue;
        DateTime pillLyricLastTapAt = DateTime.MinValue;
        string plannerProbe = "";           // TEMP calendar freeze latch
        int plannerTaps;                    // TEMP tap counter
        DateTime uiAliveAt = DateTime.MinValue;              // pump heartbeat

        // ── STALL FORENSICS (watchdog reads; the UI thread writes cheap) ──
        // When the pump locks, the next crashlog line names the STATE and the
        // last weather-card paint cost — so "stuck" resolves into a number
        // instead of a scavenger hunt. Volatile only, zero locks.
        volatile int stallMode = -1;
        volatile string stallFlags = "";
        double stallTodayPaintMs;   // via Volatile.Read/Write (volatile-forbidden on double)
        Rectangle assistantCopyRect = Rectangle.Empty;
        System.Threading.Thread? uiWatchdog;                 // stall sentinel
        bool diagHud;
        string lastPaintErr = "";      // dedupe key: one line per NEW paint error
        int paintErrCount;
        private DateTime lyricResizeAt = DateTime.MinValue, lyricCardResizeAt = DateTime.MinValue,
            timerResizeAt = DateTime.MinValue;
        private bool lyricsPanelClosing = false;
        private int lyricShownIdx = int.MinValue;   // line painted as current last frame
        private DateTime lyricHandoffAt = DateTime.MinValue;
        private DateTime lyricRequestedAt = DateTime.MinValue;
        private Rectangle lyricRetryRect = Rectangle.Empty;
        private static readonly Color LyricTeal = Color.FromArgb(64, 216, 200);

        // The accent for everything that sings on the surface: the album
        // cover's own average, lifted until it reads on black. Progress,
        // mic, EQ, bars — one colour, straight off the artwork.
        private Color UiAccent()
        {
            Color c = albumAccentColor;
            float luma = 0.2126f * c.R + 0.7152f * c.G + 0.0722f * c.B;
            if (luma < 168f)
            {
                float k = Math.Min(1f, (168f - luma) / 190f + 0.22f);
                c = Color.FromArgb(
                    (int)(c.R + (255 - c.R) * k),
                    (int)(c.G + (255 - c.G) * k),
                    (int)(c.B + (255 - c.B) * k));
            }
            return c;
        }

        // ── lyrics-panel tuning — now live settings (Settings → Island shape
        //    → Lyrics panel); clamped here so an edited settings.json can never
        //    draw nonsense. The mic glyph keeps compiled constants. ──
        private int LyricHeaderHeight => AppSettings.ClampLyricHeader(appSettings.LyricHeaderPx);
        private int LyricsPanelRow    => AppSettings.ClampLyricRow(appSettings.LyricRowPx);
        private int LyricLineGapPx    => AppSettings.ClampLyricGap(appSettings.LyricGapPx);
        private float LyricBigPt      => AppSettings.ClampLyricBigPt(appSettings.LyricBigPtF);
        private float LyricSidePt     => AppSettings.ClampLyricSidePt(appSettings.LyricSidePtF);
        private int LyricHandoffMs    => AppSettings.ClampLyricHandoff(appSettings.LyricHandoffMsV);
        private int LyricRisePx       => AppSettings.ClampLyricRise(appSettings.LyricRisePxV);
        private string LyricMotion    => AppSettings.ClampLyricMotion(appSettings.LyricMotionV);

        // 6. MOMENTUM PROJECTION — Apple's Designing-Fluid-Interfaces formula
        // verbatim: displacement = (v/1000)·r/(1−r) over the decay tail.
        // v in px/s, r the deceleration rate; ~0.42·…·v px of traveled
        // "where the finger was going" before choosing the resting side.
        static float Project(float vPxPerSec)
        {
            double r = PullDecelRate;
            return (float)((vPxPerSec / 1000d) * (r / (1d - r)));
        }

        // ── two-finger trackpad gestures on the collapsed pill ──────────
        // A trackpad's two-finger swipe arrives as mouse-wheel messages:
        // vertical over WM_MOUSEWHEEL, horizontal over WM_MOUSEHWHEEL. On
        // the resting pill only: horizontal = next/previous song, vertical
        // = free volume on the default output.
        private const int WM_MOUSEHWHEEL = 0x020E;
        private const int PillHwCommit = 220;                  // units that count as a swipe
        private const int PillHwGapMs = 350;                   // a longer pause ends the gesture
        private const float PillVolPerUnit = 1f / 1000f;    // ~1000 units = a full 0-100% sweep
        private float pillHwAccum; private int pillHwDir;
        private DateTime pillHwLast = DateTime.MinValue, pillHwCooldownUntil = DateTime.MinValue;
        private DateTime pillVolUntil = DateTime.MinValue, pillSkipFlashUntil = DateTime.MinValue;
        private int pillVolShownPct = -1, pillSkipFlashDir;
        private const float LyricMicTilt = 45f;                    // mic glyph angle (deg from vertical)
        private const float LyricMicW = 5.4f;                      // mic capsule width
        private const float LyricMicLen = 12f;                     // mic capsule length
        private const float LyricMicHandle = 11f;                  // mic handle length
        // ────────────────────────────────────────────────────────────────


        // The empty panel has three jobs now: hold whatever rows do exist, say
        // precisely why the missing ones are missing, and when the fix is
        // something you can do from there, offer it as a button.
        private SpotifyQueueStatus queueStatus = SpotifyQueueStatus.NotConnected;
        private string queueStatusDetail = "";

        // One press should be enough, so while the island is talking to Spotify
        // the panel shows a quiet "checking" line and refuses to stack a second
        // handshake on top of the first.
        private bool queueCheckRunning = false;

        // A 4s poll over a link that occasionally takes longer than that would
        // interleave two list replacements; this makes late ticks skip.
        private bool queueFetchInFlight = false;

        // The list is longer than the card window, so the wheel moves it instead
        // of the panel growing to fit every track.
        //
        // Measured in pixels rather than rows. One notch per row sent the whole
        // list past twice over, so nothing stayed readable long enough to choose;
        // three notches now advance one row, which is slow enough to stop on any
        // line and still reaches the end of a long queue quickly.
        private float queueScrollPx = 0f;
        private const float QueueScrollNotch = 18f;   // a third of QueueRowHeight
        private int hoveredQueueRow = -1;

        // --- Notification presentation: two tiers, like the island itself ---
        // Compact is a Live-Activity strip the pill's own height: glyph, one line
        // of the message, how long ago. Clicking it drops the iOS-style banner
        // underneath, which repeats the strip as its header and adds the app tile
        // plus the message at full width. The header staying put is what makes
        // the growth read as one object opening rather than a new popup.
        private bool notificationExpanded = false;
        private const int NotifCompactHeight = 42;
        private const int NotifBannerBodyHeight = 104;
        private const int NotifReadMs = 9000;      // extra reading time once opened

        // Deliberately the resting pill's own width, not a wider tile. This
        // popup is an annotation on the island, so opening it must not change
        // the silhouette's width at all — only the text inside it changes. A
        // 340px strip next to a 46px dot measured wider than the thing it was
        // reporting on, which is what read as "the collapsed island got big".
        private int NotifWidth => restingSize.Width;

        private Size NotificationSize =>
            new Size(NotifWidth, notificationExpanded
                ? NotifCompactHeight + NotifBannerBodyHeight
                : NotifCompactHeight);

        // Every text popup, not just Windows toasts: network, battery and
        // device events are the same object wearing different glyphs, and a
        // two-line battery message deserves the same room to open into.
        // toasts run their own card now; the strip/banner system stays for
        // the plain activity popups (network, power, devices)
        private bool NotificationShowing =>
            holding && transientKind is TransientKind.Network
                or TransientKind.Battery or TransientKind.Device;

        private string NotificationWhen
        {
            get
            {
                double secs = (DateTime.Now - transientStartedAt).TotalSeconds;
                if (secs < 45) return "now";
                double mins = secs / 60.0;
                return mins < 60 ? ((int)mins) + "m" : ((int)(mins / 60.0)) + "h";
            }
        }

        // A tap has to be felt before Spotify's own state comes back around: the
        // row paints a "Starting" tag that is retired by the next list that no
        // longer contains the track, or by this deadline if nothing ever does
        // (a refused write, a device that went away).
        private string queueStartedUri = "";
        private DateTime queueStartedAt = DateTime.MinValue;
        private const int QueueStartGraceMs = 5000;

        private bool QueueStartPending =>
            queueStartedUri.Length > 0 &&
            (DateTime.Now - queueStartedAt).TotalMilliseconds < QueueStartGraceMs;

        // The status line only exists in the empty panel, so a tap that fails
        // while the list is on screen would otherwise be silent — the exact
        // failure mode this whole panel was rebuilt to remove. The row that was
        // tapped carries the reason instead, for as long as it is worth reading.
        private string queueTapNoteUri = "";
        private string queueTapNoteText = "";
        private DateTime queueTapNoteAt = DateTime.MinValue;
        private const int QueueTapNoteMs = 6000;

        // Notes are per row, not per panel, because the row is the thing the note
        // is about. They fade rather than needing a dismiss control.
        private bool QueueTapNoteOn(string uri) =>
            uri.Length > 0 && uri == queueTapNoteUri &&
            (DateTime.Now - queueTapNoteAt).TotalMilliseconds < QueueTapNoteMs;

        private void NoteQueueRow(string uri, string text)
        {
            queueTapNoteUri = uri;
            queueTapNoteText = text;
            queueTapNoteAt = DateTime.Now;
        }

        // Display-only rows: anything that can populate the list but not be
        // tapped into playback (the Uri stays empty and the row hides its glyph).
        public void SetQueue(IEnumerable<(string title, string subtitle, Bitmap? art)> items)
        {
            ApplyQueueRows(items.Select(i => new QueueItem
            {
                Title = i.title,
                Subtitle = i.subtitle,
                Art = i.art,
            }));
        }

        // Spotify's own rows, with the uri and duration the panel needs to look
        // and behave like the real list.
        private void SetQueue(IReadOnlyList<SpotifyQueueService.SpotifyQueueTrack> tracks)
        {
            ApplyQueueRows(tracks.Select(t => new QueueItem
            {
                Title = t.Title,
                // "Artist — Album", the same order the client prints.
                Subtitle = t.Album.Length > 0 && t.Artist.Length > 0
                    ? t.Artist + "  —  " + t.Album
                    : t.Artist.Length > 0 ? t.Artist : t.Album,
                Art = t.Art,
                Uri = t.Uri,
            }));
        }

        private void ApplyQueueRows(IEnumerable<QueueItem> rows)
        {
            void Apply()
            {
                foreach (var existing in queueItems)
                    existing.Art?.Dispose();

                queueItems.Clear();
                queueItems.AddRange(rows);

                // The track leaving the queue is the only proof that a tap
                // landed, so the tag survives refreshes that still list it and
                // dies the moment it is gone.
                if (queueStartedUri.Length > 0 &&
                    !queueItems.Any(i => i.Uri == queueStartedUri))
                {
                    queueStartedUri = "";
                }

                // A window past the end of a shortened list would paint nothing.
                queueScrollPx = Math.Clamp(queueScrollPx, 0f, QueueScrollMaxPx);

                if (queueTapNoteUri.Length > 0 &&
                    !queueItems.Any(i => i.Uri == queueTapNoteUri))
                {
                    queueTapNoteUri = "";
                }

                RefreshVisual();
            }

            if (InvokeRequired) Invoke(new Action(Apply));
            else Apply();
        }

        // --- "Playing Next" extension geometry ---
        // The list extends the media card downward, exactly the drawer it
        // always was: full card on top, header + rows below it, the window
        // ending flush with the card bottom.
        private const int QueueMaxCardRows = 3;

        // panelTop for the header/rows block: the bottom edge of the media
        // card the list extends.
        private int QueuePanelTopY() => fullSize.Height;

        // The list window runs from under the header to the card's bottom
        // edge, lifted by the volume strip whenever one stacks below it.
        private bool QueueStripBelow =>
            clicked && queueOpen && ShowVolumeStrip;

        private int QueueListBottom()
        {
            int bottom = Height;
            if (QueueStripBelow) bottom -= VolumeStripHeight;
            return bottom;
        }

        // Rows that fit the window as CURRENTLY drawn — Height animates while
        // the extension opens, so rows slide into view instead of a clipped
        // list waiting for the card to finish growing.
        private int QueueWindowRows()
        {
            if (queueItems.Count == 0) return QueueMaxVisibleRows;
            int usable = QueueListBottom() - (QueuePanelTopY() + QueueHeaderHeight);
            return Math.Max(1, Math.Min(QueueMaxCardRows, usable / QueueRowHeight));
        }

        // The panel is a fixed-height window even when the list holds sixty
        // tracks, which is what keeps the card from resizing every time the
        // queue advances.
        private int QueueVisibleRows => Math.Min(queueItems.Count, QueueWindowRows());

        // How far the window may travel before the last row sits at the bottom.
        private float QueueScrollMaxPx =>
            Math.Max(0f, (queueItems.Count - QueueVisibleRows) * QueueRowHeight);

        // The empty state reserves room for the status line, plus a second
        // row when there is a button under it.
        private int QueueEmptyBodyHeight => ShowQueueConnectButton ? 20 + 6 + 30 + 8 : 20;

        // Total extended-card height while the queue is open: base media card
        // plus header block and however many rows the list actually earns
        // space for.
        private int QueuePageTargetHeight() => queueItems.Count > 0
            ? fullSize.Height + QueueHeaderHeight
                + Math.Min(QueueMaxCardRows, queueItems.Count) * QueueRowHeight
            : fullSize.Height + QueueHeaderHeight + QueueEmptyBodyHeight;

        private int QueueCardHeight() => QueuePageTargetHeight();

        // base card + header + the three lyric rows
        private int LyricCardHeight() =>
            fullSize.Height + LyricHeaderHeight + LyricsPanelRow * 3;
        private readonly object audioMeterLock = new object();

        private volatile WasapiLoopbackCapture? loopbackCapture;
        private readonly float[] waveformLevels = new float[9];
        // Per-band captured/smoothed loopback levels, so each bar reacts to a
        // different slice of the live audio instead of one shared peak value.
        private readonly float[] loopbackBandPeaks = new float[9];
        private readonly float[] audioBandLevels = new float[9];
        private float wavePhase = 0f;
        // Wall-clock ticks of the last block the loopback capture actually
        // HEARD (mean level above near-silence). Written from the audio
        // thread via Interlocked; read by the call watcher as evidence.
        private long lastSpeakerAudioTicks;

        // Instant tactile feedback for control clicks: which button (if any)
        // was just pressed, and when, so it can flash immediately instead of
        // waiting for the real (async, OS round-trip) state change to land.
        private int pressedControl = -1;
        private DateTime pressedAt = DateTime.MinValue;
        private const int PressFlashMs = 160;

        private bool lowBatteryAlerted = false;
        private bool batteryStateInitialized = false;
        private bool previousChargingState = false;
        private string sourceAppName = "";

        // Timeline
        private TimeSpan basePosition = TimeSpan.Zero;
        private TimeSpan trackDuration = TimeSpan.Zero;
        private DateTime basePositionStamp = DateTime.Now;
        private bool isPlaying = false;

        // Background tint
        private Color expandedTint = Color.FromArgb(28, 28, 30);

        // Progress rect
        private Rectangle progressRect = Rectangle.Empty;

        // Declare islandRectangle at class level
        private Rectangle islandRectangle = Rectangle.Empty;

        // --- Expanded-card pages ---
        // The bubble that used to sit beside the notch is gone. The card
        // now carries three pages: Media (the full card, with the "Playing
        // Next" extension still a part of it — opened by the queue button,
        // exactly like before), Search (the typed question card), and Today
        // (weather + agenda expanded, clock + battery collapsed). The pill
        // rests on the active page, a click opens it, and the wheel — or a
        // tap on the indicator dots (bottom row on the ask card, right-edge
        // column on every other card) —
        // moves between pages.
        private enum IslandMode { Media, Search, Today, Planner, Download }
        private IslandMode activeMode = IslandMode.Media;
        private int pageIndex = 0;

        // Four standing pages + the download page that exists only while
        // something transfers — wheel, dots and every clamp follow this
        // single line (4 → 5 → 4). The old Today card was split on request:
        // page 3 is weather + clock, page 4 is the calendar.
        private static int PageCount() =>
            IslandDownloads.Current is { Active: true } ? 5 : 4;

        private static IslandMode PageAt(int index) => index switch
        {
            0 => IslandMode.Media,
            1 => IslandMode.Search,
            2 => IslandMode.Today,
            3 => IslandMode.Planner,
            _ => IslandMode.Download,
        };

        // Wheel physics for page turns: a single notch turns one page — the
        // threshold sits BELOW one notch (120 units) so a lone deliberate
        // tick always crosses it. One notch never turned one page for free
        // though: a fast flick packs several events into moments, so each
        // turn enforces a short beat before the next one may fire. The beat
        // is direction-symmetric on purpose — an earlier version also banked
        // progress against a quiet-period timer, and slow single-tick
        // scrolling never accumulated enough to cross, which read as
        // "the wheel only works one way".
        private float pageTurnAccum = 0f;
        private DateTime pageLastTurnAt = DateTime.MinValue;
        private const int PageTurnTicks = 100;          // under one 120-unit notch
        private const double PageTurnHoldMs = 120;      // beat between turns

        // The single funnel every page change goes through (wheel, indicator
        // tap, tray menu). The queue extension belongs to the media page:
        // turning away from Media closes the extension — and its Spotify
        // polling — behind you.
        private void SetPage(int index, bool expand = true)
        {
            index = Math.Clamp(index, 0, PageCount() - 1);
            pageTurnAccum = 0f;
            if (index == pageIndex && activeMode == PageAt(index))
            {
                // Already parked on this page — the only work left is what
                // "navigate here" still means: open the card if it was closed,
                // and stop any idle-collapse countdown if it was open.
                if (expand)
                {
                    clicked = true;
                    collapseAt = null;
                    holding = false;
                    if (activeMode == IslandMode.Search)
                        BeginInvoke(new Action(() => Focus()));
                    RefreshVisual();
                }
                return;
            }

            pageIndex = index;
            activeMode = PageAt(index);

            CloseQueueExtension();
            ResetTranslate();   // the panel belongs to the page you left
            AskResetConversation();
            // and so does the chat: leaving the ask page ends the session —
            // no stale thread can make the card re-open at the wrong height
            assistantActive = assistantBusy = false;
            assistantQuestion = assistantAnswer = assistantError = "";
            assistantSeq++;
            if (pendingTool != null)
            { pendingTool.Tcs?.TrySetResult(0); pendingTool = null; }

            // The question card opens blank every time; keys must land on
            // the form the moment it appears.
            if (activeMode == IslandMode.Search)
            {
                askText = "";
                if (expand) BeginInvoke(new Action(() => Focus()));
            }

            if (expand)
            {
                clicked = true;
                collapseAt = null;
                holding = false;
            }
            modeSwitchAt = DateTime.Now;
            RefreshVisual();
        }

        // Shared by paging away and by Esc: the extension retracts (kept
        // painted for the frames of its own shrink), polling stops, and a
        // handshake finishing in the background is left alone to clear its
        // own latch — wiping it mid-flight would mute the next Connect press.
        private void CloseQueueExtension()
        {
            if (!queueOpen) return;
            queueOpen = false;
            queuePanelClosing = true;
            queuePollTimer.Stop();
            if (spotifyQueue.Status != SpotifyQueueStatus.Connecting)
                queueCheckRunning = false;
        }

        // Drives the fade+pop transition in DrawFadedPop whenever the page
        // flips (see SetPage).
        private DateTime modeSwitchAt = DateTime.MinValue;
        private const double ModeSwitchMs = 220;

        // --- Three-tier state model ---
        // Tier 1 "Pill": restingSize, ambient only (clock / mini waveform),
        // with the song-progress ring traced around its own border.
        // Tier 2 "Peek": peekSize, shown on hover AND briefly auto-announced
        // when a new track starts — art + title + the same progress ring
        // traced around the pill's border, animating left-to-right.
        // Tier 3 "Card": fullSize, the fully interactive view — shown only
        // on click, never just from hovering.
        private DateTime announceUntil = DateTime.MinValue;
        private bool ShowAnnouncement => DateTime.Now < announceUntil;
        private const double AnnounceMs = 3000;
        private string lastAnnouncedTrackKey = "";
        private bool everGotTrack = false;

        // The card belongs to whichever page is active. The media page owns
        // the hover peek and auto-announce — the track row is its resting
        // half-measure, on no other page.
        private bool CardShowing => clicked && overlay == OverlayKind.None;
        private bool PeekShowing => activeMode == IslandMode.Media
            && !clicked && (hovering || ShowAnnouncement) && overlay == OverlayKind.None;

        // --- Weather (Open-Meteo + ip-api.com — both free, no API key) ---
        // --- Spotify "Playing Next" queue ---
        // Real data from Spotify's Web API over an OAuth 2.0 PKCE handshake:
        // one browser approval, then access+refresh tokens kept in this exe's
        // AppData (DPAPI, current user) and renewed in the background.
        private readonly SpotifyQueueService spotifyQueue = new SpotifyQueueService();
        private readonly System.Windows.Forms.Timer queuePollTimer = new();

        private System.Windows.Forms.Timer batteryTimer = new();
        private readonly WindowsNotificationWatcher notificationWatcher = new();
        private ToastCatcher? toastCatcher;

        // iOS-style toast card: real sender icon + title + wrapped text on an
        // ask-card-sized pill. toastAppIcon is 44x44, owned by the island.
        private Bitmap? toastAppIcon;
        private bool ToastHud => holding && transientKind == TransientKind.Notification;
        private DateTime lastDeviceChangeAt = DateTime.MinValue;
        private IntPtr brightnessNotificationHandle = IntPtr.Zero;
        private float batteryPercent = 1f;   // 0..1
        private bool batteryCharging = false;
        private bool hasBattery = true;

        // With the side bubble deleted the pill IS the whole window; the page
        // indicator lives inside the card instead. Today stays
        // reachable on battery-less desktops — it is a page now, not a dot.
        private int PillWidth => Math.Max(1, Width);

        private static Size GetTotalSize(Size pillSize) => pillSize;

        // --- Third Live Activity: "Today" panel ---
        // Wide three-column card (weather / clock+date / agenda), matching the
        // reference video's notch-widget. Weather and agenda are placeholders
        // until wired to a real source — call SetWeather()/SetAgenda() to feed
        // live data the same way SetQueue() feeds the queue panel.
        private sealed class AgendaItem
        {
            public string Title = "";
            public string TimeRange = "";
            public Color Dot = Color.FromArgb(104, 182, 211);
        }

        private readonly List<AgendaItem> agendaItems = new();
        private string weatherCity = "";
        private string weatherCondition = "";
        private string weatherTemp = "";
        private string weatherIconKind = "sun";
        private bool weatherIsDay = true;
        private string weatherSunrise = "", weatherSunset = "";
        // interactive calendar state: selected day, in-place editor, and
        // "18:30 take meds" parses into a timed reminder
        DateTime? plannerSel;
        bool plannerEditing;
        string plannerText = "";
        static readonly System.Text.RegularExpressions.Regex RemindPrefix =
            new(@"^(\d{1,2})[:.](\d{2})\s+(.+)$", System.Text.RegularExpressions.RegexOptions.Compiled);
        private DateTime sunriseAt = DateTime.MinValue, sunsetAt = DateTime.MinValue;
        private readonly List<WeatherHour> weatherHours = new();

        // Today pill sizes: at rest EXACTLY the normal pill (260x50, same as
        // media/search). On hover it grows sideways by the room the full
        // readout needs — and it learns: the painter measures the REAL
        // strings at the real DPI every frame and reports the exact width
        // they occupy back here (todayNeededPx), so if anything ever needs
        // more room, the pill simply grows into it on the next frame. The
        // percentage can no longer be cut, by construction.
        private bool todayBattery => hasBattery && appSettings.BatteryActivity;
        private int todayNeededPx;         // feedback from the painter
        // The float hang (vhang) is part of the collapsed pill HEIGHT for the
        // media/search faces (DecideTargetSize adds it), so weather/calendar
        // must too — otherwise they render FloatGap px shorter than music and
        // ask while floating. 0 for the welded styles, so they are unchanged.
        private int floatVhang => Floating ? FloatGap : 0;
        private Size GetTodayCompactSize() =>
            new Size(restingSize.Width, restingSize.Height + floatVhang);

        private Size GetTodayWideSize()
        {
            if (!todayBattery)
                return new Size(restingSize.Width, restingSize.Height + floatVhang);
            var timeFont = CachedFont("Segoe UI", 10F, FontStyle.Bold);
            var pctFont = CachedFont("Segoe UI", 11F, FontStyle.Bold);
            int timeW = TextRenderer.MeasureText("00:00 PM", timeFont,
                new Size(900, 40), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            int pctW = TextRenderer.MeasureText("100%", pctFont,
                new Size(900, 40), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            int needed = 16 + timeW + 10 + pctW + 18 + 10 + 26 + 16;
            if (todayNeededPx > 0)
                needed = Math.Max(needed, todayNeededPx);
            return new Size(Math.Max(restingSize.Width + 44, needed),
                restingSize.Height + floatVhang);
        }

        // Live Today-page data: agenda + weather (see TodayServices.cs). The
        // feed self-throttles; the 5 s battery tick just knocks. agendaNote
        // carries "why is this empty" when the calendar store says no.
        private TodayDataFeed? todayFeed;
        private string agendaNote = "";

        // Rotating event-dot hues, same family as the island's accents.
        private static readonly Color[] AgendaPalette =
        {
            Color.FromArgb(104, 182, 211), Color.FromArgb(232, 190, 96),
            Color.FromArgb(150, 190, 140), Color.FromArgb(200, 140, 220),
        };

        // DPI truth: fonts laid out in POINTS render physically larger on
        // 125/150% displays (the reported bottom-clipped text), while the
        // old fixed pixel boxes assumed 96dpi. Card boxes now grow WITH the
        // device scale — the panels' layouts scale their rectangles the same
        // way, so glyphs and boxes meet at every dpi.
        // ISSUE #3: the 1.5× ceiling silently froze growth at Windows 200/250%
        // scaling. 2.5 now heads the honest range (the hand-placed geometry is
        // proportional in Sc; layouts must be eyeballed at every rung).
        float Sc => Math.Clamp(DeviceDpi / 96f, 1f, 2.5f);
        Size todaySize => new Size((int)Math.Round(430 * Math.Min(Sc, 1.25f)), (int)Math.Round(250 * Sc));
        Size plannerSize => new Size((int)Math.Round(424 * Math.Min(Sc, 1.25f)), (int)Math.Round(252 * Sc));

        // Pump-safe dispatcher for feed callbacks. The weather/agenda chain
        // now runs entirely on a pool thread (WinRT activations must never
        // touch the pump), so its results arrive here from off-thread — and
        // at STARTUP they can arrive before the HWND exists, where
        // Invoke/BeginInvoke would CREATE the handle on the wrong thread.
        // No handle yet -> queue the update and run it from OnShown; the
        // first painted frame then already carries the fresh data.
        private readonly Queue<Action> pendingUi = new();

        private void OnUi(Action a)
        {
            try
            {
                if (!IsHandleCreated)
                {
                    lock (pendingUi) pendingUi.Enqueue(a);
                    return;
                }
                if (InvokeRequired) BeginInvoke(a);
                else a();
            }
            catch { }
        }

        internal void SetWeather(WeatherInfo wx)
        {
            void Apply()
            {
                weatherCity = wx.City; weatherCondition = wx.Condition; weatherTemp = wx.Temp;
                weatherIconKind = wx.IconKind; weatherIsDay = wx.IsDay;
                weatherSunrise = wx.Sunrise; weatherSunset = wx.Sunset;
                sunriseAt = wx.SunriseAt; sunsetAt = wx.SunsetAt;
                weatherHours.Clear(); weatherHours.AddRange(wx.Hours);
                skyCache?.Dispose(); skyCache = null; skyCacheKey = "";   // new sky, new bitmap
                RefreshVisual();
            }
            OnUi(Apply);
        }

        public void SetAgenda(IEnumerable<(string title, string timeRange, Color dot)> items)
        {
            var snapshot = items.ToList();   // enumerate NOW (pool thread); the
                                             // UI step only consumes the copy
            void Apply()
            {
                agendaItems.Clear();
                foreach (var i in snapshot)
                    agendaItems.Add(new AgendaItem { Title = i.title, TimeRange = i.timeRange, Dot = i.dot });
                RefreshVisual();
            }
            OnUi(Apply);
        }

        // --- Transient overlay activities: incoming call / message reply ---
        // These behave like the existing mute popup (a temporary card that
        // takes over the pill) rather than a page in the card's cycle,
        // since they're triggered by an external event.
        private enum OverlayKind { None, Call, Reply, Ask }
        private OverlayKind overlay = OverlayKind.None;

        private readonly Size callSize = new Size(360, 96);
        private readonly Size replySize = new Size(380, 130);
        // the ask surface (user sizing pass): wider than before, a quiet
        // thin bar instead of a 100 px tall card — same family width as the
        // media card so the island never jumps sideways between pages.
        private readonly Size askSize = new Size(478, 71);

        // The chosen toast flow: quiet line → click → full card (no reply bar)
        private Size toastMiniSize => new Size(CollapsedW, Math.Max(48, CollapsedH + 2));
        // reply-edit state grows the same card by one strip (reference photo 2
        // stays clean until you opt into the reply this app adds on top).
        private Size ToastCardSize(bool edit) =>
            new Size(380, edit ? 148 : 104);
        private Rectangle ToastReplyPillRect(int w, int h) =>
            new Rectangle(w - 14 - 64, 36, 64, 24);
        private Rectangle ToastReplySendRect(int w, int h) =>
            new Rectangle(w - 14 - 30, h - (replyEdit ? 47 : 0) - 10 - 30, 30, 30);
        // Self-drawn input text: a layered (UpdateLayeredWindow) window cannot
        // host a real TextBox at all - child controls never composite onto it.
        // (The old replyBox suffered the same silent invisibility.) So the
        // ask card renders its text + blinking caret itself and eats keystrokes
        // through the form's KeyPress.
        private string askText = "";

        // ── GEMINI ASSISTANT (phase 1: text chat in-island) ── the surface
        // state for the exchange: which question is live, the answer or the
        // error, the busy flag, and a sequence stamp so a cancelled ask's late
        // reply is dropped instead of resurrecting over the next one.
        readonly GeminiText gemini = new();
        bool assistantActive, assistantBusy;
        string assistantQuestion = "", assistantAnswer = "", assistantError = "";
        DateTime assistantAskedAt, copiedFlashUntil;
        long assistantSeq;
        // phase-6 tool confirmation: the pool thread parks on the TCS while
        // the CARD shows allow/deny — the pump never waits, the tap resolves.
        sealed class ToolAsk
        {
            public string App = "";
            public TaskCompletionSource<int>? Tcs;
        }
        volatile ToolAsk? pendingTool;
        // where the chat thread parked the tool buttons last paint (the hit
        // test and the painter read the same anchor, so they cannot drift)
        int askToolBase;
        // ── CHAT HISTORY (a real conversation): every completed exchange is
        // one turn; the thread paints the whole list bottom-anchored, the
        // card shows the newest, the WHEEL scrolls up to the older ones.
        sealed class ChatTurn { public string Q = "", A = "", Err = ""; public DateTime At; }
        readonly List<ChatTurn> chatLog = new();
        float chatScrollPx;         // 0 = pinned to the newest message
        void AskResetConversation() { chatLog.Clear(); chatScrollPx = 0f; }
        bool AskChatLive => assistantActive && !translateMode &&
            (overlay == OverlayKind.Ask ||
             (activeMode == IslandMode.Search && clicked));
        long volatileLastTokTick;
        Rectangle toolOnceRect, toolAlwaysRect, toolDenyRect;
        int toolHover = -1, toolPressed = -1;
        DateTime pendingToolAt;
        DateTime toolChosenUntil; string toolChosenMsg = "";
        bool toolUpConsumed;
        string assistantNote = "";

        // ── TRANSLATE PANEL (reference photo 2, Gemini-backed) ── the bar's
        // round 文A mark is a real button: it flips the ask surface into this
        // compact panel. The typed text IS askText — the same keystroke
        // pipeline the ask field already eats — and Enter runs the
        // translation instead of the ask. Languages cycle on tap (no popup
        // menu is possible on a layered window); ⇄ swaps. Output rides in
        // the lower well with a Copy pill and the "N / 800" counter.
        bool translateMode, translateBusy;
        string transSrc = "English", transDst = "Japanese";
        string transOutput = "", transError = "";
        long transSeq;
        DateTime transAskedAt;
        // language LIST picker (0 = closed, 1 = source, 2 = target) + the
        // genie open/close choreography stamped at the chip's coordinates
        int transPick;
        readonly List<Rectangle> trPickRects = new();
        readonly List<string> trPickNames = new();
        DateTime transAnimAt, transGhostUntil;
        bool transAnimOpen;
        // a dedicated 16 ms repaint pump for the genie window — the springs
        // settle before the warp finishes, and without forced frames the
        // animation visibly stalls halfway and jumps (the reported lag)
        const int GenieMs = 300;              // open warp duration
        const int GenieMsClose = 260;         // fold-back duration
        System.Windows.Forms.Timer? geniePump;
        void StartGeniePump()
        {
            if (!MotionOn || SysMotionReduced) return;
            if (geniePump == null)
            {
                geniePump = new System.Windows.Forms.Timer { Interval = 16 };
                geniePump.Tick += (s, e) =>
                {
                    double ms = (DateTime.Now - transAnimAt).TotalMilliseconds;
                    if (ms > GenieMs + 120) { geniePump!.Stop(); return; }
                    RefreshVisual();
                };
            }
            geniePump.Start();
        }
        static readonly string[] TransLangs =
        {
            "English", "Arabic", "French", "Spanish", "German", "Italian",
            "Portuguese", "Turkish", "Russian", "Chinese", "Japanese",
            "Korean", "Hindi", "Dutch", "Polish",
        };
        // hit rects, republished every frame from the paint (one geometry
        // source, exactly like the assistant's buttons)
        Rectangle trChipRect, trSearchRect;                        // bar
        Rectangle trCloseRect, trSrcRect, trSwapRect, trDstRect,
                  trCopyRect, transInRect, transOutRect;           // panel
        // user rule: the blinking caret line belongs to the ask bar ONLY
        // after a click has landed in its text zone — never before.
        bool askFocusClick;
        Rectangle askLineRect;
        // full editing semantics for the painted ask fields (bar + panel
        // input share the same buffer: askText). Selection = anchor↔caret.
        int askCaret = -1;          // -1 = unset (typing appends, caret rides the end)
        int askSelAnchor = -1;      // >= 0 while a range is selected
        // press-drag selection inside an ask editor
        bool askDragging, askDragMoved;
        Point askDragStart;
        // metrics recorded by the painter so the hit-test can never drift
        float askEdPt;
        int askEdX0, askEdX1, askVisOffset;

        bool AskSurfaceLive =>
            !assistantBusy && pendingTool == null &&
            (!assistantActive || askText.Length > 0) &&
            (overlay == OverlayKind.Ask ||
             (activeMode == IslandMode.Search && clicked && overlay == OverlayKind.None));
        // The blink needs frames of its own: the island idles its repaints
        // when no animation runs, so a caret tied to those frames simply
        // stops mid-phase (the typed-text "disappearing line"). This private
        // 250 ms beat keeps the field alive like any normal search bar and
        // retires itself the moment the caret rule is off again.
        System.Windows.Forms.Timer? caretTimer;
        // The beat runs while the field has anything to blink for: a click
        // (askFocusClick) OR typed text — so the caret lives like any real
        // search bar whether you arrived by mouse or by just typing.
        void AskStartCaretBeat()
        {
            if (caretTimer == null)
            {
                caretTimer = new System.Windows.Forms.Timer { Interval = 250 };
                caretTimer.Tick += (s2, e2) =>
                {
                    bool live = (askFocusClick || askText.Length > 0) &&
                        (overlay == OverlayKind.Ask ||
                         (activeMode == IslandMode.Search && clicked &&
                          overlay == OverlayKind.None) || translateMode);
                    if (!live) { caretTimer!.Stop(); return; }
                    RefreshVisual();
                };
            }
            caretTimer.Start();
        }
        void FocusAskCaret()
        {
            askFocusClick = true;
            try { Focus(); } catch { }
            AskStartCaretBeat();
            RefreshVisual();
        }

        void ResetTranslate()
        {
            translateMode = translateBusy = false;
            transOutput = transError = "";
            transSeq++;                       // any late answer is dropped
            trChipRect = trSearchRect = Rectangle.Empty;
            trCloseRect = trSrcRect = trSwapRect = trDstRect =
                trCopyRect = Rectangle.Empty;
            askFocusClick = false;            // the caret waits for a click again
            askLineRect = Rectangle.Empty;
            AskClearCaretState();
            transPick = 0;
            trPickRects.Clear(); trPickNames.Clear();
            transGhostUntil = DateTime.MinValue;
            try { caretTimer?.Stop(); } catch { }
        }

        static string NextLang(string cur)
        {
            for (int i = 0; i < TransLangs.Length; i++)
                if (TransLangs[i] == cur) return TransLangs[(i + 1) % TransLangs.Length];
            return "English";
        }

        // ══ ASK TEXT CARET & SELECTION ══ the painted buffer behaves like any
        // real search field: click places the caret, double-click selects the
        // word, Shift+arrows extend, typing/backspace consume the selection,
        // Ctrl+A/C/V/X complete the vocabulary. Both editors (bar + panel)
        // share one painter so the metrics the click-mapper reads can never
        // disagree with what is on glass. (RTL text keeps the legacy
        // end-placement behaviour — mirroring per-glyph on a painted line is
        // a project of its own, and never loses characters meanwhile.)
        int AskSelStart() => (askSelAnchor < 0 || askCaret < 0)
            ? -1 : Math.Min(askSelAnchor, askCaret);
        int AskSelEnd() => (askSelAnchor < 0 || askCaret < 0)
            ? -1 : Math.Max(askSelAnchor, askCaret);
        bool AskHasSel() => AskSelStart() >= 0 && AskSelEnd() > AskSelStart();
        int AskCap() => translateMode ? 800 : 220;

        void AskClearCaretState()
        {
            askCaret = -1; askSelAnchor = -1; askVisOffset = 0;
            askDragging = false; askDragMoved = false;
        }

        void AskSetCaretAt(int px)
        {
            askCaret = AskIndexFromX(px);
            askSelAnchor = -1;
            FocusAskCaret();
            askCaret = Math.Clamp(askCaret, 0, askText.Length);
        }

        void AskSelectWordAt(int px)
        {
            if (askText.Length == 0) return;
            int idx = Math.Clamp(AskIndexFromX(px), 0, askText.Length);
            // the boundary can land a hair into the space around a word —
            // step onto the word itself before expanding (this was the whole
            // reason a double-click "did nothing" near word edges)
            int pick = -1;
            if (idx < askText.Length && !char.IsWhiteSpace(askText[idx])) pick = idx;
            else if (idx > 0 && !char.IsWhiteSpace(askText[idx - 1])) pick = idx - 1;
            else
                for (int d = 1; d <= 3 && pick < 0; d++)
                {
                    if (idx + d < askText.Length && !char.IsWhiteSpace(askText[idx + d])) pick = idx + d;
                    else if (idx - 1 - d >= 0 && !char.IsWhiteSpace(askText[idx - 1 - d])) pick = idx - 1 - d;
                }
            if (pick < 0)
            {
                // clicked deep inside a run of spaces: park the caret, no selection
                askCaret = idx; askSelAnchor = -1;
                FocusAskCaret();
                return;
            }
            int a = pick, b = pick;
            while (a > 0 && !char.IsWhiteSpace(askText[a - 1])) a--;
            while (b < askText.Length && !char.IsWhiteSpace(askText[b])) b++;
            askSelAnchor = a; askCaret = b;
            FocusAskCaret();
        }

        void AskSelectAll()
        {
            if (askText.Length == 0) return;
            askSelAnchor = 0; askCaret = askText.Length;
            FocusAskCaret();
        }

        void AskMoveCaret(int dir, bool extend)
        {
            if (askCaret < 0) askCaret = askText.Length;
            if (!extend) askSelAnchor = -1;
            else if (askSelAnchor < 0) askSelAnchor = askCaret;
            askCaret = Math.Clamp(askCaret + dir, 0, askText.Length);
            if (askSelAnchor >= 0 && askSelAnchor == askCaret) askSelAnchor = -1;
            FocusAskCaret();
        }

        void AskJumpCaret(int to, bool extend)
        {
            if (!extend) askSelAnchor = -1;
            else if (askSelAnchor < 0) askSelAnchor = askCaret < 0 ? askText.Length : askCaret;
            askCaret = Math.Clamp(to, 0, askText.Length);
            if (askSelAnchor >= 0 && askSelAnchor == askCaret) askSelAnchor = -1;
            FocusAskCaret();
        }

        void AskDeleteSelection()
        {
            int s0 = AskSelStart(), s1 = AskSelEnd();
            if (s0 < 0) return;
            askText = askText.Remove(s0, s1 - s0);
            askCaret = s0; askSelAnchor = -1;
            if (askText.Length == 0) askCaret = 0;
        }

        void AskTypeChar(char c)
        {
            if (AskHasSel()) AskDeleteSelection();
            if (askText.Length >= AskCap()) return;
            int at = askCaret < 0 ? askText.Length : askCaret;
            askText = askText.Insert(at, c.ToString());
            askCaret = at + 1;
            AskStartCaretBeat();   // typed text keeps the line blinking too
        }

        void AskBackspace()
        {
            if (AskHasSel()) { AskDeleteSelection(); return; }
            int at = askCaret < 0 ? askText.Length : askCaret;
            if (at > 0)
            {
                askText = askText.Remove(at - 1, 1);
                askCaret = at - 1;
            }
        }

        void AskForwardDelete()
        {
            if (AskHasSel()) { AskDeleteSelection(); return; }
            int at = askCaret < 0 ? askText.Length : askCaret;
            if (at < askText.Length) { askText = askText.Remove(at, 1); askCaret = at; }
        }

        void AskCopySelection()
        {
            if (!AskHasSel()) return;
            try { Clipboard.SetText(askText[AskSelStart()..AskSelEnd()]); } catch { }
        }

        void AskPaste()
        {
            string clip = "";
            try { if (Clipboard.ContainsText()) clip = Clipboard.GetText(); } catch { }
            clip = clip.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
            clip = clip.Trim();
            if (clip.Length == 0) return;
            if (AskHasSel()) AskDeleteSelection();
            int at = askCaret < 0 ? askText.Length : askCaret;
            int room = Math.Max(0, AskCap() - askText.Length);
            if (room == 0) return;
            if (clip.Length > room) clip = clip[..room];
            askText = askText.Insert(at, clip);
            askCaret = at + clip.Length;
        }

        // the painter's inverse: which character boundary sits nearest the
        // clicked x, given where the line scrolled last frame
        int AskIndexFromX(int px)
        {
            if (askText.Length == 0 || askEdX1 <= 0 || ContainsRtl(askText))
                return askText.Length;
            var f = CachedFont("Segoe UI", askEdPt, FontStyle.Regular);
            int best = 0, bestD = int.MaxValue;
            for (int i = 0; i <= askText.Length; i++)
            {
                int w = TextRenderer.MeasureText(askText[..i], f,
                    new Size(99999, 40),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
                int xp = askEdX0 - askVisOffset + w;
                int dd = Math.Abs(xp - px);
                if (dd < bestD) { bestD = dd; best = i; }
                if (xp > px) break;
            }
            return best;
        }

        // One painter, both editors: placeholder, scroll window pinned to the
        // caret, selection plate, the click-armed blinking hairline.
        void PaintAskEditor(Graphics g, float pt, float phPt, int x0, int x1,
            int yTop, int hLine, string placeholder, bool placeholderItalic,
            Color ink, Color faint)
        {
            int maxW = Math.Max(40, x1 - x0);
            askEdPt = pt; askEdX0 = x0; askEdX1 = x1;
            var f = CachedFont("Segoe UI", pt, FontStyle.Regular);
            if (askText.Length == 0)
            {
                askVisOffset = 0; askCaret = 0; askSelAnchor = -1;
                TextRenderer.DrawText(g, placeholder,
                    CachedFont("Segoe UI", phPt, placeholderItalic ? FontStyle.Italic : FontStyle.Regular),
                    new Rectangle(x0, yTop, maxW, hLine), faint, TextFormatFlags_VERTICAL(false));
                if (askFocusClick && DateTime.Now.Millisecond < 500)
                    using (var c0 = new SolidBrush(Color.FromArgb(220, 104, 182, 211)))
                        g.FillRectangle(c0, x0, yTop + (hLine - 18) / 2, 2, 18);
                return;
            }
            bool rtl = ContainsRtl(askText);
            Size full = TextRenderer.MeasureText(g, askText, f,
                new Size(int.MaxValue, hLine), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int idx = askCaret < 0 ? askText.Length : Math.Min(askCaret, askText.Length);
            int caretPx = TextRenderer.MeasureText(g, askText[..idx], f,
                new Size(int.MaxValue, hLine), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            // scroll just enough to keep the caret (or the typing head) visible
            askVisOffset = full.Width <= maxW ? 0
                : (rtl || askCaret < 0) ? full.Width - maxW : 0;   // unset/RTL ride the tail, as before
            if (full.Width > maxW && askCaret >= 0 && !rtl)
            {
                int cxv = caretPx - askVisOffset;
                if (cxv > maxW - 4) askVisOffset = Math.Min(full.Width - maxW, caretPx - maxW + 6);
                else if (cxv < 2) askVisOffset = Math.Max(0, caretPx - 6);
            }

            var st = g.Save();
            g.IntersectClip(new Rectangle(x0, yTop, maxW, hLine));
            int sx0 = AskSelStart(), sx1 = AskSelEnd();
            if (sx0 >= 0 && sx1 > sx0)
            {
                int wa = TextRenderer.MeasureText(g, askText[..sx0], f,
                    new Size(int.MaxValue, hLine), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
                int wb = TextRenderer.MeasureText(g, askText[..sx1], f,
                    new Size(int.MaxValue, hLine), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
                using var sel = new SolidBrush(Color.FromArgb(120, 62, 110, 214));
                g.FillRectangle(sel, x0 + wa - askVisOffset, yTop + (hLine - 17) / 2, wb - wa, 17);
            }
            TextRenderer.DrawText(g, askText, f,
                new Rectangle(x0 - askVisOffset, yTop, full.Width + 8, hLine), ink,
                TextFormatFlags_VERTICAL(rtl));
            // in a field that holds text the caret is ALWAYS alive (like any
            // search bar); the click rule only gates the empty-text blink
            if (DateTime.Now.Millisecond < 500)
            {
                int cxLine = x0 - askVisOffset + (rtl ? full.Width : caretPx);
                cxLine = Math.Clamp(cxLine, x0, x1 - 2);
                using var caret = new SolidBrush(Color.FromArgb(220, 104, 182, 211));
                g.FillRectangle(caret, cxLine, yTop + (hLine - 18) / 2, 2, 18);
            }
            g.Restore(st);
        }
        // ONE geometry function for both paint and hit-testing: the buttons
        // can no longer drift out of sync between frames.
        void ToolRects(int w, int h, out Rectangle once, out Rectangle always, out Rectangle deny)
        {
            int pad = (int)Math.Round(18 * Sc);
            int bw = w - pad * 2;
            // the chat thread publishes where its content ended; the buttons
            // rise from exactly there (a legacy non-thread call keeps 86*Sc)
            int by = askToolBase > 0 ? askToolBase : (int)(86 * Sc);
            once = new Rectangle(pad, by, bw, (int)(34 * Sc));
            int y2 = once.Bottom + (int)(8 * Sc);
            int half = (bw - (int)(10 * Sc)) / 2;
            always = new Rectangle(pad, y2, half, (int)(31 * Sc));
            deny = new Rectangle(pad + half + (int)(10 * Sc), y2, half, (int)(31 * Sc));
        }
        int ToolHit(Point pt)
        {
            if (pendingTool == null) return -1;
            ToolRects(ClientSize.Width, ClientSize.Height,
                out var r0, out var r1, out var r2);
            return r0.Contains(pt) ? 0 : r1.Contains(pt) ? 1 : r2.Contains(pt) ? 2 : -1;
        }
        Rectangle RiseRect(Rectangle r, float a)
        {
            int dy = (int)Math.Round((1f - Math.Clamp(a, 0f, 1f)) * 9 * Sc);
            return new Rectangle(r.X, r.Y + dy, r.Width, r.Height);
        }
        // One rounded button, three states, alpha for the stagger-in.
        void DrawToolBtn(Graphics g, Rectangle r, string txt, float a,
            bool primary, bool hot, bool press)
        {
            if (a <= 0.02f) return;
            float av = Math.Clamp(a, 0f, 1f);
            Color fill; Color ink;
            if (primary)
            {   // the cyan of the mascot eyes: one accent, only on the YES
                Color baseF = press ? Color.FromArgb(160, 236, 252)
                          : hot ? Color.FromArgb(129, 234, 251)
                          : Color.FromArgb(103, 232, 249);
                fill = Color.FromArgb((int)(255 * av), baseF);
                ink = Color.FromArgb((int)(255 * av), 8, 18, 24);
            }
            else if (txt == "Deny")
            {
                Color baseF = press ? Color.FromArgb(58, 42, 52)
                          : hot ? Color.FromArgb(44, 32, 42)
                          : Color.FromArgb(30, 24, 32);
                fill = Color.FromArgb((int)(232 * av), baseF);
                ink = Color.FromArgb((int)(255 * av),
                    hot || press ? 252 : 248, hot || press ? 165 : 113,
                    hot || press ? 165 : 113);
            }
            else
            {   // reference slate #1F2937 pill
                Color baseF = press ? Color.FromArgb(66, 80, 102)
                          : hot ? Color.FromArgb(48, 60, 80)
                          : Color.FromArgb(31, 41, 55);
                fill = Color.FromArgb((int)(240 * av), baseF);
                ink = Color.FromArgb((int)(255 * av), 243, 244, 246);
            }
            int rad = Math.Min(r.Height, r.Width) / 2;   // full pill, per the reference
            using (var path = new System.Drawing.Drawing2D.GraphicsPath())
            {
                path.AddArc(r.X, r.Y, rad, rad, 180, 90);
                path.AddArc(r.Right - rad, r.Y, rad, rad, 270, 90);
                path.AddArc(r.Right - rad, r.Bottom - rad, rad, rad, 0, 90);
                path.AddArc(r.X, r.Bottom - rad, rad, rad, 90, 90);
                path.CloseFigure();
                using var b = new SolidBrush(fill);
                g.FillPath(b, path);
            }
            var tr = new Rectangle(r.X, r.Y - (int)(press ? 1 * Sc : 0), r.Width, r.Height);
            TextRenderer.DrawText(g, txt, CachedFont("Segoe UI", primary ? 11.2F : 10.2F,
                primary ? FontStyle.Bold : FontStyle.Regular), tr, ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | (ContainsRtl(txt) ? TextFormatFlags.RightToLeft : 0));
        }

        // The ask card's FIRST-STATE bar (user reference photo): two glossy
        // wide-open eyes lead the row. Filled white discs on a breath of cyan
        // light — the mascot awake and listening, not the closed-arc eyes the
        // answer card wears. THE LEADING SYMBOL LIVES HERE ONLY: to swap the
        // eyes for a different mark later, rewrite this one helper — the bar,
        // the text indent and the call sites never need touching.

        // The bar's right-end round buttons (reference): CLEAR backgrounds —
        // no plate, no pill fill — just the mark owning a round tap zone.
        // kind "trans": the 文A lockup → opens the translate panel.
        // kind "search": the magnifier → submits the ask, exactly as Enter.
        void DrawAskRoundButton(Graphics g, Rectangle r, string kind, Color ink,
            Color? plate = null)
        {
            // the reference's SELECTED state: the translate chip sits on a
            // solid iOS-blue plate (10,132,255) with white ink while the
            // panel is open; unselected it stays a clear glyph on glass
            if (plate is { } pc)
            {
                using var pb = new SolidBrush(pc);
                var pr = new Rectangle(r.X - (int)Math.Round(2 * Sc), r.Y,
                    r.Width + (int)Math.Round(4 * Sc), r.Height);
                g.FillPath(pb, RoundedRectangle(pr, pr.Height / 2));
            }
            if (kind == "stop")
            {
                // while an answer streams the send circle IS the stop sign
                int q = (int)Math.Round(r.Width * 0.40);
                using var sb = new SolidBrush(ink);
                using var qp = RoundedRectangle(
                    new Rectangle(r.X + (r.Width - q) / 2, r.Y + (r.Height - q) / 2, q, q),
                    (int)(3 * Sc));
                g.FillPath(sb, qp);
                return;
            }
            if (kind == "search")
            {
                int inset = (int)Math.Round(r.Width * 0.14);
                DrawMiniLens(g, ink, new Rectangle(r.X + inset, r.Y + inset,
                    r.Width - inset * 2, r.Height - inset * 2));
                return;
            }
            TextRenderer.DrawText(g, "文A",
                CachedFont("Segoe UI", Math.Max(9F, r.Height * 0.40F), FontStyle.Regular), r, ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }

        void ResolveToolChoice(int choice, string via)
        {
            var t = pendingTool;
            if (t?.Tcs == null) return;
            pendingTool = null; toolPressed = -1; toolHover = -1;
            toolChosenMsg = choice == 0 ? "\u2715  Denied"
                : choice == 2 ? "\u2713  Always allowed"
                : "\u2713  Opening " + (t.App.Length > 0 ? t.App : "app") + " \u2026";
            toolChosenUntil = DateTime.Now.AddMilliseconds(choice == 0 ? 900 : 1300);
            t.Tcs.TrySetResult(choice);
            WatchdogLog("TOOL resolved choice=" + choice + " via " + via);
        }

        private string callerName = "";
        // WHO is ringing (WhatsApp / Teams / "Call detected") vs WHO is
        // calling — the old card hardcoded "FaceTime" for every single one.
        private string callApp = "";
        private DateTime callShownAt = DateTime.MinValue;
        // The call surface is TWO-STAGE now (matching the reference): a true-pill
        // banner for identify/decline/answer, and ONLY the green answer expands
        // into the big card carrying the live transcription.
        bool callExpanded;
        private readonly Size callBannerSize = new Size(360, 64);
        // in-card reply on notification banners (photo 2 + a reply the OS never gives you)
        bool replyEdit;
        string replyText = "";
        string replyFlash = ""; DateTime replyFlashUntil = DateTime.MinValue;
        private Bitmap? callerAvatar;
        private Action? onCallAccept;
        private Action? onCallDecline;

        private string replySender = "";
        private string replyPreview = "";
        private Bitmap? replyAvatar;
        private Action<string>? onReplySend;
        private TextBox replyBox = new TextBox();

        // Shows a FaceTime-style incoming call card. Safe to call from a
        // background thread. Persists until accepted, declined, or replaced.
        public void ShowIncomingCall(string name, Bitmap? avatar, Action onAccept, Action onDecline,
            string provider = "", bool startExpanded = false)
        {
            void Apply()
            {
                callerName = name;
                callApp = provider ?? "";
                callShownAt = DateTime.Now;
                callExpanded = startExpanded;
                var prevAvatar = callerAvatar;
                callerAvatar = avatar;
                if (!ReferenceEquals(prevAvatar, avatar)) prevAvatar?.Dispose();
                onCallAccept = onAccept;
                onCallDecline = onDecline;
                overlay = OverlayKind.Call;
                CueSounds.Play("call");        // 13: the ring sounds like a ring
                BeginCallTape();          // the tape owns the lower band of this card
                clicked = true;
                collapseAt = null;
                replyBox.Visible = false;
                RefreshVisual();
            }
            if (InvokeRequired) Invoke(new Action(Apply));
            else Apply();
        }

        // Shows an inline message-reply card with a real editable text field,
        // mirroring the Messages Live Activity from the reference video.
        public void ShowMessageReply(string sender, Bitmap? avatar, string preview, Action<string> onSend)
        {
            void Apply()
            {
                replySender = sender;
                var prevReplyAvatar = replyAvatar;
                replyAvatar = avatar;
                if (!ReferenceEquals(prevReplyAvatar, avatar)) prevReplyAvatar?.Dispose();
                replyPreview = preview;
                onReplySend = onSend;
                overlay = OverlayKind.Reply;
                clicked = true;
                collapseAt = null;
                replyBox.Text = "";
                replyBox.Visible = true;
                RefreshVisual();
                BeginInvoke(new Action(() => replyBox.Focus()));
            }
            if (InvokeRequired) Invoke(new Action(Apply));
            else Apply();
        }

        private void DismissOverlay()
        {
            bool wasCall = overlay == OverlayKind.Call;
            if (wasCall) callExpanded = false;

            bool wasAsk = overlay == OverlayKind.Ask;
            replyEdit = false;
            overlay = OverlayKind.None;
            if (wasCall) EndCallTape();   // last words in, transcript file saved
            replyBox.Visible = false;
            if (wasAsk)
            {
                pendingTool?.Tcs?.TrySetResult(0);
                pendingTool = null;
                // leaving the ask surface retires the whole exchange
                assistantActive = assistantBusy = false;
                assistantQuestion = assistantAnswer = assistantError = "";
                assistantSeq++;
                ResetTranslate();
                AskResetConversation();
            }
            clicked = false;
            RefreshVisual();
        }

        public Form1(AppSettings? settings = null)
        {
            appSettings = settings ?? AppSettings.Load();
            artState = new Spring(0.18f, 1.00f, 1f, 0f, 1f);   // press reaction: no flick, no bounce (real seconds since the clock fix)
            morphW = new Spring(0.27f, 1.00f, restingSize.Width, 40f, 1600f);
            morphH = new Spring(0.27f, 1.00f, restingSize.Height, 20f, 1600f);
            ApplyMotionSettings();
            spotifyQueue.Configure(appSettings);
            InitializeComponent();

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            // Only used by the OnPaint fallback path if EnableLayeredStyle
            // fails for some reason — the layered path itself renders to a
            // transparent ARGB bitmap and ignores BackColor entirely.
            BackColor = Color.Black;

            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            UpdateStyles();

            RefreshBattery(); // sets hasBattery before the first layout pass

            Size = GetTotalSize(restingSize);
            targetSize = restingSize;
            sizeAnimationStart = restingSize;
            SetAccessibilityPresence();     // ISSUE #13

            WireDownloads();
            BrowserDownloads.Start();
            StartCallWatcher();
            WireSimulator();

            StartPosition = FormStartPosition.Manual;
            anchorScreen = Screen.FromPoint(Cursor.Position);
            RepositionWindow();

            // Handle must exist before GetWindowLong/SetWindowLong can touch
            // the window's extended style, so force creation here rather
            // than waiting for it to happen implicitly on first Show().
            if (!IsHandleCreated) _ = Handle;
            EnableLayeredStyle();
            RenderLayered(); // first frame, replaces the old Region-based clip

            // ISSUE #2: claim Ctrl+Alt+Space (0x20 = VK_SPACE; MOD_ALT|MOD_CTRL)
            try
            {
                HotkeyAvailable = RegisterHotKey(Handle, HotkeySummonId, 0x0001 | 0x0002, 0x20);
                if (!HotkeyAvailable)
                    WatchdogLog("HOTKEY unavailable — Ctrl+Alt+Space is owned by another window");
            }
            catch (Exception hex) { HotkeyAvailable = false; CrashNote("RegisterHotKey", hex); }

            // Initialize controls...
            // (your existing control setup code here)
            // ...

            SetupReplyBox();

            MouseClick += Form1_MouseClick;
            MouseMove += Form1_MouseMove;
            MouseDown += Form1_MouseDown;
            MouseUp += Form1_MouseUp;
            KeyDown += Form1_KeyDown;
            KeyPress += Form1_KeyPressAsk;

            SetupTrayIcon();
            SetupMuteListener();
            SetupLoopbackCapture();
            RefreshAudioOutputName();

            mediaWatcher.MediaChanged += OnMediaInfoChanged;
            mediaWatcher.TimelineChanged += OnTimelineChanged;
            // Session roster changes (second player starts/stops) repaint the
            // badges and flip the shuffle-slot meaning on the fly.
            mediaWatcher.SessionsChanged += () =>
            {
                if (!IsDisposed && IsHandleCreated)
                    BeginInvoke(new Action(RefreshVisual));
            };

            batteryTimer.Interval = 5000;
            batteryTimer.Tick += (s, e) =>
            {
                uiAliveAt = DateTime.Now;            // heartbeat FIRST, then errands
                if (diagHud) WatchdogLog("diag5s: " + PlannerProbe);
                RefreshBattery(); CheckNetworkTransition(); todayFeed?.Tick(); CheckDayReminders();
            };
            // Stall sentinel: "stopped responding" IS a stalled message pump, and
            // the only honest evidence is whether the UI thread keeps beating. This
            // thread never touches the pump - it reads a timestamp the pump writes -
            // so it still reports while the UI is wedged.
            uiWatchdog = new System.Threading.Thread(() =>
            {
                bool stalledNow = false;
                while (true)
                {
                    System.Threading.Thread.Sleep(3000);
                    var beat = uiAliveAt;
                    if (beat == DateTime.MinValue) continue;
                    double silent = (DateTime.Now - beat).TotalSeconds;
                    if (silent > 18 && !stalledNow)
                    {
                        stalledNow = true;
                        WatchdogLog($"UI STALL - pump silent {silent:F0}s | last calendar report: "
                            + PlannerProbe + $" | mode={stallMode} flags={stallFlags}" +
                            $" win={Width}x{Height} todayPaint="
                            + System.Threading.Volatile.Read(ref stallTodayPaintMs).ToString("0.0") + "ms");
                    }
                    else if (silent < 8 && stalledNow)
                    {
                        stalledNow = false;
                        WatchdogLog("UI RESUMED after stall");
                    }
                }
            }) { IsBackground = true, Name = "ui-watchdog" };
            batteryTimer.Start();
            uiWatchdog?.Start();

            notificationWatcher.NotificationReceived += NotificationReceived;
            notificationWatcher.AccessResolved += OnNotificationAccessResolved;

            // Catches every master-volume / mute change, whatever produced it
            // (mixer slider, hotkeys, hardware dials) — see fields above.
            volumePollTimer.Interval = 250;
            volumePollTimer.Tick += VolumePollTick;
            volumePollTimer.Start();

            audioPollTimer.Interval = 2000;
            audioPollTimer.Tick += AudioDefaultPollTick;
            audioPollTimer.Start();

            // iPhone-boot-style "Hello" when the island first starts (i.e. at
            // Windows launch via the startup entry): expand, greet, collapse.
            if (appSettings.WelcomeGreeting)
            {
                welcomeStartAt = DateTime.Now;
                welcomeUntil = welcomeStartAt.AddMilliseconds(WelcomeTotalMs);
            }

            ApplySettings();

            // ISSUE #4: first launch must not vanish at 5 idle seconds —
            // the island stays fully visible for a ten-minute first session
            // and a one-line welcome tour says how to wake it and where
            // Settings lives (re-openable from the tray menu forever after).
            if (!appSettings.FirstRunDone)
            {
                appSettings.FirstRunDone = true;
                appSettings.Save();
                firstRunGraceUntil = DateTime.Now.AddMinutes(10);
                BeginInvoke(new Action(() =>
                {
                    try { ShowWelcomeTour(); } catch { }
                }));
            }

            // Today-page live data: agenda every 5 minutes, weather every 15
            // (both throttled inside the feed; the battery tick just knocks).
            // One immediate pass so the panel is never blank merely because a
            // timer had not fired yet. SetWeather/SetAgenda marshal back to
            // this thread themselves.
            todayFeed = new TodayDataFeed(
                () => (appSettings.WeatherCity, appSettings.AllowAutoLocation),
                wx => SetWeather(wx),
                (status, items) =>
                {
                    agendaNote = status switch
                    {
                        AgendaStatus.NoAccess => "Calendar blocked: run the packaged build",
                        AgendaStatus.NoCalendars => "No calendar account connected",
                        AgendaStatus.Failed => "Calendar unavailable",
                        _ => "",
                    };
                    SetAgenda(items.Select((it, i) =>
                        (it.Title, it.TimeRange, AgendaPalette[i % AgendaPalette.Length])));
                    // The feed may now complete on a pool thread (it is started
                    // with Task.Run so WinRT activations can never stall the
                    // pump) — ask the pump for the repaint instead of painting
                    // from the wrong apartment.
                    try { BeginInvoke(new Action(RefreshVisual)); } catch { }
                });
            // °F is wired through the feed today; the settings toggle is a later item.
            todayFeed.Fahrenheit = false;
            todayFeed.Tick();

            // Gemini phase 1: pick up the DPAPI-stored key + saved model.
            gemini.SetKey(GeminiAuth.Load());
            if (!string.IsNullOrWhiteSpace(appSettings.GeminiModel))
                gemini.Model = appSettings.GeminiModel.Trim();

            // Queue polling only runs while the "Playing Next" extension is
            // open (see ToggleQueuePanel), so it's created here but not
            // started.
            queuePollTimer.Interval = 4000;
            queuePollTimer.Tick += (s, e) => _ = RefreshSpotifyQueueAsync();

            // A login finishing in the background would otherwise stay invisible
            // until the next tick, which reads as the button not working.
            spotifyQueue.StatusChanged += OnSpotifyQueueStatusChanged;

            animationTimer.Interval = 16; // fallback lane
            animationTimer.Tick += AnimationTick;
            try
            {
                pumpCb = (_, __, ___, ____, _____) =>
                {
                    if (Interlocked.Exchange(ref pumpPending, 1) == 0)
                    {
                        try
                        {
                            BeginInvoke(new Action(() =>
                            {
                                Interlocked.Exchange(ref pumpPending, 0);
                                AnimationTick(this, EventArgs.Empty);
                            }));
                        }
                        catch { Interlocked.Exchange(ref pumpPending, 0); }
                    }
                };
                pumpId = timeSetEvent(8u, 1u, pumpCb, UIntPtr.Zero, 1u /* PERIODIC */);
            }
            catch { pumpId = 0; }
            if (pumpId == 0) animationTimer.Start();   // no winmm? old honest lane

            // Start hover detection timer
            hoverTimer = new System.Windows.Forms.Timer { Interval = 50 };
            hoverTimer.Tick += (s, e) => UpdateHoverState();
            hoverTimer.Start();

            FormClosing += Form1_FormClosing;

            // Initialize islandRectangle with some default or calculated value
            islandRectangle = new Rectangle(0, 0, Width, Height);
        }

        // --- Your existing methods ---

        // Real WinForms TextBox overlaid on the drawn reply card — owner-drawn
        // pills can't host a native caret/IME themselves, so this is the one
        // bit of actual UI floating on top of the painted content, positioned
        // in DrawReplyOverlay each frame while visible.
        private void SetupReplyBox()
        {
            replyBox.BorderStyle = BorderStyle.None;
            replyBox.BackColor = Theme.Surface;
            replyBox.ForeColor = Color.White;
            replyBox.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            replyBox.Visible = false;
            replyBox.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    SendReply();
                }
                else if (e.KeyCode == Keys.Escape)
                {
                    e.SuppressKeyPress = true;
                    DismissOverlay();
                }
            };
            Controls.Add(replyBox);
            replyBox.BringToFront();
        }

        private void SendReply()
        {
            string text = replyBox.Text;
            var callback = onReplySend;
            DismissOverlay();
            if (!string.IsNullOrWhiteSpace(text))
                callback?.Invoke(text);
        }

        // The form itself is the input: the ask card renders its own text and
        // caret (see DrawAskOverlay), because a layered window physically
        // cannot composite a child TextBox on top of its bitmap.
        public void ShowAsk()
        {
            void Apply()
            {
                overlay = OverlayKind.Ask;
                clicked = false;
                collapseAt = null;
                welcomeUntil = DateTime.MinValue; // an ask beats the greeting
                replyBox.Visible = false;
                askText = "";
                ResetTranslate();
                AskResetConversation();
                Focus(); // keystrokes must land on the form itself
                RefreshVisual();
            }
            if (InvokeRequired) BeginInvoke(new Action(Apply));
            else Apply();
        }

        // The form's own keystroke feed while the ask card is open: printable
        // characters append, backspace deletes, Enter submits. (Esc already
        // routes through Form1_KeyDown -> DismissOverlay.)
        private void Form1_KeyPressAsk(object? sender, KeyPressEventArgs e)
        {
            // The ask overlay or the Search page's card — both eat keystrokes
            // the same way, and neither can host a real TextBox (a layered
            // window never composites child controls).
            bool askPage = activeMode == IslandMode.Search && clicked &&
                overlay == OverlayKind.None;
            bool toasting = ToastHud && notificationExpanded && replyEdit;
            bool planning = clicked && activeMode == IslandMode.Planner && plannerEditing;
            if (overlay != OverlayKind.Ask && !askPage && !toasting && !planning) return;

            if (e.KeyChar == (char)Keys.Enter)
            {
                e.Handled = true;
                if (planning) CommitDayNote();
                else if (toasting) TrySendToastReply();
                // translate panel owns Enter: it runs the translation, it
                // never falls through to the browser/Gemini-ask path below.
                else if (translateMode && !assistantBusy) RunTranslate();
                else SubmitAsk();
                return;
            }
            if (e.KeyChar == (char)Keys.Back)
            {
                e.Handled = true;
                if (planning) { if (plannerText.Length > 0) plannerText = plannerText[..^1]; }
                else if (toasting) { if (replyText.Length > 0) replyText = replyText[..^1]; }
                else AskBackspace();   // selection first, then the char before the caret
                RefreshVisual();
                return;
            }
            if (!char.IsControl(e.KeyChar))
            {
                e.Handled = true;
                if (planning) { if (plannerText.Length < 160) plannerText += e.KeyChar; }
                else if (toasting) { if (replyText.Length < 400) replyText += e.KeyChar; }
                // inserts AT THE CARET, consuming any selection; the panel's
                // reference counter tops out at 800 — AskTypeChar enforces it
                else AskTypeChar(e.KeyChar);
                RefreshVisual();
            }
        }

        // ── ASSISTANT (phase 1) ────────────────────────────────────────
        // One question in flight; the reply is applied through OnUi so the
        // pool thread never touches the pump. Clipboard mirrors the answer —
        // the assistant path needs no paste automation at all (the browser
        // SendKeys machinery stays untouched for the fallback route).
        void AskGemini(string q)
        {
            if (assistantBusy && q == assistantQuestion) return;
            // the visible exchange parks into history before the new question
            // replaces it — the thread keeps them BOTH (older via the wheel)
            if (assistantQuestion.Length > 0 &&
                (assistantAnswer.Length > 0 || assistantError.Length > 0))
            {
                chatLog.Add(new ChatTurn
                { Q = assistantQuestion, A = assistantAnswer,
                  Err = assistantError, At = assistantAskedAt });
                if (chatLog.Count > 24) chatLog.RemoveRange(0, chatLog.Count - 24);
            }
            chatScrollPx = 0f;      // always ride the newest message
            long me = ++assistantSeq;
            assistantActive = true; assistantBusy = true;
            assistantQuestion = q; assistantAnswer = ""; assistantError = "";
            assistantNote = "";
            assistantAskedAt = DateTime.Now;
            RefreshVisual();
            var gx = gemini;
            string ctx = AskContext();   // gathered on the UI thread, read-only
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                string res; bool ok;
                bool adoptTried = false;
                for (int tries = 0; ; tries++)
                {
                    try
                    {
                        long seqLocal = me;
                        res = await gx.AskStreamedAsync(q, ctx, RunToolAsync, piece =>
                        {
                            // tokens land on the pool thread; marshal + throttle
                            if (Interlocked.Read(ref assistantSeq) != seqLocal) return;
                            OnUi(() =>
                            {
                                if (Interlocked.Read(ref assistantSeq) != seqLocal) return;
                                if (assistantNote.Length > 0) assistantNote = "";
                                assistantAnswer += piece;
                                long nowT = Environment.TickCount64;
                                if (nowT - volatileLastTokTick >= 45)
                                {
                                    volatileLastTokTick = nowT;
                                    RefreshVisual();
                                }
                            });
                        },
                        note => OnUi(() =>
                        {
                            if (Interlocked.Read(ref assistantSeq) != seqLocal) return;
                            assistantNote = note; RefreshVisual();
                        }));
                        ok = res.Length > 0;
                        if (!ok) res = "the model came back empty";
                        break;
                    }
                    catch (Exception ex)
                    {
                        string m = ex.Message ?? "request failed";
                        // stale/refused model id? heal it once from the key's
                        // own model list and run the SAME question again
                        if (!adoptTried &&
                            m.Contains("invalid argument", StringComparison.OrdinalIgnoreCase))
                        {
                            adoptTried = true;
                            if (await AdoptLeanModelAsync(gx)) continue;
                            res = "that model id was refused and no callable one was " +
                                  "found for this key — check the API key in Settings.";
                            ok = false;
                            break;
                        }
                        bool busy =
                            m.Contains("high demand", StringComparison.OrdinalIgnoreCase) ||
                            m.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase) ||
                            m.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
                            m.Contains("429", StringComparison.Ordinal) ||
                            m.Contains("503", StringComparison.Ordinal);
                        if (busy && tries < 3)
                        {   // slide to the next working lane; patience only
                            // after the ladder is exhausted
                            if (await gx.AdvanceLaneAsync())
                            {
                                string nmL = gx.Model;
                                OnUi(() => { if (me == assistantSeq)
                                { assistantNote = "crowded — moving to " + nmL; RefreshVisual(); } });
                            }
                            else if (tries < 1) await System.Threading.Tasks.Task.Delay(2600);
                            else { res = "AURE's model lanes are all crowded right now — try once more."; ok = false; break; }
                            continue;
                        }
                        res = busy
                            ? "AURE's model lane is crowded right now — try once more; " +
                              "Settings can switch the model id."
                            : m.Contains("invalid argument", StringComparison.OrdinalIgnoreCase)
                                ? "that model id was refused — open Settings and press " +
                                  "“Check key + model”: it lists the ids your key can see."
                                : (m.Length > 190 ? m[..190] + "…" : m);
                        ok = false;
                        break;
                    }
                }
                OnUi(() =>
                {
                    // a congestion slide is temporary: the session lane snaps
                    // back to the saved model (self-heal ADOPTION already wrote
                    // its answer into appSettings, so that one sticks)
                    if (!string.IsNullOrWhiteSpace(appSettings.GeminiModel) &&
                        !string.Equals(gx.Model, appSettings.GeminiModel, StringComparison.OrdinalIgnoreCase))
                        gx.Model = appSettings.GeminiModel.Trim().ToLowerInvariant();
                    if (me != assistantSeq) return;
                    assistantBusy = false; assistantNote = "";
                    if (ok)
                    {
                        assistantAnswer = res;   // authoritative full text (stream tail may repeat it)
                        // NO automatic Clipboard call here — that was a
                        // synchronous COM round-trip on the UI thread with
                        // EVERY answer, and one wedged clipboard chain = one
                        // frozen island. The copy button under the answer
                        // performs it only when actually tapped.
                    }
                    else assistantError = res;
                    RefreshVisual();
                });
            });
        }

        // What the island KNOWS right now, handed to Gemini with every
        // question: date/time, battery, the live cached weather (city,
        // condition, temp, a few hours ahead), and what's playing. Cheap,
        // honest ("weather now" answers correctly long before the
        // function-calling phase adds weather LOOKUPS).
        void ToolButtonRow(Graphics g, Rectangle r, string label, Color fill, Color ink)
        {
            using var b = new SolidBrush(fill);
            using var p = RoundedRectangle(r, (int)(7 * Sc));
            g.FillPath(b, p);
            DrawTextAt(g, label, 9F, FontStyle.Bold, ink, r, true);
        }

        string AskContext()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("- local date/time: ").Append(DateTime.Now.ToString("dddd d MMMM yyyy, HH:mm"));
            if (hasBattery)
                sb.Append("\n- battery: ").Append((int)Math.Round(batteryPercent * 100)).Append('%')
                  .Append(batteryCharging ? " (charging)" : " (on battery)");
            if (weatherTemp.Length > 0)
                sb.Append("\n- weather in ").Append(weatherCity).Append(": ")
                  .Append(weatherCondition).Append(", ").Append(weatherTemp);
            if (weatherHours.Count > 0)
            {
                sb.Append(" (ahead: ");
                int hc = Math.Min(4, weatherHours.Count);
                for (int hwi = 0; hwi < hc; hwi++)
                {
                    if (hwi > 0) sb.Append(", ");
                    sb.Append(weatherHours[hwi].Time).Append(' ').Append(weatherHours[hwi].Temp);
                }
                sb.Append(')');
            }
            if (!string.IsNullOrWhiteSpace(mediaText)
                && !mediaText.Equals("No media playing", StringComparison.OrdinalIgnoreCase))
                sb.Append("\n- playing on this PC: \"").Append(mediaText).Append('"');
            return sb.ToString();
        }

        void CancelAssistant()
        {
            assistantSeq++;
            pendingTool?.Tcs?.TrySetResult(0);
            pendingTool = null;
            assistantBusy = false;
            assistantAnswer = assistantError = assistantQuestion = "";
            assistantNote = ""; toolChosenMsg = "";
            RefreshVisual();
        }

        // The island's own visual grammar: whisper question, hairline, state.
        // ── PHASE-6 TOOL RUNNER ── names match EXACTLY the five declarations;
        // open_application always routes through the human-confirm card (pool
        // thread parks on the TCS — the pump never waits).
        async Task<string> RunToolAsync(string name, string argsJson)
        {
            try
            {
                switch (name)
                {
                    case "get_battery_status":
                        return TJ(new Dictionary<string, object>
                        {
                            ["has_battery"] = hasBattery,
                            ["percent"] = (int)Math.Round(batteryPercent * 100),
                            ["charging"] = batteryCharging,
                        });

                    case "get_system_info":
                    {
                        var ram = new MEMORYSTATUSEX();
                        ram.dwLength = (uint)System.Runtime.InteropServices.Marshal
                            .SizeOf<MEMORYSTATUSEX>();
                        ulong tot = 0, avail = 0;
                        try { if (GlobalMemoryStatusEx(ref ram)) { tot = ram.ullTotalPhys; avail = ram.ullAvailPhys; } }
                        catch { }
                        string cpu = "";
                        try
                        {
                            using var ck = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                            cpu = (ck?.GetValue("ProcessorNameString") as string ?? "").Trim();
                        }
                        catch { }
                        return TJ(new Dictionary<string, object>
                        {
                            ["os"] = Environment.OSVersion.VersionString,
                            ["machine"] = Environment.MachineName,
                            ["user"] = Environment.UserName,
                            ["cpu"] = cpu,
                            ["cores"] = Environment.ProcessorCount,
                            ["ram_total_gb"] = Math.Round(tot / 1073741824.0, 1),
                            ["ram_available_gb"] = Math.Round(avail / 1073741824.0, 1),
                            ["uptime_minutes"] = (int)(Environment.TickCount64 / 60000),
                        });
                    }

                    case "get_storage_space":
                    {
                        var drives = new List<Dictionary<string, object>>();
                        foreach (var d in System.IO.DriveInfo.GetDrives())
                        {
                            try
                            {
                                if (!d.IsReady || d.DriveType != System.IO.DriveType.Fixed) continue;
                                drives.Add(new Dictionary<string, object>
                                {
                                    ["name"] = d.Name,
                                    ["total_gb"] = Math.Round(d.TotalSize / 1073741824.0, 0),
                                    ["free_gb"] = Math.Round(d.TotalFreeSpace / 1073741824.0, 0),
                                });
                            }
                            catch { }
                        }
                        return TJ(new Dictionary<string, object> { ["drives"] = drives });
                    }

                    case "get_volume_info":
                    {
                        var vt = System.Threading.Tasks.Task.Run(() =>
                        {
                            try
                            {
                                using var en = new MMDeviceEnumerator();
                                using var dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                                var evol = dev.AudioEndpointVolume;   // the SAME NAudio
                                float vpct = evol == null ? -1 : evol.MasterVolumeLevelScalar * 100f;
                                bool vmute = evol != null && evol.Mute;   // surface this file
                                if (evol == null) return null;             // already uses at ~4900
                                return new Dictionary<string, object>
                                {
                                    ["device"] = dev.FriendlyName ?? "default output",
                                    ["volume"] = vpct < 0 ? -1 : (int)Math.Round(vpct),
                                    ["muted"] = vmute,
                                };
                            }
                            catch { return null; }
                        });
                        if (await System.Threading.Tasks.Task.WhenAny(vt,
                                System.Threading.Tasks.Task.Delay(1800)) == vt)
                        {
                            var vres = vt.Result;
                            if (vres != null) return TJ(vres);
                        }
                        return TJ(new Dictionary<string, object>
                            { ["error"] = "audio device query timed out" });
                    }

                    case "open_application":
                        return await OpenAppToolAsync(argsJson);

                    default:
                        return TJ(new Dictionary<string, object> { ["error"] = "unknown tool" });
                }
            }
            catch (Exception tex)
            {
                return TJ(new Dictionary<string, object>
                { ["error"] = "tool failed: " + (tex.Message ?? "").Replace("\n", " ") });
            }
        }

        static string TJ(Dictionary<string, object> d) =>
            System.Text.Json.JsonSerializer.Serialize(d);

        async Task<string> OpenAppToolAsync(string argsJson)
        {
            string slug;
            try
            {
                using var jd = System.Text.Json.JsonDocument.Parse(
                    string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);
                slug = (jd.RootElement.TryGetProperty("app", out var ap)
                    ? ap.GetString() : "") ?? "";
            }
            catch { return TJ(new Dictionary<string, object> { ["error"] = "bad args" }); }

            slug = slug.Trim().ToLowerInvariant().Replace(" ", "");
            bool okName = slug.Length is > 0 and <= 32 &&
                slug.All(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_');
            if (!okName)
                return TJ(new Dictionary<string, object> { ["error"] = "app name not allowed" });

            int choice;
            if (AppListContains(appSettings.TrustedApps, slug)) choice = 1;
            else
            {
                var tcs = new TaskCompletionSource<int>(
                    System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                pendingTool = new ToolAsk { App = slug, Tcs = tcs };
                pendingToolAt = DateTime.Now;
                toolHover = -1; toolPressed = -1;
                OnUi(() => RefreshVisual());
                choice = await tcs.Task;
                pendingTool = null;
                OnUi(() => RefreshVisual());
            }
            if (choice == 0)
                return TJ(new Dictionary<string, object>
                    { ["status"] = "denied", ["note"] = "user denied opening this app" });
            if (choice == 2)
            {
                appSettings.TrustedApps = AddToList(appSettings.TrustedApps, slug);
                try { appSettings.Save(); } catch { }
            }

            string? exe = ResolveApp(slug);
            WatchdogLog($"TOOL resolve '{slug}' -> {(exe ?? "NOT FOUND")}");
            if (exe == null)
                return TJ(new Dictionary<string, object>
                {
                    ["status"] = "failed",
                    ["error"] = "'" + slug + "' was not found (App Paths and PATH checked)"
                });
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = exe,
                    UseShellExecute = false,   // CreateProcess — no shell parsing, no args
                };
                System.Diagnostics.Process.Start(psi);
                WatchdogLog("TOOL opened " + slug + (choice == 2 ? " (always)" : ""));
                OnUi(() =>
                {
                    assistantNote = slug + " launched \u2014 writing the recap\u2026";
                    RefreshVisual();
                });
                return TJ(new Dictionary<string, object> { ["status"] = "opened", ["app"] = slug });
            }
            catch (Exception lex)
            {
                return TJ(new Dictionary<string, object>
                    { ["status"] = "failed", ["error"] = (lex.Message ?? "").Replace("\n", " ") });
            }
        }

        static bool AppListContains(string csv, string slug)
        {
            foreach (var part in (csv ?? "").Split(',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (string.Equals(part.Replace(" ", ""), slug, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
        static string AddToList(string csv, string slug)
        {
            csv = (csv ?? "").Trim();
            if (csv.Contains(slug, StringComparison.OrdinalIgnoreCase)) return csv;
            string merged = csv.Length == 0 ? slug : csv + ", " + slug;
            return merged.Length > 320 ? csv : merged;
        }

        // Approved resolution ONLY: App Paths (both hives) then literal PATH
        // probe for <slug>.exe; launched via CreateProcess, zero shell.
        static string? ResolveApp(string slug)
        {
            string exefile = slug.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? slug : slug + ".exe";
            foreach (var hive in new[] { Microsoft.Win32.Registry.LocalMachine,
                                          Microsoft.Win32.Registry.CurrentUser })
            {
                try
                {
                    using var k = hive.OpenSubKey(
                        @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exefile);
                    if (k?.GetValue(null) is string p && System.IO.File.Exists(p)) return p;
                }
                catch { }
            }
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try
                {
                    string d = dir.Trim();
                    if (d.Length == 0) continue;
                    string cand = System.IO.Path.Combine(d, exefile);
                    if (System.IO.File.Exists(cand)) return cand;
                }
                catch { }
            }
            return null;
        }

        [System.Runtime.InteropServices.StructLayout(
            System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile,
                         ullAvailPageFile, ullTotalVirtual, ullAvailVirtual;
        }
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(
            System.Runtime.InteropServices.UnmanagedType.Bool)]
        static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        // Chat thread of the ask card — REBUILT bottom-anchored (user fix):
        // the newest message always ends flush with the thread's bottom edge
        // and blocks are laid UPWARD from it, clipped to the thread window —
        // so an overlong previous answer can never be painted over the bar
        // line. Sending a new question pushes the old exchange out of view
        // the way a real chat does, and the WHEEL scrolls back over history.
        // The composer (bar row) stays visible and usable WHILE the thread
        // is on screen: typing the next command no longer collapses the chat.
        void DrawAssistantCard(Graphics g, int w, int y0, int hTotal)
        {
            float s = Sc;
            int pad = (int)Math.Round(24 * s);
            bool toolBlock = pendingTool != null ||
                (toolChosenUntil > DateTime.Now && toolChosenMsg.Length > 0);
            askToolBase = 0;
            int visTop = y0 + (int)Math.Round(6 * s);
            int visBot = hTotal - (int)Math.Round(26 * s)
                       - (toolBlock ? (int)Math.Round(124 * s) : 0);
            if (visBot <= visTop) visBot = visTop + 40;
            int visH = visBot - visTop;

            var turns = ChatTurns();
            if (turns.Count == 0) return;

            int contentH = ThreadMetrics(w, true);      // fills blockHeights
            int maxScroll = Math.Max(0, contentH - visH);
            if (chatScrollPx < 0) chatScrollPx = 0;
            if (chatScrollPx > maxScroll) chatScrollPx = maxScroll;

            var qf = CachedFont("Segoe UI", 9.6F, FontStyle.Regular);
            var af = CachedFont("Segoe UI", 10.4F, FontStyle.Regular);
            int qMax = Math.Max(80, w - pad * 2 - (int)(56 * s));
            int aMax = Math.Max(90, w - pad * 2);

            int cursor = visBot + (int)chatScrollPx;    // newest sits at the bottom
            var st = g.Save();
            g.IntersectClip(new Rectangle(0, visTop, w, visH));
            for (int ti = turns.Count - 1; ti >= 0 && cursor - 8 > visTop; ti--)
            {
                var turn = turns[ti];
                (int qh, int ah, int ag) = blockHeights[ti];
                bool live = ti == turns.Count - 1;
                int top = cursor - (qh > 0 ? qh + (int)(12 * s) : 0)
                                - (ah > 0 ? ah + ag : 0);
                int yy = top;
                if (turn.q.Length > 0 && qh > 0)
                {
                    float ease = 1f;
                    if (live)
                    {
                        double t0 = (DateTime.Now - assistantAskedAt).TotalMilliseconds;
                        float k = (float)Math.Clamp(t0 / 240.0, 0.0, 1.0);
                        ease = 1f - (1f - k) * (1f - k);
                    }
                    // pill: width recomputed from its own text (the height is
                    // the cached one, so layout and measure never disagree)
                    Rectangle br;
                    Size qm = TextRenderer.MeasureText(g, turn.q, qf,
                        new Size(qMax, 4000),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
                    int bw = Math.Min(qMax, qm.Width) + (int)(28 * s);
                    br = new Rectangle(w - pad - bw,
                        (int)(yy + (live ? (1f - ease) * 10f * s : 0f)), bw, qh);
                    using (var bp = RoundedRectangle(br, qh / 2))
                    using (var bb = new SolidBrush(Color.FromArgb((int)(235 * ease), 38, 38, 42)))
                        g.FillPath(bb, bp);
                    TextRenderer.DrawText(g, turn.q, qf,
                        new Rectangle(br.X + (int)(14 * s), br.Y + (int)(8 * s),
                            bw - (int)(28 * s), qh - (int)(16 * s)),
                        Color.FromArgb((int)(240 * ease), 240, 241, 246),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPadding |
                        TextFormatFlags.Left |
                        (ContainsRtl(turn.q) ? TextFormatFlags.RightToLeft : 0));
                    yy += qh + (int)(12 * s);
                }
                string body = turn.e.Length > 0 ? turn.e : turn.a;
                if (body.Length > 0 && ah > 0)
                {
                    TextRenderer.DrawText(g, ChatTail(body), af,
                        new Rectangle(pad, yy, aMax, ah),
                        turn.e.Length > 0 ? Color.FromArgb(240, 130, 120) : Color.White,
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPadding |
                        TextFormatFlags.Top |
                        (ContainsRtl(body) ? TextFormatFlags.RightToLeft : 0));
                }
                cursor = top;
            }
            g.Restore(st);

            // ── PERMISSION STATE (phase 6) ── pinned under the thread, so a
            // tool request is answerable no matter where the scroll sits
            if (pendingTool is { } ta)
            {
                double tt = (DateTime.Now - pendingToolAt).TotalMilliseconds;
                float ha = (float)Math.Clamp(tt / 150.0, 0.0, 1.0);
                int ty = visBot + (int)Math.Round(2 * s);
                DrawTextAt(g, "Assistant wants to open", 8.6F, FontStyle.Regular,
                    Theme.Faint,
                    new Rectangle(pad, ty, w - pad * 2, (int)(14 * s)), false);
                var nameRect = new Rectangle(pad, ty + (int)(16 * s),
                    w - pad * 2, (int)(26 * s));
                TextRenderer.DrawText(g, ta.App, CachedFont("Segoe UI", 15F, FontStyle.Bold),
                    nameRect, Color.FromArgb((int)(255 * ha), 255, 255, 255),
                    TextFormatFlags.Left | TextFormatFlags.NoPadding |
                    (ContainsRtl(ta.App) ? TextFormatFlags.RightToLeft : 0));
                askToolBase = ty + (int)(44 * s);
                ToolRects(w, hTotal, out var rOnce, out var rAlways, out var rDeny);
                toolOnceRect = rOnce; toolAlwaysRect = rAlways; toolDenyRect = rDeny;
                float aO = (float)Math.Clamp((tt - 60) / 140.0, 0.0, 1.0);
                float aA = (float)Math.Clamp((tt - 130) / 140.0, 0.0, 1.0);
                float aD = (float)Math.Clamp((tt - 190) / 140.0, 0.0, 1.0);
                DrawToolBtn(g, RiseRect(rOnce, aO), "Open once", aO,
                    true, toolHover == 0, toolPressed == 0);
                DrawToolBtn(g, RiseRect(rAlways, aA), "Always allow", aA,
                    false, toolHover == 1, toolPressed == 1);
                DrawToolBtn(g, RiseRect(rDeny, aD), "Deny", aD,
                    false, toolHover == 2, toolPressed == 2);
                return;
            }
            if (toolChosenUntil > DateTime.Now && toolChosenMsg.Length > 0)
            {
                askToolBase = visBot + (int)Math.Round(2 * s);
                ToolRects(w, hTotal, out var fO, out _, out _);
                float fa = (float)Math.Clamp(
                    (toolChosenUntil - DateTime.Now).TotalMilliseconds / 500.0, 0.25, 1.0);
                DrawToolBtn(g, fO, toolChosenMsg, fa, true, true, false);
                askToolBase = 0;
            }
        }

        static string ChatTail(string t) =>
            t.Length > 520 ? "\u2026" + t[^520..] : t;

        // One snapshot — the painter and every height/scroll measure consume
        // the SAME list, so content can never disagree with geometry.
        readonly List<(string q, string a, string e)> chatBuf = new();
        List<(string q, string a, string e)> ChatTurns()
        {
            chatBuf.Clear();
            foreach (ChatTurn t in chatLog) chatBuf.Add((t.Q, t.A, t.Err));
            if (assistantQuestion.Length > 0 || assistantAnswer.Length > 0
                || assistantError.Length > 0 || assistantBusy)
                chatBuf.Add((assistantQuestion, assistantAnswer, assistantError));
            return chatBuf;
        }

        // Per-turn pill/answer pixel heights, measured with the painter's own
        // fonts; fill=true also caches them for the bottom-anchored walk.
        readonly List<(int qh, int ah, int ag)> blockHeights = new();
        int ThreadMetrics(int w, bool fill)
        {
            float s = Sc;
            int pad = (int)Math.Round(24 * s);
            var qf = CachedFont("Segoe UI", 9.6F, FontStyle.Regular);
            var af = CachedFont("Segoe UI", 10.4F, FontStyle.Regular);
            int qMax = Math.Max(80, w - pad * 2 - (int)(56 * s));
            int aMax = Math.Max(90, w - pad * 2);
            double total = 6 * s;
            if (fill) blockHeights.Clear();
            foreach (var (q, a, e) in ChatTurns())
            {
                int qh = 0, ah = 0;
                if (q.Length > 0)
                {
                    Size qm = TextRenderer.MeasureText(q, qf, new Size(qMax, 4000),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
                    qh = qm.Height + (int)(16 * s);
                }
                string body = e.Length > 0 ? e : a;
                if (body.Length > 0)
                {
                    Size am = TextRenderer.MeasureText(ChatTail(body), af,
                        new Size(aMax, 4000),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
                    ah = am.Height;
                }
                if (fill) blockHeights.Add((qh, ah, (int)(14 * s)));
                total += qh + (qh > 0 ? (int)(12 * s) : 0)
                       + ah + (ah > 0 ? (int)(14 * s) : 0);
            }
            return (int)Math.Round(total);
        }
        int ChatThreadContentHeight(int w) => ThreadMetrics(w, false);

        int ChatVisibleHeight()
        {
            float s = Sc;
            int y0b = Math.Min(Height, askSize.Height);
            bool toolBlock = pendingTool != null ||
                (toolChosenUntil > DateTime.Now && toolChosenMsg.Length > 0);
            return Math.Max(40, Height - y0b - (int)Math.Round(32 * s)
                - (toolBlock ? (int)Math.Round(124 * s) : 0));
        }
        int ChatMaxScroll(int w) =>
            Math.Max(0, ChatThreadContentHeight(w) - ChatVisibleHeight());

        // Sizing (user rule): the card's height answers for the LIVE exchange
        // only — history never inflates it. A small peek stays when there IS
        // a previous exchange (the tail of the older answer, so the chat
        // reads as continuous), and everything above that is wheel-reach.
        private Size AssistantChatSize()
        {
            // nothing left to show (question answered-and-retired, or a dead
            // session restored) → the card is simply the plain bar again.
            // This was the "stays taller after the chat" bug: a minimum clamp
            // kept ~96 px alive even for an empty thread.
            if (ChatTurns().Count == 0) return askSize;
            int w = Math.Max(askSize.Width, (int)Math.Round(410 * Sc));
            int visible = LiveExchangeHeight(w)
                        + (chatLog.Count > 0 ? (int)Math.Round(44 * Sc) : 0)
                        + (pendingTool != null ? (int)Math.Round(124 * Sc) : 0);
            visible = Math.Min(visible, (int)ChatThreadContentHeight(w));
            if (visible <= (int)(8 * Sc)) return askSize;
            int h = Math.Clamp(askSize.Height + visible + (int)Math.Round(28 * Sc),
                askSize.Height, (int)Math.Round(486 * Sc));
            return new Size(w, h);
        }

        // The live (uncommitted) exchange measured with the painter's fonts.
        int LiveExchangeHeight(int w)
        {
            float s = Sc;
            int pad = (int)Math.Round(24 * s);
            var qf = CachedFont("Segoe UI", 9.6F, FontStyle.Regular);
            var af = CachedFont("Segoe UI", 10.4F, FontStyle.Regular);
            int qMax = Math.Max(80, w - pad * 2 - (int)(56 * s));
            int aMax = Math.Max(90, w - pad * 2);
            double hg = 6 * s;
            if (assistantQuestion.Length > 0)
            {
                Size qm = TextRenderer.MeasureText(assistantQuestion, qf,
                    new Size(qMax, 4000),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
                hg += qm.Height + (int)(16 * s) + (int)(12 * s);
            }
            string body = assistantError.Length > 0 ? assistantError : assistantAnswer;
            if (body.Length > 0)
            {
                Size am = TextRenderer.MeasureText(ChatTail(body), af,
                    new Size(aMax, 4000),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
                hg += am.Height + (int)(14 * s);
            }
            return (int)Math.Round(hg);
        }

        // The translate panel (reference frames, measured): header row —
        // "Translate" left on plain glass, the language selector on the
        // RIGHT EDGE, and when a language is picked the chip sits on a solid
        // iOS-blue plate (10,132,255) with white ink — the selected state.
        // Then the two SOURCE/target buttons spread wide (▾ opens the
        // language LIST, no tap-cycling), the two text wells side by side —
        // source left, translation right — the counter under the left well,
        // the keyboard hint footer. It opens with a GENIE stretch out of the
        // translate button and folds back into it on close (macOS feel,
        // rubber-scale + settle-overshoot around the chip origin, no mesh
        // warp: the island stays a layered GDI surface, no pixel path risk).
        void DrawTranslatePanel(Graphics g, int w, int h)
        {
            int pad = (int)Math.Round(16 * Sc);
            float s = Sc;
            Color ink = Color.FromArgb(238, 239, 244);
            Color faint = Color.FromArgb(118, 118, 126);

            // ── the genie: a REVEAL window, not a content warp ── the panel
            // is painted straight (text never stretches); what animates is
            // the visible region, unfolding from the chip's corner over the
            // card with an ease-out-back, and on close being sucked back
            // into that same corner. (An earlier scale/shear attempt moved
            // the glyphs themselves — that was the wrong feel.)
            GraphicsState genSave = g.Save();
            double at = (DateTime.Now - transAnimAt).TotalMilliseconds;
            double dur = transAnimOpen ? GenieMs : GenieMsClose;
            if (MotionOn && !SysMotionReduced && at < dur)
            {
                float k = (float)(at / dur);
                float e = transAnimOpen
                    ? EaseOutBack(Math.Clamp(k, 0f, 1f))
                    : 1f - k * k;                                   // in-quad away
                // the chip mouth (same corner trCloseRect will occupy)
                int mx0 = w - pad - (int)Math.Round(40 * s), mw = (int)Math.Round(40 * s);
                int mh = Math.Max((int)(24 * s), (int)(h * 0.14f));
                int y1 = Math.Max(mh, (int)Math.Round(mh + (h - mh) * e));
                int x0 = (int)Math.Round(mx0 * Math.Max(0f, (1f - e)));
                using var reveal = TopFlatRoundedRectangle(
                    new Rectangle(x0, 0, w - x0, y1), (int)Math.Round(18 * s));
                g.SetClip(reveal, CombineMode.Intersect);
            }

            DrawTextAt(g, "Translate", 10.5F, FontStyle.Bold, ink,
                new Rectangle(pad, (int)(10 * s), (int)(130 * s), (int)(18 * s)), false);
            int btnD = (int)Math.Round(24 * s);
            trCloseRect = new Rectangle(w - pad - btnD, (int)(8 * s), btnD, btnD);
            DrawAskRoundButton(g, trCloseRect, "trans", Color.White,
                Color.FromArgb(10, 132, 255));

            // ── language row: source button LEFT, swap centre, target RIGHT ──
            int lw = (int)Math.Round(118 * s), lh = (int)Math.Round(28 * s);
            int ly = (int)(45 * s);
            int swW = (int)Math.Round(26 * s);
            trSrcRect = new Rectangle(pad, ly, lw, lh);
            trSwapRect = new Rectangle(w / 2 - swW / 2, ly, swW, lh);
            trDstRect = new Rectangle(w - pad - lw, ly, lw, lh);
            DrawLangPill(g, trSrcRect, transSrc, transPick == 1);
            DrawLangPill(g, trDstRect, transDst, transPick == 2);
            TextRenderer.DrawText(g, "\u21C4", CachedFont("Segoe UI", 11.5F, FontStyle.Regular),
                trSwapRect, Color.FromArgb(170, 172, 180),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

            int wellsTop = ly + lh + (int)(10 * s);
            int wellsBot = h - (int)(18 * s);

            if (transPick > 0)
            {
                // ── THE LANGUAGE LIST: replaces the wells while choosing;
                // chips in a 3-column grid, the live value on a blue plate,
                // tap one to set that side and close, tap the pill again
                // (or Esc) to cancel. No dropdowns: a layered window cannot
                // host a real combo, so the card itself grows the list.
                DrawTextAt(g, transPick == 1 ? "Translate from" : "Translate to",
                    8.4F, FontStyle.Italic, faint,
                    new Rectangle(pad, wellsTop, (int)(200 * s), (int)(14 * s)), false);
                int gridTop = wellsTop + (int)(18 * s);
                int cols = 4, gap = (int)Math.Round(8 * s);
                int chW = (w - pad * 2 - gap * (cols - 1)) / cols;
                int chH = (int)Math.Round(26 * s), vGap = (int)Math.Round(7 * s);
                trPickRects.Clear(); trPickNames.Clear();
                string now = transPick == 1 ? transSrc : transDst;
                for (int i = 0; i < TransLangs.Length; i++)
                {
                    int r0 = i / cols, c0 = i % cols;
                    var rc = new Rectangle(pad + c0 * (chW + gap),
                        gridTop + r0 * (chH + vGap), chW, chH);
                    if (rc.Bottom > wellsBot) break;
                    trPickRects.Add(rc); trPickNames.Add(TransLangs[i]);
                    bool on = TransLangs[i] == now;
                    using var pb = new SolidBrush(on
                        ? Color.FromArgb(235, 10, 132, 255)
                        : Color.FromArgb(255, 26, 26, 29));
                    using var pp = RoundedRectangle(rc, chH / 2);
                    g.FillPath(pb, pp);
                    TextRenderer.DrawText(g, TransLangs[i],
                        CachedFont("Segoe UI", 9.2F, FontStyle.Regular), rc,
                        on ? Color.White : Color.FromArgb(214, 215, 222),
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                }
            }
            else
            {
                // ── two wells side by side: SOURCE left, RESULT right ──
                int gapW = (int)Math.Round(12 * s);
                int oneW = (w - pad * 2 - gapW) / 2;
                var inRect = new Rectangle(pad, wellsTop, oneW, Math.Max((int)(60 * s), wellsBot - wellsTop));
                var outRect = new Rectangle(pad + oneW + gapW, wellsTop, oneW,
                    Math.Max((int)(60 * s), wellsBot - wellsTop));
                // grey-black plates, borderless (user pass): flatter than the
                // glass Inset — a soft charcoal slab on the OLED body
                using (var wf = new SolidBrush(Color.FromArgb(255, 26, 26, 29)))
                {
                    using var pw1 = RoundedRectangle(inRect, 12);
                    using var pw2 = RoundedRectangle(outRect, 12);
                    g.FillPath(wf, pw1);
                    g.FillPath(wf, pw2);
                }
                transInRect = inRect; transOutRect = outRect;

                PaintAskEditor(g, 10.4F, 9.4F, inRect.X + (int)(12 * s), inRect.Right - (int)(12 * s),
                    inRect.Y + (int)(8 * s), (int)(22 * s),
                    "type something to translate\u2026", true, ink, faint);
                // live counter, bottom of the source well (reference: 44 / 800)
                DrawTextAt(g, $"{askText.Length} / 800", 7.6F, FontStyle.Regular, faint,
                    new Rectangle(inRect.X + (int)(12 * s), inRect.Bottom - (int)(22 * s),
                        (int)(80 * s), (int)(14 * s)), false);

                // result side
                trCopyRect = Rectangle.Empty;
                if (translateBusy)
                {
                    int t = (int)(DateTime.Now - transAskedAt).TotalMilliseconds;
                    DrawTextAt(g, "Translating" + new string('.', 1 + (t / 420) % 3),
                        9.8F, FontStyle.Regular, faint,
                        new Rectangle(outRect.X + (int)(12 * s), outRect.Y + (int)(10 * s),
                            outRect.Width - (int)(24 * s), (int)(18 * s)), false);
                }
                else if (transError.Length > 0)
                {
                    TextRenderer.DrawText(g, transError,
                        CachedFont("Segoe UI", 9.2F, FontStyle.Regular),
                        new Rectangle(outRect.X + (int)(12 * s), outRect.Y + (int)(10 * s),
                            outRect.Width - (int)(24 * s), outRect.Height - (int)(20 * s)),
                        Color.FromArgb(240, 130, 120),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPadding | TextFormatFlags.Top |
                        (ContainsRtl(transError) ? TextFormatFlags.RightToLeft : 0));
                }
                else if (transOutput.Length > 0)
                {
                    string show = transOutput.Length > 420 ? "\u2026" + transOutput[^420..] : transOutput;
                    var of = CachedFont("Segoe UI", 10F, FontStyle.Regular);
                    Size sz = TextRenderer.MeasureText(g, show, of,
                        new Size(outRect.Width - (int)(24 * s), outRect.Height - (int)(44 * s)),
                        TextFormatFlags.WordBreak);
                    var stp = g.Save();
                    g.IntersectClip(new Rectangle(outRect.X + 2, outRect.Y + 2,
                        outRect.Width - 4, outRect.Height - (int)(26 * s) - 4));
                    TextRenderer.DrawText(g, show, of,
                        new Rectangle(outRect.X + (int)(12 * s),
                            Math.Max(outRect.Y + (int)(10 * s),
                                outRect.Bottom - (int)(26 * s) - sz.Height),
                            outRect.Width - (int)(24 * s), sz.Height), Color.White,
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPadding | TextFormatFlags.Top |
                        (ContainsRtl(show) ? TextFormatFlags.RightToLeft : 0));
                    g.Restore(stp);
                    // copy chip, bottom of the result well
                    int cw = (int)Math.Round(46 * s), ch2 = (int)Math.Round(18 * s);
                    trCopyRect = new Rectangle(outRect.Right - (int)(12 * s) - cw,
                        outRect.Bottom - (int)(6 * s) - ch2, cw, ch2);
                    bool flashC = DateTime.Now < copiedFlashUntil;
                    using (var cb = new SolidBrush(Color.FromArgb(flashC ? 78 : 235,
                        flashC ? 103 : 31, flashC ? 232 : 41, flashC ? 249 : 55)))
                    using (var cp = RoundedRectangle(trCopyRect, ch2 / 2))
                        g.FillPath(cb, cp);
                    DrawTextAt(g, flashC ? "copied \u2713" : "copy", 7.4F, FontStyle.Bold,
                        flashC ? Color.FromArgb(8, 18, 24) : Color.FromArgb(243, 244, 246),
                        trCopyRect, true);
                }
                else
                {
                    TextRenderer.DrawText(g, "the translation lands here",
                        CachedFont("Segoe UI", 9.2F, FontStyle.Italic),
                        new Rectangle(outRect.X + (int)(12 * s), outRect.Y + (int)(10 * s),
                            outRect.Width - (int)(24 * s), (int)(18 * s)), faint,
                        TextFormatFlags.Left | TextFormatFlags.NoPadding |
                        TextFormatFlags.SingleLine);
                }
            }

            g.Restore(genSave);
        }

        void DrawLangPill(Graphics g, Rectangle r, string name, bool picked)
        {
            // borderless grey-black button; the picked (list-open) state
            // wears the same iOS blue as the chip
            using var path = RoundedRectangle(r, r.Height / 2);
            using var b = new SolidBrush(picked
                ? Color.FromArgb(255, 10, 132, 255)
                : Color.FromArgb(255, 26, 26, 29));
            g.FillPath(b, path);
            TextRenderer.DrawText(g, name + "  \u25BE",
                CachedFont("Segoe UI", 9.4F, FontStyle.Regular), r,
                picked ? Color.White : Color.FromArgb(232, 233, 238),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }

        // One funnel for every ask-surface control tap (the two bar circles
        // or the panel's row/copy/close). True = the tap was a control.
        // Clicks in the text zones park the CARET AT THE CLICKED GLYPH
        // (double-click = word selection), exactly like any text field.
        bool HandleAskSurfaceClick(Point p, int clicks = 1)
        {
            if (translateMode)
            {
                // the open language list owns its chips first
                for (int i2 = 0; transPick > 0 && i2 < trPickRects.Count; i2++)
                {
                    if (!trPickRects[i2].Contains(p)) continue;
                    string name = trPickNames[i2];
                    if (transPick == 1)
                    {
                        if (transDst == name) transDst = transSrc;   // dodge a dupe
                        transSrc = name;
                    }
                    else
                    {
                        if (transSrc == name) transSrc = transDst;
                        transDst = name;
                    }
                    transPick = 0;
                    InvalidateTransResult(); RefreshVisual();
                    return true;
                }
                if (trCloseRect.Contains(p))
                {
                    // fold the panel back INTO the chip (genie close keeps
                    // playing while the card spring collapses to the bar)
                    ResetTranslate();
                    transAnimAt = DateTime.Now; transAnimOpen = false;
                    transGhostUntil = DateTime.Now.AddMilliseconds(
                        MotionOn && !SysMotionReduced ? GenieMsClose : 0);
                    StartGeniePump();
                    RefreshVisual(); return true;
                }
                if (trSrcRect.Contains(p))
                { transPick = transPick == 1 ? 0 : 1; RefreshVisual(); return true; }
                if (trDstRect.Contains(p))
                { transPick = transPick == 2 ? 0 : 2; RefreshVisual(); return true; }
                if (trSwapRect.Contains(p))
                {
                    transPick = 0;
                    string t = transSrc; transSrc = transDst; transDst = t;
                    InvalidateTransResult(); RefreshVisual(); return true;
                }
                if (transOutput.Length > 0 && trCopyRect.Contains(p))
                {
                    try { Clipboard.SetText(transOutput);
                          copiedFlashUntil = DateTime.Now.AddSeconds(4); } catch { }
                    RefreshVisual(); return true;
                }
                // a tap in the input well: it IS a click into the field —
                // caret at the glyph, keyboard aimed (double = word select)
                if (transInRect.Contains(p))
                {
                    transPick = 0;
                    if (clicks >= 2) AskSelectWordAt(AskIndexFromX(p.X));
                    else AskSetCaretAt(p.X);
                    RefreshVisual();
                    return true;
                }
                // a tap on the result well is inert BY DESIGN (nothing to
                // edit there); anywhere else in the panel keeps typing aimed
                return true;
            }
            if (pendingTool == null)
            {
                if (!trChipRect.IsEmpty && trChipRect.Contains(p))
                {
                    translateMode = true;
                    translateBusy = false;
                    transOutput = transError = "";
                    transSeq++;
                    transPick = 0;
                    transAnimAt = DateTime.Now; transAnimOpen = true;
                    StartGeniePump();
                    RefreshVisual();
                    return true;
                }
                if (!trSearchRect.IsEmpty && trSearchRect.Contains(p))
                {
                    // streaming answer: the circle is a STOP, not a send
                    if (assistantActive && assistantBusy && askText.Length == 0)
                        CancelAssistant();
                    else SubmitAsk();
                    return true;
                }
                // a click in the text zone: the caret rule's one and only
                // trigger — before it, no blinking line is ever drawn
                if (!askLineRect.IsEmpty && askLineRect.Contains(p))
                {
                    if (clicks >= 2) AskSelectWordAt(AskIndexFromX(p.X));
                    else AskSetCaretAt(p.X);
                    RefreshVisual();
                    return true;
                }
            }
            return false;
        }

        void InvalidateTransResult()
        {
            transOutput = transError = "";
            translateBusy = false;
            transSeq++;
        }

        // When the API refuses the saved model id ("invalid argument"), ask
        // the key's own list for the leanest CALLABLE one, adopt it — and
        // persist it, so settings and every later ask use the truth. Runs on
        // pool threads on purpose (network), touching only simple state.
        async Task<bool> AdoptLeanModelAsync(GeminiText gx)
        {
            string? alt = null;
            try { alt = await gx.ResolveLeanModelAsync(); }
            catch { return false; }
            if (string.IsNullOrWhiteSpace(alt)) return false;
            if (string.Equals(alt, gx.Model, StringComparison.OrdinalIgnoreCase)) return false;
            gx.Model = alt!;
            appSettings.GeminiModel = alt!;
            appSettings.Save();
            WatchdogLog("GEMINI model self-heal: " + alt);
            return true;
        }

        // Gemini does the translating; the answer arrives through OnUi so the
        // pool thread never touches the pump (same idiom as the assistant).
        void RunTranslate()
        {
            string src = askText.Trim();
            if (translateBusy) return;
            if (src.Length == 0) { transError = "nothing to translate yet"; RefreshVisual(); return; }
            if (!gemini.Ready)
            {
                transError = "translation needs a Gemini key \u2014 add one in Settings";
                RefreshVisual();
                return;
            }
            long me = ++transSeq;
            translateBusy = true;
            transOutput = ""; transError = "";
            transAskedAt = DateTime.Now;
            RefreshVisual();
            var gx = gemini;
            string q = "Translate this text from " + transSrc + " to " + transDst +
                ". Reply with ONLY the translated text \u2014 no quotes, no notes, no explanation:" +
                "\n\n" + src;
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                string res = ""; bool ok = false;
                for (int shot = 0; shot < 2; shot++)
                {
                    try
                    {
                        res = await gx.AskResilientAsync(q, "");
                        ok = res.Length > 0 && !res.StartsWith("(", StringComparison.Ordinal);
                    }
                    catch (Exception ex)
                    {
                        ok = false;
                        res = (ex.Message ?? "").Trim().Length > 0 ? ex.Message! : "the request failed";
                    }
                    // refused id → adopt a callable one and re-run this very request
                    if (!ok && shot == 0 &&
                        res.Contains("invalid argument", StringComparison.OrdinalIgnoreCase) &&
                        await AdoptLeanModelAsync(gx))
                        continue;
                    break;
                }
                // quota exhaustion needs an explanation, not a stack of API
                // words: the lanes (model + fallback) are both empty for now.
                bool outOfQuota = !ok &&
                    (res.Contains("429") ||
                     res.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase) ||
                     res.Contains("quota", StringComparison.OrdinalIgnoreCase) ||
                     res.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
                     res.Contains("(the model returned no text", StringComparison.OrdinalIgnoreCase));
                if (outOfQuota)
                    res = "Google's free quota for this key is used up \u2014 it refreshes " +
                          "within a minute (per-minute cap) or around midnight Pacific " +
                          "(daily cap). Gemini in Settings can check the lane.";
                OnUi(() =>
                {
                    if (me != Interlocked.Read(ref transSeq)) return;
                    translateBusy = false;
                    if (ok) transOutput = res.Trim();
                    else transError = res.Length > 110 ? res[..110] + "…" : res.Trim();
                    RefreshVisual();
                });
            });
        }

        // Settings' Check button adopts straight into the island once the
        // probe succeeds — identical pipeline to Save's, wrapped so a
        // failure delays the assistant but never breaks the apply.
        public void GeminiAdopt(string key, string model)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    GeminiAuth.Save(key.Trim());
                    gemini.SetKey(key.Trim());
                }
                if (!string.IsNullOrWhiteSpace(model))
                {
                    appSettings.GeminiModel = model.Trim();
                    appSettings.Save();
                }
                gemini.Model = appSettings.GeminiModel;
                WatchdogLog("GEMINI adopt via check ok (key len " + (key ?? "").Trim().Length + ")");
            }
            catch (Exception ex) { WatchdogLog("GEMINI adopt FAIL " + ex.GetType().Name); }
        }

        public System.Threading.Tasks.Task<string> GeminiProbeAsync(string key, string model) =>
            new GeminiText().ProbeAsync(key, model);

        private void SubmitAsk()
        {
            if (pendingTool != null) return;   // a parked permission card owns the keyboard
            string query = askText.Trim();

            // ── GEMINI PHASE 1 ── with a stored key + the switch on, the
            // answer opens INSIDE the island and the browser round-trip is
            // skipped entirely. No key / toggle off  →  the proven legacy path
            // below runs byte-identical (its removal is a later approval).
            if (query.Length > 0 && appSettings.AssistantEnabled && gemini.Ready)
            {
                askText = "";
                askFocusClick = false;    // the bar's caret waits for a click again
                AskClearCaretState();
                try { caretTimer?.Stop(); } catch { }
                AskGemini(query);
                return;
            }
            if (overlay == OverlayKind.Ask)
            {
                DismissOverlay();
            }
            else
            {
                // Search-page question: the browser (or at least the
                // clipboard) carries the words now, so the card has done its
                // job — wipe the field and collapse back to the pill.
                askText = "";
                askFocusClick = false;
                AskClearCaretState();
                try { caretTimer?.Stop(); } catch { }
                clicked = false;
                collapseAt = null;
                SetPage(0, expand: false);
                RefreshVisual();
            }
            if (query.Length == 0) return;

            try
            {
                // SafeAskUrl: a template only executes when it parses as an
                // absolute http(s) URL — settings.json is user-writable, and a
                // shell path used to survive to Process.Start (ShellExecute).
                string template = AppSettings.SafeAskUrl(appSettings.AiAskUrl);

                // Park it on the clipboard first: assistants that refuse
                // query URLs (ChatGPT/Claude/Gemini open their app and ignore
                // params) can still be driven - and with the auto-send below
                // they usually drive themselves.
                try { Clipboard.SetText(query); } catch { }

                bool autoPasteSend = !template.Contains("google.com",
                    StringComparison.OrdinalIgnoreCase);
                string url = template.Replace("{query}", Uri.EscapeDataString(query));
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

                if (autoPasteSend) WaitForBrowserThenSend();
            }
            catch
            {
                // Bad template or no browser association - the words are at
                // least on the clipboard, so nothing is lost.
            }
        }

        // Which processes can own the new foreground window and be *expected*
        // to treat Enter as "send". Anything else that grabbed focus during
        // the launch (a dialog, an editor, a terminal) is a window we must not
        // type into — the words stay on the clipboard there.
        static bool ForegroundIsBrowser(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0) return false;
                string name = Process.GetProcessById((int)pid).ProcessName.ToLowerInvariant();
                return name is "chrome" or "msedge" or "firefox" or "brave"
                    or "opera" or "vivaldi" or "edge" or "safari";
            }
            catch { return false; }
        }

        // Poll until the freshly-opened browser window is the foreground (up
        // to ~4s), then Ctrl+V + Enter to the agent's own page via SendKeys.
        // "Somewhere new" alone used to be the trigger — and an Enter lands in
        // whatever the foreground ACTUALLY was at that instant (a terminal, a
        // form: an action, not a suggestion). Now all three must hold when the
        // send runs: the foreground changed from this window, it belongs to a
        // browser process, and it is STILL that window on the UI side.
        private void WaitForBrowserThenSend()
        {
            IntPtr was = GetForegroundWindow();
            _ = Task.Run(() =>
            {
                for (int i = 0; i < 34; i++)
                {
                    Thread.Sleep(120);
                    if (IsDisposed) return;
                    IntPtr now = GetForegroundWindow();
                    if (now == was || now == Handle) continue;
                    if (!ForegroundIsBrowser(now)) return;   // clipboard only
                    IntPtr target = now;
                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            try
                            {
                                if (GetForegroundWindow() != target) return;
                                SendKeys.SendWait("^v");
                                Thread.Sleep(150);
                                if (GetForegroundWindow() == target) SendKeys.SendWait("{ENTER}");
                            }
                            catch { }
                        }));
                    }
                    catch { }
                    return;
                }
            });
        }

        // Ask / Search card. When opened as a PAGE (askSize 100px tall) the
        // typed question sits centered and large with a live caret right after
        // the last character — the way the real island grows into search. Over
        // the ask OVERLAY (also 100px) it reads the same. Provider mark bottom
        // left, key line bottom right.
        private void DrawAskOverlay(Graphics g)
        {
            int w = PillWidth;
            int h = Height;
            bool pageMode = activeMode == IslandMode.Search && clicked;

            // ASSISTANT MODE (phase 1): the card shows the exchange itself —
            // question whisper, then the live state (thinking / error /
            // answer). All ink + hair + motion idioms are the island's own;
            // the card rides the existing size springs untouched.
            // The exchange owns the card ONLY while you are not composing:
            // the instant you start typing the next question the classic
            // input field (with its live caret) takes the view back, so what
            // you send is always what you see.
            if (translateMode)
            {
                DrawTranslatePanel(g, w, h);
                return;
            }
            if (DateTime.Now < transGhostUntil)
            {
                // the panel keeps painting (folding into the chip) for the
                // length of the genie close, riding the shrinking card
                DrawTranslatePanel(g, w, h);
                return;
            }
            // CHAT VIEW: the bar row pins to the top band of the card and the
            // exchange flows below it inside the SAME card (reference video).
            bool threaded = assistantActive;   // typing the next command keeps the chat visible
            int bandH = threaded ? Math.Min(h, askSize.Height) : h;

            // ── ONE QUIET BAR, EMPTY OR TYPED ── (user pass: eyes gone, footers
            // gone, the card is wider and thinner, the text runs small, and the
            // style never flips when typing starts). The only thing that ever
            // appears is the hairline caret — and only AFTER a click landed in
            // the text zone (askFocusClick), like clicking into any real field.
            int textTop = (bandH - (pageMode ? 30 : 26)) / 2;
            int textH = pageMode ? 30 : 26;

            int leftPad = pageMode ? 20 : 26;
            int cy = textTop + textH / 2;
            var rowRect = new Rectangle(leftPad, textTop, w - leftPad * 2, textH);

            // the two CLEAR round buttons hold the right end in every state
            int btnD = (int)Math.Round(24f * Sc);
            int edge = w - (pageMode ? 20 : 26);
            trSearchRect = new Rectangle(edge - btnD, cy - btnD / 2, btnD, btnD);
            trChipRect = new Rectangle(trSearchRect.X - (int)Math.Round(8 * Sc) - btnD,
                cy - btnD / 2, btnD, btnD);
            Color rInk = Color.FromArgb(198, 199, 206);
            DrawAskRoundButton(g, trChipRect, "trans", rInk);
            // while an answer streams, the send circle IS the stop button
            DrawAskRoundButton(g, trSearchRect,
                threaded && assistantBusy ? "stop" : "search", rInk);
            // the click-to-focus zone: the whole text run, minus the buttons
            askLineRect = new Rectangle(leftPad - 8, textTop - 8,
                Math.Max(60, trChipRect.X - leftPad), textH + 16);

            // thinking status rides the BAR LINE itself (reference): the
            // thread below only ever carries messages
            string phTxt = "Ask AURE anything";
            if (threaded && assistantBusy && askText.Length == 0)
                phTxt = assistantNote.Length > 0 ? assistantNote
                    : "AURE is thinking" + new string('.',
                        1 + (int)(DateTime.Now - assistantAskedAt).TotalMilliseconds / 420 % 3);

            // one editor painter for both states: placeholder, caret-aligned
            // scroll, word selection plate, blinking hairline — and the
            // metrics the click mapper reads are recorded inside it
            PaintAskEditor(g, pageMode ? 11F : 10.5F, pageMode ? 10.5F : 9.5F,
                leftPad, trChipRect.X - (int)Math.Round(12 * Sc),
                textTop, textH, phTxt, false,
                Color.White, Color.FromArgb(206, 206, 214));

            if (threaded) DrawAssistantCard(g, w, bandH, h);
        }

        static TextFormatFlags TextFormatFlags_VERTICAL(bool rtl)
        {
            var f = TextFormatFlags.VerticalCenter | TextFormatFlags.Left |
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            if (rtl) f |= TextFormatFlags.RightToLeft | TextFormatFlags.Right;
            return f;
        }

        // Prefer the user's OWN name for the agent whose URL is live, so a
        // custom "Mistral" shows as "Mistral" — not a guessed brand string.
        // Falls back to a short brand heuristic only for URLs not in the list.
        private string AgentDisplayName(string? url)
        {
            url = (url ?? "").Trim();
            foreach (AppSettings.AiPreset p in appSettings.AiPresetsOrDefault())
                if (!string.IsNullOrWhiteSpace(p.Name) &&
                    string.Equals((p.Url ?? "").Trim(), url, StringComparison.OrdinalIgnoreCase))
                    return p.Name;

            if (url.Contains("chatgpt", StringComparison.OrdinalIgnoreCase)) return "ChatGPT";
            if (url.Contains("claude", StringComparison.OrdinalIgnoreCase)) return "Claude";
            if (url.Contains("gemini", StringComparison.OrdinalIgnoreCase)) return "Gemini";
            if (url.Contains("udm=50", StringComparison.Ordinal)) return "Google AI";
            return "Ask anything";
        }

        // Small vector brand marks for the ask card: Claude's asterisk,
        // Gemini's four-point star, ChatGPT's hexagon ring, Google's blue-G
        // circle. Chosen by the live AIAskUrl, so the tray's "Ask with..."
        // switch is instantly visible in the notch.
        private static void DrawAiProviderMark(Graphics g, string? url, Rectangle area)
        {
            float cx = area.X + area.Width / 2f, cy = area.Y + area.Height / 2f;
            float r = area.Width / 2f - 1.5f;
            url = url ?? "";
            using var pen = new Pen(Color.White, 1.8f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };

            if (url.Contains("claude"))
            {
                for (int i = 0; i < 3; i++)
                {
                    double a = Math.PI / 2.0 * i / 3.0 + 0.5236; // 30/90/150 deg
                    g.DrawLine(pen,
                        cx - (float)Math.Cos(a) * r, cy - (float)Math.Sin(a) * r,
                        cx + (float)Math.Cos(a) * r, cy + (float)Math.Sin(a) * r);
                }
                return;
            }
            if (url.Contains("gemini"))
            {
                using var b = new SolidBrush(Color.White);
                g.FillPolygon(b, new[]
                {
                    new PointF(cx, cy - r), new PointF(cx + r * 0.30f, cy - r * 0.30f),
                    new PointF(cx + r, cy), new PointF(cx + r * 0.30f, cy + r * 0.30f),
                    new PointF(cx, cy + r), new PointF(cx - r * 0.30f, cy + r * 0.30f),
                    new PointF(cx - r, cy), new PointF(cx - r * 0.30f, cy - r * 0.30f),
                });
                return;
            }
            if (url.Contains("chatgpt"))
            {
                var pts = new PointF[6];
                for (int i = 0; i < 6; i++)
                {
                    double a = -Math.PI / 2 + i * Math.PI / 3.0;
                    pts[i] = new PointF(cx + (float)Math.Cos(a) * r, cy + (float)Math.Sin(a) * r);
                }
                using (var path = new GraphicsPath())
                {
                    path.AddPolygon(pts);
                    g.DrawPath(pen, path);
                }
                using var dot = new SolidBrush(Color.White);
                g.FillEllipse(dot, cx - r * 0.16f, cy - r * 0.16f, r * 0.32f, r * 0.32f);
                return;
            }
            using (var circle = new Pen(Color.FromArgb(66, 133, 244), 1.9f))
                g.DrawEllipse(circle, area.X, area.Y, area.Width - 2, area.Height - 2);
            var gf = CachedFont("Segoe UI", 9.5F, FontStyle.Bold);
            TextRenderer.DrawText(g, "G", gf, area, Color.FromArgb(66, 133, 244),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        // Two items, the whole notch menu now. Built lazily, styled like the
        // tray menu it shares colours with.
        private void ShowQuickMenu()
        {
            if (quickMenu == null)
            {
                quickMenu = new ContextMenuStrip
                {
                    BackColor = Color.FromArgb(30, 30, 32),
                    ForeColor = Color.White,
                    ShowImageMargin = false
                };
                // Turns the crashlog heartbeat on: with it set, every 5 s the log
                // carries the last calendar probe line, so a stall can be read out of
                // crashlog.txt with no screenshot.
                var hudItem = new ToolStripMenuItem("Diagnostics log");
                hudItem.Click += (_, _) =>
                {
                    diagHud = !diagHud;
                    hudItem.Text = diagHud ? "Diagnostics log — ON" : "Diagnostics log";
                    WatchdogLog($"diag log {(diagHud ? 1 : 0)} | {PlannerProbe}");
                };
                quickMenu.Items.Add(hudItem);

                var openItem = new ToolStripMenuItem("Open settings");
                openItem.Click += (_, _) => SettingsRequested?.Invoke();
                var exitItem = new ToolStripMenuItem("Exit");
                exitItem.Click += (_, _) => Close();
                quickMenu.Items.Add(openItem);
                quickMenu.Items.Add(exitItem);
            }
            quickMenu.Show(Cursor.Position);
        }

        // "Ask with…" is no longer a compiled-in list — it mirrors the agents
        // the user keeps in Settings > Intelligence, refreshed every time the
        // tray menu opens. Typed words always land on the clipboard too, so
        // assistants that refuse query links open one Ctrl+V away.
        private void RebuildAskWithMenu(ToolStripMenuItem withMenu)
        {
            withMenu.DropDownItems.Clear();
            foreach (AppSettings.AiPreset p in appSettings.AiPresetsOrDefault())
            {
                string capturedName = p.Name;
                string capturedTemplate = p.Url;
                var aiItem = new ToolStripMenuItem(capturedName)
                {
                    Tag = capturedTemplate,
                    Checked = (appSettings.AiAskUrl ?? "").Contains(capturedTemplate,
                        StringComparison.Ordinal)
                };
                aiItem.Click += (_, _) =>
                {
                    appSettings.AiAskUrl = capturedTemplate;
                    appSettings.Save();
                    foreach (ToolStripItem child in withMenu.DropDownItems)
                        if (child is ToolStripMenuItem mi)
                            mi.Checked = string.Equals((string?)mi.Tag, capturedTemplate,
                                StringComparison.Ordinal);
                };
                withMenu.DropDownItems.Add(aiItem);
            }
        }


        private void SetupTrayIcon()
        {
            trayIcon.Icon = CreateTrayIcon();
            trayIcon.Text = "My Dynamic Island — settings and updates from this menu";   // ISSUE #13 (tooltip for AT + sighted)
            trayIcon.Visible = true;

            islandMenu = new ContextMenuStrip
            {
                BackColor = Color.FromArgb(30, 30, 32),
                ForeColor = Color.White,
                ShowImageMargin = false
            };

            // The old mode list drove the beside-notch bubble; the bubble is
            // gone, so these now jump the expanded card to a page (and open
            // it when it was closed). The queue is not here — it is the media
            // page's extension, opened by the button on the card itself.
            var mediaItem = new ToolStripMenuItem("Now Playing");
            mediaItem.Click += (_, _) => SetPage(0);
            islandMenu.Items.Add(mediaItem);

            var searchMenuItem = new ToolStripMenuItem("Search");
            searchMenuItem.Click += (_, _) => SetPage(1);
            islandMenu.Items.Add(searchMenuItem);

            var todayMenuItem = new ToolStripMenuItem("Weather & Clock");
            todayMenuItem.Click += (_, _) => SetPage(2);
            islandMenu.Items.Add(todayMenuItem);
            var plannerMenuItem = new ToolStripMenuItem("Calendar");
            plannerMenuItem.Click += (_, _) => SetPage(3);
            islandMenu.Items.Add(plannerMenuItem);

            var displayMenu = new ToolStripMenuItem("Move to display");
            for (int i = 0; i < Screen.AllScreens.Length; i++)
            {
                Screen screen = Screen.AllScreens[i];
                string label = screen.Primary ? $"Display {i + 1} (Primary)" : $"Display {i + 1}";
                var item = new ToolStripMenuItem(label);
                item.Click += (_, _) =>
                {
                    anchorScreen = screen;
                    RepositionWindow();
                    RenderLayered();
                };
                displayMenu.DropDownItems.Add(item);
            }

            islandMenu.Items.Add(new ToolStripSeparator());
            islandMenu.Items.Add(displayMenu);
            islandMenu.Items.Add(new ToolStripSeparator());

            var askItem = new ToolStripMenuItem("Ask anything (AI)");
            askItem.Click += (_, _) => ShowAsk();
            islandMenu.Items.Add(askItem);

            var settingsItem = new ToolStripMenuItem("Open settings");
            settingsItem.Click += (_, _) => SettingsRequested?.Invoke();
            islandMenu.Items.Add(settingsItem);

            // A stale token can also be fixed from here, which matters because
            // the queue panel is only reachable through the card.
            var spotifyItem = new ToolStripMenuItem("Reconnect Spotify account");
            spotifyItem.Click += (_, _) => _ = ReconnectSpotifyAsync();
            islandMenu.Items.Add(spotifyItem);

            // The way to hand the island to a different Spotify account: the
            // protected token file alone would keep silently refreshing the old
            // one, and Connect without this just renews it.
            var spotifySignOut = new ToolStripMenuItem("Sign out of Spotify")
            {
                Visible = spotifyQueue.IsConfigured
            };
            spotifySignOut.Click += (_, _) => spotifyQueue.Disconnect();
            islandMenu.Items.Add(spotifySignOut);
            var startupItem = new ToolStripMenuItem("Launch at Windows startup")
            {
                Checked = StartupManager.IsEnabled(),
                CheckOnClick = true
            };
            startupItem.CheckedChanged += (_, _) => StartupManager.SetEnabled(startupItem.Checked);
            islandMenu.Items.Add(startupItem);
            var exitItem = new ToolStripMenuItem("Exit");
            exitItem.Click += (s, e) => Close();
            islandMenu.Items.Add(exitItem);
            // ISSUE #2 (visibility) + #4 (re-openable tour)
            var hkItem = new ToolStripMenuItem(
                HotkeyAvailable ? "Summon island  (Ctrl+Alt+Space)"
                                : "Summon hotkey unavailable — Ctrl+Alt+Space is taken")
            { Enabled = HotkeyAvailable };
            hkItem.Click += (_, _ev) => SummonIsland();
            islandMenu.Items.Add(hkItem);
            var tourItem = new ToolStripMenuItem("Show welcome tour");
            tourItem.Click += (_, _ev) => ShowWelcomeTour();
            islandMenu.Items.Add(tourItem);

            // ISSUE #13: CheckGitHubUpdateAsync / IslandDownloads.Start existed
            // with no caller. The tray menu now drives the real flow: compare
            // releases, and on yes, download the new exe NEXT TO nothing that
            // runs (Downloads folder, never the live path — audit note B5).
            var updateItem = new ToolStripMenuItem("Check for updates")
            { ToolTipText = "GitHub releases · downloads into your Downloads folder" };
            updateItem.Click += async (_, _ev) =>
            {
                string keep = updateItem.Text;
                updateItem.Text = "Checking…";
                var rel = await IslandDownloads.CheckGitHubUpdateAsync(
                    "walidyassin050-glitch/dynamic-island");
                updateItem.Text = keep;
                if (rel == null)
                {
                    ShowSystemActivity("Up to date", "This build is the newest release on GitHub.",
                        TransientKind.Device, 4200);
                    return;
                }
                var (url, file, tag) = rel.Value;
                string dest = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Downloads", file);
                if (string.Equals(System.IO.Path.GetFullPath(dest),
                    Environment.ProcessPath ?? "", StringComparison.OrdinalIgnoreCase))
                    dest = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        "Downloads", System.IO.Path.GetFileNameWithoutExtension(file) + "-new.exe");
                if (MessageBox.Show("A newer island exists: " + tag +
                        "\n\nDownload " + file + " into your Downloads folder?",
                        "Island update", MessageBoxButtons.YesNo, MessageBoxIcon.Question)
                    == DialogResult.Yes)
                    IslandDownloads.Start(url, dest, file);   // card gets Pause/Cancel — now reachable
            };
            islandMenu.Items.Add(updateItem);

            trayIcon.ContextMenuStrip = islandMenu;
            trayIcon.DoubleClick += (_, _) => SettingsRequested?.Invoke();
        }

        private static Icon CreateTrayIcon()
        {
            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using var brush = new SolidBrush(Color.White);
                g.FillEllipse(brush, 4, 10, 24, 12);
            }

            IntPtr hIcon = bmp.GetHicon();
            try
            {
                using var handleIcon = Icon.FromHandle(hIcon);
                return (Icon)handleIcon.Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(
            IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        // ISSUE #13: accessibility baseline. The island paints its own pixels,
        // so a screen reader can only get truth from metadata: the window and
        // tray announce what this is and where the keyboard-reachable halves
        // live (the tray menu is ordinary accessible menu items).
        private void SetAccessibilityPresence()
        {
            try
            {
                AccessibleName = "My Dynamic Island";
                AccessibleDescription =
                    "Custom-drawn notification island. The tray icon menu and the Settings window " +
                    "are fully keyboard accessible.";
                AccessibleRole = AccessibleRole.Client;
            }
            catch { }
        }

        private void RepositionWindow()
        {
            Rectangle screen = anchorScreen.WorkingArea;
            int hang = Floating ? FloatGap : 0;        // detached: clear of the edge
            Location = new Point(
                screen.Left + (screen.Width - Width) / 2,
                screen.Top + hang - appliedHideOffset);
        }

        private void ApplyExactWindowSize(Size totalSize)
        {
            Rectangle screen = anchorScreen.WorkingArea;
            int x = screen.Left + (screen.Width - totalSize.Width) / 2;
            // ISSUE #13: RepositionWindow hangs floating by FloatGap but this
            // pass did not — switching displays jumped the capsule by exactly
            // that gap. Both paths now agree.
            int hang = Floating ? FloatGap : 0;
            int y = screen.Top + hang - appliedHideOffset;

            // Keep WinForms' managed bounds and the real layered HWND in sync.
            // SetWindowPos bypasses any late AutoScale/layout pass that tries to
            // restore the old 260x72 shell after lyrics/notification callbacks.
            ClientSize = totalSize;
            _ = !IsHandleCreated || SetWindowPos(
                Handle, new IntPtr(-1), x, y, totalSize.Width, totalSize.Height,
                0x0010 | 0x0040); // SWP_NOACTIVATE | SWP_SHOWWINDOW

            lastAppliedWindowSize = totalSize;
        }

        private Size CurrentPillSize()
            => new Size(Math.Max(1, PillWidth), Math.Max(1, Height));

        // ── settings-driven geometry ────────────────────────────────────
        // Collapsed is raw pixels; Expanded is a percentage scale over each
        // card's designed size, so no card's internal layout can outgrow
        // itself — everything inside still measures off the real client box.
        // FLOATING carries its OWN collapsed pair (FloatPillW/H): the capsule
        // floats free of the screen edge, so what looks right welded need not
        // look right detached. The rest of the pipeline (restingSize, card
        // ratchets, springs, DecideTargetSize) reads these getters, so the
        // float size flows everywhere with one rule — and the welded styles
        // keep reading IslandWidth/HeightCollapsed untouched.
        private int CollapsedW => AppSettings.ClampWidthCollapsed(Floating
            ? appSettings.FloatPillW : appSettings.IslandWidthCollapsed);
        private int CollapsedH => AppSettings.ClampHeightCollapsed(Floating
            ? appSettings.FloatPillH : appSettings.IslandHeightCollapsed);

        // 62 % of the screen — in LOGICAL px (the coordinate space every
        // auto-sizer lives in).
        private int AutoWidthCap() =>
            Math.Max(320, (int)(anchorScreen.WorkingArea.Width * 0.62f / Math.Max(1f, DeviceDpi / 96f)));

        private Size FitExpanded(Size s)
        {
            if (s.Height <= 92) return s;                       // pill family (peek/toast-mini): exact px — 92 so the
                                                                  // taller Arabic-safe peek still counts as pill-family
            int w = AppSettings.ClampWidthExpanded(appSettings.IslandWidthExpanded);
            int h = AppSettings.ClampHeightExpanded(appSettings.IslandHeightExpanded);
            return new Size(
                w == 100 ? s.Width : Math.Max(CollapsedW, (int)Math.Round(s.Width * w / 100.0)),
                h == 100 ? s.Height : Math.Max(104, (int)Math.Round(s.Height * h / 100.0)));
        }

        private void RetargetSizeAnimation(Size desiredSizeRaw)
        {
            var desiredSize = FitExpanded(desiredSizeRaw);
            if (desiredSize == targetSize) return;

            sizeAnimationStart = CurrentPillSize();   // legacy readers (collapse heuristics)
            targetSize = desiredSize;
            // Interruption: nothing restarts. The springs keep their current
            // x AND v and simply chase the new target — a tap that reverses a
            // closing card grabs it mid-flight and turns it smoothly, with the
            // velocity blended through zero rather than hard-cut. Motion off?
            // Spring.Step hard-snaps, so the re-target IS the animation.
        }

        void OpenCardOnPress()
        {
            clicked = true;
            collapseAt = null;
            holding = false;
            if (activeMode == IslandMode.Search)
            { askText = ""; BeginInvoke(new Action(() => Focus())); }
            RefreshVisual();
        }

        private void UpdateSizeAnimation()
        {
            bool volumeStripShowing = ShowVolumeStrip;
            if (volumeStripWasShowing && !volumeStripShowing)
                volumeStripClosing = true;
            else if (volumeStripShowing)
                volumeStripClosing = false;
            volumeStripWasShowing = volumeStripShowing;

            RetargetSizeAnimation(DecideTargetSize());

            // One spring step per REAL elapsed time. The old chain
            // (frame-fraction clamped against 16f..90f "ms") paid every step a
            // flat 16 ms no matter the clock: ArtDt returns 16.7 ms-frame
            // units — always <= 4 — so the clamp floor pinned every caller to
            // 16 ms. And UpdateSizeAnimation is re-entered from RefreshVisual
            // on every mouse move, media event and download ping, each one
            // cashing another phantom frame. The springs therefore morphed at
            // 2-3x wall speed during busy frames and 1x when idle, while the
            // page fade, marquee and lyric handoffs (all DateTime-based)
            // stayed at 1x — that is the desync. Now physics integrates true
            // seconds, and a same-frame re-entry adds ~0 ms instead of a free
            // frame. Motion Off still snaps inside Spring.Step; the
            // MotionSpeed dial still scales the clock.
            float fdtMs = ArtDt();                        // true ms since last step, 0..100
            float dt = fdtMs / 1000f / Math.Max(0.15f, MotionSpeed);
            // One clock, one stability ceiling: every spring — dim, width,
            // height — integrates the same real, dial-scaled seconds in <=8 ms
            // sub-steps, so the island behaves identically at 50% and 200%,
            // at 8 ms and at 30 ms frame times.
            artState.StepSub(isPlaying ? 1f : 0f, dt);   // artwork shrink+dim
            float morphDt = dt;
            // Peek is a hello, not a presentation: brisker both ways.
            if (targetSize.Height == peekSize.Height && targetSize.Width == peekSize.Width)
                morphDt *= 1.9f;
            if (!draggingPill)
            {
                morphW.StepSub(targetSize.Width, morphDt);
                morphH.StepSub(targetSize.Height, morphDt);
            }

            bool running = Math.Abs(targetSize.Width - morphW.X) > 0.75f ||
                           Math.Abs(targetSize.Height - morphH.X) > 0.75f;
            sizeAnimationRunning = running;
            if (!running)
            {
                if (!queueOpen)
                    queuePanelClosing = false;
                if (!lyricsOpen)
                    lyricsPanelClosing = false;
                if (!lyricsOpen && micSync != null) StopMicSync();
                if (!ShowVolumeStrip)
                    volumeStripClosing = false;
                Size exact = GetTotalSize(targetSize);
                if (lastAppliedWindowSize != exact) ApplyExactWindowSize(exact);
                return;
            }

            // 11. FRAME SMOOTHNESS — tiny velocity-proportional stretch:
            // fast frames elongate slightly, which reads as momentum in the
            // one axis the eye actually tracks (height), and never strobes.
            float stretch = MotionOn && !morphH.Settled
                // ×MotionSpeed keeps the elongation a constant visual amount
                // whatever the dial says: a faster morph really does move
                // faster (double V), and without this the stretch doubled at
                // 200% — the residual wobble at high animation speed.
                ? Math.Clamp(morphH.V * 0.006f * MotionSpeed, -3f, 8f) : 0f;
            Size totalFrame = GetTotalSize(new Size(
                Math.Max(2, (int)Math.Round(morphW.X)),
                Math.Max(2, (int)Math.Round(morphH.X + stretch))));
            if (lastAppliedWindowSize != totalFrame)
                ApplyExactWindowSize(totalFrame);
        }

        // The pill's shape: a short flat run at the very top (flush against
        // the screen edge) that flows into the corner via a gentle bend —
        // not a hard 90° angle — before the sides go straight down into the
        // bigger squircle-rounded bottom corners. Wing geometry ported directly
        // from the standalone SVG tuner (len=70 rise=31 angle=-29 b1=100 b2=100
        // offset=5 drop=25), mirrored programmatically so left/right are
        // pixel-symmetric regardless of parameter values, and sealed so the
        // wing's return curve terminates exactly at the top-edge/side-wall
        // corner point (no gap/sliver between wing and body).
        private static GraphicsPath TopFlatRoundedRectangle(Rectangle rect, int radius)
        {
            var path = new GraphicsPath();
            int r = Math.Max(1, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2));

            if (r <= 6)
            {
                int d = r * 2;
                path.AddLine(rect.X, rect.Y, rect.Right, rect.Y);
                path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
                path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                return path;
            }

            // --- Wing tuner parameters (from the SVG tuner, tuned at 640x300
            // reference canvas with pill top=80/bottom=230/left=130/right=490,
            // i.e. a 360x150 pill). Scaled below to the actual rect/radius. ---
            const float tunerLen = 70f;
            const float tunerRise = 31f;
            const float tunerAngleDeg = -29f;
            const float tunerB1 = 1.0f;   // 100/100
            const float tunerB2 = 1.0f;   // 100/100
            const float tunerOffset = 5f;
            const float tunerDrop = 25f;
            const float tunerPillHeight = 150f; // 230 - 80

            float scale = rect.Height / tunerPillHeight;
            float len = tunerLen * scale;
            float rise = tunerRise * scale;
            float dropPx = tunerDrop * scale;
            float tipYAdj = -tunerOffset * scale;

            float top = rect.Y, left = rect.X, right = rect.Right, bottom = rect.Bottom;
            float centerX = (left + right) / 2f;

            double ang = tunerAngleDeg * Math.PI / 180.0;
            float dx = (float)Math.Cos(ang) * len;
            float dy = (float)Math.Sin(ang) * len;

            // --- Compute the LEFT wing only ---
            float lBaseX = left, lBaseY = top + dropPx;
            float lTipX = lBaseX - dx, lTipY = top - rise - dy + tipYAdj;
            float lC1x = lBaseX - dx * tunerB1 * 0.25f, lC1y = lBaseY - (lBaseY - top) * tunerB1;
            float lC2x = lTipX + dx * (1 - tunerB2), lC2y = lTipY + (lBaseY - lTipY) * (1 - tunerB2) * 0.5f;

            var lStart = new PointF(lBaseX, lBaseY + 6 * scale);
            var lMid1 = new PointF(lTipX + (lC2x - lTipX) * 0.3f, lTipY + 10 * scale);
            var lTip = new PointF(lTipX, lTipY);
            var lMid2 = new PointF(lBaseX - dx * 0.2f, top + (lBaseY - top) * 0.15f);
            var lEnd = new PointF(left, top);
            var lC1 = new PointF(lC1x, lC1y);
            var lC2 = new PointF(lC2x, lC2y);

            // --- RIGHT wing = mirror image of the left wing across centerX ---
            // Guarantees pixel-symmetric sides regardless of parameter values.
            PointF Mirror(PointF p) => new PointF(2 * centerX - p.X, p.Y);
            var rStart = Mirror(lStart);
            var rC1 = Mirror(lC1);
            var rMid1 = Mirror(lMid1);
            var rTip = Mirror(lTip);
            var rC2 = Mirror(lC2);
            var rMid2 = Mirror(lMid2);
            var rEnd = Mirror(lEnd);

            // --- Build the sealed outline: left wing -> top edge -> right wing
            // (mirrored, walked tip->base) -> right wall -> bottom squircle
            // corners -> left wall -> close. ---
            path.AddBezier(lStart, lC1, lMid1, lTip);
            path.AddBezier(lTip, lC2, lMid2, lEnd);

            path.AddLine(lEnd, rEnd);

            path.AddBezier(rEnd, rMid2, rC2, rTip);
            path.AddBezier(rTip, rMid1, rC1, rStart);

            // Right wall + existing bottom-right squircle corner.
            path.AddLine(rStart, new PointF(right, bottom - r));
            var bottomRightPts = new List<PointF>();
            AddSquircleCorner(bottomRightPts, right - r, bottom - r, r, startDeg: 0);
            for (int i = 0; i < bottomRightPts.Count - 1; i++)
                path.AddLine(bottomRightPts[i], bottomRightPts[i + 1]);

            // Bottom-left squircle corner + left wall.
            var bottomLeftPts = new List<PointF>();
            AddSquircleCorner(bottomLeftPts, left + r, bottom - r, r, startDeg: 90);
            for (int i = 0; i < bottomLeftPts.Count - 1; i++)
                path.AddLine(bottomLeftPts[i], bottomLeftPts[i + 1]);
            path.AddLine(bottomLeftPts[bottomLeftPts.Count - 1], lStart);

            path.CloseFigure();
            return path;
        }

        private void RefreshBattery()
        {
            try
            {
                var status = SystemInformation.PowerStatus;
                hasBattery = status.BatteryChargeStatus != BatteryChargeStatus.NoSystemBattery;
                batteryPercent = status.BatteryLifePercent;
                batteryCharging = status.PowerLineStatus == PowerLineStatus.Online && hasBattery;

                if (appSettings.BatteryActivity && batteryStateInitialized &&
                    batteryCharging != previousChargingState && IsHandleCreated)
                {
                    ShowSystemActivity(
                        "Power",
                        batteryCharging ? $"Charging · {batteryPercent:P0}" : $"On battery · {batteryPercent:P0}",
                        TransientKind.Battery,
                        2400);
                }

                if (hasBattery && !batteryCharging && batteryPercent <= 0.20f)
                {
                    if (appSettings.LowBatteryAlerts && !lowBatteryAlerted && IsHandleCreated)
                    {
                        lowBatteryAlerted = true;
                        ShowSystemActivity("Low Battery", $"{batteryPercent:P0} remaining", TransientKind.Battery, 4000);
                    }
                }
                else if (batteryCharging || batteryPercent >= 0.25f)
                {
                    lowBatteryAlerted = false;
                }

                previousChargingState = batteryCharging;
                batteryStateInitialized = true;
            }
            catch
            {
                hasBattery = false;
            }

            if (IsHandleCreated)
                RefreshVisual();
        }

        private void NetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
        {
            if (!appSettings.NetworkChanges) return;
            if (IsDisposed) return;
            // The NLA callback may already be off-thread and the NIC walk is
            // an IP-Helper RPC — enumerate on the worker, show the verdict on
            // the pump. (The old shape ran GetCurrentNetworkInterfaces INSIDE
            // the BeginInvoke, i.e. on the message pump.)
            bool available = e.IsAvailable;
            if (Interlocked.CompareExchange(ref netNlaBusy, 1, 0) != 0) return;
            ComWorker.Post(() =>
            {
                string title, detail;
                try
                {
                    bool wifi = available && NetworkInterface.GetAllNetworkInterfaces().Any(n =>
                        n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
                        n.OperationalStatus == OperationalStatus.Up);
                    title = available ? (wifi ? "Wi-Fi Connected" : "Network Connected") : "Network Offline";
                    detail = available ? "Internet access is available" : "Check your connection";
                }
                catch
                {
                    title = available ? "Network Connected" : "Network Offline";
                    detail = "";
                }
                try
                {
                    BeginInvoke(new Action(() =>
                        ShowSystemActivity(title, detail, TransientKind.Network, 2800)));
                }
                catch { }
                finally { Interlocked.Exchange(ref netNlaBusy, 0); }
            });
        }

        private void NotificationReceived(string appName, string message, byte[]? logoPng)
        {
            if (!appSettings.WindowsNotifications) return;

            // A ring is not a toast: it gets the call card (and the tape).
            if (appSettings.CallDetectNotifications && DateTime.Now > callSuppressUntil
                && IsRingNotification(appName, message))
            {
                Bitmap? av = null;
                try
                {
                    if (logoPng is { Length: > 0 })
                    {
                        using var ms = new MemoryStream(logoPng);
                        using var t = new Bitmap(ms);
                        av = new Bitmap(t);
                    }
                }
                catch { }
                // WhatsApp-style toasts carry the human either as
                // "Contact: Incoming call" or "Incoming voice call from Ahmad"
                // — show the CONTACT big and the app small, not the app alone.
                string ringName = appName, body = message ?? "";
                int fromIx = body.IndexOf(" from ", StringComparison.OrdinalIgnoreCase);
                int colon = body.IndexOf(':');
                if (fromIx >= 0)
                {
                    string tail = body[(fromIx + 6)..].Trim();
                    foreach (char cut in new[] { '\u2014', '\u2013', '-', '.' })
                    {
                        int c = tail.IndexOf(cut);
                        if (c > 0) tail = tail[..c];
                    }
                    if (tail.Trim().Length > 0) ringName = tail.Trim();
                }
                else if (colon > 0 && colon <= 42)
                {
                    string head = body[..colon].Trim();
                    if (head.Length > 0) ringName = head;
                }
                ShowIncomingCall(ringName, av,
                    onAccept: () => { },
                    onDecline: () => callSuppressUntil = DateTime.Now.AddMinutes(5),
                    provider: appName);
                return;
            }

            // icon swap happens on the UI thread with the popup itself;
            // the previous sender's bitmap dies the moment a new one lands
            Bitmap? nextIcon = null;
            if (logoPng != null && logoPng.Length > 64)
            {
                try
                {
                    using var ms = new MemoryStream(logoPng);
                    using var raw = Image.FromStream(ms);
                    nextIcon = new Bitmap(raw, new Size(44, 44));
                }
                catch { nextIcon = null; }
            }

            void Apply()
            {
                var old = toastAppIcon;
                toastAppIcon = nextIcon;
                old?.Dispose();
                ShowSystemActivity(
                    string.IsNullOrWhiteSpace(appName) ? "Notification" : appName,
                    message,
                    TransientKind.Notification,
                    5200);
            }

            if (IsDisposed) { try { nextIcon?.Dispose(); } catch { } return; }
            // The check above and the call below are not one atomic act:
            // FormClosing can land in between (this runs on the watcher's
            // thread), and an unhandled ObjectDisposedException on a WinRT
            // thread-pool thread takes the process down. Sibling marshalling
            // sites wrap; this one did not — and it leaked the decoded icon.
            if (InvokeRequired)
            {
                try { BeginInvoke((Action)Apply); }
                catch { try { nextIcon?.Dispose(); } catch { } }
            }
            else Apply();
        }

        // ── notification simulator (Settings ▸ toast tester) ──
        // Works in every build, packaged or portable, because the fake enters
        // through the same door the watcher uses — no OS listener involved.
        public static event Action<string, string>? SimulatedNotification;
        public static void SimulateNotification(string app, string message) =>
            SimulatedNotification?.Invoke(app, message);

        private bool simWired;
        private void WireSimulator()
        {
            if (simWired) return;
            simWired = true;
            SimulatedNotification += (app, msg) =>
            {
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        toastAppIcon = null;   // fallback tile: initial + tint
                        ShowSystemActivity(app, msg, TransientKind.Notification, 5500);
                    }));
                }
                catch { }
            };
        }

        private void ShowSystemActivity(string title, string detail, TransientKind kind, int durationMs)
        {
            // Same-card dedupe: the wifi poll, NLA event, DBT broadcast and
            // the default-audio poll can all describe ONE physical moment.
            string key = title + "|" + detail;
            if (holding && transientTitle + "|" + transientDetail == key &&
                (DateTime.Now - transientStartedAt).TotalMilliseconds < 1400) return;

            notificationExpanded = false;
            transientKind = kind;
            transientTitle = title;
            transientDetail = detail;
            transientStartedAt = DateTime.Now;
            holding = true;
            holdUntil = DateTime.Now.AddMilliseconds(durationMs);
            collapseAt = null;
            RefreshVisual();
        }

        public void ApplySettings()
        {
            // Battery is no longer its own page — the Today pill carries the
            // readout — so the setting only gates what the collapsed pill
            // shows and the alerts. The clamp just keeps the index honest.
            pageIndex = Math.Clamp(pageIndex, 0, PageCount() - 1);
            activeMode = PageAt(pageIndex);

            if (appSettings.MediaActivity && !mediaEventsEnabled)
            {
                mediaWatcher.Start();
                mediaEventsEnabled = true;
            }
            else if (!appSettings.MediaActivity && mediaEventsEnabled)
            {
                mediaWatcher.Stop();
                mediaEventsEnabled = false;
                mediaText = "";
                mediaArtist = "";
                albumArtBox.Image?.Dispose();
                albumArtBox.Image = null;
            }

            if (appSettings.NetworkChanges && !networkEventsEnabled)
            {
                NetworkChange.NetworkAvailabilityChanged += NetworkAvailabilityChanged;
                networkEventsEnabled = true;
            }
            else if (!appSettings.NetworkChanges && networkEventsEnabled)
            {
                NetworkChange.NetworkAvailabilityChanged -= NetworkAvailabilityChanged;
                networkEventsEnabled = false;
            }

            if (appSettings.WindowsNotifications && !notificationEventsEnabled)
            {
                notificationWatcher.Start();
                // Plain-exe fallback that needs no identity at all (and stays
                // silent whenever the real listener is allowed). The OLD
                // instance is disposed first: every re-enable used to spawn a
                // fresh ToastCatcher whose 1.3 s UI-Automation scan kept
                // running next to the new one — forever, growing per toggle.
                toastCatcher?.Dispose();
                toastCatcher = new ToastCatcher();
                toastCatcher.Captured += (app, title, body) =>
                {
                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            if (notificationAccess == WindowsNotificationWatcher.AccessState.Allowed)
                                return;                       // the real listener owns this feed
                            NotificationReceived(app, string.IsNullOrEmpty(title)
                                ? body : title + ": " + body, null);
                        }));
                    }
                    catch { }
                };
                toastCatcher.ShouldSkip = () =>
                    notificationAccess == WindowsNotificationWatcher.AccessState.Allowed ||
                    !appSettings.WindowsNotifications;
                toastCatcher.Start();
                notificationEventsEnabled = true;
            }
            else if (!appSettings.WindowsNotifications && notificationEventsEnabled)
            {
                notificationWatcher.Dispose();
                // Stop the automation walker the moment the feature is off,
                // not only when the next window appears or the app closes.
                toastCatcher?.Dispose();
                toastCatcher = null;
                notificationEventsEnabled = false;
            }

            if (appSettings.BrightnessChanges && !brightnessEventsEnabled)
            {
                RegisterBrightnessNotifications();
                brightnessEventsEnabled = brightnessNotificationHandle != IntPtr.Zero;
            }
            else if (!appSettings.BrightnessChanges && brightnessEventsEnabled)
            {
                UnregisterPowerSettingNotification(brightnessNotificationHandle);
                brightnessNotificationHandle = IntPtr.Zero;
                brightnessEventsEnabled = false;
            }

            RefreshVisual();
        }

        // --- Public surface for the settings window (SettingsForm) ---
        public AppSettings Settings => appSettings;

        // Copies dialog values into the live settings instance, persists first,
        // then re-runs ApplySettings so every watcher starts/stops immediately.
        public void ApplyNewSettings(AppSettings fresh)
        {
            // Boundary validation (clamps, list caps, http(s)-only ask URLs)
            // — SettingsForm.Collect() already sanitizes, but this method is
            // public and any future caller or second settings.json writer
            // funnels through it too.
            fresh.Sanitize();
            appSettings.MediaActivity = fresh.MediaActivity;
            appSettings.BatteryActivity = fresh.BatteryActivity;
            appSettings.LowBatteryAlerts = fresh.LowBatteryAlerts;
            appSettings.WindowsNotifications = fresh.WindowsNotifications;
            appSettings.NetworkChanges = fresh.NetworkChanges;
            appSettings.DeviceChanges = fresh.DeviceChanges;
            appSettings.BrightnessChanges = fresh.BrightnessChanges;
            appSettings.WelcomeGreeting = fresh.WelcomeGreeting;
            // The cue toggle used to die in Collect() (never carried): this
            // copy plus ApplyMotionSettings() makes SoundCues stick.
            appSettings.SoundCues = fresh.SoundCues;
            appSettings.AutoHide = fresh.AutoHide;
            appSettings.AutoHideSeconds = Math.Clamp(fresh.AutoHideSeconds, 1, 600);
            // Turning the feature on (or tuning the clock) should never hide
            // the island instantly out from under whoever just clicked Save.
            notchLastActive = DateTime.Now;
            appSettings.SpotifyClientId = (fresh.SpotifyClientId ?? "").Trim();
            appSettings.SpotifyRedirectUri = string.IsNullOrWhiteSpace(fresh.SpotifyRedirectUri)
                ? SpotifyQueueService.DefaultRedirect : fresh.SpotifyRedirectUri.Trim();
            // Picks up a freshly pasted Client ID and re-reads the protected
            // token file it owns — no restart needed.
            spotifyQueue.Configure(appSettings);
            // Last gate before the value is persisted and used by SubmitAsk:
            // a non-web template must never be stored, let alone executed.
            appSettings.AiAskUrl = AppSettings.SafeAskUrl(fresh.AiAskUrl);
            appSettings.WeatherCity = (fresh.WeatherCity ?? "").Trim();
            appSettings.AllowAutoLocation = fresh.AllowAutoLocation;
            appSettings.AiPresets = fresh.AiPresets ?? new List<AppSettings.AiPreset>();
            appSettings.IslandShoulderPx = AppSettings.ClampShoulder(fresh.IslandShoulderPx);
            appSettings.IslandShoulderDepthPx = AppSettings.ClampShoulderDepth(fresh.IslandShoulderDepthPx);
            appSettings.IslandShoulderSlimPct = AppSettings.ClampShoulderSlim(fresh.IslandShoulderSlimPct);
            appSettings.IslandShoulderCurvePct = AppSettings.ClampShoulderCurve(fresh.IslandShoulderCurvePct);
            appSettings.IslandShoulderExpandedPx = AppSettings.ClampShoulder(fresh.IslandShoulderExpandedPx);
            appSettings.IslandWidthCollapsed = AppSettings.ClampWidthCollapsed(fresh.IslandWidthCollapsed);
            appSettings.IslandHeightCollapsed = AppSettings.ClampHeightCollapsed(fresh.IslandHeightCollapsed);
            appSettings.IslandWidthExpanded = AppSettings.ClampWidthExpanded(fresh.IslandWidthExpanded);
            appSettings.IslandHeightExpanded = AppSettings.ClampHeightExpanded(fresh.IslandHeightExpanded);
            appSettings.IslandCornerCollapsed = AppSettings.ClampCornerCollapsed(fresh.IslandCornerCollapsed);
            appSettings.IslandCornerExpanded = AppSettings.ClampCornerExpanded(fresh.IslandCornerExpanded);
            appSettings.LyricHeaderPx = AppSettings.ClampLyricHeader(fresh.LyricHeaderPx);
            appSettings.LyricRowPx = AppSettings.ClampLyricRow(fresh.LyricRowPx);
            appSettings.LyricGapPx = AppSettings.ClampLyricGap(fresh.LyricGapPx);
            appSettings.LyricBigPtF = AppSettings.ClampLyricBigPt(fresh.LyricBigPtF);
            appSettings.LyricSidePtF = AppSettings.ClampLyricSidePt(fresh.LyricSidePtF);
            appSettings.LyricHandoffMsV = AppSettings.ClampLyricHandoff(fresh.LyricHandoffMsV);
            appSettings.LyricRisePxV = AppSettings.ClampLyricRise(fresh.LyricRisePxV);
            appSettings.LyricMotionV = AppSettings.ClampLyricMotion(fresh.LyricMotionV);
            appSettings.AnimationsEnabled = fresh.AnimationsEnabled;
            appSettings.IslandTheme = AppSettings.ClampTheme(fresh.IslandTheme);
            appSettings.IslandStyle = AppSettings.ClampStyle(fresh.IslandStyle);
            // the floating-only collapsed size — copied here so the new dials
            // retarget the pill the moment Save lands (the retarget below and
            // RepositionWindow pick the new resting box up).
            appSettings.FloatPillW = AppSettings.ClampWidthCollapsed(fresh.FloatPillW);
            appSettings.FloatPillH = AppSettings.ClampHeightCollapsed(fresh.FloatPillH);
            // the capsule's corner roundness — one int, read through
            // FloatRadiusFor by the glass, rim, ring and every clip at once
            appSettings.FloatCornerPct = AppSettings.ClampFloatCorner(fresh.FloatCornerPct);

            // ── assistant (phase 1) ── switch + model every save; the key
            // arrives ONLY as this transient paste (JsonIgnore — it can never
            // reach settings.json) and goes straight into the DPAPI blob.
            // "!!FORGET!!" wipes it. Nothing here ever logs the key.
            appSettings.AssistantEnabled = fresh.AssistantEnabled;
            if (!string.IsNullOrWhiteSpace(fresh.GeminiModel))
                appSettings.GeminiModel = fresh.GeminiModel.Trim();
            string keyPaste = (fresh.GeminiKeyInput ?? "").Trim();
            fresh.GeminiKeyInput = "";
            try
            {
                if (keyPaste == "!!FORGET!!")
                {
                    GeminiAuth.Forget();
                    gemini.SetKey(null);
                    assistantActive = assistantBusy = false;
                    assistantSeq++;
                    WatchdogLog("GEMINI forget ok");
                }
                else if (keyPaste.Length > 0)
                {
                    GeminiAuth.Save(keyPaste);
                    gemini.SetKey(keyPaste);
                    WatchdogLog("GEMINI adopt ok (key len " + keyPaste.Length + ")");
                }
            }
            catch (Exception kex) { WatchdogLog("GEMINI adopt FAIL " + kex.GetType().Name); }
            gemini.Model = appSettings.GeminiModel;
            appSettings.GlassTint = AppSettings.ClampGlassStop(fresh.GlassTint);
            appSettings.WashStrength = AppSettings.ClampWashPct(fresh.WashStrength);
            appSettings.WashThick = AppSettings.ClampWashPct(fresh.WashThick);
            appSettings.HairlinePct = AppSettings.ClampWashPct(fresh.HairlinePct);
            ApplyMaterialSettings();
            appSettings.AnimationSpeedPct = AppSettings.ClampMotionSpeedPct(fresh.AnimationSpeedPct);
            ApplyMotionSettings();
            appSettings.Save();
            // A changed city must reflect within seconds, not at the next
            // quarter-hour refresh; emptying it re-reads via IP on the next
            // tick too.
            todayFeed?.InvalidateWeather();
            ApplySettings();
            RepositionWindow();          // the floating gap changes with the style
            // Geometry may have just changed — re-aim at the right box now
            // instead of waiting for whatever event comes next.
            try { RetargetSizeAnimation(DecideTargetSize()); } catch { }
        }

        // Records whatever Windows answered our notification-access request so
        // the settings window can show it as a status line. Deliberately does
        // NOT pop up an island card on failure anymore: a plain .exe can never
        // be granted Windows' notification-reader permission (the API requires
        // package identity), so repeating "access denied" on every launch was
        // noise, not a fixable problem.
        private void OnNotificationAccessResolved(WindowsNotificationWatcher.AccessState state)
        {
            notificationAccess = state;
            notificationAccessDetail = notificationWatcher.AccessDetail;
        }

        // Human-readable access verdict for the settings dialog. When Windows
        // said something specific, the dialog now quotes it instead of a
        // shrug - "unavailable in this build" was near-useless forensics.
        public string NotificationAccessText => notificationAccess switch
        {
            WindowsNotificationWatcher.AccessState.Allowed =>
                "Windows access: granted",
            WindowsNotificationWatcher.AccessState.Denied =>
                "Windows access: denied ("
                    + (string.IsNullOrWhiteSpace(notificationAccessDetail) ? "user consent declined" : notificationAccessDetail) + ")",
            WindowsNotificationWatcher.AccessState.Failed =>
                // The honest portable-exe sentence: Windows grants the
                // notification listener only to installed (packaged) apps, so
                // this is not a malfunction to fix but a door by design.
                "unavailable in the portable build — Windows gives live-notification "
                + "access only to installed apps; every other feature works",
            _ => "Windows access: not checked yet",
        };

        // The settings dialog prints this under the field you just typed into,
        // instead of a "possible?: yes" that says nothing about what it found.
        // What the settings window prints under the field you just typed into:
        // the saved Client ID's own problem if it has one, otherwise whether the
        // token behind it is live.
        public string SpotifyStatusText
        {
            get
            {
                if (!spotifyQueue.IsConfigured)
                    return "Not set up yet — a Client ID (or SPOTIFY_ACCESS_TOKEN) is needed.";

                string why = appSettings.SpotifyCredentialProblem();
                if (why.Length > 0) return "Credentials: " + why;

                return spotifyQueue.Status switch
                {
                    SpotifyQueueStatus.Ok => "Signed in; the token renews by itself.",
                    SpotifyQueueStatus.PremiumRequired => "Signed in, but Spotify gates the " +
                        "up-next list behind Premium.",
                    SpotifyQueueStatus.Connecting => "Sign-in in progress...",
                    _ => "Credentials look usable; not signed in yet.",
                };
            }
        }

        // Pulls the live Spotify queue while the panel is open. This path never
        // raises a browser: a 4s timer that decided you "should" log in would
        // spawn a tab every four seconds. Sign-in only starts from something you
        // press — the panel's Connect button or the tray's reconnect entry.
        private async Task RefreshSpotifyQueueAsync()
        {
            if (!queueOpen || queueFetchInFlight) return;

            queueFetchInFlight = true;
            try
            {
                var items = await spotifyQueue.GetQueueAsync();
                if (items == null)
                {
                    // No answer at all. Keep the rows already on screen — a
                    // momentary network blip should not blank a list you were
                    // reading — and let the status line carry the reason.
                    SetQueueStatus(spotifyQueue.Status, spotifyQueue.StatusDetail);
                    return;
                }

                SetQueue(items);
                SetQueueStatus(SpotifyQueueStatus.Ok, "");
            }
            catch
            {
                // Network hiccup or an expired session: the next tick retries.
                SetQueueStatus(spotifyQueue.Status, spotifyQueue.StatusDetail);
            }
            finally
            {
                queueFetchInFlight = false;
            }
        }

        // Only touches the status line, never the rows, so the list and the
        // explanation for what is missing from it can change independently.
        private void SetQueueStatus(SpotifyQueueStatus status, string detail)
        {
            void Apply()
            {
                queueStatus = status;
                queueStatusDetail = detail ?? "";
                RefreshVisual();
            }

            if (InvokeRequired) BeginInvoke(new Action(Apply));
            else Apply();
        }

        // Raised by the service when a background token refresh lands or a
        // browser handshake finishes — i.e. exactly when the panel should redraw
        // rather than sit until the next poll.
        private void OnSpotifyQueueStatusChanged()
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (queueCheckRunning) return;
                    SetQueueStatus(spotifyQueue.Status, spotifyQueue.StatusDetail);
                    if (queueOpen && spotifyQueue.Status == SpotifyQueueStatus.Ok)
                        _ = RefreshSpotifyQueueAsync();
                }));
            }
            catch
            {
            }
        }

        // Skips the cached token on purpose. Spotify's refresh call can only
        // re-issue scopes that were already granted, so a token minted before
        // queue control existed has to go through the browser again — pressing
        // Reconnect must never look like it did nothing.
        private async Task ReconnectSpotifyAsync()
        {
            if (queueCheckRunning) return;
            queueCheckRunning = true;
            SetQueueStatus(SpotifyQueueStatus.Connecting, "Re-approving in the browser...");

            try
            {
                if (await spotifyQueue.ReauthorizeAsync())
                    await RefreshSpotifyQueueAsync();
                else
                    SetQueueStatus(spotifyQueue.Status, spotifyQueue.StatusDetail);
            }
            catch
            {
            }
            finally
            {
                queueCheckRunning = false;
            }
        }

        // Toggling the "Playing Next" button opens/closes the extension under
        // the media card AND starts/stops polling Spotify for it, kicking off
        // login the first time it's opened if we don't have a session yet.
        private void ToggleQueuePanel()
        {
            if (lyricsOpen) CloseLyricsPanel();   // one extension at a time
            if (!queueOpen)
            {
                queueOpen = true;
                queuePanelClosing = false;
                queueScrollPx = 0f;
                queuePollTimer.Start();
                _ = EnsureSpotifyLoginAndRefreshAsync();
            }
            else
            {
                CloseQueueExtension();
            }
            hoveredQueueRow = -1;
        }

        private void ToggleLyricsPanel()
        {
            if (lyricsOpen) { CloseLyricsPanel(); return; }
            if (queueOpen) CloseQueueExtension();
            lyricsOpen = true;
            lyricsPanelClosing = false;
            lyricShownIdx = int.MinValue;
            if (!lyrics.HasLyrics) RequestLyrics();
            StartMicSync();
            RefreshVisual();
        }

        void StartMicSync()
        {
            if (micSyncStart || micSync != null) return;
            int gen = ++micSyncGen;     // UI thread owns the generation number
            micSyncStart = true;
            ComWorker.Post(() =>
            {
                WasapiCapture? made = null;
                try
                {
                    using var en = new MMDeviceEnumerator();
                    var dev = en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                    var cap = new WasapiCapture(dev);
                    made = cap;             // tracked from the moment it exists
                    cap.DataAvailable += (_, e) =>
                    {
                        try
                        {
                            byte[] b = e.Buffer;
                            float peak = 0; int n = b.Length / 4;
                            for (int i = 0; i < n; i++)
                            {
                                float v = Math.Abs(BitConverter.ToSingle(b, i * 4));
                                if (v > peak) { peak = v; if (peak >= 1f) break; }
                            }
                            voice.Push(WordAligner.NowMs, Math.Clamp(peak, 0f, 1f));
                        }
                        catch { }
                    };
                    // THE STOP RACE: this body runs on the audio worker while
                    // StopMicSync runs on the UI thread. A panel closed before
                    // the task landed used to leave `micSync = cap` published
                    // AFTER the stop — a live microphone nobody owns, can
                    // stop, or disposes. Every Stop bumps the generation, so a
                    // too-late start tears down its own capture instead.
                    if (gen != micSyncGen) throw new OperationCanceledException();
                    cap.StartRecording();
                    micSync = cap;
                    voice.SourceLive = true;
                }
                catch { voice.SourceLive = false; }
                finally
                {
                    micSyncStart = false;
                    // Anything built but never published (stale generation,
                    // StartRecording throwing) is destroyed right here.
                    if (made != null && !ReferenceEquals(micSync, made))
                    {
                        micSync = null;
                        voice.SourceLive = false;
                        try { made.StopRecording(); made.Dispose(); } catch { }
                    }
                }
            });
        }
        volatile bool micSyncStart;
        volatile int micSyncGen;   // cross-thread last-write needs a barrier

        void StopMicSync()
        {
            micSyncGen++;               // invalidate any start still in flight
            var pending = micSync;
            micSync = null;
            voice.SourceLive = false;
            if (pending == null) return;
            ComWorker.Post(() =>
            {
                try { pending.StopRecording(); pending.Dispose(); } catch { }
            });
        }

        private void CloseLyricsPanel()
        {
            if (!lyricsOpen) return;
            StopMicSync();
            lyricsOpen = false;
            lyricWantedPx = 0; lyricPillNeededPx = 0;
            lyricPillOverflow = false; lyricPillMarq = 0f;
            pillLyricShown = int.MinValue; pillLyricLine = false;
            lyricsPanelClosing = true;
            RefreshVisual();
        }

        // One lookup per track, only ever fired from the mic path — no panel
        // open, no network call. The answer lands on the UI context and just
        // repaints; a late answer for a skipped track is dropped by the
        // service's own key check.
        private void RequestLyrics()
        {
            string title = mediaText ?? "", artist = mediaArtist ?? "";
            if (title.Length == 0 ||
                string.Equals(title, "No media playing", StringComparison.OrdinalIgnoreCase))
            { lyricRequestedAt = DateTime.MinValue; return; }
            int dur = trackDuration > TimeSpan.Zero ? (int)Math.Round(trackDuration.TotalSeconds) : 0;
            lyricRequestedAt = DateTime.Now;
            lyrics.LoadFor(artist, title, "", dur, _ =>
            {
                if (IsDisposed) return;
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        lyricShownIdx = int.MinValue;
                        RefreshVisual();
                    }));
                }
                catch { }
            });
        }

        // The interactive path, and the only place allowed to open a browser.
        // Guarded so a double press cannot queue two handshakes.
        private async Task EnsureSpotifyLoginAndRefreshAsync()
        {
            if (queueCheckRunning) return;
            queueCheckRunning = true;
            SetQueueStatus(SpotifyQueueStatus.Connecting, "Contacting Spotify...");

            try
            {
                if (!spotifyQueue.IsConfigured)
                {
                    // The panel shows this plus an "Open settings" button, so no
                    // popup is stacked on top of the card you are already reading.
                    SetQueueStatus(SpotifyQueueStatus.NoClientConfigured,
                        "developer.spotify.com/dashboard -> Create app, add the redirect, " +
                        "paste the Client ID in Settings.");
                    return;
                }

                // A scope-gated failure is not fixed by another silent handshake,
                // so once Spotify has said insufficient_scope, pressing the button
                // means "re-approve" and goes straight to the browser.
                bool signedIn = queueStatus == SpotifyQueueStatus.ReapprovalNeeded
                    ? await spotifyQueue.ReauthorizeAsync()
                    : await spotifyQueue.ConnectAsync();

                if (!signedIn)
                {
                    SetQueueStatus(spotifyQueue.Status, spotifyQueue.StatusDetail);
                    return;
                }

                await RefreshSpotifyQueueAsync();
            }
            catch
            {
            }
            finally
            {
                queueCheckRunning = false;
            }
        }

        // The panel's single button. Its label is the action, because "Connect"
        // is wrong on a machine where credentials are missing entirely.
        // The states where a press can actually change the outcome. Premium and
        // "nothing playing" are deliberately absent: no button fixes those, and a
        // control that cannot work is worse than a sentence that says so.
        private bool QueueNeedsAttention =>
            !queueCheckRunning &&
            queueStatus is SpotifyQueueStatus.NoClientConfigured or
                SpotifyQueueStatus.NotConnected or
                SpotifyQueueStatus.ConnectionDeclined or
                SpotifyQueueStatus.RejectedBySpotify or
                SpotifyQueueStatus.ReapprovalNeeded or
                SpotifyQueueStatus.NetworkError;

        private bool ShowQueueConnectButton => QueueNeedsAttention;

        // "Reconnect" rather than "Retry" wherever a fresh approval is what the
        // state actually needs, because pressing a button called Retry must not
        // silently do nothing twice in a row.
        private string QueueConnectLabel =>
            queueStatus == SpotifyQueueStatus.NoClientConfigured ? "Open settings"
            : queueStatus is SpotifyQueueStatus.NotConnected
                or SpotifyQueueStatus.ReapprovalNeeded ? "Reconnect Spotify"
            : "Retry Spotify";

        private void UpdateAudioWaveform(float tf = 1f)
        {
            wavePhase += 0.22f * tf;

            float capturedTotal;
            lock (audioMeterLock)
            {
                capturedTotal = 0f;
                // The blend/decay constants are per-60fps-frame numbers,
                // re-expressed over tf true frames.
                float mix = EasePerFrames(0.5f, tf);
                float bleed = (float)Math.Pow(0.25f, tf);
                for (int i = 0; i < waveformLevels.Length; i++)
                {
                    // Smooth each band toward its latest captured peak so bars
                    // rise and fall with the actual audio instead of snapping.
                    audioBandLevels[i] = audioBandLevels[i] * (1f - mix) + loopbackBandPeaks[i] * mix;
                    capturedTotal += loopbackBandPeaks[i];
                    loopbackBandPeaks[i] *= bleed; // consumed this frame — decay for the next one
                }
            }

            if (!isPlaying)
            {
                // Ease every bar down to a calm, static baseline when nothing is playing.
                float settle = (float)Math.Pow(0.85f, tf);
                for (int i = 0; i < waveformLevels.Length; i++)
                    waveformLevels[i] = Math.Max(0.06f, waveformLevels[i] * settle);
                RefreshVisual();
                return;
            }

            bool hasSignal = capturedTotal > 0.015f;

            for (int i = 0; i < waveformLevels.Length; i++)
            {
                if (hasSignal)
                {
                    // Real audio: each bar reflects its own captured band level.
                    float level = 0.12f + audioBandLevels[i] * 2.6f;
                    waveformLevels[i] = Math.Clamp(level, 0.1f, 1f);
                }
                else
                {
                    // Loopback capture isn't producing a signal (it can fail
                    // silently on some devices/VMs) — fall back to a gentle
                    // synthetic wave so the meter still reads as "alive".
                    float phase = wavePhase + i * 0.85f;
                    float pulse = 0.5f + 0.5f * (float)Math.Sin(phase);
                    waveformLevels[i] = Math.Clamp(0.2f + pulse * 0.5f, 0.16f, 1f);
                }
            }

            RefreshVisual();
        }

        // The translate panel's box: same width family as the assistant view,
        // tall enough for header + language row + two wells + footer.
        private Size TranslatePanelSize() =>
            new Size(Math.Max(askSize.Width, (int)Math.Round(410 * Sc)),
                     (int)Math.Round(252 * Sc));

        private Size DecideTargetSize()
        {
            // FLOATING raises every vertical anchor by the gap; the welded
            // styles add nothing. Declared first because the method has many
            // early returns above the glance block.
            int vhang = Floating ? FloatGap : 0;
            if (overlay == OverlayKind.Call)
                return callExpanded
                    ? new Size(Math.Max(callSize.Width, 360), callSize.Height + CallTapeHeight())
                    : new Size(Math.Max(callBannerSize.Width, 360), callBannerSize.Height);
            if (overlay == OverlayKind.Reply)
                return replySize;
            if (overlay == OverlayKind.Ask)
                return translateMode ? TranslatePanelSize()
                    : assistantActive ? AssistantChatSize() : askSize;

            // Greeting wins even over transient popups at launch (see PaintFrame
            // for the same ordering rule) - the brightness broadcast Windows
            // fires on boot used to steal the first seconds of the hello.
            if (ShowWelcome)
                return welcomeSize;

            if (holding)
            {
                if (transientKind == TransientKind.Download)
                    return downloadSize;

                if (transientKind == TransientKind.Notification)
                    return notificationExpanded ? ToastCardSize(replyEdit) : toastMiniSize;

                if (transientKind == TransientKind.Volume || transientKind == TransientKind.Brightness)
                    // v4 (reference-approved): nothing opens — the level simply
                    // happens TO the pill at its resting 283x46 size.
                    return new Size(restingSize.Width, restingSize.Height + vhang);

                // Text notifications open narrow and expand downward on click.
                return NotificationShowing ? NotificationSize
                    : new Size(Math.Max(340, peekSize.Width), peekSize.Height);
            }

            // Expanded card: exactly one page visible at a time, sized to fit
            // what that page shows. The wheel and the right-edge indicator
            // are how you move; the window itself morphs with the page.
            if (clicked)
            {
                if (activeMode == IslandMode.Search)
                    return translateMode ? TranslatePanelSize()
                        : assistantActive ? AssistantChatSize() : askSize;
                if (activeMode == IslandMode.Today)
                    return todaySize;
                if (activeMode == IslandMode.Planner)
                    return plannerSize;
                if (activeMode == IslandMode.Download)
                    return downloadSize;

                // The media page: base card, the queue extension when it's
                // open, and the volume strip when that's up too.
                int strip = ShowVolumeStrip ? VolumeStripHeight : 0;
                int body = queueOpen ? QueueCardHeight() : lyricsOpen ? LyricCardHeight() : fullSize.Height;
                return new Size(fullSize.Width, body + strip);
            }

            // Glance states. The media page reveals the track on hover or
            // right after a change; Search and Today answer a hover with
            // their pill-sized content at the resting width — exactly what
            // the old dot bubble volunteered, now for free and without ever
            // changing the silhouette.
            if (activeMode == IslandMode.Today)
                return (hovering || ShowAnnouncement)
                    ? GetTodayWideSize()      // hover: pill widens, % appears
                    : GetTodayCompactSize();  // rest: time + capsule only
            if (activeMode == IslandMode.Planner)
                return GetTodayCompactSize(); // the planner pill reads like time/battery too

            // Search answers a hover with its pill glyph, never expansion.
            // The resting/peek width, though, follows what is ON the pill —
            // an open lyrics window widens it until the line fits.
            var restW = activeMode == IslandMode.Media && lyricsOpen && lyricWantedPx > 0
                ? Math.Max(restingSize.Width, lyricWantedPx) : restingSize.Width;

            if (hovering || ShowAnnouncement)
            {
                if (activeMode is IslandMode.Search or IslandMode.Download)
                    // include the float hang so the collapse height matches
                    // media/weather (identical for the welded styles, where
                    // vhang is 0)
                    return new Size(restingSize.Width, restingSize.Height + vhang);
                int peekW = activeMode == IslandMode.Media && lyricsOpen
                    ? Math.Max(peekSize.Width, lyricWantedPx) : peekSize.Width;
                return new Size(peekW, peekSize.Height + vhang);
            }

            return new Size(restW, restingSize.Height + vhang);
        }

        // Layout constants for the Sneak Peek's pinned top row + the
        // marquee row that grows in below it.
        // Sneak Peek marquee right margin — keeps the scrolled title clear
        // of the waveform glyph at the pill's right edge.
        private const int PeekTextRightMargin = 34;

        private Size GetPeekSize() => peekSize;

        private void Form1_MouseClick(object? sender, MouseEventArgs e)
        {
            UiEvClicks++;
            UiLastVerdict = $"clk({e.X},{e.Y}){e.Button}";
            if (e.Button == MouseButtons.Right)
            {
                // ON THE NOTCH: just the two decisions anyone reaches for in a
                // second — open settings, or exit. The full toolbox (displays,
                // Spotify, startup, agent picker) stays on the tray-icon menu.
                ShowQuickMenu();
                return;
            }
            if (e.Button != MouseButtons.Left) return;

            // Any real interaction means the user wants the island itself —
            // retire the launch greeting immediately, then handle the click
            // normally below.
            if (ShowWelcome)
                welcomeUntil = DateTime.MinValue;

            // a DOUBLE-click anywhere in an ask editor line always means
            // "select this word" claimed here, ahead of the dot strip, the
            // round buttons and every dismiss rule, so the second press of
            // the pair can never be eaten by another owner of the pixel.
            if (e.Clicks >= 2 && AskSurfaceLive && !assistantActive &&
                ((askLineRect.Width > 0 && askLineRect.Contains(e.Location)) ||
                 (translateMode && transInRect.Width > 0 && transInRect.Contains(e.Location))))
            {
                askDragging = false;
                AskSelectWordAt(AskIndexFromX(e.Location.X));
                RefreshVisual();
                return;
            }

            if (overlay == OverlayKind.Call)
            {
                HandleCallOverlayClick(e.Location);
                return;
            }
            if (overlay == OverlayKind.Reply)
            {
                HandleReplyOverlayClick(e.Location);
                return;
            }
            if (overlay == OverlayKind.Ask)
            {
                WatchdogLog($"ASKclick busy={assistantBusy} act={assistantActive}"
                    + $" pend={pendingTool?.App ?? "none"} p={e.X},{e.Y} sz={Width}x{Height}");
                if (toolUpConsumed) { toolUpConsumed = false; return; }
                // PERMISSION CARD FIRST and unconditional: if a tool is
                // parked, the ONLY valid taps are the three buttons (outside
                // = inert). No busy/active conjunction can strand the card.
                if (pendingTool != null)
                {
                    {
                        ToolRects(ClientSize.Width, ClientSize.Height,
                            out var cOnce, out var cAlways, out var cDeny);
                        int choice = cOnce.Contains(e.Location) ? 1
                            : cAlways.Contains(e.Location) ? 2
                            : cDeny.Contains(e.Location) ? 0 : -1;
                        WatchdogLog($"TOOL tap p={e.X},{e.Y} size={ClientSize.Width}x{ClientSize.Height}"
                            + $" once={cOnce} always={cAlways} deny={cDeny} -> choice={choice}");
                        if (choice >= 0)
                        {
                            ResolveToolChoice(choice, "click");
                            RefreshVisual();
                            return;
                        }
                        // tap outside the three buttons: refuse silently —
                        // cancelling the whole request here would make the
                        // model hang without ever getting a tool result.
                        return;
                    }
                }
                // bar circles / translate panel answer before the exchange
                // view's own tap rules (a tool card still owns everything —
                // that check already ran above)
                if (HandleAskSurfaceClick(e.Location, e.Clicks))
                    return;
                if (assistantActive && assistantBusy)
                {
                    CancelAssistant(); return;
                }
                if (assistantActive && !assistantBusy)
                {
                    assistantActive = false;
                    assistantAnswer = assistantError = "";
                    assistantSeq++;
                    AskResetConversation();
                    RefreshVisual();
                    return;
                }
                DismissOverlay();
                return;
            }

            // Page indicator, while the card is open: tapping a dot's slot
            // jumps to that page. One funnel for both shapes — the ask card
            // answers from the centred bottom row (GetIndicatorHitRect
            // switches geometry on DotsRowMode), every other card from the
            // classic right-edge column, exactly as before.
            if (CardShowing && !holding)
            {
                for (int i = 0; i < PageCount(); i++)
                {
                    if (GetIndicatorHitRect(i).Contains(e.Location))
                    {
                        SetPage(i);
                        return;
                    }
                }
            }

            if (suppressClickToggle)
            {
                suppressClickToggle = false;
                return;
            }

            // second tap on the fitting collapsed lyric line = advance a line
            if (pillLyricLine && !clicked && !holding && activeMode == IslandMode.Media &&
                (DateTime.Now - pillLyricTapAt).TotalMilliseconds <= 420 &&
                (DateTime.Now - pillLyricLastTapAt).TotalMilliseconds > 420)
            {
                pillLyricLastTapAt = DateTime.Now;
                AdvancePillLyric();
                return;
            }
            pillLyricLastTapAt = DateTime.Now;

            // The volume tile is a live control while it's up: speaker icon =
            // mute, track tap = set level. Brightness shows the same control
            // READ-ONLY (Windows gives no API to set brightness by percentage
            // on every panel), but clicks on it are swallowed all the same so
            // a HUD tap can never accidentally expand the card behind it.
            // A text notification is a two-tier object: the strip opens into the
            // banner, and pressing it again closes the banner back down. Handled
            // before the card toggle so a press can never expand the media card
            // underneath a popup the user is still reading.
            if (NotificationShowing)
            {
                notificationExpanded = !notificationExpanded;

                // Opening buys reading time. Closing hands the clock straight
                // back: an unconditional short hold, because the remaining
                // window from before the expand would leave the banner sitting
                // there for seconds the user has already finished reading.
                holdUntil = DateTime.Now.AddMilliseconds(notificationExpanded
                    ? Math.Max(NotifReadMs, (holdUntil - DateTime.Now).TotalMilliseconds)
                    : 1500);

                RefreshVisual();
                return;
            }

            if (DownloadHudActive)
            {
                DownloadCardClick(e.Location);
                RefreshVisual();
                return;
            }

            if (ToastHud)
            {
                if (!notificationExpanded)
                {
                    notificationExpanded = true;
                    holdUntil = DateTime.Now.AddMilliseconds(6500);
                }
                else if (replyEdit)
                {
                    if (ToastReplySendRect(PillWidth, Height).Contains(e.Location))
                    {
                        TrySendToastReply();
                        return;
                    }
                    replyEdit = false;       // tap off the strip: leave edit, keep card
                }
                else if (ToastReplyPillRect(PillWidth, Height).Contains(e.Location))
                {
                    replyEdit = true;
                    replyText = "";
                    holdUntil = DateTime.Now.AddSeconds(60);
                    try { Focus(); } catch { }
                }
                else if (ToastReplySendRect(PillWidth, Height).Contains(e.Location))
                {
                    TrySendToastReply();
                    return;
                }
                else
                {
                    holding = false;         // tap outside the pill: dismiss
                }
                RefreshVisual();
                return;
            }

            if (holding && (transientKind == TransientKind.Volume ||
                            transientKind == TransientKind.Brightness))
            {
                if (transientKind == TransientKind.Volume)
                {
                    if (GetHudIconRect().Contains(e.Location))
                    {
                        ToggleMute();
                        ShowVolumeHud(); // keep the tile alive while it's being used
                    }
                    else if (GetHudTrackRect().Contains(e.Location))
                        SetVolumeFromPoint(e.Location.X, GetHudTrackCoreRect());
                }
                return;
            }

            if (!clicked && !appSettings.MediaActivity && activeMode == IslandMode.Media)
            {
                SettingsRequested?.Invoke();
                return;
            }
            // Transport chip first — a hover-summoned button must win over
            // the generic expand/collapse under it.
            if (!clicked && !holding && waveHover &&
                GetWaveHitRect().Contains(e.Location) &&
                !string.IsNullOrWhiteSpace(mediaText))
            {
                // Same optimistic flip the expanded card's button uses — the
                // bead changes glyph the instant it is tapped; the OS session
                // event corrects it if the player disagreed.
                isPlaying = !isPlaying;
                basePosition = GetCurrentPosition();
                basePositionStamp = DateTime.Now;
                _ = mediaWatcher.TogglePlayPauseAsync();
                RefreshVisual();
                return;
            }

            // Tapping the artwork opens the app the media is playing from,
            // instead of expanding/collapsing the card. Works in the resting
            // pill and the peek alike — both draw the same left-edge thumbnail.
            if (activeMode == IslandMode.Media && !clicked
                && !string.IsNullOrWhiteSpace(sourceAppName)
                && GetCollapsedArtHitRect().Contains(e.Location))
            {
                TapArtwork();
                return;
            }
            // Expanded page content: the indicator handled above owns the
            // right strip; HandleExpandedClick keeps its hit-testing to the
            // active page so a tap in dead space collapses the card.
            // The progress page shares the media card's exact footprint —
            // its controls MUST be consulted before HandleExpandedClick, or
            // the media play/next hitzones answer through the card on top.
            if (clicked && activeMode == IslandMode.Download)
            {
                if (DownloadPageClick(e.Location))
                {
                    RefreshVisual();
                    return;
                }
                clicked = false;
                collapseAt = null;
                RefreshVisual();
                return;
            }
            if (CardShowing)
            {
                bool verdict = HandleExpandedClick(e.Location, e.Clicks);
                UiLastVerdict = $"clk({e.X},{e.Y}) expanded->{(verdict ? "handled" : "collapse-toggle")}";
                if (verdict) return;
            }
            clicked = !clicked;
            collapseAt = null;
            if (clicked && activeMode == IslandMode.Search)
            {
                // Opening the question card from the collapsed lens: start it
                // blank and put the caret in it, so typing works immediately.
                askText = "";
                ResetTranslate();
                BeginInvoke(new Action(() => Focus()));
            }
            RefreshVisual();
        }

        private void Form1_KeyDown(object? sender, KeyEventArgs e)
        {
                        // Permission card is keyboard-traversable: even if every mouse
            // path in the world went wrong, Enter/Space opens once and Esc
            // denies. (Also stops Enter from re-submitting a hidden ask.)
            if (pendingTool is { Tcs: { } kt })
            {
                if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)
                {
                    var ka = pendingTool; pendingTool = null;
                    toolChosenMsg = "\u2713  Opening " + (ka?.App ?? "app") + " \u2026";
                    toolChosenUntil = DateTime.Now.AddMilliseconds(1300);
                    kt.TrySetResult(1); RefreshVisual();
                    e.SuppressKeyPress = true; e.Handled = true; return;
                }
                if (e.KeyCode == Keys.Escape || e.KeyCode == Keys.Delete)
                {
                    var kb = pendingTool; pendingTool = null;
                    kb?.Tcs?.TrySetResult(0); RefreshVisual();
                    e.SuppressKeyPress = true; e.Handled = true; return;
                }
            }
            // ── ask bar editing keys (normal search-field semantics) ── only
            // while an ask editor owns the keyboard; everything else (Esc,
            // wheel, media) keeps routing exactly as before.
            if (AskSurfaceLive)
            {
                bool sh = (e.Modifiers & Keys.Shift) != 0;
                bool ct = (e.Modifiers & Keys.Control) != 0;
                bool ate = true;
                if (ct && e.KeyCode == Keys.A) AskSelectAll();
                else if (ct && e.KeyCode == Keys.C) AskCopySelection();
                else if (ct && e.KeyCode == Keys.X) { AskCopySelection(); if (AskHasSel()) AskDeleteSelection(); }
                else if (ct && e.KeyCode == Keys.V) AskPaste();
                else if (e.KeyCode == Keys.Left) AskMoveCaret(-1, sh);
                else if (e.KeyCode == Keys.Right) AskMoveCaret(1, sh);
                else if (e.KeyCode == Keys.Home) AskJumpCaret(0, sh);
                else if (e.KeyCode == Keys.End) AskJumpCaret(askText.Length, sh);
                else if (e.KeyCode == Keys.Delete) AskForwardDelete();
                else ate = false;
                if (ate)
                {
                    e.SuppressKeyPress = true; e.Handled = true;
                    RefreshVisual();
                    return;
                }
            }
if (e.KeyCode != Keys.Escape) return;

            if (plannerEditing)
            {
                plannerEditing = false; plannerText = "";
                RefreshVisual();
                e.Handled = true;
                return;
            }
            // Esc closes the open language list before it closes the panel
            if (translateMode && transPick > 0)
            {
                transPick = 0; RefreshVisual();
                e.Handled = true;
                return;
            }
            // Esc leaves the TRANSLATE panel first — going back to the ask
            // bar, not closing the card the panel lives in.
            if (translateMode)
            {
                ResetTranslate();
                transAnimAt = DateTime.Now; transAnimOpen = false;
                transGhostUntil = DateTime.Now.AddMilliseconds(
                    MotionOn && !SysMotionReduced ? GenieMsClose : 0);
                StartGeniePump();
                RefreshVisual();
                e.Handled = true;
                return;
            }
            // Esc with a chat thread open retires the CONVERSATION first —
            // the card stays, the bar comes back, ready for the next question.
            if (assistantActive && askText.Length == 0 &&
                activeMode == IslandMode.Search && clicked)
            {
                assistantActive = assistantBusy = false;
                assistantQuestion = assistantAnswer = assistantError = "";
                assistantSeq++;
                AskClearCaretState();
                AskResetConversation();   // retire = the log starts fresh
                RefreshVisual();
                e.Handled = true;
                return;
            }
            if (ToastHud && replyEdit)
            {
                replyEdit = false;
                replyText = "";
                RefreshVisual();
                e.Handled = true;
                return;
            }
            if (overlay != OverlayKind.None)
            {
                DismissOverlay();
            }
            else if (DownloadHudActive)
            {
                holding = false;
                RefreshVisual();
            }
            else if (ToastHud)
            {
                holding = false;
                RefreshVisual();
            }
            else if (NotificationShowing && notificationExpanded)
            {
                // One press per layer: Esc closes the banner, a second closes
                // the notification itself.
                notificationExpanded = false;
                holdUntil = DateTime.Now.AddMilliseconds(1500);
                RefreshVisual();
            }
            else
            {
                clicked = false;
                collapseAt = null;

                // Esc off the media card takes the extension with it — an
                // off-screen list has nothing to refresh.
                CloseQueueExtension();
                CloseLyricsPanel();

                hoveredQueueRow = -1;
                RefreshVisual();
            }

            e.Handled = true;
        }

        private bool HandleExpandedClick(Point point, int clicks = 1)
        {
            // The calendar page owns its own taps now (day select, note
            // strip) — and ONLY ever handles its own: routing first keeps
            // media control zones from answering calendar taps.
            if (activeMode == IslandMode.Planner)
                return HandlePlannerClick(point);

            if (activeMode == IslandMode.Today)
            {
                // The weather block's refresh button is this page's only
                // control; it pulls a new reading (which re-geocodes too, so
                // a freshly typed city shows without waiting 15 minutes).
                if (GetWeatherRefreshRect().Contains(point))
                {
                    FlashControl(5);
                    todayFeed?.InvalidateWeather();
                    todayFeed?.Tick();
                    return true;
                }
                return false; // anywhere else — tap falls through to collapse
            }

            // Search card: a tap on it is how you aim your typing at it, not
            // how you close it. Esc (or Enter) leaves; a stray click stays,
            // like clicking into any text field. The ask-surface controls
            // (bar circles, translate panel) answer BEFORE the focus rule.
            if (activeMode == IslandMode.Search)
            {
                // the surface's own controls (circles, panel wells) answer
                // first; in every case the tap also aims the keyboard here,
                // exactly like clicking into a real field
                HandleAskSurfaceClick(point, clicks);
                BeginInvoke(new Action(() => Focus()));
                return true;
            }

            // Volume strip live at the card's foot: icon mutes, track sets.
            // With the extension open it rides up under the list, so its
            // top edge is where the extension ends.
            if (ShowVolumeStrip)
            {
                int stripTop = queueOpen ? QueueCardHeight() : lyricsOpen ? LyricCardHeight() : fullSize.Height;
                if (HandleVolumeStripClick(point, stripTop))
                    return true;
            }

            // Same clamp as DrawExpandedMedia's controlsY, so hit-testing
            // matches the drawn positions (the media card's controls are
            // pinned to the base-card height).
            int y = Math.Min(Height, fullSize.Height) - 25;
            int center = PillWidth / 2;
            int spread = Math.Clamp((PillWidth - 170) / 2, 26, 72);

            // Big album art in the card: tapping it switches to the next
            // live player (or opens the app when there's only one).
            // Same rect DrawExpandedMedia paints into.
            if (new Rectangle(20, 24, 72, 72).Contains(point) &&
                !string.IsNullOrWhiteSpace(sourceAppName))
            {
                TapArtwork();
                return true;
            }

            if (new Rectangle(14, y - 24, 55, 48).Contains(point))
            {
                ToggleQueuePanel();
                FlashControl(0);
                return true;
            }

            if (queueOpen && HandleQueueClick(point))
                return true;

            if (lyricsOpen && HandleLyricsClick(point))
                return true;

            if (new Rectangle(center - spread - 24, y - 24, 48, 48).Contains(point))
            {
                FlashControl(1);
                _ = mediaWatcher.PreviousAsync();
                return true;
            }
            if (new Rectangle(center - 28, y - 28, 56, 56).Contains(point))
            {
                // Flip immediately instead of waiting for the OS media session
                // to round-trip back a PlaybackInfoChanged event — that hop can
                // take a noticeable moment, which is what was reading as a long
                // delay on the button. The real event still corrects this if
                // the source app disagrees (e.g. it refuses to toggle).
                isPlaying = !isPlaying;
                basePosition = GetCurrentPosition();
                basePositionStamp = DateTime.Now;
                FlashControl(2);
                _ = mediaWatcher.TogglePlayPauseAsync();
                return true;
            }
            if (new Rectangle(center + spread - 24, y - 24, 48, 48).Contains(point))
            {
                FlashControl(3);
                _ = mediaWatcher.NextAsync();
                return true;
            }
            if (new Rectangle(PillWidth - 82, y - 24, 55, 48).Contains(point))
            {
                if (mediaWatcher.ActiveSessionCount >= 2)
                {
                    // Second live player appeared: this slot is now "open the
                    // playing app", and shuffle keeps its real state for when
                    // only one player is left.
                    FlashControl(4);
                    OpenSourceApp();
                    return true;
                }

                // 15 (mapping): a TAP means lyrics — what the pill has always
                // done. A 500 ms HOLD is the mic speaking its real name: the
                // manual live-transcription card (again to stop & save).
                FlashControl(4);
                if (ctrlDownIndex == 4 &&
                    (DateTime.Now - ctrlDownAt).TotalMilliseconds >= 500 &&
                    (Math.Abs(point.X - ctrlDownPt.X) + Math.Abs(point.Y - ctrlDownPt.Y)) <= 12)
                    ToggleManualTranscription();
                else ToggleLyricsPanel();
                return true;
            }

            Rectangle progressArea = GetProgressHitArea();
            if (progressArea.Contains(point) &&
                trackDuration > TimeSpan.Zero)
            {
                float fraction = Math.Clamp(
                    (point.X - progressArea.Left) / (float)progressArea.Width, 0f, 1f);
                _ = mediaWatcher.SeekAsync(TimeSpan.FromSeconds(
                    trackDuration.TotalSeconds * fraction));
                return true;
            }
            return false;
        }

        // Shared by both card pages' hit-testing mirrors of DrawVolumeStrip's
        // geometry, so mute/set land exactly where they look.
        private bool HandleVolumeStripClick(Point point, int stripTop)
        {
            if (point.Y < stripTop || point.Y > stripTop + VolumeStripHeight) return false;

            hoveredQueueRow = -1; // a strip press is not a row press
            Rectangle sIcon = GetStripIconRect(stripTop);
            sIcon.Inflate(6, 6);
            Rectangle sTrack = GetStripTrackRect(PillWidth, stripTop);
            sTrack.Inflate(0, 12);

            if (sIcon.Contains(point)) ToggleMute();
            else if (sTrack.Contains(point)) SetVolumeFromPoint(point.X, sTrack);
            return true; // the strip owns its row, always
        }

        // Marks a control as just-pressed so DrawExpandedMedia can give it an
        // immediate visual flash, independent of how long the real action
        // (which may involve an OS round-trip) takes to actually complete.
        int ctrlDownIndex = -1;
        Point ctrlDownPt;
        DateTime ctrlDownAt = DateTime.MinValue;

        // Long-press of the mic: open the call tape manually (or close it:
        // the same card decline path saves the transcript exactly like a
        // real hang-up would).
        void ToggleManualTranscription()
        {
            if (overlay == OverlayKind.Call || txActive)
            {
                DismissOverlay();
                return;
            }
            ShowIncomingCall("Transcription", null, onAccept: () => { }, onDecline: () => { }, provider: "Manual tape", startExpanded: true);
        }

        volatile WasapiCapture? micSync;
        bool MicLive => micSync != null;

        private void FlashControl(int controlIndex)
        {
            pressedControl = controlIndex;
            pressedAt = DateTime.Now;
            RefreshVisual();
        }

        // Every press answers in full on the DOWN: card-open, control flash,
        // volume grab. The old path answered on CLICK — after the finger
        // lifted — and that half-beat was the whole "disconnect".
        private void Form1_MouseDown(object? sender, MouseEventArgs e)
        {
            UiEvDowns++;
            if (e.Button != MouseButtons.Left) return;
            if (pendingTool != null)
            {
                toolPressed = ToolHit(e.Location);
                if (toolPressed >= 0) { RefreshVisual(); return; }
            }
            else toolPressed = -1;

            // ── ASK-EDITOR PRESS ── a press inside a text zone arms a real
            // drag: the pointer walks the caret and selects glyphs under it,
            // exactly like any field. The click that follows the release is
            // suppressed, so the selection it drew is never overwritten.
            if (AskSurfaceLive && !assistantActive &&
                ((askLineRect.Width > 0 && askLineRect.Contains(e.Location)) ||
                 (translateMode && transInRect.Width > 0 && transInRect.Contains(e.Location))))
            {
                askDragging = true; askDragMoved = false;
                askDragStart = e.Location;
                int i0 = AskIndexFromX(e.Location.X);
                askSelAnchor = i0; askCaret = i0;
                FocusAskCaret();
                Capture = true;
                RefreshVisual();
                return;
            }

            if (CardShowing && activeMode == IslandMode.Media && trackDuration > TimeSpan.Zero)
            {
                Rectangle hitArea = GetProgressHitArea();
                if (hitArea.Contains(e.Location))
                {
                    draggingProgress = true;              // scrub: 1:1 from this frame
                    suppressClickToggle = true;
                    Capture = true;
                    PreviewSeek(e.X);
                    return;
                }
            }

            if (CardShowing)
            {
                int stripTop = queueOpen ? QueueCardHeight() : lyricsOpen ? LyricCardHeight() : fullSize.Height;
                Rectangle sTrack = GetStripTrackRect(PillWidth, stripTop);
                sTrack.Inflate(0, 12);
                if (ShowVolumeStrip && e.Location.Y >= stripTop && sTrack.Contains(e.Location))
                {
                    draggingVolumeStrip = true;           // volume follows the drag live
                    suppressClickToggle = true;
                    Capture = true;
                    SetVolumeFromPoint(e.X, sTrack);
                    return;
                }
            }

            if (CardShowing && activeMode == IslandMode.Media)
            {
                int y = Math.Min(Height, fullSize.Height) - 25;
                int center = PillWidth / 2;
                int spread = Math.Clamp((PillWidth - 170) / 2, 26, 72);
                ctrlDownIndex = -1;
                if (new Rectangle(14, y - 24, 55, 48).Contains(e.Location)) ctrlDownIndex = 0;
                else if (new Rectangle(center - spread - 24, y - 24, 48, 48).Contains(e.Location)) ctrlDownIndex = 1;
                else if (new Rectangle(center - 28, y - 28, 56, 56).Contains(e.Location)) ctrlDownIndex = 2;
                else if (new Rectangle(center + spread - 24, y - 24, 48, 48).Contains(e.Location)) ctrlDownIndex = 3;
                else if (new Rectangle(PillWidth - 82, y - 24, 55, 48).Contains(e.Location)) ctrlDownIndex = 4;
                if (ctrlDownIndex >= 0) { ctrlDownAt = DateTime.Now; ctrlDownPt = e.Location; FlashControl(ctrlDownIndex); }
                // 7. SPATIAL CONSISTENCY: remember where this press sat, so
                // an upward drag can take the card back down the SAME path it
                // came up. Intent test lives in MouseMove; a plain click of
                // the card background still closes as it always has.
                pillDragAnchor = e.Location;
                pillDragPrev = e.Location;
                pillDragStamp = DateTime.Now;
                pillDragVel = 0f;
                pillDragStartedOpen = true;
                return;
            }

            if (!CardShowing && overlay == OverlayKind.None && !ShowWelcome && !holding && !ToastHud)
            {
                // The hover-summoned transport bead is a real button: a press
                // on it pauses/resumes on the DOWN and claims the gesture -
                // previously the pill's press-expand path swallowed it whole.
                if (waveHover && !string.IsNullOrWhiteSpace(mediaText) &&
                    GetWaveHitRect().Contains(e.Location) && Height >= 40)
                {
                    isPlaying = !isPlaying;
                    basePosition = GetCurrentPosition();
                    basePositionStamp = DateTime.Now;
                    _ = mediaWatcher.TogglePlayPauseAsync();
                    suppressClickToggle = true;
                    pillDragAnchor = e.Location;
                    RefreshVisual();
                    return;
                }
                // The answer to the press is immediate (veil + capture), but
                // what it MEANS waits 110 ms: move first = pull-to-open with
                // the finger; stay still = the press-expand (fires from the
                // animation timer or the release, whichever comes first).
                pillPressFlashAt = DateTime.Now;
                pillPendingPress = true;
                pillDragStartedOpen = false;
                pillPendingAt = DateTime.Now;
                pillDragAnchor = e.Location;
                pillDragPrev = e.Location;
                pillDragVel = 0f;
                suppressClickToggle = true;               // follow-up click must not flip anything
                RefreshVisual();
                return;
            }
        }

        private void Form1_MouseUp(object? sender, MouseEventArgs e)
        {
            // an editor drag ends as a selection, never as a click: swallow
            // the follow-up MouseClick so the caret is not re-parked
            if (askDragging)
            {
                askDragging = false;
                Capture = false;
                if (askDragMoved && AskSelEnd() != AskSelStart()) suppressClickToggle = true;
                askDragMoved = false;
                RefreshVisual();
                return;
            }
            if (pendingTool != null && toolPressed >= 0)
            {
                int up = ToolHit(e.Location);
                toolPressed = -1;
                if (up >= 0)
                {
                    ResolveToolChoice(up, "mouse");
                    toolUpConsumed = true;   // the follow-up click must not cancel
                    RefreshVisual();
                    return;
                }
                RefreshVisual();
            }
            if (draggingPill)
            {
                draggingPill = false;
                Capture = false;
                suppressClickToggle = true;               // the release is the gesture, not a click
                // 6. DON'T snap to the nearest boundary — snap to the nearest
                // boundary of WHERE THE THROW IS GOING: project the decay
                // tail from the live value, then choose pill/card around that
                // landing point. 100 px/s at half-travel still closes;
                // 380 px/s at a tenth of travel still opens.
                float v = pillDragVel;
                float landing = morphH.X + Project(v);
                bool goOpen = landing >= (46f + fullSize.Height) / 2f;
                clicked = goOpen;
                collapseAt = null;
                if (goOpen && activeMode == IslandMode.Search)
                { askText = ""; BeginInvoke(new Action(() => Focus())); }
                // ── VELOCITY HANDOFF ── the springs catch the finger exactly
                // where it let go. Heights take the raw pointer velocity; the
                // width gets the SAME fractional rate (v normalized by each
                // axis' span) so the two decomposed axes never corner-cut out
                // of step with each other.
                float hSpan = fullSize.Height - 46f, wSpan = fullSize.Width - 283f;
                morphH.Impart(v);
                morphW.Impart(hSpan > 1f ? v * wSpan / hSpan : 0f);
                RefreshVisual();
                return;
            }
            if (pillPendingPress)
            {
                pillPendingPress = false;                 // quick tap: fire the press-expand now
                OpenCardOnPress();
                return;
            }
            pillDragStartedOpen = false;                  // a card click that never dragged stays on the old path
            if (draggingVolumeStrip)
            {
                draggingVolumeStrip = false;
                Capture = false;
                suppressClickToggle = true;   // a finished drag is not a click
                return;
            }
            if (!draggingProgress) return;

            draggingProgress = false;
            Capture = false;
            PreviewSeek(e.X);
            _ = mediaWatcher.SeekAsync(basePosition);
        }

        private void Form1_MouseMove(object? sender, MouseEventArgs e)
        {
            UiEvMoves++;
            // live word-picking while an editor press is held down
            if (askDragging)
            {
                int ci = AskIndexFromX(e.Location.X);
                if (ci != askCaret) { askCaret = ci; RefreshVisual(); }
                if (!askDragMoved &&
                    (Math.Abs(e.X - askDragStart.X) > 3 || Math.Abs(e.Y - askDragStart.Y) > 3))
                    askDragMoved = true;
                return;
            }
            if (pendingTool != null)
            {
                int th = ToolHit(e.Location);
                if (th != toolHover) { toolHover = th; RefreshVisual(); }
            }
            else if (toolHover != -1) toolHover = -1;
            UpdateHoverState();
            UpdateWaveHover(e.Location);
            if (draggingProgress)
                PreviewSeek(e.X);
            else if (draggingVolumeStrip)
            {
                // 1:1 the whole way — never just at the end
                int stripTop = queueOpen ? QueueCardHeight() : lyricsOpen ? LyricCardHeight() : fullSize.Height;
                SetVolumeFromPoint(e.X, GetStripTrackRect(PillWidth, stripTop));
            }
            else if (!draggingPill && Math.Abs(e.Y - pillDragAnchor.Y) >= DragIntentPx &&
                     (pillPendingPress || pillDragStartedOpen))
            {
                // 8 px of truth: the finger takes the wheel. From the pill a
                // pull-down opens; from the card a push-up closes — same
                // curve, same path, opposite journeys (7.).
                draggingPill = true;
                pillPendingPress = false;
                Capture = true;
                suppressClickToggle = true;              // now a drag is never also a click
                pillDragStamp = DateTime.Now;
                pillDragPrev = e.Location;
            }
            if (draggingPill)
            {
                DateTime nowP = DateTime.Now;
                double dtMs = (nowP - pillDragStamp).TotalMilliseconds;
                if (dtMs > 0.5)
                {
                    float inst = (e.Y - pillDragPrev.Y) / (float)dtMs * 1000f;   // px/s
                    pillDragVel = Math.Clamp(pillDragVel * 0.6f + inst * 0.4f, -2400f, 2400f);
                    pillDragStamp = nowP;
                    pillDragPrev = e.Location;
                }
                // 1:1 with Apple's decelerating drag curve, applied to the
                // PROGRESS of whichever path we're on — a pull-down from 0
                // and a push-up from 1 trace mirror images of the same ride.
                float raw = (e.Y - pillDragAnchor.Y) / (float)PillPullPx;
                float over = 0f;
                float p = pillDragStartedOpen
                    ? MathF.Min(raw, 1f)                      // open path: 0 (pill) → 1 (card)
                    : Math.Clamp(1f + raw, 0f, 1f);           // close path: 1 (card) → 0 (pill)
                p = 1f - (1f - Math.Max(0f, p)) * (1f - Math.Max(0f, p)) * (1f - Math.Max(0f, p));
                if (pillDragStartedOpen && raw > 1f)
                    over = Rubberband((raw - 1f) * PillPullPx) / (fullSize.Height - 46f);
                float h = p + over, wcw = over > 0f ? 1f : p;   // width stops at the card's own
                morphH.Place(46f + (fullSize.Height - 46f) * h);
                morphW.Place(283f + (fullSize.Width - 283f) * wcw);
                RefreshVisual();
            }
        }

        private Rectangle GetProgressHitArea()
        {
            Rectangle track = GetProgressTrackRect();
            return new Rectangle(track.X, track.Y - 12, track.Width, 28);
        }

        private Rectangle GetProgressTrackRect()
        {
            const int edgePadding = 18;
            const int timeWidth = 40;
            const int timeGap = 9;
            int left = edgePadding + timeWidth + timeGap;
            int width = Math.Max(40, PillWidth - left * 2);
            return new Rectangle(left, 108, width, 4);
        }

        private void PreviewSeek(int x)
        {
            Rectangle area = GetProgressHitArea();
            float fraction = Math.Clamp((x - area.Left) / (float)area.Width, 0f, 1f);
            basePosition = TimeSpan.FromSeconds(trackDuration.TotalSeconds * fraction);
            basePositionStamp = DateTime.Now;
            RefreshVisual();
        }

        private void Form1_FormClosing(object? sender, FormClosingEventArgs e)
        {
            // ISSUE #2: hand the global hotkey back to Windows
            try { if (HotkeyAvailable && IsHandleCreated) UnregisterHotKey(Handle, HotkeySummonId); }
            catch { }
            animationTimer.Stop();
            if (pumpId != 0) { try { timeKillEvent(pumpId); } catch { } pumpId = 0; }
            hoverTimer?.Stop();
            hoverTimer?.Dispose();
            hoverTimer = null;
            caretTimer?.Stop(); caretTimer?.Dispose(); caretTimer = null;
            geniePump?.Stop(); geniePump?.Dispose(); geniePump = null;
            volumePollTimer.Stop();
            audioPollTimer.Stop();
            batteryTimer.Stop();
            queuePollTimer.Stop();
            spotifyQueue.StatusChanged -= OnSpotifyQueueStatusChanged;
            NetworkChange.NetworkAvailabilityChanged -= NetworkAvailabilityChanged;
            StopMicSync();
            notificationWatcher.NotificationReceived -= NotificationReceived;
            notificationWatcher.Dispose();
            toastCatcher?.Dispose();
            if (brightnessNotificationHandle != IntPtr.Zero)
            {
                UnregisterPowerSettingNotification(brightnessNotificationHandle);
                brightnessNotificationHandle = IntPtr.Zero;
            }
            trayIcon.Visible = false;
            trayIcon.Dispose();
            islandMenu?.Dispose();
            quickMenu?.Dispose();   // the notch right-click menu was created
                                    // lazily and never owned a disposal site
            mediaWatcher.Stop();
            spotifyQueue.Dispose();
            lyrics.Clear();   // drops this track's lines; the shared HttpClient stays
            lyricWantedPx = 0; lyricPillNeededPx = 0;
            toastAppIcon?.Dispose();
            skyCache?.Dispose(); skyCache = null; skyCacheKey = "";

            foreach (var item in queueItems)
                item.Art?.Dispose();
            albumArtBox.Image?.Dispose();
            appIconBadge.Image?.Dispose();
            callerAvatar?.Dispose();
            replyAvatar?.Dispose();
            fullTitleFont.Dispose();
            fullArtistFont.Dispose();
            fullTimeFont.Dispose();
            fullOutputFont.Dispose();

            frameBuffer?.Dispose();
            frameBuffer = null!;

            // Teardown runs on the audio worker in queue order (the capture
            // stop above already posted itself there), then the thread retires.
            ComWorker.Post(() =>
            {
                var d = device; device = null;
                if (d != null)
                {
                    try { d.AudioEndpointVolume.OnVolumeNotification -= OnVolumeChanged; } catch { }
                    try { d.Dispose(); } catch { }
                }
                try { loopbackCapture?.StopRecording(); loopbackCapture?.Dispose(); }
                catch { }
                loopbackCapture = null;
            });
            ComWorker.Shutdown();
        }

        private void SetupMuteListener()
        {
            RefreshDefaultAudioDevice(false);
        }

        private void RefreshDefaultAudioDevice(bool announce)
        {
            // Re-hook the default render endpoint entirely on the audio
            // worker: enumerating, creating and reading a device are each a
            // cross-process RPC, and any one of them can hold for seconds
            // while Windows negotiates with Bluetooth. The pump's only
            // contact is the BeginInvoke of whatever card should show.
            // Claim-and-release used to run on the UI thread here (a
            // `device = null` pluck out from under the worker, racing a second
            // refresh into an orphan MMDevice nobody unsubscribed or disposed).
            // Now everything touching `device` happens inside ONE queued
            // worker action, serialised against every other device access.
            string previousName = audioOutputName;
            bool wantAnnounce = announce;
            ComWorker.Post(() =>
            {
                MMDevice? old = Interlocked.Exchange(ref device, null);
                if (old != null)
                {
                    try { old.AudioEndpointVolume.OnVolumeNotification -= OnVolumeChanged; } catch { }
                    try { old.Dispose(); } catch { }
                }

                MMDevice? next = null;
                string name = "";
                string id = "";
                try
                {
                    using var enumerator = new MMDeviceEnumerator();
                    next = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    name = next.FriendlyName ?? "";
                    id = next.ID;
                    next.AudioEndpointVolume.OnVolumeNotification += OnVolumeChanged;
                }
                catch { next = null; }

                Interlocked.Exchange(ref device, next);
                if (id.Length > 0) lastDefaultRenderId = id;
                audioOutputName = name;
                // The first ~1.5 s after an endpoint swap, volume deltas are
                // the SWITCH talking, not the user - re-learn the new device's
                // baseline silently instead of popping over the device card.
                volumeSuppressUntil = DateTime.Now.AddMilliseconds(1500);
                lastPolledVolume = -1f;
                audioLevelCache = -1f;

                if (!wantAnnounce || !appSettings.DeviceChanges) return;
                if (string.IsNullOrWhiteSpace(name) ||
                    string.Equals(previousName, name, StringComparison.OrdinalIgnoreCase)) return;

                string lowered = name.ToLowerInvariant();
                bool headphones = lowered.Contains("headphone") || lowered.Contains("earbud") ||
                    lowered.Contains("airpod") || lowered.Contains("buds") ||
                    lowered.Contains("galaxy buds") || lowered.Contains("pixelbud") ||
                    lowered.Contains("sony") || lowered.Contains("bose") ||
                    lowered.Contains("jbl") || lowered.Contains("sennheiser");
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (headphones)
                            // AirPods-style: the DEVICE'S name is the headline,
                            // "Connected" the kicker, earbud glyph spinning behind.
                            ShowSystemActivity(name, "Connected", TransientKind.DeviceAudio, 3400);
                        else
                            ShowSystemActivity("Audio Connected", name, TransientKind.Device, 3200);
                    }));
                }
                catch { }
            });
        }

        private const int WM_DEVICECHANGE = 0x0219;
        private const int WM_POWERBROADCAST = 0x0218;
        private const int PBT_POWERSETTINGCHANGE = 0x8013;
        private const int DBT_DEVICEARRIVAL = 0x8000;
        private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
        private const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0;
        private static readonly Guid VideoBrightnessSetting =
            new Guid("8FFEE2C6-2D01-46BE-ADB9-398ADDC5B4FF");

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct PowerBroadcastSetting
        {
            public Guid PowerSetting;
            public uint DataLength;
            public byte Data;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr RegisterPowerSettingNotification(
            IntPtr recipient, ref Guid powerSettingGuid, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterPowerSettingNotification(IntPtr handle);

        private void RegisterBrightnessNotifications()
        {
            if (brightnessNotificationHandle != IntPtr.Zero) return;
            try
            {
                Guid setting = VideoBrightnessSetting;
                brightnessNotificationHandle = RegisterPowerSettingNotification(
                    Handle, ref setting, DEVICE_NOTIFY_WINDOW_HANDLE);
            }
            catch
            {
                brightnessNotificationHandle = IntPtr.Zero;
            }
        }

        // ISSUE #3: Windows sent WM_DPICHANGED (PerMonitorV2 is declared) and
        // nothing listened — crossing to a different-scale monitor left the
        // island sized for the old one until restart. Re-run the whole
        // geometry pass on the change.
        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            try
            {
                anchorScreen = Screen.FromHandle(Handle);
                RepositionWindow();
                targetSize = sizeAnimationStart = DecideTargetSize();
                morphW.Place(targetSize.Width);
                morphH.Place(targetSize.Height);
                ApplyExactWindowSize(targetSize);
                WatchdogLog($"DPI changed {e.DeviceDpiOld}→{e.DeviceDpiNew}: re-laid out");
            }
            catch (Exception ex) { CrashNote("OnDpiChanged", ex); }
            RefreshVisual();
        }

        // ISSUE #1: is the foreground window an exclusive fullscreen one?
        // QUNS_BUSY(3)/D3D fullscreen(4)/presentation(5) answers for the well-
        // behaved cases; a borderless window covering its whole monitor
        // answers for the rest (players, some capture apps).
        bool FullscreenForegroundNow()
        {
            try
            {
                if (SHQueryUserNotificationState(out int st) == 0 &&
                    (st == 3 || st == 4 || st == 5)) return true;
                IntPtr h = GetForegroundWindow();
                if (h == IntPtr.Zero || h == Handle) return false;
                if (!GetWindowRect(h, out RECT wr)) return false;
                var b = Screen.FromHandle(h).Bounds;
                return wr.Left <= b.Left && wr.Top <= b.Top &&
                       wr.Right >= b.Right && wr.Bottom >= b.Bottom;
            }
            catch { return false; }
        }

        static void CrashNote(string where, Exception ex)
        {
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "MyDynamicIsland"));
            }
            catch { }
            WatchdogLog(where + " failed: " + (ex?.Message ?? "?"));
        }

        protected override void WndProc(ref Message m)
        {
            // ISSUE #2: WM_HOTKEY — the global summon.
            if (m.Msg == 0x0312 && m.WParam.ToInt64() == HotkeySummonId)
            {
                SummonIsland();
                m.Result = IntPtr.Zero;
                return;
            }
            // Two-finger horizontal on the resting pill = next/previous.
            // Consumed before base so no other path ever sees it.
            if (m.Msg == WM_MOUSEHWHEEL)
            {
                int hd = unchecked((short)((m.WParam.ToInt64() >> 16) & 0xFFFF));
                if (hd != 0 && PillGesturesLive)
                {
                    HandlePillHorizontal(hd);
                    m.Result = IntPtr.Zero;
                    return;
                }
            }

            base.WndProc(ref m);

            if (appSettings.BrightnessChanges && m.Msg == WM_POWERBROADCAST &&
                m.WParam.ToInt32() == PBT_POWERSETTINGCHANGE &&
                m.LParam != IntPtr.Zero && IsHandleCreated && !IsDisposed)
            {
                try
                {
                    var setting = Marshal.PtrToStructure<PowerBroadcastSetting>(m.LParam);
                    if (setting.PowerSetting == VideoBrightnessSetting && setting.DataLength >= 1)
                    {
                        // Percentage in, sun-slider HUD out - the same
                        // icon+bar control as volume, no text anywhere.
                        float lvl = Math.Clamp(setting.Data / 100f, 0f, 1f);
                        brightnessTargetLevel = lvl;
                        if (brightnessShownLevel < 0f) brightnessShownLevel = lvl; // snap the first time
                        ShowSystemActivity("Brightness", "", TransientKind.Brightness, 1900);
                    }
                }
                catch
                {
                }
                return;
            }

            if (!appSettings.DeviceChanges || m.Msg != WM_DEVICECHANGE || !IsHandleCreated || IsDisposed) return;

            int change = m.WParam.ToInt32();
            if (change != DBT_DEVICEARRIVAL && change != DBT_DEVICEREMOVECOMPLETE) return;
            if ((DateTime.Now - lastDeviceChangeAt).TotalMilliseconds < 900) return;
            lastDeviceChangeAt = DateTime.Now;

            // IsHandleCreated/!IsDisposed above and this call are two separate
            // acts — closing from the tray mid-event threw
            // InvalidOperationException right inside WndProc. Sibling
            // marshalling sites wrap; this one now does too.
            try
            {
                BeginInvoke(new Action(async () =>
                {
                    await Task.Delay(650);
                    string before = audioOutputName;
                    bool arrival = change == DBT_DEVICEARRIVAL;
                    RefreshDefaultAudioDevice(arrival);
                    // Queue order guarantees this runs AFTER the re-hook: when the
                    // friendly name did NOT change, this is the generic card; a
                    // name change already announced itself from the worker.
                    ComWorker.Post(() =>
                    {
                        if (!appSettings.DeviceChanges) return;
                        if (!string.Equals(before, audioOutputName, StringComparison.OrdinalIgnoreCase)) return;
                        try
                        {
                            BeginInvoke(new Action(() => ShowSystemActivity(
                                arrival ? "Device Connected" : "Device Disconnected",
                                arrival ? "Windows detected a new device" : "A Windows device was removed",
                                TransientKind.Device, 2600)));
                        }
                        catch { }
                    });
                }));
            }
            catch { }
        }

        private void OnVolumeChanged(AudioVolumeNotificationData data)
        {
            // Fires reliably for mute toggles on practically every device.
            // Plain volume changes reach us through VolumePollTick instead.
            // COM raises this on its own RPC thread — caches here, pixels in
            // the marshaled hop below.
            audioMuteCache = data.Muted;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    textLabel.Text = data.Muted ? "Muted" : "Unmuted";
                    ShowVolumeHud();
                }));
            }
            catch { }
        }

        // The volume HUD — shown for mute AND plain level changes. If the card
        // is already expanded, it grows in as a strip at the bottom; otherwise
        // the pill swells into the wider/taller volume tile. Both spring back
        // down automatically when the HUD times out.
        private void ShowVolumeHud()
        {
            // A tile already on screen means the user is USING it - refresh
            // that freely. The suppression window and any other system
            // activity mid-flight only gate NEW volume pops.
            bool alreadyShowingVolume = holding && transientKind == TransientKind.Volume;
            if (!alreadyShowingVolume)
            {
                if (DateTime.Now < volumeSuppressUntil) { lastPolledVolume = -1f; return; }
                if (holding) return; // another system activity owns the notch right now
            }

            transientKind = TransientKind.Volume;

            if (CardShowing)
            {
                // Whichever page is open, the strip grows under it — the card
                // never swaps out from under a volume change in progress.
                volumeStripUntil = DateTime.Now.AddMilliseconds(VolumeHudMs);
                RefreshVisual();
                return;
            }

            holding = true;
            holdUntil = DateTime.Now.AddMilliseconds(VolumeHudMs);
            collapseAt = null;
            RefreshVisual();
        }

        // 250 ms poller: the one thing OnVolumeChanged can't be trusted to
        // deliver is plain slider movement (device-dependent), so we read the
        // real master volume ourselves and announce any delta.
        private void VolumePollTick(object? sender, EventArgs e)
        {
            // 250 ms poller: the one thing OnVolumeChanged can't be trusted
            // to deliver is plain slider movement (device-dependent). The read
            // is a cross-process RPC, so it runs on the audio worker now; the
            // pump only ever gets the answer to act on.
            if (Interlocked.CompareExchange(ref volPollBusy, 1, 0) != 0) return;
            ComWorker.Post(() =>
            {
                var dev = device;
                try
                {
                    if (dev == null) return;
                    float level = dev.AudioEndpointVolume.MasterVolumeLevelScalar;
                    bool mute = dev.AudioEndpointVolume.Mute;
                    audioLevelCache = level;
                    audioMuteCache = mute;

                    bool haveBaseline = lastPolledVolume >= 0f;
                    bool levelMoved = haveBaseline && Math.Abs(level - lastPolledVolume) > 0.005f;
                    bool muteMoved = haveBaseline && mute != lastPolledMute;
                    lastPolledVolume = level;
                    lastPolledMute = mute;

                    if (levelMoved || muteMoved)
                        try { BeginInvoke(new Action(ShowVolumeHud)); } catch { }
                }
                catch
                {
                    // Device swap in flight — RefreshDefaultAudioDevice re-hooks.
                    lastPolledVolume = -1f;
                }
                finally { Interlocked.Exchange(ref volPollBusy, 0); }
            });
        }

        // The reliable "earbuds connected/disconnected" signal: whatever the
        // default render endpoint IS right now, compared to what we last saw.
        // Bluetooth dongles, USB docks, 3.5mm jack - all flip this.
        private void AudioDefaultPollTick(object? sender, EventArgs e)
        {
            // The reliable "earbuds connected/disconnected" signal: whatever
            // the default render endpoint IS right now, compared to what we
            // last saw. Enumeration + the ID read are RPCs — worker thread.
            if (Interlocked.CompareExchange(ref audioDefBusy, 1, 0) != 0) return;
            ComWorker.Post(() =>
            {
                try
                {
                    using var enumerator = new MMDeviceEnumerator();
                    using var endpoint = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    string id = endpoint.ID;

                    if (lastDefaultRenderId == null) { lastDefaultRenderId = id; return; }
                    if (string.Equals(lastDefaultRenderId, id, StringComparison.Ordinal)) return;

                    lastDefaultRenderId = id;
                    if (!appSettings.DeviceChanges) return;
                    RefreshDefaultAudioDevice(true); // announces only if the NAME changed
                }
                catch
                {
                    // Transient COM hiccup mid-unplug - the next tick settles it.
                }
                finally { Interlocked.Exchange(ref audioDefBusy, 0); }
            });
        }

        // Wifi on/off the user actually PERFORMED, regardless of whether
        // internet "availability" (NLA) technically flipped.
        private void CheckNetworkTransition()
        {
            if (!appSettings.NetworkChanges) return;
            // GetAllNetworkInterfaces is an IP-Helper RPC: on VPN stacks mid-
            // renegotiation it has held threads for seconds. It rides the
            // worker; only the verdict comes back to the pump.
            if (Interlocked.CompareExchange(ref netCheckBusy, 1, 0) != 0) return;
            ComWorker.Post(() =>
            {
                try
                {
                    bool up = false;
                    string detailName = "";
                    foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                        if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback ||
                            nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;

                        up = true;
                        if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211)
                        { detailName = "Wi-Fi"; break; }
                        if (detailName == "" && nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ethernet)
                            detailName = "Ethernet";
                    }

                    bool first = knownNetworkUp == null;
                    bool changed = !first && knownNetworkUp!.Value != up;
                    knownNetworkUp = up;
                    if (!changed) return;

                    string title = up ? (detailName == "" ? "Network Connected" : detailName + " Connected")
                                       : "Network Offline";
                    string detail = up ? "Internet access is available" : "Check your connection";
                    try
                    {
                        BeginInvoke(new Action(() =>
                            ShowSystemActivity(title, detail, TransientKind.Network, 2800)));
                    }
                    catch { }
                }
                catch { }
                finally { Interlocked.Exchange(ref netCheckBusy, 0); }
            });
        }

        // --- Artwork tap → activate the playing app ---
        // Hit rect mirroring DrawCollapsedMediaRow's thumbnail in BOTH the
        // resting pill (icon centred in the full pill height) and the peek
        // (icon pinned inside the row at restingSize.Height) — the pill's
        // left-edge artwork, padded generously.
        private Rectangle GetCollapsedArtHitRect()
        {
            const int iconSize = 28;
            int rowH = Height > restingSize.Height ? restingSize.Height : Height;
            // 14 px from the window edge was safe while the sides were straight.
            // With a flare the body starts further in, so the tile must be
            // measured from the GLASS, not from the window: same 14 px margin,
            // whatever the profile looks like.
            var rect = new Rectangle(WinX(14), (rowH - iconSize) / 2, iconSize, iconSize);
            rect.Inflate(8, 8);
            return rect;
        }

        // Best-effort launch/activation of whatever app owns the current
        // media session. Packaged sources (Spotify, Movies & TV, browsers
        // with modern AppUserModelIDs) resolve through AppInfo and start —
        // or simply come to the foreground if already running. Sources whose
        // AUMID doesn't resolve stay put (the same limitation the app-icon
        // badge already quietly lives with).
        private void OpenSourceApp()
        {
            // AppInfo lookup + explorer launch are disk/registry work that can
            // hold a moment; never on the paint thread's queue.
            string aumid = sourceAppName;
            if (string.IsNullOrWhiteSpace(aumid)) return;
            ComWorker.Post(() =>
            {
                try
                {
                    // The AUMID is NOT trusted data — any process can register
                    // a media session carrying any string, and this used to be
                    // interpolated raw into explorer's command line (spaces and
                    // quotes became argument seams) or started with shell
                    // semantics whenever it happened to name an existing file.
                    // Now: an AUMID-shaped token check, ArgumentList (one argv
                    // entry), and — for the classic path — a rooted .exe only,
                    // launched with UseShellExecute = false (CreateProcess).
                    if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) &&
                        IsPlausibleAumid(aumid))
                    {
                        var info = Windows.ApplicationModel.AppInfo.GetFromAppUserModelId(aumid);
                        if (info != null)
                        {
                            var psi = new System.Diagnostics.ProcessStartInfo("explorer.exe")
                            { UseShellExecute = false };
                            psi.ArgumentList.Add("shell:AppsFolder" + "\\" + aumid);
                            System.Diagnostics.Process.Start(psi);
                            return;
                        }
                    }
                    if (aumid.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                        Path.IsPathRooted(aumid) &&
                        aumid.IndexOfAny(new[] { '"', '\r', '\n' }) < 0 &&
                        System.IO.File.Exists(aumid))
                    {
                        System.Diagnostics.Process.Start(
                            new System.Diagnostics.ProcessStartInfo(aumid) { UseShellExecute = false });
                    }
                }
                catch
                {
                    // Unresolvable identity — same silent-failure contract as
                    // the icon badge; the tap just does nothing rather than error.
                }
            });
        }

        // "Publisher.AppName!Publisher.AppId" shape — letters, digits and the
        // punctuation AUMIDs legally carry, nothing else. Rejects paths, UNC
        // locations, and quote/control seams before they reach explorer.
        static bool IsPlausibleAumid(string aumid)
        {
            if (aumid.Length == 0 || aumid.Length > 512) return false;
            foreach (char c in aumid)
                if (!(char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-' ||
                      c == '!' || c == '(' || c == ')' || c == ' '))
                    return false;
            return true;
        }

        // One tap on the artwork: with 2+ live players it hands Windows'
        // current-session pointer to the next one (Spotify <-> YouTube; the
        // island relayouts by itself via CurrentSessionChanged). With a
        // single player it activates/opens that app like it always did.
        private void TapArtwork()
        {
            if (mediaWatcher.ActiveSessionCount >= 2)
            {
                _ = mediaWatcher.SwitchToNextSessionAsync();
                return;
            }
            OpenSourceApp();
        }

        // Control-slot glyph for "open the app that's playing": a mini window
        // frame with an arrow lifting out of it — the universal launch mark,
        // in the same 2px-stroke hand as shuffle/next.
        private static void DrawLaunchAppIcon(Graphics g, Brush brush, int centerX, int centerY)
        {
            using var pen = new Pen(brush, 1.9F)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            g.DrawRectangle(pen, centerX - 11, centerY - 8, 14, 13);
            g.DrawLine(pen, centerX - 2, centerY + 2, centerX + 10, centerY - 10);
            g.DrawLine(pen, centerX + 10, centerY - 10, centerX + 3, centerY - 10);
            g.DrawLine(pen, centerX + 10, centerY - 10, centerX + 10, centerY - 3);
        }

        // Resting pill for the Search page: quiet lens glyph at the art's
        // usual spot + gray prompt text; clicking the pill expands the card
        // straight into the question card (the same page, bigger).
        private void DrawSearchRest(Graphics g)
        {
            const int iconSize = 24;
            var iconRect = new Rectangle(WinX(14), GlassTop + (Math.Min(GlassInnerH, restingSize.Height) - iconSize) / 2,
                iconSize, iconSize);
            DrawMiniLens(g, Color.White, iconRect);

            DrawTextAt(g, "Ask anything...", 9.4F, FontStyle.Regular,
                Color.FromArgb(168, 168, 176),
                new Rectangle(iconRect.Right + 10, 0,
                    Math.Max(20, PillWidth - iconRect.Right - 20), Height),
                false);
        }

        private static void DrawMiniLens(Graphics g, Color color, Rectangle area)
        {
            using var pen = new Pen(color, 1.9F)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            float d = Math.Min(area.Width, area.Height) * 0.62f;
            float glassX = area.X + area.Width * 0.12f;
            float glassY = area.Y + area.Height * 0.12f;
            g.DrawEllipse(pen, glassX, glassY, d, d);
            float hx = glassX + d * 0.82f;
            float hy = glassY + d * 0.82f;
            g.DrawLine(pen, hx, hy, hx + d * 0.42f, hy + d * 0.42f);
        }

        private void ToggleMute()
        {
            // Optimistic: the HUD answers from the cache the same frame, the
            // RPC runs on the worker, and OnVolumeChanged will confirm (or
            // correct) it the moment the audio service answers.
            bool want = !audioMuteCache;
            audioMuteCache = want;
            ComWorker.Post(() =>
            {
                try { var d = device; if (d != null) d.AudioEndpointVolume.Mute = want; }
                catch { }
            });
        }

        // --- Volume control geometry contracts -------------------------------
        // Exactly mirrors DrawSliderHud so drawing and clicking can't drift.
        private Rectangle GetHudIconRect()
        {
            var r = new Rectangle(14, (Height - 24) / 2, 24, 24);
            r.Inflate(8, 8);
            return r;
        }

        private Rectangle GetHudTrackCoreRect()
        {
            int railW = Math.Max(60, (int)(PillWidth * 0.40f));
            return new Rectangle(PillWidth - 12 - railW, (Height - 4) / 2, railW, 4);
        }

        private Rectangle GetHudTrackRect()
        {
            var r = GetHudTrackCoreRect();
            r.Inflate(0, 16);   // a 4px rail is unflickable without a runway
            return r;
        }

        private static Rectangle GetStripIconRect(int panelTop)
            => new Rectangle(20, panelTop + (VolumeStripHeight - 18) / 2, 18, 18);

        private static Rectangle GetStripTrackRect(int w, int panelTop)
            => new Rectangle(50, panelTop + (VolumeStripHeight - 8) / 2,
                Math.Max(40, w - 50 - 58), 8);

        // Zone: only the plain resting pill — never while the card, a press,
        // an overlay, the greeting, a scrub or a notification owns the
        // interaction.
        private bool PillGesturesLive =>
            !CardShowing && !holding && overlay == OverlayKind.None && !ShowWelcome &&
            !draggingProgress && !ToastHud && !NotificationShowing;

        private void NudgePillVolume(int delta)
        {
            try
            {
                float cur = audioLevelCache < 0f ? 0f : audioLevelCache;
                // Same touchpad convention as the horizontal leg: a two-finger
                // move UP arrives as a negative wheel delta, so subtract —
                // drag up = louder, drag down = quieter.
                float nv = Math.Clamp(cur - delta * PillVolPerUnit, 0f, 1f);
                audioLevelCache = nv;
                audioMuteCache = false;
                ComWorker.Post(() =>
                {
                    // ~1000 wheel units = a full sweep, so events arrive in
                    // bursts; every write is an RPC — one serialized per
                    // tick on the worker instead of one per event on the pump.
                    try { var d = device; if (d != null) d.AudioEndpointVolume.MasterVolumeLevelScalar = nv; }
                    catch { }
                });
                volumeShownLevel = nv;                    // the expanded strip agrees on next look
                pillVolShownPct = (int)Math.Round(nv * 100f);
                pillVolUntil = DateTime.Now.AddMilliseconds(1200);
                RefreshVisual();
            }
            catch { }
        }

        private void HandlePillHorizontal(int delta)
        {
            DateTime now = DateTime.Now;
            if (now < pillHwCooldownUntil) return;                       // one skip per flick, period
            if ((now - pillHwLast).TotalMilliseconds > PillHwGapMs) pillHwAccum = 0;
            // Windows Precision touchpads report a finger move to the RIGHT
            // as a NEGATIVE horizontal-wheel delta — flip once, here, so
            // everything downstream reads accum > 0 as "went rightward".
            pillHwAccum -= delta;
            pillHwLast = now;
            pillHwDir = pillHwAccum >= 0 ? 1 : -1;
            if (Math.Abs(pillHwAccum) >= PillHwCommit)
            {
                bool next = pillHwAccum > 0;
                _ = next ? mediaWatcher.NextAsync() : mediaWatcher.PreviousAsync();
                pillSkipFlashUntil = now.AddMilliseconds(520);
                pillSkipFlashDir = next ? 1 : -1;
                pillHwAccum = 0;
                pillHwCooldownUntil = now.AddMilliseconds(450);
            }
            RefreshVisual();
        }

        private bool PillSwipeHintLive =>
            Math.Abs(pillHwAccum) > 18 &&
            (DateTime.Now - pillHwLast).TotalMilliseconds < PillHwGapMs;

        private void SetVolumeFromPoint(int x, Rectangle track)
        {
            try
            {
                float f = Math.Clamp((x - track.X) / (float)Math.Max(1, track.Width), 0f, 1f);

                // Snap the tween to the tapped spot immediately — the worker's
                // write + the service's confirmation agree a moment later.
                audioLevelCache = f;
                audioMuteCache = false;
                ComWorker.Post(() =>
                {
                    try { var d = device; if (d != null) d.AudioEndpointVolume.MasterVolumeLevelScalar = f; }
                    catch { }
                });
                volumeShownLevel = f;
                volumeStripUntil = DateTime.Now.AddMilliseconds(VolumeHudMs);
                if (!clicked)
                {
                    holding = true;
                    holdUntil = DateTime.Now.AddMilliseconds(VolumeHudMs);
                }
                RefreshVisual();
            }
            catch
            {
                // Volume is being set by another app mid-tap - drop it.
            }
        }

        private void SetupLoopbackCapture()
        {
            // Opening the endpoint and starting the render loop are RPCs too —
            // the compositor thread of the capture lives inside NAudio, but
            // the DEVICE object must not be created on the pump either.
            ComWorker.Post(() =>
            {
                try
                {
                    var cap = new WasapiLoopbackCapture();
                    cap.DataAvailable += LoopbackCapture_DataAvailable;
                    // Publish BEFORE starting: the first DataAvailable can
                    // fire while this method is still on the stack, and the
                    // handler used to read `loopbackCapture?.WaveFormat` —
                    // null at that instant — and fall back to a hardcoded
                    // 48 kHz/float guess, parsing a 44.1k or 16-bit stream
                    // with the wrong stride.
                    loopbackCapture = cap;
                    cap.StartRecording();
                }
                catch { loopbackCapture = null; }
            });
        }

        private void LoopbackCapture_DataAvailable(object? sender, WaveInEventArgs e)
        {
            try
            {
                // The sender IS the capture that produced these bytes — its
                // format is the only correct ruler, even if the field already
                // moved on to a new device.
                var src = sender as WasapiLoopbackCapture ?? loopbackCapture;
                WaveFormat format = src?.WaveFormat ?? new WaveFormat(48000, 32, 2);
                int bands = waveformLevels.Length;
                Span<float> bandPeaks = stackalloc float[bands];
                bandPeaks.Clear();   // stackalloc is NOT zero-filled; the peak
                                     // loops below assume a zero baseline

                // Slice this chunk of audio across the bars in time order, so
                // each bar reflects a different moment within the ~10-20ms of
                // audio this callback delivers. It's not a real spectrum
                // analyzer, but it makes the bars move independently with the
                // actual track rather than all moving together off one number.
                double env = 0; int envN = 0;
                if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
                {
                    int totalSamples = e.BytesRecorded / 4;
                    int samplesPerBand = Math.Max(1, totalSamples / bands);
                    for (int i = 0; i + 3 < e.BytesRecorded; i += 8) // every other sample
                    {
                        int band = Math.Min(bands - 1, (i / 4) / samplesPerBand);
                        float sample = Math.Abs(BitConverter.ToSingle(e.Buffer, i));
                        if (sample > bandPeaks[band]) bandPeaks[band] = sample;
                        env += sample; envN++;
                    }
                }
                else if (format.BitsPerSample == 16)
                {
                    int totalSamples = e.BytesRecorded / 2;
                    int samplesPerBand = Math.Max(1, totalSamples / bands);
                    for (int i = 0; i + 1 < e.BytesRecorded; i += 4) // every other sample
                    {
                        int band = Math.Min(bands - 1, (i / 2) / samplesPerBand);
                        float sample = Math.Abs(BitConverter.ToInt16(e.Buffer, i) / 32768f);
                        if (sample > bandPeaks[band]) bandPeaks[band] = sample;
                        env += sample; envN++;
                    }
                }

                // The island hears everything its own speakers play, all the
                // time, through this loopback capture. A voice call keeps
                // that stream continuously audible; an app merely HOLDING a
                // hot mic session (WhatsApp keeps one permanently while
                // logged in!) does not. Stamp the last moment real sound
                // was present — CallWatcher demands this proof before a
                // sustained-mic detection may raise a call card, which is
                // what stops the "expanded card that answers nothing" trap.
                if (envN > 0 && env / envN > 0.006)
                    Interlocked.Exchange(ref lastSpeakerAudioTicks, DateTime.Now.Ticks);

                lock (audioMeterLock)
                {
                    for (int b = 0; b < bands; b++)
                    {
                        float peak = Math.Clamp(bandPeaks[b], 0f, 1f);
                        if (peak > loopbackBandPeaks[b])
                            loopbackBandPeaks[b] = peak;
                    }
                }
            }
            catch { }
        }

        private void RefreshAudioOutputName()
        {
            ComWorker.Post(() =>
            {
                try
                {
                    var d = device;
                    audioOutputName = d == null ? "" : (d.FriendlyName ?? "");
                }
                catch { audioOutputName = ""; }
            });
        }

        private void OnMediaInfoChanged(MediaInfo info)
        {
            if (InvokeRequired)
            {
                Invoke(new Action(() => ApplyMediaInfo(info)));
            }
            else
            {
                ApplyMediaInfo(info);
            }
        }

        private async void ApplyMediaInfo(MediaInfo info)
        {
            mediaText = string.IsNullOrWhiteSpace(info.Title) ? "No media playing" : info.Title;
            mediaArtist = info.Artist ?? "";

            // New track, new words (and the previous song's line is cleared
            // immediately so it cannot flash under the one that replaced it).

            // Duration is deliberately NOT sent. At this instant trackDuration
            // still holds the *previous* song's length (the timeline event lands
            // a moment later), and LRCLIB treats duration as a matching key — a
            // wrong length doesn't widen a search, it steers it onto the wrong
            // recording. Artist + title plus the search fallback is the honest
            // query; a mismatched lyric is worse than a missing one.
            // New track: drop the old words so they cannot flash under the
            // new one. Refetch only while the panel is open, so a track flip
            // never puts a network call behind a feature nobody is looking at.
            lyrics.Clear();
            lyricShownIdx = int.MinValue;
            lyricWantedPx = 0;
            pillLyricShown = int.MinValue; lyricPillMarq = 0f;
            if (lyricsOpen) RequestLyrics();
            sourceAppName = info.Aumid ?? "";
            peekMarqueeOffset = 0f;
            fullMarqueeOffset = 0f;

            // Auto-announce (Tier 2 "Expanded Pill") whenever a genuinely
            // new track starts — not on the very first load (that would just
            // flash on app startup) and not while the user already has the
            // Card open via hover/click.
            string key = mediaText + "|" + mediaArtist;
            bool hasRealTrack = !string.Equals(mediaText, "No media playing", StringComparison.OrdinalIgnoreCase);
            if (hasRealTrack && key != lastAnnouncedTrackKey)
            {
                if (everGotTrack && !CardShowing)
                    announceUntil = DateTime.Now.AddMilliseconds(AnnounceMs);
                lastAnnouncedTrackKey = key;
                everGotTrack = true;
            }

            if (albumArtBox.Image != null)
            {
                var previous = albumArtBox.Image;
                albumArtBox.Image = null;
                previous.Dispose();
            }

            albumArtBox.Image = info.Thumbnail;
            albumArtBox.SizeMode = PictureBoxSizeMode.Zoom;

            albumAccentColor = LiveImage(info.Thumbnail)
                ? SafeAverageColor(info.Thumbnail!)
                : Color.FromArgb(64, 216, 200);
            Theme.SetWashAccent(info.Thumbnail != null ? albumAccentColor : (Color?)null);

            if (appIconBadge.Image != null)
            {
                appIconBadge.Image.Dispose();
                appIconBadge.Image = null;
            }

            if (!string.IsNullOrWhiteSpace(sourceAppName))
                appIconBadge.Image = await MediaWatcher.GetAppIconAsync(sourceAppName);

            RefreshVisual();
        }

        private void OnTimelineChanged(TimeSpan position, TimeSpan duration, bool playing)
        {
            if (InvokeRequired)
            {
                Invoke(new Action(() => SetTimeline(position, duration, playing)));
            }
            else
            {
                SetTimeline(position, duration, playing);
            }
        }

        private void SetTimeline(TimeSpan position, TimeSpan duration, bool playing)
        {
            trackDuration = duration;
            isPlaying = playing;

            if (draggingProgress) return;

            basePosition = position;
            basePositionStamp = DateTime.Now;
        }

        private void AnimationTick(object? sender, EventArgs e)
        {
            // The pump now times ITSELF: rate was healthy (26-39 tick/s is a
            // coalesced 15 ms timer, not starvation), so the hunt moved to
            // per-tick cost. tickMs in perf.log is the verdict.
            long st = System.Diagnostics.Stopwatch.GetTimestamp();
            try { AnimationTickCore(sender, e); }
            finally
            {
                DbgTickMs += (System.Diagnostics.Stopwatch.GetTimestamp() - st) * 1000.0
                             / System.Diagnostics.Stopwatch.Frequency;
                DbgAnimTicks++;
                 if ((DateTime.Now - DbgPerfLast).TotalSeconds >= 5)
                {
                    DbgPerfLast = DateTime.Now;
                    // Opt-out switch for the always-on diagnostic writer.
                    if (Environment.GetEnvironmentVariable("MDI_NO_PERF_LOG") != "1")
                    try
                    {
                        string dir = System.IO.Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            "MyDynamicIsland");
                        System.IO.Directory.CreateDirectory(dir);
                        string perfPath = System.IO.Path.Combine(dir, "perf.log");
                        // perf.log had no ceiling at all and grew without
                        // bound for weeks; crashlog always delete-rotated —
                        // same rule now.
                        try
                        {
                            if (System.IO.File.Exists(perfPath) &&
                                new System.IO.FileInfo(perfPath).Length > 900_000)
                                System.IO.File.Delete(perfPath);
                        }
                        catch { }
                        double avg = DbgAnimTicks > 0 ? DbgTickMs / DbgAnimTicks : 0;
                        System.IO.File.AppendAllLines(perfPath, new[] {
                            DateTime.Now.ToString("HH:mm:ss") +
                            $" anim/s={DbgAnimTicks / 5.0:0.#} tickMs={avg:0.00}" +
                            $" motion={MotionOn} reduce={SysMotionReduced}" +
                            $" scale={FontScale:0.##} catcherScans={ToastCatcher.Scans}" +
                            $" descents={ToastCatcher.Descents} callProbes={DbgCallProbes}",
                            UiProbeLine() });
                        // Event counters are per flush so the log reads
                        // "events in the last five seconds".
                        UiEvClicks = 0; UiEvDowns = 0; UiEvMoves = 0; UiEvWheels = 0;
                        DbgAnimTicks = 0; DbgTickMs = 0;
                    }
                    catch { }
                }
            }
        }

        // ── UI-input probe — answers the "expanded card ignores everything"
        // report from ONE session. Every perf flush appends a `ui` line:
        //  * in(5s): did mouse messages REACH this form at all?
        //  * state: what the click/wheel handlers see when they run.
        //  * wf vs real: WinForms' believed size vs the OS client rect — a
        //    mismatch here means the hit region and the painted card live in
        //    different windows, which is exactly a "dead card" signature.
        //  * under: whose window is on top where the cursor points — ours =
        //    input arrives and the logic decides; anything else names the
        //    invisible window stealing the clicks.
        long UiEvClicks, UiEvDowns, UiEvMoves, UiEvWheels;
        string UiLastVerdict = "-";

        string UiProbeLine()
        {
            string under = "cursor-off-window";
            try
            {
                Point cp = Cursor.Position;
                Rectangle scr = RectangleToScreen(new Rectangle(0, 0, Width, Height));
                if (scr.Contains(cp))
                {
                    IntPtr top = WindowFromPoint(new POINT { x = cp.X, y = cp.Y });
                    IntPtr root = top == IntPtr.Zero ? IntPtr.Zero : GetAncestor(top, 2 /*GA_ROOT*/);
                    if (root == Handle) under = "ours";
                    else if (root == IntPtr.Zero) under = "none";
                    else
                    {
                        var cb = new System.Text.StringBuilder(96);
                        _ = GetClassName(root, cb, cb.Capacity);
                        under = cb + (GetForegroundWindow() == root ? "(f)" : "");
                    }
                }
            }
            catch { under = "probe-fail"; }

            int rw = -1, rh = -1;
            try { if (GetClientRect(Handle, out RECT rc)) { rw = rc.Right - rc.Left; rh = rc.Bottom - rc.Top; } }
            catch { }

            return DateTime.Now.ToString("HH:mm:ss") + " ui " +
                $"in(5s) clk={UiEvClicks} dn={UiEvDowns} mv={UiEvMoves} wh={UiEvWheels} | " +
                $"cl={(clicked ? 1 : 0)} h={(holding ? 1 : 0)} ov={overlay} md={activeMode} pi={pageIndex} " +
                $"hv={(hovering ? 1 : 0)} q={(queueOpen ? 1 : 0)} l={(lyricsOpen ? 1 : 0)} strip={(ShowVolumeStrip ? 1 : 0)} | " +
                $"wf={Width}x{Height}@{Left},{Top} real={rw}x{rh} applied={lastAppliedWindowSize} hideOff={appliedHideOffset} " +
                $"tm={TopMost} cap={Capture} scr={(anchorScreen is null ? "-" : anchorScreen.Bounds.ToString())} | " +
                $"last={UiLastVerdict} under={under}";
        }

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT pt);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int max);

        private void AnimationTickCore(object? sender, EventArgs e)
        {
            // One honest frame scale for every per-tick animation in here —
            // same clock the springs now chase.
            float tf = TickFrameScale();

            bool wasHov = hovering;
            UpdateHoverState();
            if (hovering != wasHov) lastPointerAt = DateTime.Now;
            uiAliveAt = DateTime.Now;              // the pump proves itself each frame

            {
                stallMode = (int)activeMode;
                stallFlags =
                    (clicked ? "click " : "") + (holding ? "hold " : "") +
                    (overlay != OverlayKind.None ? "overlay " : "") +
                    (assistantBusy ? "aiBusy " : "") + (assistantActive ? "aiCard " : "");
            }
            CallTapeTick();

            // permission-card entrance stagger + tap-receipt flash pump frames
            if (assistantBusy && (
                    (pendingTool != null &&
                        (DateTime.Now - pendingToolAt).TotalMilliseconds < 420)
                    || toolChosenUntil > DateTime.Now))
                RefreshVisual();

            // marquee only while the line genuinely overflows the widest allowed
            // pill; MotionOn keeps reduce-motion users on a static (clipped) line.
            if (!clicked && lyricsOpen && lyricPillOverflow && MotionOn)
            {
                lyricPillMarq += 0.5f * TickFrameScale();
                RefreshVisual();
            }

            // A held press that never turned into a drag IS the expand.
            if (pillPendingPress && !draggingPill &&
                (DateTime.Now - pillPendingAt).TotalMilliseconds >= PendingPressMs)
            { pillPendingPress = false; OpenCardOnPress(); }

            // Re-pin topmost roughly once a second (60 x 16ms ticks). SetWindowPos
            // with HWND_TOPMOST + NOACTIVATE/NOMOVE/NOSIZE reasserts the z-order
            // slot without ever stealing focus or moving the window - the repair
            // for fullscreen apps' enter/exit quietly demoting a layered window.
            // Exclusive-fullscreen games are a hardware scanout layer above the
            // desktop itself and are the one thing topmost cannot cross.
            // 4. Ring replay: the pill leaves hover and settles home - the
            // timeline does not just sit there, it DRAWS itself in again from
            // zero to the current position (600 ms ease-out), like iOS
            // re-rendering its own progress hairline.
            bool hasTrackNow2 = !string.IsNullOrWhiteSpace(mediaText) &&
                !mediaText.Equals("No media playing", StringComparison.OrdinalIgnoreCase);
            if (wasHoveringReplay && !hovering && !clicked && !holding &&
                activeMode == IslandMode.Media && overlay == OverlayKind.None &&
                hasTrackNow2)
                timelineRevealAt = DateTime.Now;
            wasHoveringReplay = hovering;

            if (++topmostReassertTick >= 60)
            {
                topmostReassertTick = 0;
                // ISSUE #1: do not claw topmost back while a fullscreen app
                // owns the display (video, presentation, exclusive game) — the
                // island drops behind for the duration and the same one-second
                // pump re-asserts it within ~1s of leaving fullscreen.
                if (IsHandleCreated && !IsDisposed && !FullscreenForegroundNow())
                    SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            }

            if (holding && DateTime.Now >= holdUntil)
            {
                holding = false;
                textLabel.Text = "";
            }

            if (!hovering && collapseAt.HasValue && DateTime.Now >= collapseAt.Value)
            {
                clicked = false;
                collapseAt = null;
            }

            // Volume HUD fill tween — chases the real master level (0 when
            // muted) so the bar visibly grows/moves with each change and the
            // strip drains back when it resets, instead of snapping.
            if (VolumeHudActive)
            {
                // Cache read: this runs on EVERY animation frame — the RPC it
                // replaced is what made the volume tile stutter the island.
                float goal = audioMuteCache ? 0f : Math.Max(0f, audioLevelCache);
                volumeShownLevel += (goal - volumeShownLevel) * EasePerFrames(0.22f, DialFrames(tf));
            }

            if (BrightnessHudActive && brightnessTargetLevel >= 0f)
                brightnessShownLevel += (brightnessTargetLevel - brightnessShownLevel)
                    * EasePerFrames(0.22f, DialFrames(tf));

            bool hasTrack = !string.IsNullOrWhiteSpace(mediaText) &&
                !string.Equals(mediaText, "No media playing", StringComparison.OrdinalIgnoreCase);

            if (CardShowing && hasTrack)
            {
                fullMarqueeOffset += 0.45F * DialFrames(tf);
            }
            else if (!CardShowing)
            {
                fullMarqueeOffset = 0f;
            }

            if (PeekShowing && hasTrack)
                peekMarqueeOffset += 0.4F * DialFrames(tf);
            else if (!PeekShowing)
                peekMarqueeOffset = 0f;
            UpdateSizeAnimation();

            UpdateAudioWaveform(tf);

            // The timeline sweeps in from empty the moment the plain
            // collapsed pill (with its own timeline) reappears after being
            // hidden by Peek/Card/an overlay — not just left sitting at
            // whatever fraction is "correct" the instant it's visible again.
            bool showingCollapsedTimeline = activeMode == IslandMode.Media
                && !clicked && !holding &&
                overlay == OverlayKind.None && !(hovering || ShowAnnouncement) && hasTrack;
            if (showingCollapsedTimeline && !progressBarWasVisible)
                timelineRevealAt = DateTime.Now;
            progressBarWasVisible = showingCollapsedTimeline;
        }

        // Retained for the welcome ink's small visual pop.
        private static float EaseOutBack(float t)
        {
            const float c1 = 0.55f;
            const float c3 = c1 + 1f;
            float tm1 = t - 1f;
            return 1f + c3 * tm1 * tm1 * tm1 + c1 * tm1 * tm1;
        }

        private void UpdateHoverState()
        {
            // The whole window is the pill now — hover anywhere on it peeks.
            islandRectangle = new Rectangle(0, 0, PillWidth, Height);

            Point cursor = Cursor.Position;
            Point localCursor = PointToClient(cursor);
            bool inside = islandRectangle.Contains(localCursor);

            // RAIL hover: pointer over the rail column blooms dots->logos;
            // over the gear slot brightens the gear. Computed before the
            // early returns below so every path keeps it honest.

            // FLOATING: "hover on IT" means the visible capsule, not the
            // transparent margins the window keeps around it. Outside the
            // drawn body counts as leaving — so the card closes when the
            // pointer drops into the hang gap beside it, like any island.
            if (inside && Floating)
                inside = localCursor.X >= FloatSide &&
                         localCursor.X <= PillWidth - 1 - FloatSide &&
                         localCursor.Y >= GlassTop;

            bool wasHovering = hovering;

            if (inside)
            {
                hovering = true;
                collapseAt = null;

                // FLOATING HAS NO PEEK: the capsule hangs off the edge, so the
                // half-open band was a third state nobody asked for. Touching
                // it opens the real card instead — same OpenCardOnPress the
                // press route uses, so size, paint and hit logic stay on the
                // ONE clicked path. Leaving runs the existing collapse timer.
                if (Floating && !wasHovering && !clicked && !holding &&
                    overlay == OverlayKind.None && !ShowWelcome &&
                    !NotificationShowing && !DownloadHudActive)
                {
                    OpenCardOnPress();
                    return;   // OpenCardOnPress already refreshed the visual
                }
            }
            else
            {
                if (hovering)
                {
                    if (collapseAt == null)
                        collapseAt = DateTime.Now.AddSeconds(CollapseDelaySeconds);
                }
                hovering = false;
            }

            // After the branch, not inside it: a row can only be under the
            // pointer while the card is open, and this must not break the
            // if/else pair above.
            hoveredQueueRow = QueueRowUnderPointer(localCursor);

            if (collapseAt.HasValue && DateTime.Now >= collapseAt.Value)
            {
                if (Size != GetTotalSize(restingSize))
                {
                    clicked = false;
                }
                collapseAt = null;
            }

            if (wasHovering != hovering)
                RefreshVisual();
        }

        // Row index for a Y inside the panel, offset included. Shared by the
        // highlight, the click and the painter, so a row can never light up under
        // the pointer and then start a different track.
        private int QueueRowIndexAt(int y, int panelTop)
        {
            float at = y - (panelTop + QueueHeaderHeight) + queueScrollPx;
            return at < 0f ? -1 : (int)(at / QueueRowHeight);
        }

        // Which queue row the pointer is over, as an index into the full list —
        // so the highlight follows the item and not the slot it happens to be
        // painted into after a wheel scroll. Returns -1 for anywhere else on
        // the island, including the header strip above a closed list.
        private int QueueRowUnderPointer(Point local)
        {
            if (!queueOpen || queueItems.Count == 0) return -1;

            int top = QueuePanelTopY() + QueueHeaderHeight;
            if (local.Y < top || local.Y >= QueueListBottom()) return -1;

            int index = QueueRowIndexAt(local.Y, QueuePanelTopY());
            return index < queueItems.Count ? index : -1;
        }

        // Windows delivers the wheel to the window under the cursor (that is the
        // default "scroll inactive windows" behaviour), so this works without the
        // island ever taking focus — which it must not, being a topmost overlay.
        // While the card is open the wheel is the page turner. Exception that
        // proves the rule: with the queue extension open and the pointer
        // inside the list window, the wheel belongs to the list until it
        // bottoms out, and only the gesture after that flips the page.
        // Anywhere else over the card, one notch turns one page — with a
        // short beat of recovery, so a hard flick can't stream past them all.
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            lastPointerAt = DateTime.Now;
            UiEvWheels++;
            base.OnMouseWheel(e);

            // Two-finger vertical over the resting pill = volume; it takes
            // the wheel before the page-flip logic, which only exists for
            // the open card anyway.
            // The gesture stays ours while its chip window is alive, even
            // after the volume nudge summoned the island's own volume tile
            // (which sets `holding` and would otherwise close the gate).
            if (e.Delta != 0 && (PillGesturesLive || DateTime.Now < pillVolUntil))
            {
                NudgePillVolume(e.Delta);
                return;
            }

            // the translate panel owns its space: the wheel never page-flips
            // underneath a language list or a half-typed source text
            if (e.Delta != 0 && translateMode) return;

            // ── CHAT SCROLL ── while a thread has hidden history the wheel
            // belongs to the conversation (bottom-pinned like a real chat);
            // with nothing hidden, it keeps flipping pages untouched.
            if (e.Delta != 0 && AskChatLive)
            {
                int maxS = ChatMaxScroll(Width);
                if (maxS > 0)
                {
                    chatScrollPx = Math.Clamp(chatScrollPx + e.Delta * 1.2f, 0, maxS);
                    RefreshVisual();
                    return;
                }
            }

            Point p = PointToClient(Cursor.Position);

            if (queueOpen && queueItems.Count > 0 &&
                p.Y >= QueuePanelTopY() + QueueHeaderHeight && p.Y < QueueListBottom())
            {
                float notch = e.Delta < 0 ? QueueScrollNotch : -QueueScrollNotch;
                float moved = Math.Clamp(queueScrollPx + notch, 0f, QueueScrollMaxPx);
                if (Math.Abs(moved - queueScrollPx) >= 0.01f)
                {
                    queueScrollPx = moved;
                    RefreshVisual();
                    return;
                }
            }

            if (!CardShowing || holding || overlay != OverlayKind.None) return;

            int pages = PageCount();
            if (pages < 2) return;

            // A single notch turns a page in either direction; the beat only
            // reined in fast flicks (several events land in moments).
            DateTime now = DateTime.Now;
            int dir = e.Delta < 0 ? 1 : -1;

            int target = Math.Clamp(pageIndex + dir, 0, PageCount() - 1);
            if (target == pageIndex)
            {
                pageTurnAccum = 0f;
                return;
            }
            if ((now - pageLastTurnAt).TotalMilliseconds < PageTurnHoldMs)
            {
                pageTurnAccum = 0f;
                return;
            }

            pageTurnAccum += Math.Abs(e.Delta);
            if (pageTurnAccum < PageTurnTicks) return;

            pageTurnAccum = 0f;
            pageLastTurnAt = now;
            SetPage(target);
        }

        private void SuspendDrawing()
        {
            SendMessage(Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
        }

        private void ResumeDrawing()
        {
            SendMessage(Handle, WM_SETREDRAW, new IntPtr(1), IntPtr.Zero);
            RefreshVisual();
        }

        private const int WM_SETREDRAW = 0x000B;

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(
            IntPtr hWnd, int message, IntPtr wParam, IntPtr lParam);

        // --- Layered window (per-pixel alpha) ---
        // A Region clip only lets a pixel be fully opaque or fully invisible.
        // UpdateLayeredWindow composites a full 32bpp ARGB bitmap with true
        // per-pixel alpha instead, so soft edges fade honestly to the desktop.
        private const int WS_EX_LAYERED = 0x80000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int GWL_EXSTYLE = -20;
        private const int ULW_ALPHA = 0x2;
        private const byte AC_SRC_OVER = 0x0;
        private const byte AC_SRC_ALPHA = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE { public int cx; public int cy; }
        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x; public int y; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(
            IntPtr hWnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pprSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);
        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        private bool layeredEnabled = false;

        // A full-window 32bpp bitmap is megabytes, not kilobytes per frame at
        // 60 fps. One is allocated and reused for as long as the size lives,
        // and the composite itself is capped at ~30 fps while the LOGIC
        // (tweens, marquee, hover) keeps ticking at 60 — motion at 30 still
        // reads as smooth; churn at 60 is what was making the machine crawl.
        // Anything genuinely mid-move (size morph, page fade, welcome ink, a
        // scrub drag, the auto-hide glide) pushes every tick, so transitions
        // keep their full-rate silk.

        private Bitmap frameBuffer = null!;   // per-size off-screen drawing surface
        private DateTime lastRenderAt = DateTime.MinValue;

        private void EnableLayeredStyle()
        {
            int exStyle = GetWindowLong(Handle, GWL_EXSTYLE);
            SetWindowLong(Handle, GWL_EXSTYLE, exStyle | WS_EX_LAYERED | WS_EX_TOOLWINDOW);
            layeredEnabled = true;
        }

        // Renders the whole frame into an off-screen 32bpp ARGB bitmap
        // (via the same drawing methods OnPaint used to call directly) and
        // hands it to UpdateLayeredWindow. This is the layered-window
        // equivalent of what OnPaint + the Region clip used to do together.
        // IDLE PAINT THROTTLE — the cards that simply SIT (calendar read,
        // weather read, settled pill) were being re-rasterised at the full
        // pump rate: hundreds of dead GDI objects per second, GC pressure,
        // the 47ms averages and the 219ms spikes. State logic keeps ticking
        // at full speed; only the PIXEL PUSH rests, at ~10 fps. Any sign of
        // life (pointer, animation, flash, media, editing, timers, hovers,
        // overlays) disqualifies the frame instantly — and a real repaint
        // is never more than ~100 ms away, or immediate via the flags below.
        private DateTime lastPointerAt = DateTime.MinValue;


        private void RenderLayered()
        {
            if (!layeredEnabled || Width <= 0 || Height <= 0) return;

            // Frame-rate floor for the composite. Logic still ticks at 60;
            // only the expensive UpdateLayeredWindow push is paced, and even
            // that pacing steps aside for anything visibly in motion so no
            // transition ever drops a frame.
            DateTime now = DateTime.Now;
            bool midMotion = sizeAnimationRunning || !artState.Settled ||
                draggingProgress || draggingVolumeStrip ||
                (now - pillPressFlashAt).TotalMilliseconds < 180 ||
                GetModeSwitchProgress() < 1f ||
                ShowWelcome || draggingProgress || autoHideOffset != appliedHideOffset ||
                volumeStripClosing || pillVolUntil > DateTime.Now || TxAnimatingNow ||
                PillSwipeHintLive || pillSkipFlashUntil > DateTime.Now;
            if (!midMotion && (now - lastRenderAt).TotalMilliseconds < 31) return;
            lastRenderAt = now;

            if (frameBuffer == null || frameBuffer.Width != Width || frameBuffer.Height != Height)
            {
                frameBuffer?.Dispose();
                frameBuffer = new Bitmap(Math.Max(1, Width), Math.Max(1, Height),
                    System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            }
            using (var g = Graphics.FromImage(frameBuffer))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;   // HighQuality = supersampled = lag
                // Smooth grayscale AA WITHOUT grid-fit. Grid-fit snaps stems to
                // whole device pixels — great at 100 %, ragged and unevenly thin
                // at the fractional scales (125/150 %) real displays use, since
                // every stem rounds a different way. Plain AntiAlias places
                // stems proportionally: consistent weight, no jaggies, and no
                // colour fringes (still grayscale, never ClearType, on this
                // per-pixel-alpha surface — the old reported "glow" cause).
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.Clear(Color.Transparent);
                try { PaintFrame(g); }
                catch (Exception ex)
                {
                    // A broken frame is worth ONE log line, not a flood. The pump
                    // keeps running: the island stays responsive to clicks and the
                    // next event still gets drawn instead of the app going dark.
                    if (lastPaintErr != ex.GetType().Name + " " + ex.Message)
                    {
                        lastPaintErr = ex.GetType().Name + " " + ex.Message;
                        WatchdogLog("PAINT-ERR x" + (++paintErrCount) + " " + lastPaintErr);
                    }
                }
            }

            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBitmap = frameBuffer.GetHbitmap(Color.FromArgb(0, 0, 0, 0));
            IntPtr oldBitmap = SelectObject(memDc, hBitmap);

            try
            {
                var size = new SIZE { cx = Width, cy = Height };
                var pointSource = new POINT { x = 0, y = 0 };
                var topPos = new POINT { x = Left, y = Top };
                var blend = new BLENDFUNCTION
                {
                    BlendOp = AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = AC_SRC_ALPHA
                };
                UpdateLayeredWindow(Handle, screenDc, ref topPos, ref size, memDc,
                    ref pointSource, 0, ref blend, ULW_ALPHA);
            }
            finally
            {
                SelectObject(memDc, oldBitmap);
                DeleteObject(hBitmap);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        // Control.RefreshVisual() is not virtual, so it cannot be overridden —
        // this is a same-signature replacement method instead. A layered
        // window never actually receives WM_PAINT for visible compositing,
        // so the base RefreshVisual() would silently do nothing once layering
        // is on. Every call site in this file was switched from
        // RefreshVisual() to RefreshVisual() to route through RenderLayered.
        private void RefreshVisual()
        {
            if (!syncingWindowSize)
            {
                syncingWindowSize = true;
                try
                {
            UpdateAutoHide();
            UpdateSizeAnimation();
                }
                finally
                {
                    syncingWindowSize = false;
                }
            }

            if (layeredEnabled) RenderLayered();
            else base.Invalidate();
        }

        // Layered windows don't receive normal WM_PAINT compositing, so
        // OnPaint is no longer where drawing happens (see RenderLayered,
        // which builds the ARGB frame and pushes it via UpdateLayeredWindow).
        // OnPaint is kept only as a safety no-op in case anything still
        // triggers it, and PaintFrame holds the actual drawing logic that
        // used to live directly in OnPaint.
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!layeredEnabled)
                PaintFrame(e.Graphics); // fallback if layering failed to enable
        }

        // Which corner family the CURRENT window is showing. ONE definition,
        // used by PaintFrame for the glass AND by the content clip below, so
        // the clip can never disagree with the shape actually painted.
        private int FrameCornerRadius() =>
            overlay == OverlayKind.Call && !callExpanded
                ? Height / 2
                : DownloadHudActive || clicked ||
                  overlay != OverlayKind.None || ShowWelcome ||
                  (NotificationShowing && notificationExpanded)
                    ? Math.Min(CardCorner, Height / 2)
                    : Math.Min(PillCorner, Height / 2);

        private void PaintFrame(Graphics g)
        {
            Rectangle bounds = new Rectangle(0, 0, Math.Max(1, PillWidth - 1), Math.Max(1, Height - 1));
            // An opened notification banner is the same class of object as the
            // card and the overlays; left out of this test it inherited the
            // pill's 15px radius and its flatter shoulder curve, so a 146px-tall
            // body rendered as a boxy slab with the bottom row clipped. The
            // compact strip stays on the pill radius, because it IS the pill.
            // reference photo 1: the call BANNER is a true pill (semicircle ends).
            // Answering expands it into the carded state, which keeps the island's
            // regular notch geometry.
            int cornerRadius = FrameCornerRadius();
            Rectangle glass = GlassRect(bounds);
            using (var pillPath = FlaredNotchPath(glass, cornerRadius))
            {
                // (the floating drop-shadow ellipses are REMOVED by request:
                //  the capsule now floats clean — and honestly, they were three
                //  huge ellipses reaching ~0.57 body-heights below the bottom
                //  edge, which is exactly the dark slab the screenshots showed
                //  under the expanded card, defying the rounded corners.)
                FillLiquidGlass(g, pillPath, glass);

                // Rim: the glass edge light — FROST ONLY now. On midnight it
                // was the pale 1 px stroke tracing the whole silhouette (the
                // reported "white outline" around collapsed + expanded). The
                // color is transparent there (Theme change), so drawing it is
                // a no-op; frost keeps its separation light.
                if (Theme.Frosted)
                {
                Rectangle rimRect = Floating
                    ? new Rectangle(glass.X + 1, glass.Y + 1,
                        Math.Max(1, glass.Width - 2), Math.Max(1, glass.Height - 2))
                    : new Rectangle(1, 0, Math.Max(1, bounds.Width - 2), Math.Max(1, bounds.Height - 2));
                using (var rimB = new LinearGradientBrush(Floating ? glass : bounds,
                           Theme.RimTop, Theme.RimBot, LinearGradientMode.Vertical))
                using (var rim = new Pen(rimB, 1f))
                using (var rimPath = FlaredNotchPath(rimRect, Math.Max(1, cornerRadius - 1)))
                    g.DrawPath(rim, rimPath);
                }

                // iOS-27 rule: dark outer outline + the bright rim above keep
                // the glass legible on plain wallpapers (no-op on midnight).
                Theme.EdgeOutline(g, pillPath);

                // Depth: shade pooling at the bottom of any tall card.
                if (bounds.Height > 120)
                {
                    Region? oldRim = g.Clip;
                    g.SetClip(pillPath, CombineMode.Replace);
                    using var shade = new LinearGradientBrush(
                        new Rectangle(0, bounds.Height - 10, Math.Max(2, bounds.Width), 10),
                        Color.FromArgb(0, 0, 0, 0), Color.FromArgb(56, 0, 0, 0), LinearGradientMode.Vertical);
                    g.FillRectangle(shade, 0, Math.Max(0, bounds.Height - 10), bounds.Width, 10);
                    g.Clip = oldRim;
                }

                // (press veil removed by request: the island answers a press
                // with its motion, never with a white flash)
            }

            // FLOATING LOCKS EVERY REMAINING FRAME PIXEL INSIDE THE CAPSULE.
            // The dispatch below — call banner, reply, ask card, welcome ink,
            // every held popup (volume/brightness/toast/download) and the
            // page indicator — runs OUTSIDE DrawActiveModeContent's clip, so
            // those states could still paint into the transparent margins
            // around a floating island. One silhouette clip here covers the
            // whole rest of the frame; a floating pixel can now no longer
            // exist outside the drawn body, whatever state the island is in.
            if (Floating)
            {
                using var frameClip = FlaredNotchPath(glass, cornerRadius);
                g.SetClip(frameClip, CombineMode.Replace);
            }

            if (overlay == OverlayKind.Call)
            {
                DrawCallOverlay(g);
                return;
            }
            if (overlay == OverlayKind.Reply)
            {
                DrawReplyOverlay(g);
                return;
            }
            if (overlay == OverlayKind.Ask)
            {
                DrawAskOverlay(g);
                return;
            }

            // Boot greeting outranks everything except real user interaction
            // (the overlays and volume strip above). Deliberately ahead of
            // "holding": at launch Windows fires a brightness broadcast and
            // the island would otherwise flash the brightness chip before the
            // hello - which was exactly the report this ordering fixes.
            if (ShowWelcome)
            {
                DrawWelcome(g);
                return;
            }

            if (holding)
            {
                if (transientKind == TransientKind.Volume)
                    DrawVolumePopup(g);
                else if (transientKind == TransientKind.Brightness)
                    DrawSliderHud(g, false);
                else if (transientKind == TransientKind.Notification)
                {
                    if (notificationExpanded) DrawToastCard(g);
                    else DrawToastMini(g);
                }
                else if (transientKind == TransientKind.Download)
                    DrawDownloadCard(g);
                else
                    DrawSystemActivityPopup(g);
                return;
            }

            float modeFade = GetModeSwitchProgress();
            if (modeFade < 1f)
                DrawFadedPop(g, modeFade, DrawActiveModeContent);
            else
                    DrawActiveModeContent(g);

            // (12. "MATERIALIZE" frost — a near-white veil laid over the whole
            // glass while the morph travelled fast — was REMOVED: it read as a
            // white flash on every expand, page turn and popup morph. The spring
            // motion and the page fade alone carry the transition now.)

            // Painted after (and above) the pages — the indicator is fixed
            // furniture of the open card, no matter what animates under it.
            DrawPageIndicator(g);
        }

        // Everything after the pill background / dot / mute-popup that
        // depends on which "Live Activity" (Media or Battery) is currently
        // showing. Split out so it can be rendered either directly or into
        // an offscreen buffer for the fade-in transition below.
        private void DrawActiveModeContent(Graphics g)
        {
            // Hard boundary: nothing drawn for any mode/state may leave the
            // pill, however a marquee offset or mid-animation width computes
            // out. This is enforced here once instead of trusting every draw
            // method to clip itself correctly. The boundary is the GLASS
            // SILHOUETTE, not the window: floating draws the shape inside a
            // bigger transparent frame (FloatSide/FloatGap margins), so a
            // window-sized clip still let marquee tails, artwork corners and
            // column text spill onto the wallpaper just past the capsule.
            int fr = FrameCornerRadius();
            Region pillClip;
            using (var path = FlaredNotchPath(
                       GlassRect(new Rectangle(0, 0, Math.Max(1, PillWidth - 1), Math.Max(1, Height - 1))),
                       FrameCornerRadius()))
                pillClip = new Region(path);
            Region? previousClip = g.Clip;
            pillClip.Intersect(previousClip);
            g.Clip = pillClip;

            try
            {
                DrawActiveModeContentInner(g);
            }
            finally
            {
                g.Clip = previousClip;
                pillClip.Dispose();
            }
        }

        private void DrawActiveModeContentInner(Graphics g)
        {
            if (activeMode == IslandMode.Download)
            {
                // While selected, the progress card IS the page; resting and
                // peek defer to the media drawing (plus the mini ring chip).
                if (clicked) DrawDownloadCard(g);
                else DrawCollapsedMedia(g);
                return;
            }

            if (activeMode == IslandMode.Today)
            {
                // Expanded: weather + clock. Collapsed: the unified idle face
                // — bars · time · waveform — in EVERY style (user rule).
                    if (clicked) DrawTodayPanel(g);
                else DrawIdleStatusRow(g, Height);
                return;
            }

            if (activeMode == IslandMode.Planner)
            {
                // Expanded: the calendar alone; collapsed: the unified face.
                    if (clicked) DrawPlannerPanel(g);
                else DrawIdleStatusRow(g, Height);
                return;
            }
            // Search is a page of the card (the question card itself); its
            // resting pill wears the unified face too — the lens and the
            // "Ask anything…" hint belong to the opened card, where the
            // placeholder already lives inside the field.
            if (activeMode == IslandMode.Search)
            {
                if (clicked) DrawAskOverlay(g);
                else DrawIdleStatusRow(g, Height);
                return;
            }

            // Media and Queue are two heights of one card: un-expanded, both
            // show the track — the list only exists below the card.
            bool cardCollapsing = sizeAnimationRunning && !clicked &&
                sizeAnimationStart.Width >= fullSize.Width && targetSize.Width <= peekSize.Width;
            if (clicked || cardCollapsing)
            {
                    DrawExpandedMedia(g);
                return;
            }

            bool hasTrackNow = !string.IsNullOrWhiteSpace(mediaText) &&
                !string.Equals(mediaText, "No media playing", StringComparison.OrdinalIgnoreCase);

            bool peekCollapsing = sizeAnimationRunning && targetSize == restingSize &&
                sizeAnimationStart.Width <= peekSize.Width &&
                sizeAnimationStart.Height <= peekSize.Height;
            if ((hovering || ShowAnnouncement || peekCollapsing) && hasTrackNow)
            {
                DrawPeekMedia(g);
                return;
            }

            DrawCollapsedMedia(g);
        }

        // How far into the post-tap transition we are, 0 (just switched) to
        // 1 (settled). Driving both the fade-in and a tiny "liquid" pop.
        private float GetModeSwitchProgress()
        {
            if (!MotionOn) return 1f;
            // The fade's budget rides the Motion-speed dial so the page and
            // the size morph settle together at 50% and 200% alike.
            double budget = ModeSwitchMs * Math.Max(0.15f, MotionSpeed);
            double elapsed = (DateTime.Now - modeSwitchAt).TotalMilliseconds;
            if (elapsed >= budget) return 1f;
            return (float)Math.Clamp(elapsed / budget, 0.0, 1.0);
        }

        // Page turns composite the incoming page into an offscreen buffer at
        // its NATIVE geometry and cross-fade it onto the glass. There used to
        // also be a 96%→100% scale on that buffer — every intermediate frame
        // resampled every glyph bicubic, so ClearType fringes ghosted into
        // whatever lay behind them: on the weather card (dark text over a
        // light sky, big display numerals) that read as the card "rendering
        // badly" while it settled. The glass is already morphing; the content
        // only needed the fade. Grayscale AA keeps edges neutral under alpha.
        private void DrawFadedPop(Graphics target, float progress, Action<Graphics> draw)
        {
            int w = Math.Max(1, Width);
            int h = Math.Max(1, Height);

            using var buffer = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var bg = Graphics.FromImage(buffer))
            {
                bg.SmoothingMode = SmoothingMode.AntiAlias;
                bg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                bg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                bg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                bg.CompositingQuality = CompositingQuality.HighQuality;

                draw(bg);
            }

            float alpha = 1f - (float)Math.Pow(1f - progress, 2); // ease-out fade
            var matrix = new System.Drawing.Imaging.ColorMatrix { Matrix33 = alpha };
            using var attr = new System.Drawing.Imaging.ImageAttributes();
            attr.SetColorMatrix(matrix, System.Drawing.Imaging.ColorMatrixFlag.Default,
                System.Drawing.Imaging.ColorAdjustType.Bitmap);
            target.DrawImage(buffer, new Rectangle(0, 0, w, h), 0, 0, w, h, GraphicsUnit.Pixel, attr);
        }

        private void DrawCenteredText(Graphics g, string value, float size, FontStyle style)
        {
            var font = CachedFont("Segoe UI", size, style);
            var rect = new Rectangle(0, 0, PillWidth, Height);
            TextRenderer.DrawText(g, value, font, rect, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }

        // Averaging wrapped: a session image can die between threads, and an
        // accent colour is not worth an exception on the UI thread.
        private static Color SafeAverageColor(Bitmap bmp)
        {
            try { return ComputeAverageColor(bmp); }
            catch { return Color.FromArgb(64, 216, 200); }
        }

        private static Color ComputeAverageColor(Bitmap bmp)
        {
            long r = 0, g = 0, b = 0;
            int count = 0;
            int stepX = Math.Max(1, bmp.Width / 12);
            int stepY = Math.Max(1, bmp.Height / 12);

            for (int y = 0; y < bmp.Height; y += stepY)
            {
                for (int x = 0; x < bmp.Width; x += stepX)
                {
                    var px = bmp.GetPixel(x, y);
                    if (px.A < 32) continue; // skip transparent padding
                    r += px.R; g += px.G; b += px.B;
                    count++;
                }
            }

            if (count == 0) return Color.FromArgb(104, 182, 211);

            int ar = (int)(r / count), ag = (int)(g / count), ab = (int)(b / count);

            // Boost saturation/brightness a touch — raw average color tends
            // to read muddy/gray, while the reference ring reads vivid.
            float max = Math.Max(ar, Math.Max(ag, ab));
            if (max > 0 && max < 200)
            {
                float boost = 200f / max;
                ar = Math.Clamp((int)(ar * boost), 0, 255);
                ag = Math.Clamp((int)(ag * boost), 0, 255);
                ab = Math.Clamp((int)(ab * boost), 0, 255);
            }

            return Color.FromArgb(255, ar, ag, ab);
        }

        // Timestamp of the moment the collapsed pill (with its timeline)
        // last became visible after being hidden by Peek/Card. Drives the
        // "sweeps in from the start" reveal below.
        private DateTime timelineRevealAt = DateTime.MinValue;
        bool wasHoveringReplay;
        private const double TimelineRevealMs = 550;

        private void DrawProgressOutline(Graphics g, float progress, Color color)
        {
            color = Theme.Contrast(color);   // album accents stay legible on light glass too
            progress = Math.Clamp(progress, 0f, 1f);
            double elapsed = (DateTime.Now - timelineRevealAt).TotalMilliseconds;
            float revealT = (float)Math.Clamp(elapsed / TimelineRevealMs, 0.0, 1.0);
            float eased = 1f - (float)Math.Pow(1f - revealT, 3);
            float shown = progress * eased;

            float inset = 1.4f;
            // THE RING TRACES THE GLASS, not the window: welded styles start at
            // the screen edge, floating starts at the capsule's own top, and the
            // walls come from SilhouetteLeftX/RightX which already know about
            // the capsule inset (SidePad) and the flare (per style).
            float gt2 = GlassTop, gh2 = GlassInnerH;
            float bottom = gt2 + gh2 - inset;
            float top = gt2 + inset;
            // RIDE THE REAL OUTLINE. A constant inset made the walls straight (and
            // visibly cut the corner beside the shoulder); every point below is the
            // border sampled AT ITS OWN HEIGHT through SilhouetteLeftX/RightX, which
            // evaluate the same cubic the path was drawn from. The ring therefore
            // follows a constant gap inside the glass, up through both shoulders,
            // whatever slimness is set to. inset keeps its old 1.4 px margin.
            const int arcSamples = 16;
            const int shoulderSamples = 10;
            List<PointF> pts;
            if (Floating)
            {
                // FLOATING: the DIALLED SHAPE, inset. The welded builder below
                // owns the notch/island silhouette (flat connection, sampled
                // shoulders). A floating body has no screen-edge side — its
                // corners are the roundness the user dialled — so the ring
                // walks the SAME rounded rectangle the glass path builds (via
                // FloatRadiusFor), sampled at radius-minus-inset: TL arc ->
                // left wall -> BL arc -> bottom -> BR arc -> right wall -> TR
                // arc, ending where the top edge meets the right cap. At 100 %
                // (full stadium) the two corner centers of each side coincide
                // and the walls vanish — the exact concentric capsule verified
                // before, derived here by the general rule.
                Rectangle gf = GlassRect(new Rectangle(0, 0,
                    Math.Max(1, PillWidth - 1), Math.Max(1, Height - 1)));
                float RR = FloatRadiusFor(gf.Height);
                float r2 = Math.Max(0.5f, RR - inset);
                float lX = gf.X + RR, rX = gf.Right - RR;
                float tY = gf.Y + RR, bY = gf.Bottom - RR;
                static PointF SquirclePoint(float cx, float cy, float rr, double deg)
                {
                    double t = deg * Math.PI / 180.0, c = Math.Cos(t), s = Math.Sin(t);
                    return new PointF(
                        cx + rr * (float)Math.Pow(Math.Abs(c), 2.0 / SquircleExponent) * Math.Sign(c),
                        cy + rr * (float)Math.Pow(Math.Abs(s), 2.0 / SquircleExponent) * Math.Sign(s));
                }
                pts = new List<PointF>((arcSamples + 1) * 4 + 4);
                for (int i = 0; i <= arcSamples; i++)                      // TL arc: top -> left
                    pts.Add(SquirclePoint(lX, tY, r2, 270.0 - 90.0 * i / arcSamples));
                pts.Add(new PointF(gf.X + inset, bY));                     // left wall, zero-length
                for (int i = 0; i <= arcSamples; i++)                      // BL arc: left -> bottom
                    pts.Add(SquirclePoint(lX, bY, r2, 180.0 - 90.0 * i / arcSamples));
                pts.Add(new PointF(rX, gf.Bottom - inset));                // bottom straight
                for (int i = 0; i <= arcSamples; i++)                      // BR arc: bottom -> right
                    pts.Add(SquirclePoint(rX, bY, r2, 90.0 - 90.0 * i / arcSamples));
                pts.Add(new PointF(gf.Right - inset, tY));                 // right wall, zero-length
                for (int i = 0; i <= arcSamples; i++)                      // TR arc: right -> top
                    pts.Add(SquirclePoint(rX, tY, r2, 0.0 - 90.0 * i / arcSamples));
            }
            else
            {
            float radius = Floating ? gh2 / 2f : Math.Min(PillCorner, (gh2 - inset * 2f) / 2f);
            // flare depth resolved through the SAME helper the path uses
            float dyf = (Floating || !FlareOn) ? 0f : FlareDepthFor(Height, radius);
            float yTop = top;
            float yShoulder = Math.Min(bottom - radius, top + dyf);
            pts = new List<PointF>(arcSamples * 2 + shoulderSamples * 2 + 6)
            {
                new PointF(SilhouetteLeftX(yTop) + inset, yTop)
            };
            // left shoulder, sampled downward, then the straight body wall
            for (int i = 1; i <= shoulderSamples; i++)
            {
                float yy = yTop + (yShoulder - yTop) * i / (float)shoulderSamples;
                pts.Add(new PointF(SilhouetteLeftX(yy) + inset, yy));
            }
            pts.Add(new PointF(SilhouetteLeftX(bottom) + inset, bottom - radius));

            for (int i = 0; i <= arcSamples; i++)
            {
                double angle = Math.PI - Math.PI / 2 * (i / (double)arcSamples);
                float ll = SilhouetteLeftX(bottom) + inset;
                pts.Add(new PointF(
                    ll + radius + (float)Math.Cos(angle) * radius,
                    bottom - radius + (float)Math.Sin(angle) * radius));
            }

            float rl = SilhouetteRightX(bottom) - inset;
            pts.Add(new PointF(rl - radius, bottom));
            for (int i = 1; i <= arcSamples; i++)
            {
                double angle = Math.PI / 2 - Math.PI / 2 * (i / (double)arcSamples);
                pts.Add(new PointF(
                    rl - radius + (float)Math.Cos(angle) * radius,
                    bottom - radius + (float)Math.Sin(angle) * radius));
            }
            // right side travels UP: body wall, then sampled shoulder, then the edge
            for (int i = shoulderSamples; i >= 1; i--)
            {
                float yy = yTop + (yShoulder - yTop) * i / (float)shoulderSamples;
                pts.Add(new PointF(SilhouetteRightX(yy) - inset, yy));
            }
            pts.Add(new PointF(SilhouetteRightX(yTop) - inset, yTop));
            }

            if (shown <= 0f) return;

            var lengths = new float[pts.Count];
            float total = 0f;
            for (int i = 1; i < pts.Count; i++)
            {
                total += Distance(pts[i - 1], pts[i]);
                lengths[i] = total;
            }

            float targetLen = total * shown;
            var strip = new List<PointF> { pts[0] };
            for (int i = 1; i < pts.Count; i++)
            {
                if (lengths[i] >= targetLen)
                {
                    float segStart = lengths[i - 1];
                    float segLen = Math.Max(0.0001f, lengths[i] - segStart);
                    float t = Math.Clamp((targetLen - segStart) / segLen, 0f, 1f);
                    strip.Add(Lerp(pts[i - 1], pts[i], t));
                    break;
                }
                strip.Add(pts[i]);
            }

            if (strip.Count < 2) return;

            var strip2 = strip.ToArray();

            using (var progressPen = new Pen(color, 2.4f)
            {
                LineJoin = LineJoin.Round,
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            })
                g.DrawLines(progressPen, strip2);

            static float Distance(PointF a, PointF b) => (float)Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));
            static PointF Lerp(PointF a, PointF b, float t) => new PointF(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
        }

        // Swipe overlay: two chevrons on the side the gesture is travelling
        // to, a progress hairline along the direction of travel, and a teal
        // flash while the track flips.
        private void DrawPillSwipe(Graphics g, int dir, float progress, bool committed)
        {
            int pw = Math.Max(1, PillWidth), ph = Math.Max(1, Height);
            // Welded: the exact old rect. Floating: the GLASS, so the veil (and
            // the chevrons/track painted under this clip) cannot shade the
            // transparent hang band above the capsule.
            using var clip = FlaredNotchPath(Floating
                       ? GlassRect(new Rectangle(0, 0, Math.Max(1, pw - 1), Math.Max(1, ph - 1)))
                       : new Rectangle(0, 0, BodyW - 1, ph - 1),
                       Math.Min(PillCorner, ph / 2));
            g.SetClip(clip, CombineMode.Replace);
            using (var veil = new SolidBrush(Theme.Veil(committed ? 225 : 185)))
                g.FillRectangle(veil, 0, 0, pw, ph);

            using var ink = new SolidBrush(committed ? UiAccent() : Color.White);
            float cy = ph / 2f;
            int ax = dir > 0 ? pw - 34 : 24;
            for (int i = 0; i < 2; i++)
            {
                float bx = ax + i * 7f * dir;
                g.FillPolygon(ink, dir > 0
                    ? new[] { new PointF(bx, cy - 6), new PointF(bx + 5.5f, cy), new PointF(bx, cy + 6) }
                    : new[] { new PointF(bx, cy - 6), new PointF(bx - 5.5f, cy), new PointF(bx, cy + 6) });
            }

            float bw = (pw - 92f) * Math.Clamp(progress, 0f, 1f);
            int bx0 = dir > 0 ? (int)(pw - 58f - bw) : 58;
            using (var pb = new SolidBrush(committed ? UiAccent() : Color.FromArgb(180, 255, 255, 255)))
            using (var pp = RoundedRectangle(new Rectangle(bx0, ph - 12, Math.Max(2, (int)bw), 3), 1))
                g.FillPath(pb, pp);
            g.ResetClip();
        }

        // Volume overlay: speaker mark, gradient level bar, live percent —
        // the expanded card's strip language rescaled to the pill.
        private void DrawPillVolumeChip(Graphics g)
        {
            int pw = Math.Max(1, PillWidth), ph = Math.Max(1, Height);
            // Welded: the exact old rect; floating: the glass (see DrawPillSwipe).
            using var clip = FlaredNotchPath(Floating
                       ? GlassRect(new Rectangle(0, 0, Math.Max(1, pw - 1), Math.Max(1, ph - 1)))
                       : new Rectangle(0, 0, BodyW - 1, ph - 1),
                       Math.Min(PillCorner, ph / 2));
            g.SetClip(clip, CombineMode.Replace);
            using (var veil = new SolidBrush(Theme.Veil(238)))
                g.FillRectangle(veil, 0, 0, pw, ph);

            float sx = 16, cy = ph / 2f;
            using (var sp = new SolidBrush(Theme.ControlInk))
                g.FillPolygon(sp, new[]
                {
                    new PointF(sx, cy - 3f), new PointF(sx + 4f, cy - 3f),
                    new PointF(sx + 8f, cy - 7f), new PointF(sx + 8f, cy + 7f),
                    new PointF(sx + 4f, cy + 3f), new PointF(sx, cy + 3f),
                });
            using (var arcs = new Pen(Color.White, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawArc(arcs, sx + 10f, cy - 5f, 6f, 10f, -70, 140);
                g.DrawArc(arcs, sx + 12.5f, cy - 8f, 10f, 16f, -70, 140);
            }

            float frac = Math.Clamp(pillVolShownPct / 100f, 0f, 1f);
            var track = new Rectangle(42, ph / 2 - 3, pw - 42 - 54, 6);
            using (var tb = new SolidBrush(Color.FromArgb(38, 255, 255, 255)))
            using (var tp = RoundedRectangle(track, 3)) g.FillPath(tb, tp);
            if (frac > 0.005f)
            {
                var lit = new Rectangle(track.X, track.Y, Math.Max(3, (int)(track.Width * frac)), track.Height);
                using var fb = new LinearGradientBrush(lit, Color.FromArgb(94, 92, 230), UiAccent(),
                    LinearGradientMode.Horizontal);
                using var fp = RoundedRectangle(lit, 3);
                g.FillPath(fb, fp);
            }
            // right-anchored percent: 10 px inside the BODY edge — GlassRight
            // when floating (window-anchored it sat a pixel past the capsule
            // and the clip bit the last digit; welded the value is unchanged).
            TextRenderer.DrawText(g, pillVolShownPct + "%",
                CachedFont("Segoe UI", 10.5F, FontStyle.Bold),
                new Rectangle(Floating ? GlassRight - 50 : pw - 50, 0, 40, ph), Color.White,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            g.ResetClip();
        }

        // ── UNIFIED IDLE STATUS FACE — ALL STYLES ── the resting pill of
        // every page (media-with-nothing-playing, weather, ask, calendar)
        // wears the same three readouts: battery far left, time dead centre,
        // live waveform far right. Anchors respect the style: floating rides
        // the capsule walls, notch rides the flared body inset, island's
        // straight sides need none.
        // THE ROW ALWAYS FITS ITSELF: measure first, then step down — full
        // "h:mm tt", then short "h:mm", then the smaller font — and the
        // waveform (the least load-bearing of the three) gives up its place
        // only when even the short time needs the room. Nothing is ever
        // measured off the screen edge, and nothing lands outside the glass.
        private void DrawIdleStatusRow(Graphics g, int rowHeight)
        {
            int gt = GlassTop, gh = Math.Max(1, Math.Min(rowHeight, GlassInnerH));
            float s = Sc;
            int pad = (int)(14 * s);

            // style-correct walls
            int edgeInset = FlareOn ? (int)Math.Round(ContentInsetInBand(gt, gt + gh)) : 0;
            int edgeL = Floating ? FloatSide : edgeInset;
            int edgeR = Floating ? GlassRight : PillWidth - 1 - edgeInset;

            // BATTERY RING (the reference): hollow circle, thick stroke (~¼ of
            // its diameter), left-edge with one pad of air from the cap. The
            // lit arc sweeps clockwise from 12 o'clock by the charge
            // fraction — full circle = full charge — green (the photo's neon
            // language), red at <=20 % on battery, white when charged-ish
            // and unplugged. The unlit remainder stays a dim ghost so the
            // ring reads as a gauge at every level.
            float d = Math.Min(17f * s, gh - 8f);
            float stroke = Math.Max(1.8f, d * 0.17f);   // thinner ring line (user ask)
            float ringCx = edgeL + pad + d / 2f + stroke / 2f;
            float ringCy = gt + gh / 2f;
            float frac = Math.Clamp(batteryPercent, 0f, 1f);
            Color litC = batteryCharging || frac >= 0.999f
                ? Color.FromArgb(64, 225, 64)          // the photo's lime
                : (frac <= 0.20f ? Color.FromArgb(230, 90, 90) : Color.White);
            var ringBox = new RectangleF(ringCx - d / 2f, ringCy - d / 2f, d, d);
            using (var ghost = new Pen(Color.FromArgb(56, 255, 255, 255), stroke))
                g.DrawEllipse(ghost, ringBox.X + stroke / 2f, ringBox.Y + stroke / 2f,
                              d - stroke, d - stroke);
            {
                float rIn = d / 2f - stroke / 2f;      // arc box fits the stroke
                var arcBox = new RectangleF(ringCx - rIn, ringCy - rIn, rIn * 2f, rIn * 2f);
                int sweep = (int)Math.Round(358f * Math.Max(0.01f, frac));
                if (frac < 0.005f) sweep = 0;
                if (sweep > 0)
                    using (var lit = new Pen(litC, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        g.DrawArc(lit, arcBox, -90f, sweep);   // 12 o'clock start, clockwise
            }
            int rightOfRing = (int)(ringCx + d / 2f + stroke);

            int waveW = (int)(26 * s);
            int gap = (int)(10 * s);
            var waveRect = new Rectangle(edgeR - pad - waveW, gt, waveW, gh);

            const TextFormatFlags idleFlags = TextFormatFlags.NoPadding |
                TextFormatFlags.SingleLine | TextFormatFlags.HorizontalCenter |
                TextFormatFlags.VerticalCenter;
            int bandL = rightOfRing + gap;
            int bandR = waveRect.X - gap;

            string full = DateTime.Now.ToString("h:mm tt");
            string shortT = DateTime.Now.ToString("h:mm");
            var bigFont = CachedFont("Segoe UI", 10F, FontStyle.Bold);
            var smallFont = CachedFont("Segoe UI", 8.6F, FontStyle.Bold);

            string timeText = full;
            Font timeFont = bigFont;
            Size need = TextRenderer.MeasureText(g, full, bigFont,
                new Size(4000, gh), idleFlags);
            if (need.Width > bandR - bandL)
            {
                Size needShort = TextRenderer.MeasureText(g, shortT, bigFont,
                    new Size(4000, gh), idleFlags);
                if (needShort.Width <= bandR - bandL)
                    timeText = shortT;
                else
                {
                    // last compact attempt: short text + small font + the
                    // waveform yields its slot to the clock
                    timeText = shortT;
                    timeFont = smallFont;
                    Size needTiny = TextRenderer.MeasureText(g, shortT, smallFont,
                        new Size(4000, gh), idleFlags);
                    if (needTiny.Width > bandR - bandL)
                    {
                        // genuinely no room for both: centre the time between
                        // the bars and the body's right inner edge and drop
                        // the waveform for this face
                        bandR = edgeR - pad;
                        waveRect = Rectangle.Empty;
                    }
                }
            }

            if (bandR > bandL)
                TextRenderer.DrawText(g, timeText, timeFont,
                    new Rectangle(bandL, gt, bandR - bandL, gh), Color.White, idleFlags);
            if (waveRect != Rectangle.Empty)
                DrawIdleEqualizer(g, waveRect, edgeR, pad, s);
        }

        // The RIGHT-edge equaliser, exactly as the reference: FOUR thin white
        // bars of UNEQUAL heights, vertically centred, sharp corners, flush
        // one pad off the pill's rounded cap. Live levels still drive the bar
        // heights (min floor so idle keeps the glyph present), and the whole
        // group is RIGHT-aligned to edgeR - pad so it truly reaches the far
        // edge instead of drifting into the middle.
        private void DrawIdleEqualizer(Graphics g, Rectangle area, int edgeR, int pad, float s)
        {
            const int bars = 4;
            float bw = Math.Max(2.6f, 3.0f * s);
            float gp = Math.Max(3.0f, 3.6f * s);
            float totalW = bars * bw + (bars - 1) * gp;
            float hMax = Math.Min(area.Height - 6f, 16f * s);
            float startX = edgeR - pad - totalW;              // right-anchored
            float cy = area.Y + area.Height / 2f;
            using var w = new SolidBrush(Color.FromArgb(230, 255, 255, 255));
            for (int i = 0; i < bars; i++)
            {
                float lvl = i < waveformLevels.Length ? waveformLevels[i] : 0.3f;
                float bh = Math.Max(4f * s, (0.35f + 0.65f * Math.Clamp(lvl, 0f, 1f)) * hMax);
                g.FillRectangle(w, startX + i * (bw + gp), cy - bh / 2f, bw, bh);
            }
        }

        private void DrawCollapsedMediaRow(Graphics g, int rowHeight)
        {
            const int iconSize = 28;
            int left = WinX(14);          // was const 14 (window edge)
            int gt = GlassTop, gh = Math.Min(rowHeight, GlassInnerH);
            var iconRect = new Rectangle(left, gt + (gh - iconSize) / 2, iconSize, iconSize);

            Image? art = albumArtBox.Image ?? appIconBadge.Image;
            if (!DrawPauseAwareArt(g, art, iconRect, 0.32f))   // radius mirrored from old code
            {
                using var dotBrush = new SolidBrush(albumAccentColor);
                g.FillEllipse(dotBrush, left + iconSize / 2 - 4, rowHeight / 2 - 4, 8, 8);
            }

            // Resting stays exactly two things: artwork and the live
            // visualizer. The song name belongs to the peek band below.
            // right-anchored: the OLD patch ADDED the inset, which pushed the
            // visualizer toward the left - the opposite of hugging the body. The
            // remap handles it, and the band narrows automatically.
            var waveRect = new Rectangle(WinX(GlassRight - 51f), gt, 34, gh);
            _ = plannerProbe;

            bool hasTitle = !string.IsNullOrWhiteSpace(mediaText);

            // ── LIVE LYRIC ON THE COLLAPSED PILL ──
            // With the lyrics panel open, the resting pill shows the CURRENT line
            // centred between the artwork and the visualiser. The window width it
            // really needs is published to lyricWantedPx, which DecideTargetSize
            // already reads - the island grows to the words instead of cutting
            // them to the island.
            bool lineShown = false;
            string line = "";
            if (lyricsOpen && !clicked && lyrics.HasLyrics)
            {
                int idxL = lyrics.LineAt(GetCurrentPosition());
                if (pillLyricShown != int.MinValue && pillLyricShown >= idxL &&
                    (DateTime.Now - pillLyricTapAt).TotalSeconds < 26) idxL = pillLyricShown;
                line = idxL >= 0 ? lyrics.TextAt(idxL) : "";
            }
            if (line.Length > 0)
            {
                lineShown = true;
                var lf = CachedFont("Segoe UI", 9.6F * (float)FontScale, FontStyle.Bold);
                int textW = MeasureLogical(line, lf, new Size(4000, 40),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;

                int bandL = WinX(14) + 28 + 11;
                int bandR = WinX(GlassRight - 51f) - 10;
                var band = new Rectangle(bandL, gt, Math.Max(1, bandR - bandL), gh);

                int cap = Math.Max(AutoWidthCap(), CollapsedW);      // never shrink the user's width
                int need = bandL + textW + (PillWidth - bandR) + 6;  // WINDOW width that fits the line
                lyricPillTextW = textW;
                lyricPillNeededPx = need;
                lyricPillOverflow = textW + 6 > Math.Max(1, cap - bandL - (PillWidth - bandR));

                int want = Math.Min(CeilTo(Math.Max(CollapsedW, Math.Min(need, cap)), 8), cap);
                if (SettleWidth(ref lyricWantedPx, want, ref lyricResizeAt, 1200))
                    try { RetargetSizeAnimation(DecideTargetSize()); } catch { }

                var st = g.Save();
                g.SetClip(band);
                if (!lyricPillOverflow)
                {
                    TextRenderer.DrawText(g, line, lf, band, Color.White,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                }
                else
                {
                    int span = textW + 40;
                    int off = (int)(lyricPillMarq % span);
                    TextRenderer.DrawText(g, line, lf,
                        new Rectangle(band.Right - off, 0, span, rowHeight), Color.White,
                        TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.SingleLine);
                }
                g.Restore(st);
            }
            else if (lyricWantedPx != 0)
            {
                lyricWantedPx = 0; lyricPillNeededPx = 0; lyricPillOverflow = false;
                try { RetargetSizeAnimation(DecideTargetSize()); } catch { }
            }
            pillLyricLine = lineShown && !lyricPillOverflow;

            // The visualiser is NOT displaced by the line: artwork, words and bars
            // own the pill together, the band being exactly what widens.
            if (waveHover && (hasTitle || lineShown) && !clicked && rowHeight >= 40)
                DrawTransportChip(g, waveRect, rowHeight);
            else
                DrawMiniWaveform(g, waveRect, 7);
        }

        // Double-tap a FITTING collapsed line to step forward one; a scrolling
        // line keeps its taps for the marquee/expand gestures.
        void AdvancePillLyric()
        {
            if (!lyrics.HasLyrics) return;
            int count = lyrics.LineCount;
            int idx = lyrics.LineAt(GetCurrentPosition());
            int next = pillLyricShown == int.MinValue ? idx + 1 : pillLyricShown + 1;
            if (next >= count) next = count - 1;
            if (next < 0) next = 0;
            pillLyricShown = next;
            pillLyricTapAt = DateTime.Now;
            lyricPillMarq = 0f;
            RefreshVisual();
        }

        // Liquid-glass transport bead: the SAME FillLiquidGlass that renders
        // the island body, cropped to a 27px disc — no rim stroke (the
        // transparent-border request), one crisp white glyph on top.
        private void DrawTransportChip(Graphics g, Rectangle waveRect, int rowHeight)
        {
            const int d = 27;
            var chipRect = new Rectangle(waveRect.X + (waveRect.Width - d) / 2 + 3,
                (rowHeight - d) / 2, d, d);
            using (var path = new System.Drawing.Drawing2D.GraphicsPath())
            {
                path.AddEllipse(chipRect);
                var bounds = new Rectangle(0, 0, Math.Max(1, PillWidth - 1), Math.Max(1, Height - 1));
                FillLiquidGlass(g, path, bounds);
            }
            using var glyph = new SolidBrush(Theme.ControlInk);
            float cx = chipRect.X + d / 2f + 0.5f, cy = chipRect.Y + d / 2f;
            if (isPlaying)   // live SMTC transport state, not the icon cache
            {
                g.FillRectangle(glyph, cx - 4.6f, cy - 5.5f, 3.4f, 11f);
                g.FillRectangle(glyph, cx + 1.2f, cy - 5.5f, 3.4f, 11f);
            }
            else
                g.FillPolygon(glyph, new[]
                {
                    new PointF(cx - 3.6f, cy - 6f), new PointF(cx + 6f, cy),
                    new PointF(cx - 3.6f, cy + 6f),
                });
        }

        private bool waveHover;
        private Rectangle GetWaveHitRect() =>
            new(PillWidth - 66, 0, 56, Math.Min(Height, restingSize.Height));

        private void UpdateWaveHover(Point local)
        {
            bool want = hovering && !clicked && !holding &&
                overlay == OverlayKind.None &&
                activeMode == IslandMode.Media &&
                !string.IsNullOrWhiteSpace(mediaText) &&
                GetWaveHitRect().Contains(local);
            if (want == waveHover) return;
            waveHover = want;

            if (Control.MouseButtons != MouseButtons.Left)
                RefreshVisual();
        }

        // Sneak Peek keeps the resting width and grows downward. Its media row
        // is pinned to the compact height and the remaining space becomes a
        // marquee title row. No progress outline here — that's collapsed-only.
        private void DrawPeekMedia(Graphics g)
        {
            // The row rides the window's true center (60px of the 72 give
            // the band room to breathe under it); the marquee fades IN with
            // the growth and fades OUT before the closing pill could clip
            // it - no more text stranded past the edge.
            int rowH = Math.Min(Height, 60);
            float grow = Math.Clamp((Height - 54f) / (peekSize.Height - 54f), 0f, 1f);
            DrawCollapsedMediaRow(g, rowH);

            if (grow > 0.03f)
            {
            string song = string.IsNullOrWhiteSpace(mediaText) ? "No media playing" : mediaText;
            const int sidePadding = 16;
            var textRow = new Rectangle(sidePadding, rowH,
                Math.Max(1, PillWidth - sidePadding * 2),
                Math.Max(6, Height - rowH));
            textRow.Y += (int)((1f - grow) * 5f);

            // Hard stop pinned to PillWidth itself (not just the margin-
            // derived textRow width) — this is what stops the peek marquee
            // from visually running into the dot sitting just past the pill.
            int peekHardStop = PillWidth - sidePadding;

            DrawScrollingText(g, song, 9.8F, FontStyle.Bold,
                Color.FromArgb((int)(255 * grow), 255, 255, 255), textRow, ref peekMarqueeOffset, peekHardStop);
            }
        }

        private void DrawCollapsedMedia(Graphics g)
        {
            bool hasTrack = !string.IsNullOrWhiteSpace(mediaText) &&
                !string.Equals(mediaText, "No media playing", StringComparison.OrdinalIgnoreCase);

            if (!hasTrack)
            {
                // IDLE (nothing playing): the unified status face — battery
                // bars left · time centre · waveform right — in EVERY style.
                DrawIdleStatusRow(g, Height);
                return;
            }

            DrawCollapsedMediaRow(g, Height);

            // Progress starts at the upper-left, travels down and around the
            // lower edge, then finishes at the upper-right.
            if (trackDuration > TimeSpan.Zero)
            {
                float progress = (float)Math.Clamp(
                    GetCurrentPosition().TotalSeconds / trackDuration.TotalSeconds, 0d, 1d);
                DrawProgressOutline(g, progress, albumAccentColor);
            }

            // two-finger feedback, layered over the pill's ambient row:
            // the skip flash outranks everything, then the volume chip, then
            // the in-progress swipe hint; only one is ever up at a time.
            if (DateTime.Now < pillSkipFlashUntil)
                DrawPillSwipe(g, pillSkipFlashDir, 1f, true);
            else if (DateTime.Now < pillVolUntil)
                DrawPillVolumeChip(g);
            else if (PillSwipeHintLive)
                DrawPillSwipe(g, pillHwDir, Math.Abs(pillHwAccum) / PillHwCommit, false);
        }

        // ── Page indicator ── the classic right-edge column stays the dock
        // for every card EXCEPT the ask (Search) card, which wears the
        // reference bar: there the dots join into one quiet row centred in
        // the card's bottom band. Same pill idiom, rotated — in the row the
        // ACTIVE dot stretches sideways where it stretches downward in the
        // column. In floating both variants anchor to the visible GLASS
        // edges, not the transparent window margin — the verified early fix.
        private const int IndicatorDotSize = 5;
        private const int IndicatorPitch = 14;
        private const int IndicatorZone = 18;

        // The ask card owns the bottom-row variant; every other card keeps
        // the classic column untouched.
        private bool DotsRowMode =>
            CardShowing && !holding && activeMode == IslandMode.Search && PageCount() > 1;

        private bool IndicatorVisible =>
            DotsRowMode ||
            (CardShowing && PageCount() > 1 &&
             Height >= (PageCount() - 1) * IndicatorPitchNow() + IndicatorDotSize + 8);

        private int IndicatorPitchNow()
        {
            int pages = Math.Max(2, PageCount());
            if (Height >= (pages - 1) * IndicatorPitch + IndicatorDotSize + 10)
                return IndicatorPitch;
            return Math.Max(10, (Height - IndicatorDotSize - 6) / (pages - 1));
        }

        private int IndicatorTopY()
        {
            int span = (PageCount() - 1) * IndicatorPitchNow() + IndicatorDotSize;
            return Floating ? GlassTop + (GlassInnerH - span) / 2 : Height / 2 - span / 2;
        }

        private int IndicatorAnchor => PillWidth - 1 - (Floating ? FloatSide : 0);

        // ── bottom-row geometry (ask card only) ──
        // Centre line of the band: 11 logical px above the glass bottom,
        // clear of the rim hairline and of the footer text on each side.
        private int IndicatorRowY()
            => (Floating ? GlassTop + GlassInnerH : Height) - 11;

        // x of one dot's centre — the whole row is always centred, whatever
        // the live page count (the download page joins and leaves it).
        private int IndicatorDotX(int index)
        {
            int n = PageCount();
            return PillWidth / 2 + (int)Math.Round((index - (n - 1) / 2.0) * IndicatorPitch);
        }

        private Rectangle GetIndicatorDotRect(int index)
        {
            bool active = index == pageIndex && activeMode == PageAt(index);
            if (DotsRowMode)
            {
                int wd = active ? IndicatorPitch - 3 : IndicatorDotSize;
                int cx = IndicatorDotX(index);
                return new Rectangle(cx - wd / 2, IndicatorRowY() - IndicatorDotSize / 2,
                    wd, IndicatorDotSize);
            }
            int pitch = IndicatorPitchNow();
            int centerY = IndicatorTopY() + index * pitch + IndicatorDotSize / 2;
            int h = active ? pitch : IndicatorDotSize;
            int ci = Math.Min((int)Math.Round(ContentInsetInBand(centerY - h, centerY + h)),
                              PillWidth / 2 - IndicatorZone);
            return new Rectangle(IndicatorAnchor - 12 - ci, centerY - h / 2, IndicatorDotSize, h);
        }

        private Rectangle GetIndicatorHitRect(int index)
        {
            if (!IndicatorVisible) return Rectangle.Empty;
            if (DotsRowMode)
            {
                int cx = IndicatorDotX(index);
                return new Rectangle(cx - IndicatorPitch / 2, IndicatorRowY() - IndicatorZone / 2,
                    IndicatorPitch, IndicatorZone);
            }
            int pitch = IndicatorPitchNow();
            int centerY = IndicatorTopY() + index * pitch + IndicatorDotSize / 2;
            int zi = Math.Min((int)Math.Round(ContentInsetInBand(centerY - pitch, centerY + pitch)),
                              PillWidth / 2 - IndicatorZone);
            return new Rectangle(IndicatorAnchor - IndicatorZone - zi + 1, centerY - pitch / 2,
                IndicatorZone, pitch);
        }

        private void DrawPageIndicator(Graphics g)
        {
            if (!IndicatorVisible) return;

            for (int i = 0; i < PageCount(); i++)
            {
                bool active = i == pageIndex && activeMode == PageAt(i);
                using var brush = new SolidBrush(active
                    ? Theme.OnGlass(230)
                    : Theme.OnGlass(75));
                FillRoundedRectangle(g, brush, GetIndicatorDotRect(i), 2);
            }
        }


        // Battery-mode icon: a clean horizontal capsule, thin outline, no
        // terminal nub, accent fill from the left. One glyph now that the
        // ring variant existed only for the deleted bubble.
        private void DrawBatteryCapsuleIcon(Graphics g, Rectangle area, Color accent)
        {
            int w = Math.Max(20, Math.Min(area.Width, 30));
            int h = Math.Max(10, area.Height / 2);
            var body = new Rectangle(area.X + (area.Width - w) / 2,
                area.Y + (area.Height - h) / 2, w, h);

            using (var outline = new Pen(Color.FromArgb(200, 235, 235, 235), 1.6f))
            using (var outlinePath = RoundedRectangle(body, h / 2))
                g.DrawPath(outline, outlinePath);

            const int inset = 3;
            int innerW = Math.Max(1, body.Width - inset * 2);
            int innerH = Math.Max(2, body.Height - inset * 2);
            int fillW = (int)(innerW * Math.Clamp(batteryPercent, 0f, 1f));
            if (fillW > 1)
            {
                using var fill = new SolidBrush(accent);
                FillRoundedRectangle(g, fill,
                    new Rectangle(body.X + inset, body.Y + inset, fillW, innerH),
                    Math.Max(1, innerH / 2));
            }
        }

        // Top-right corner, per the reference — no longer trailing the city
        // text. Both the painter and the click handler read this one source.
        private Rectangle GetWeatherRefreshRect()
        {
            float s = Sc;
            int w = Math.Max(PillWidth, 300);
            int rightGuard = IndicatorVisible ? IndicatorZone : 0;
            int sz = (int)Math.Round(17 * s);
            return new Rectangle(w - rightGuard - sz - (int)Math.Round(14 * s), (int)Math.Round(12 * s), sz, sz);
        }

        // The sky block, painted offscreen at 80% strength and clipped to the
        // notch silhouette — vertical day/night gradient, low sun bloom by
        // day, twinkling star scatter by night, all dissolving rightward
        // into the card's black long before the clock column.
        // The sky is repainted into ONE reusable bitmap: it only changes with
        // the weather code, day/night, or the card's geometry — and its
        // twinkle is quantized to 20 Hz. Before this, every frame of a page
        // turn (60-120 per morph) allocated a fresh full-card ARGB bitmap and
        // re-rendered the gradient, the sun bloom / 26 stars and the dissolve
        // from scratch — the weather card strobing while it settled.
        private Bitmap? skyCache;
        private string skyCacheKey = "";

        private void DrawSkyWash(Graphics g, int w, int h, int colWidth)
        {
            int skyW = Math.Min(Math.Max(2, w), (int)(colWidth * 2.1f));
            int skyH = Math.Max(2, h);

            // THE SKY IS STATIC — gradients, sun bloom and the dissolve only
            // move with geometry, conditions or day/night. The key used to
            // carry a 50 ms tick (for the star twinkle), which turned this
            // "cache" into a guaranteed full bitmap rebuild ~20x every second
            // the weather card sat open: a fresh card-sized ARGB allocation
            // plus two interpolate-color gradients on the UI THREAD, forever,
            // while nothing visibly changed. The reported weather-card lag.
            // Stars now paint live over the cached sky (see below), so the
            // twinkle rides the real frame clock and the churn is gone.
            //
            // The cache also quantises SIZE to 32 px buckets: during an open/
            // close morph every frame used to be a new exact pixel size = a
            // new full rebuild (60-120 per morph, the stutter WHILE opening
            // the card). Now a morph crosses only a couple of buckets and the
            // bitmap is stretched to the exact rect — a soft gradient scaled
            // a few percent is the same gradient.
            int qw = CeilTo(skyW, 32), qh = CeilTo(skyH, 32);
            string key = qw + "x" + qh + "|" + weatherIconKind + (weatherIsDay ? "d" : "n");
            float skyAlpha = Theme.Frosted ? .52f : .8f;
            if (skyCache is not { } bmpCached || skyCacheKey != key)
            {
                skyCache?.Dispose();
                skyCache = BuildSkyBitmap(qw, qh, colWidth);
                skyCacheKey = key;
            }
            var bmp = skyCache!;

            var state = g.Save();
            var bounds = new Rectangle(0, 0, Math.Max(1, PillWidth - 1), Math.Max(1, Height - 1));
            using (var np = FlaredNotchPath(GlassRect(bounds), Math.Min(CardCorner, Height / 2)))
                g.SetClip(np, CombineMode.Intersect);
            using (var attrs = new System.Drawing.Imaging.ImageAttributes())
            {
                var m = new System.Drawing.Imaging.ColorMatrix { Matrix33 = skyAlpha };
                attrs.SetColorMatrix(m, System.Drawing.Imaging.ColorMatrixFlag.Default,
                    System.Drawing.Imaging.ColorAdjustType.Bitmap);
                g.DrawImage(bmp, new Rectangle(0, 0, skyW, skyH),
                    0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, attrs);
            }

            if (!weatherIsDay)
            {
                // Same golden-angle scatter, same radii, same sine. Star
                // pixels used to bake into the bitmap and share its alpha
                // scale; drawing them straight onto the frame is exactly the
                // SAME image once their alpha carries that factor too
                // (SourceOver compositing is associative: m*s*star over m*sky
                // over desk == s'*(star over sky) with s' = m*s). One brush,
                // recolored per size bucket.
                float tw0 = (float)(Environment.TickCount64 / 50.0) * 0.05f;
                using var starBrush = new SolidBrush(Color.FromArgb(0, 242, 246, 255));
                for (int i = 0; i < 26; i++)
                {
                    float fx = (i * .7548776f) % 1f;
                    float fy = (i * .618034f) % 1f;
                    float px = 6 + fx * (skyW * .86f);
                    float py = 4 + fy * skyH * .55f;
                    float tw = .5f + .5f * (float)Math.Sin(tw0 * 1.15 + i * 2.3);
                    int a = (int)((50 + 150 * tw) * skyAlpha);
                    float r = i % 5 == 0 ? 1.5f : 1f;
                    starBrush.Color = Color.FromArgb(a, 242, 246, 255);
                    g.FillEllipse(starBrush, px, py, r * 2, r * 2);
                }
            }
            g.Restore(state);
        }

        private Bitmap BuildSkyBitmap(int skyW, int skyH, int colWidth)
        {
            var bmp = new Bitmap(skyW, skyH, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var bg = Graphics.FromImage(bmp))
            {
                bg.SmoothingMode = SmoothingMode.AntiAlias;
                bg.CompositingQuality = CompositingQuality.HighQuality;
                bg.Clear(Color.Transparent);

                SkyTones(out Color top, out Color horizon);
                var vRect = new Rectangle(0, 0, skyW, skyH);
                using (var v = new LinearGradientBrush(vRect, top, horizon, 90f, true))
                {
                    var cb = new System.Drawing.Drawing2D.ColorBlend
                    {
                        Colors = new[] { top, SkyMix(top, horizon, .4f), SkyMix(top, horizon, .72f), horizon },
                        Positions = new[] { 0f, .38f, .7f, 1f },
                    };
                    v.InterpolationColors = cb;
                    bg.FillRectangle(v, vRect);
                }

                if (weatherIsDay)
                {
                    var sunRect = new Rectangle(-54, -40, 190, 150);
                    using var sp = new GraphicsPath();
                    sp.AddEllipse(sunRect);
                    using var sun = new PathGradientBrush(sp)
                    {
                        CenterPoint = new PointF(62f, 34f),
                        CenterColor = Color.FromArgb(150, 255, 241, 205),
                        SurroundColors = new[] { Color.FromArgb(0, 255, 241, 205) },
                    };
                    bg.FillEllipse(sun, sunRect);
                }
                // (night stars moved to DrawSkyWash — drawn live over the
                // cached sky so this bitmap never needs a timed rebuild)

                // breathe out rightward: black creeps in as x grows, so the
                // sky dissolves past the weather block instead of ending at it
                int fadeX = (int)(colWidth * .5f);
                int fadeW = Math.Max(2, skyW - fadeX);
                var hRect = new Rectangle(fadeX, 0, fadeW, skyH);
                using (var hf = new LinearGradientBrush(hRect,
                    Color.FromArgb(0, 0, 0, 0), Color.FromArgb(255, 0, 0, 0), 0f, true))
                {
                    var cb = new System.Drawing.Drawing2D.ColorBlend
                    {
                        Colors = new[]
                        {
                            Color.FromArgb(0, 0, 0, 0), Color.FromArgb(70, 0, 0, 0),
                            Color.FromArgb(190, 0, 0, 0), Color.FromArgb(255, 0, 0, 0),
                        },
                        Positions = new[] { 0f, .4f, .78f, 1f },
                    };
                    hf.InterpolationColors = cb;
                    bg.FillRectangle(hf, hRect);
                }
            }
            return bmp;
        }

        private static Color SkyMix(Color a, Color b, float t) => Color.FromArgb(
            (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

        private void SkyTones(out Color top, out Color horizon)
        {
            (Color, Color) d = weatherIconKind switch
            {
                "sun"    => (Color.FromArgb(84, 140, 208), Color.FromArgb(178, 216, 246)),
                "partly" => (Color.FromArgb(96, 130, 174), Color.FromArgb(172, 192, 214)),
                "cloud"  => (Color.FromArgb(96, 106, 124), Color.FromArgb(150, 158, 172)),
                "fog"    => (Color.FromArgb(112, 118, 128), Color.FromArgb(156, 160, 168)),
                "rain"   => (Color.FromArgb(52, 72, 102), Color.FromArgb(106, 130, 156)),
                "snow"   => (Color.FromArgb(98, 122, 154), Color.FromArgb(178, 202, 226)),
                "storm"  => (Color.FromArgb(44, 40, 72), Color.FromArgb(92, 84, 122)),
                _        => (Color.FromArgb(84, 140, 208), Color.FromArgb(178, 216, 246)),
            };
            if (weatherIsDay) { top = d.Item1; horizon = d.Item2; return; }
            top = SkyDim(d.Item1); horizon = SkyDim(d.Item2);
        }

        private static Color SkyDim(Color c) => Color.FromArgb(
            Math.Min(255, c.R * 10 / 255 + 9),
            Math.Min(255, c.G * 11 / 255 + 11),
            Math.Min(255, c.B * 17 / 255 + 28));

        // Character trim for GDI+ draw paths (TextRenderer's EndEllipsis
        // isn't available there).
        private static string TrimToFit(Graphics g, string text, Font fnt,
            StringFormat fmt, int maxPx)
        {
            if (g.MeasureString(text, fnt, int.MaxValue, fmt).Width <= maxPx) return text;
            string cut = text;
            while (cut.Length > 1 && g.MeasureString(cut + "…", fnt, int.MaxValue, fmt).Width > maxPx)
                cut = cut[..^1];
            return cut.TrimEnd() + "…";
        }

        // Chrome's reload: an open ring whose endpoint wears a proper arrow
        // head pointing along the clockwise tangent, gap centred on top.
        private static void DrawRefreshGlyph(Graphics g, Rectangle area, Color color)
        {
            var r = Rectangle.Inflate(area, 0, 0);
            using var pen = new Pen(color, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            const float start = 288, sweep = 324;           // GDI+ y-down/cw angles
            g.DrawArc(pen, r, start, sweep);

            double e = (start + sweep) * Math.PI / 180.0;   // 252° — near top, gap's left lip
            float rx = r.Width / 2f - 0.8f, ry = r.Height / 2f - 0.8f;
            float ex = r.X + r.Width / 2f + (float)Math.Cos(e) * rx;
            float ey = r.Y + r.Height / 2f + (float)Math.Sin(e) * ry;
            float dx = -(float)Math.Sin(e), dy = (float)Math.Cos(e);   // clockwise tangent
            using var head = new SolidBrush(color);
            g.FillPolygon(head, new[]
            {
                new PointF(ex + dx * 5.2f, ey + dy * 5.2f),
                new PointF(ex - dy * 3.1f + dx * 0.6f, ey + dx * 3.1f + dy * 0.6f),
                new PointF(ex + dy * 3.1f + dx * 0.6f, ey - dx * 3.1f + dy * 0.6f),
            });
        }

        // Collapsed face of the Today page: one vertically centred row —
        // time left, capsule right, percentage between them on hover. The
        // percentage is drawn with exactly the flags it was measured with
        // (no padding mismatch, no EndEllipsis to bite), and every string's
        // true width is reported back to GetTodayWideSize — so the pill
        // self-sizes until the whole readout fits.
        private void DrawCollapsedToday(Graphics g)
        {
            // battery capsule rides the body edge too (right side, pill band)
            int bi = (int)Math.Round(ContentInsetInBand(0f, Height));
            var capRect = new Rectangle(GlassRight - 14 - 26 - bi, GlassTop + (GlassInnerH - 16) / 2, 26, 16);
            const TextFormatFlags mFlags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;

            string timeText = DateTime.Now.ToString("h:mm tt");
            var timeFont = CachedFont("Segoe UI", 10F, FontStyle.Bold);
            int timeW = TextRenderer.MeasureText(g, timeText, timeFont,
                new Size(900, Height), mFlags).Width;

            string pct = "";
            var pctFont = CachedFont("Segoe UI", 11F, FontStyle.Bold);
            int pctW = 0;
            bool wide = PillWidth > restingSize.Width + 6;
            if (todayBattery && wide)
            {
                pct = $"{(int)Math.Round(Math.Clamp(batteryPercent, 0f, 1f) * 100)}%";
                pctW = TextRenderer.MeasureText(g, pct, pctFont,
                    new Size(900, Height), mFlags).Width;
            }
            int pctBoxW = pctW > 0 ? pctW + 8 : 0;

            // report the exact requirement to the sizer (feedback loop)
            todayNeededPx = 16 + timeW + 10 + (pctBoxW > 0 ? pctBoxW + 10 : 0) + 26 + 14;

            var pctRect = pctW == 0
                ? Rectangle.Empty
                : new Rectangle(capRect.X - 14 - pctBoxW, 0, pctBoxW, Height);
            int textRight = pctRect.IsEmpty ? capRect.X - 14 : pctRect.X - 10;
            var row = new Rectangle(16, 0, Math.Max(1, textRight - 16), Height);

            DrawTextAt(g, timeText, 10F, FontStyle.Bold, Color.White, row, false);

            if (todayBattery)
            {
                Color accent = batteryCharging ? Color.FromArgb(100, 220, 130)
                    : (batteryPercent <= 0.2f ? Color.FromArgb(230, 90, 90) : Color.White);
                if (!pctRect.IsEmpty)
                    TextRenderer.DrawText(g, pct, pctFont, pctRect, accent,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
                        TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
                DrawBatteryCapsuleIcon(g, capRect, accent);
            }
        }

        // Three-column "Today" card — weather / big clock+date / agenda —
        // matching the reference video's expanded notch widget, separated by
        // thin vertical hairlines the way the original does.
        // Weather card after the reference pass: NO clock (the pill already
        // reads time), city top-left, big temp + condition in the same place,
        // refresh moved to the top-right corner, the sun arc across the
        // MIDDLE on its own row, and the real hourly strip along the bottom.
        // Everything scales with Sc, so 125/150% displays stop clipping the
        // lines the fixed-96dpi boxes used to amputate.
        // The weather card BAKES itself (same medicine the calendar page uses):
        // the whole composition — sky, sun arc curve, six vector icons, all the
        // text — is rendered ONCE into a cached bitmap and blitted every frame.
        // Rebuild happens only when the weather facts, the size buckets or the
        // minute actually change. The per-frame paint storm that was starving
        // the pump on this page becomes a single DrawImage.
        private Bitmap? todayBake;
        private string todayBakeKey = "";

        private void DrawTodayPanel(Graphics g)
        {
            long tsp0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int wB = Math.Max(PillWidth, 300);
            int hB = Math.Max(Height, (int)Math.Round(150 * Sc));
            var hbS = new System.Text.StringBuilder();
            int hN = Math.Min(weatherHours.Count, 5);
            for (int hi = 0; hi < hN; hi++)
                hbS.Append(weatherHours[hi].Time).Append('~').Append(weatherHours[hi].Temp).Append(';');

            string key = wB + "x" + hB + "|" + weatherIconKind + (weatherIsDay ? "d" : "n")
                + "|" + weatherCity + "|" + weatherCondition + "|" + weatherTemp
                + "|" + weatherSunrise + weatherSunset
                + "|" + hbS + "|" + DateTime.Now.ToString("yyyyMMddHH");

            if (todayBake is not { } cachedBmp || todayBakeKey != key)
            {
                long bake0 = System.Diagnostics.Stopwatch.GetTimestamp();
                var bmp = new Bitmap(wB, hB, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var bg = Graphics.FromImage(bmp))
                {
                    bg.SmoothingMode = SmoothingMode.AntiAlias;
                    bg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                    bg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    bg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    bg.CompositingQuality = CompositingQuality.HighQuality;
                    bg.Clear(Color.Transparent);
                    DrawTodayBaked(bg);
                }
                todayBake?.Dispose();
                todayBake = bmp;
                todayBakeKey = key;
                double bakeMs = (System.Diagnostics.Stopwatch.GetTimestamp() - bake0) * 1000.0
                                / System.Diagnostics.Stopwatch.Frequency;
                WatchdogLog("TODAY-BAKE " + bakeMs.ToString("0.0") + "ms (" + wB + "x" + hB + ")");
            }

            var bake = todayBake!;
            g.DrawImage(bake, 0, 0, wB, hB);   // ONE call replaces the whole page

            // the refresh button's press flash stays LIVE on top of the bake
            {
                var refresh = GetWeatherRefreshRect();
                float rpLive = GetPressFlash(5);
                if (rpLive > 0.01f)
                {
                    using var hb = new SolidBrush(Color.FromArgb((int)(70 * rpLive), 255, 255, 255));
                    g.FillEllipse(hb, refresh.X - 3, refresh.Y - 3, refresh.Width + 6, refresh.Height + 6);
                    DrawRefreshGlyph(g, refresh, Color.White);
                }
            }

            double tspMs = (System.Diagnostics.Stopwatch.GetTimestamp() - tsp0) * 1000.0
                           / System.Diagnostics.Stopwatch.Frequency;
            System.Threading.Volatile.Write(ref stallTodayPaintMs, tspMs);
        }

        // The former per-frame body, now bake-time only. Logic untouched.
        private void DrawTodayBaked(Graphics g)
        {
            float s = Sc;
            int w = Math.Max(PillWidth, 300);
            int h = Math.Max(Height, (int)Math.Round(150 * s));
            int rightGuard = IndicatorVisible ? IndicatorZone : 0;
            int bodyW = Math.Max(140, w - rightGuard);
            int colW = Math.Max((int)(126 * s), (int)(bodyW * 0.42f));   // temp/city column

            if (weatherTemp.Length > 0 && Theme.SkyOK)
                DrawSkyWash(g, w, h, bodyW);

            Color wxInk = Theme.SkyOK && weatherIsDay
                ? Color.FromArgb(16, 24, 32) : Color.FromArgb(240, 245, 250);

            // ---- city top-left + refresh top-right (its own row now) ----
            string cityLine = string.IsNullOrWhiteSpace(weatherCity)
                ? "Unknown place — set a city in Settings" : weatherCity;
            int cityMax = Math.Max(40, (int)(bodyW * 0.55));
            DrawTextAt(g, cityLine, 9.5F, FontStyle.Bold, wxInk,
                new Rectangle((int)Math.Round(16 * s), (int)Math.Round(12 * s),
                    cityMax, (int)Math.Round(16 * s)), false);

            var refresh = GetWeatherRefreshRect();
            float rp = GetPressFlash(5);
            if (rp > 0.01f)
            {
                using var hb = new SolidBrush(Color.FromArgb((int)(70 * rp), 255, 255, 255));
                g.FillEllipse(hb, refresh.X - 3, refresh.Y - 3, refresh.Width + 6, refresh.Height + 6);
            }
            DrawRefreshGlyph(g, refresh, rp > 0.01f ? Color.White : wxInk);

            // ---- temp + condition, same corner as always, just taller ----
            string temp = string.IsNullOrWhiteSpace(weatherTemp) ? "--°" : weatherTemp;
            DrawTextAt(g, temp, 30F, FontStyle.Bold, Color.White,
                new Rectangle((int)Math.Round(13 * s), (int)Math.Round(28 * s),
                    (int)Math.Round(170 * s), (int)Math.Round(58 * s)), false);
            DrawTextAt(g, weatherCondition, 9.5F, FontStyle.Regular, wxInk,
                new Rectangle((int)Math.Round(17 * s), (int)Math.Round(84 * s), colW,
                    (int)Math.Round(15 * s)), false);

            int stripH = weatherHours.Count > 0 ? (int)Math.Round(60 * s) : 0;
            // ---- the sun arc starts RIGHT BESIDE the temperature block ----
            DrawSunArc(g, colW + (int)Math.Round(14 * s),
                Math.Min((int)Math.Round(112 * s), h - stripH - (int)Math.Round(16 * s)),
                Math.Max(90, bodyW - colW - (int)Math.Round(34 * s) - rightGuard),
                Math.Max(28, h - stripH - (int)Math.Round(120 * s)));

            // ---- real hourly strip ----
            int n = Math.Min(weatherHours.Count, 5);
            if (n > 0)
            {
                int stripTop = h - (int)Math.Round(60 * s);
                using (var topRule = new Pen(Theme.Hair(16), 1f))
                    g.DrawLine(topRule, (int)Math.Round(16 * s), stripTop, bodyW - (int)Math.Round(8 * s), stripTop);
                int cellW = Math.Max(30, (bodyW - (int)Math.Round(32 * s)) / n);
                for (int i = 0; i < n; i++)
                {
                    var hr = weatherHours[i];
                    int cx = (int)Math.Round(16 * s) + i * cellW;
                    DrawTextAt(g, hr.Time, 7.6F, FontStyle.Regular, Color.FromArgb(150, 152, 162),
                        new Rectangle(cx, (int)Math.Round(6 * s) + stripTop, cellW, (int)Math.Round(12 * s)), true);
                    DrawWeatherIcon(g, new Rectangle(cx + cellW / 2 - (int)Math.Round(9.5f * s),
                        stripTop + (int)Math.Round(19 * s), (int)Math.Round(19 * s), (int)Math.Round(19 * s)),
                        hr.IconKind, true);
                    DrawTextAt(g, hr.Temp, 9.4F, FontStyle.Bold, Color.White,
                        new Rectangle(cx, stripTop + (int)Math.Round(40 * s), cellW, (int)Math.Round(14 * s)), true);
                    if (i > 0)
                    {
                        using var sep = new Pen(Theme.Hair(12), 1f);
                        g.DrawLine(sep, cx, stripTop + (int)Math.Round(8 * s),
                            cx, h - (int)Math.Round(12 * s));
                    }
                }
            }

        }

        private void DrawSunArc(Graphics g, int x, int baseY, int wdt, int heightBudget)
        {
            float s = Sc;
            DateTime now = DateTime.Now;
            var sr = sunriseAt != DateTime.MinValue ? sunriseAt
                : new DateTime(now.Year, now.Month, now.Day, 6, 0, 0);
            var ss = sunsetAt != DateTime.MinValue ? sunsetAt
                : new DateTime(now.Year, now.Month, now.Day, 18, 0, 0);
            double span = Math.Max(60, (ss - sr).TotalMinutes);
            double tRaw = (now - sr).TotalMinutes / span;
            float t = (float)Math.Clamp(tRaw, 0.03, 0.97);
            bool dayNow = weatherIsDay;

            int amp = Math.Clamp((int)(heightBudget * 0.55f), 16, (int)(62 * s));
            float yAt(float tt) => baseY + (float)Math.Sin(tt * Math.PI) * -amp;
            float xAt(float tt) => x + tt * wdt;

            var pts = new List<PointF>();
            for (int i = 0; i <= 40; i++) { float tt = i / 40f; pts.Add(new PointF(xAt(tt), yAt(tt))); }
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var curvePen = dayNow && Theme.SkyOK
                    ? new Pen(Color.FromArgb(210, 255, 208, 96), 1.8f)
                    : new Pen(Theme.OnGlass(64), 1.5f) { DashStyle = DashStyle.Dot })
            using (var smooth = new GraphicsPath())
            {
                smooth.AddCurve(pts.ToArray());
                g.DrawPath(curvePen, smooth);
            }

            float sx = xAt(t), sy = yAt(t);
            if (dayNow)
            {
                using var halo = new SolidBrush(Color.FromArgb(46, 255, 214, 96));
                g.FillEllipse(halo, sx - 9 * s, sy - 9 * s, 18 * s, 18 * s);
                using var sun = new SolidBrush(Color.FromArgb(255, 236, 178, 84));
                g.FillEllipse(sun, sx - 5 * s, sy - 5 * s, 10 * s, 10 * s);
            }
            else
            {
                using var moon = new SolidBrush(Color.FromArgb(230, 234, 240, 250));
                g.FillEllipse(moon, sx - 4.5f * s, sy - 4.5f * s, 9 * s, 9 * s);
            }

            if (weatherSunrise.Length > 0)
            {
                DrawTextAt(g, "↑ " + weatherSunrise, 7.4F, FontStyle.Regular,
                    Color.FromArgb(120, (int)Theme.Text2.R, (int)Theme.Text2.G, (int)Theme.Text2.B),
                    new Rectangle(x - (int)Math.Round(6 * s), baseY + (int)Math.Round(6 * s),
                        (int)Math.Round(60 * s), (int)Math.Round(12 * s)), false);
                DrawTextAt(g, weatherSunset + " ↓", 7.4F, FontStyle.Regular,
                    Color.FromArgb(120, (int)Theme.Text2.R, (int)Theme.Text2.G, (int)Theme.Text2.B),
                    new Rectangle(x + wdt - (int)Math.Round(54 * s), baseY + (int)Math.Round(6 * s),
                        (int)Math.Round(60 * s), (int)Math.Round(12 * s)), false, true);
            }
        }

        // Calendar card, per the reference — plus the interactive half the
        // static widget never had: tap a day to select it; the free strip at
        // the bottom is a note/reminder slot ("18:30 take meds" becomes a
        // timed reminder that wakes the island at 18:30). Existing notes show
        // there instead, with a ✕ to clear.
        // Calendar card, per the reference — plus the interactive half the
        // static widget never had: tap a day to select it; the free strip at
        // the bottom is a note/reminder slot ("18:30 take meds" becomes a
        // timed reminder that wakes the island at 18:30). Existing notes show
        // there instead, with a ✕ to clear. Everything scales with Sc so
        // 125/150% displays show every line whole.
        private void DrawPlannerPanel(Graphics g)
        {
            // TEMP calendar-freeze probe: one line + one on-screen string per open.
            // Absent  -> the stall happens before this painter (sizing/routing).
            // Endless  -> the page paints itself in a loop.
            if (plannerProbe != "in")
            {
                plannerProbe = "in"; plannerTaps = 0;
                PlannerProbe = $"PAINT win {Width}x{Height} target {targetSize.Width}x{targetSize.Height} " +
                    $"anim {(sizeAnimationRunning ? 1 : 0)} box {Math.Max(PillWidth, 300)}x{Math.Max(Height, (int)Math.Round(140 * Sc))}";
                WatchdogLog("PLANPAINT " + PlannerProbe);
            }
            float s = Sc;
            int w = Math.Max(PillWidth, 300);
            int h = Math.Max(Height, (int)Math.Round(140 * s));
            int rightGuard = IndicatorVisible ? IndicatorZone : 0;
            var now = DateTime.Now;
            var sel = plannerSel ?? now.Date;

            DrawTextAt(g, now.ToString("MMMM yyyy").ToUpperInvariant(), 8.8F, FontStyle.Bold,
                Color.FromArgb(150, 152, 162),
                new Rectangle((int)Math.Round(22 * s), (int)Math.Round(18 * s), (int)Math.Round(140 * s), (int)Math.Round(13 * s)), false);
            DrawTextAt(g, now.Day.ToString(), 38F, FontStyle.Bold, Color.FromArgb(255, 69, 58),
                new Rectangle((int)Math.Round(18 * s), (int)Math.Round(30 * s), (int)Math.Round(112 * s), (int)Math.Round(62 * s)), false);
            DrawTextAt(g, now.ToString("dddd"), 10F, FontStyle.Regular,
                Color.FromArgb(190, 190, 198),
                new Rectangle((int)Math.Round(22 * s), (int)Math.Round(94 * s), (int)Math.Round(130 * s), (int)Math.Round(16 * s)), false);

            // weekday initials — bright enough to actually read now
            string[] initials = { "S", "M", "T", "W", "T", "F", "S" };
            int gx = (int)Math.Round(126 * s), gw = Math.Max(60, w - gx - rightGuard - (int)Math.Round(14 * s));
            float cw = gw / 7f;
            for (int c = 0; c < 7; c++)
                DrawTextAt(g, initials[c], 8.6F, FontStyle.Bold, Color.FromArgb(205, 158, 166, 182),
                    new Rectangle((int)(gx + c * cw), (int)Math.Round(20 * s), (int)cw, (int)Math.Round(12 * s)), true);

            var cells = PlannerCells(w, h, s);
            foreach (var (rect, day, _) in cells)
            {
                bool isToday = day == now.Day;
                bool isSel = day == sel.Day;
                float cxc = rect.X + rect.Width / 2f, cyc = rect.Y + rect.Height / 2f;
                if (isToday)
                {
                    float rr = Math.Min(rect.Width, rect.Height) * 0.46f;
                    using var disc = new SolidBrush(Color.FromArgb(255, 69, 58));
                    g.FillEllipse(disc, cxc - rr, cyc - rr, rr * 2, rr * 2);
                }
                else if (isSel)
                {
                    float rr = Math.Min(rect.Width, rect.Height) * 0.46f;
                    using var sel_b = new SolidBrush(Color.FromArgb(34, 255, 255, 255));
                    g.FillEllipse(sel_b, cxc - rr, cyc - rr, rr * 2, rr * 2);
                    using var ring = new Pen(Theme.OnGlass(150), 1.2f);
                    g.DrawEllipse(ring, cxc - rr, cyc - rr, rr * 2, rr * 2);
                }
                DrawTextAt(g, day.ToString(), isToday || isSel ? 9.2F : 9F,
                    isToday || isSel ? FontStyle.Bold : FontStyle.Regular,
                    isToday ? Color.White : Theme.OnGlass(isSel ? 235 : 205),
                    rect, true);
                if (DayNotes.Has(new DateTime(now.Year, now.Month, day)))
                {
                    using var ev = new SolidBrush(Color.FromArgb(255, 64, 216, 200));
                    g.FillEllipse(ev, cxc - 1.7f * s, rect.Bottom - 4.4f * s, 3.4f * s, 3.4f * s);
                }
            }

            // ---- bottom note strip ----
            int by = h - (int)Math.Round(46 * s);
            using (var rule = new Pen(Theme.Hair(14), 1f))
                g.DrawLine(rule, (int)Math.Round(18 * s), by - (int)Math.Round(8 * s),
                    w - rightGuard - (int)Math.Round(18 * s), by - (int)Math.Round(8 * s));
            int rowH = (int)Math.Round(28 * s);
            var entry = DayNotes.Get(sel);

            if (plannerEditing && plannerSel.HasValue)
            {
                var well = new Rectangle((int)Math.Round(16 * s), by, Math.Max(60, w - rightGuard - (int)Math.Round(16 * s) - (int)Math.Round(44 * s)), rowH);
                using (var wb = new SolidBrush(Theme.Surface))
                using (var wp = RoundedRectangle(well, 9))
                    g.FillPath(wb, wp);
                var textRect = new Rectangle(well.X + (int)Math.Round(10 * s), well.Y, well.Width - (int)Math.Round(16 * s), well.Height);
                if (plannerText.Length == 0)
                    DrawTextAt(g, "Note, or reminder: 18:30 name it", 9.2F, FontStyle.Regular,
                        Theme.Faint, textRect, false);
                else
                {
                    bool rtl = ContainsRtl(plannerText);
                    TextRenderer.DrawText(g, plannerText, CachedFont("Segoe UI", 9.4F, FontStyle.Regular),
                        textRect, Color.White,
                        TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine
                        | (rtl ? TextFormatFlags.RightToLeft | TextFormatFlags.Right : TextFormatFlags.Left));
                    if (DateTime.Now.Millisecond < 500 && !rtl)
                    {
                        int tw2 = TextRenderer.MeasureText(g, plannerText, CachedFont("Segoe UI", 9.4F, FontStyle.Regular),
                            new Size(9999, 20), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
                        using var caret = new SolidBrush(Color.FromArgb(220, 64, 216, 200));
                        g.FillRectangle(caret, Math.Min(textRect.Right - 3, textRect.X + tw2 + 2), well.Y + 6, 2, rowH - 12);
                    }
                }
                var send = PlannerSendRect(w, s);
                using var sb = new SolidBrush(Color.FromArgb(52, 199, 89));
                g.FillEllipse(sb, send);
                using var pen = new Pen(Color.White, 2f) { StartCap = LineCap.Round };
                g.DrawLines(pen, new[]
                {
                    new PointF(send.X + 9, send.Y + 15), new PointF(send.X + 15.5f, send.Y + 9),
                    new PointF(send.X + 22, send.Y + 15), new PointF(send.X + 15.5f, send.Y + 9),
                    new PointF(send.X + 15.5f, send.Y + 9), new PointF(send.X + 15.5f, send.Y + 22),
                });
            }
            else if (entry != null && (entry.Note.Length > 0 || entry.Remind.Length > 0))
            {
                string head = entry.Remind.Length > 0 ? entry.Remind + "  " : "";
                DrawTextAt(g, head + (entry.Note.Length > 0 ? entry.Note : "reminder"),
                    entry.Remind.Length > 0 ? 10F : 9.4F, FontStyle.Bold, Color.White,
                    new Rectangle((int)Math.Round(16 * s), by, Math.Max(40, w - rightGuard - (int)Math.Round(70 * s)), rowH), false);
                var del = PlannerDeleteRect(w, s);
                using (var db = new SolidBrush(Color.FromArgb(28, 255, 255, 255)))
                using (var dp = RoundedRectangle(del, del.Height / 2))
                    g.FillPath(db, dp);
                using var xp = new Pen(Color.FromArgb(200, 235, 235, 240), 1.7f) { StartCap = LineCap.Round };
                int ex = del.X + del.Width / 2, ey = del.Y + del.Height / 2, ea = 4;
                g.DrawLine(xp, ex - ea, ey - ea, ex + ea, ey + ea);
                g.DrawLine(xp, ex + ea, ey - ea, ex - ea, ey + ea);
            }
            else
            {
                DrawTextAt(g, sel.Day == now.Day
                        ? "Tap here to add a note or a reminder"
                        : sel.ToString("d MMM") + " — tap to add a note or reminder",
                    8.8F, FontStyle.Regular, Theme.Faint,
                    new Rectangle((int)Math.Round(16 * s), by, Math.Max(40, w - (int)Math.Round(40 * s)) - rightGuard, rowH), false);
            }
        }

        // One geometry for painter AND clicks — they can never drift apart.
        private List<(Rectangle rect, int day, float cx)> PlannerCells(int w, int h, float s)
        {
            var list = new List<(Rectangle, int, float)>();
            var now = DateTime.Now;
            int rightGuard = IndicatorVisible ? IndicatorZone : 0;
            int gx = (int)Math.Round(126 * s), gw = Math.Max(60, w - gx - rightGuard - (int)Math.Round(14 * s));
            float cw = gw / 7f;
            var first = new DateTime(now.Year, now.Month, 1);
            int pad = (int)first.DayOfWeek;
            int days = DateTime.DaysInMonth(now.Year, now.Month);
            float rowH = Math.Max(18f, (h - (int)Math.Round(104 * s)) / Math.Max(4f, (pad + days + 6) / 7f));
            float gy = (int)Math.Round(36 * s);
            for (int dd = 1; dd <= days; dd++)
            {
                int cell = pad + dd - 1;
                int r = cell / 7, c = cell % 7;
                var rect = new Rectangle((int)(gx + c * cw), (int)(gy + r * rowH), (int)cw, (int)rowH);
                list.Add((rect, dd, rect.X + rect.Width / 2f));
            }
            return list;
        }

        private Rectangle PlannerSendRect(int w, float s)
            => new Rectangle(w - (IndicatorVisible ? IndicatorZone : 0) - (int)Math.Round(44 * s),
                              Math.Max(Height, (int)Math.Round(140 * s)) - (int)Math.Round(47 * s),
                              (int)Math.Round(30 * s), (int)Math.Round(30 * s));

        private Rectangle PlannerDeleteRect(int w, float s)
            => new Rectangle(w - (IndicatorVisible ? IndicatorZone : 0) - (int)Math.Round(42 * s),
                              Math.Max(Height, (int)Math.Round(140 * s)) - (int)Math.Round(46 * s),
                              (int)Math.Round(26 * s), (int)Math.Round(26 * s));

        // Calendar taps: days select, the note strip opens the editor, the
        // check saves, the ✕ clears. Anything unclaimed still collapses the
        // card (the old cross-page media triggers stayed out of this page).
        private bool HandlePlannerClick(Point point)
        {
            // TEMP: dozens from ONE physical tap = the click router re-enters itself.
            plannerProbe = "tap"; plannerTaps++;
            PlannerProbe = $"TAP {point.X},{point.Y} in {Math.Max(PillWidth, 300)}x{Math.Max(Height, (int)Math.Round(140 * Sc))} " +
                $"edit {(plannerEditing ? 1 : 0)} cells {PlannerCells(Math.Max(PillWidth, 300), Math.Max(Height, (int)Math.Round(140 * Sc)), Sc).Count} tap#{plannerTaps}";
            WatchdogLog("PLANTAP " + PlannerProbe);
            float s = Sc;
            int w = Math.Max(PillWidth, 300);
            int h = Math.Max(Height, (int)Math.Round(140 * s));
            var now = DateTime.Now;

            if (plannerEditing)
            {
                if (PlannerSendRect(w, s).Contains(point)) { CommitDayNote(); return true; }
                if (point.Y < h - (int)Math.Round(46 * s))
                {
                    // tap above the strip: save what was typed, land on the
                    // tapped day if there was one, and leave the editor closed.
                    // The old code cleared plannerText BEFORE the commit path
                    // could read it, so every typed note was silently lost.
                    // Guarded with plannerEditing: committing while NOT
                    // editing would write the empty buffer over a saved note.
                    if (plannerEditing) CommitDayNote();
                    SelectDayAt(point, now);
                    RefreshVisual();
                    return true;
                }
                return true;    // tap inside the strip keeps editing
            }

            var sel = plannerSel ?? now.Date;
            var entry = DayNotes.Get(sel);
            if (entry != null && (entry.Note.Length > 0 || entry.Remind.Length > 0)
                && PlannerDeleteRect(w, s).Contains(point))
            {
                DayNotes.Remove(sel);
                RefreshVisual();
                return true;
            }

            int by = h - (int)Math.Round(46 * s);
            if (point.Y >= by - (int)Math.Round(8 * s))   // the note strip (row or hint)
            {
                plannerEditing = true;
                var e0 = DayNotes.Get(sel);
                plannerText = e0 == null ? "" :
                    (e0.Remind.Length > 0 ? e0.Remind + " " + e0.Note : e0.Note);
                try { Focus(); } catch { }
                RefreshVisual();
                return true;
            }
            return SelectDayAt(point, now);
        }

        private bool SelectDayAt(Point point, DateTime now)
        {
            foreach (var (rect, day, _) in PlannerCells(Math.Max(PillWidth, 300),
                         Math.Max(Height, (int)Math.Round(140 * Sc)), Sc))
            {
                if (!rect.Contains(point)) continue;
                if (plannerEditing) CommitDayNote();   // idempotent: text already cleared above
                plannerSel = new DateTime(now.Year, now.Month, day);
                RefreshVisual();
                return true;
            }
            return false;   // outside the calendar: the card collapses, as it did before the interactivity
        }

        void CommitDayNote()
        {
            plannerEditing = false;
            var sel = plannerSel ?? DateTime.Now.Date;
            string raw = plannerText.Trim();
            plannerText = "";
            var m = RemindPrefix.Match(raw);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int hh) && hh <= 23
                && int.TryParse(m.Groups[2].Value, out int mm) && mm <= 59)
                DayNotes.Set(sel, m.Groups[3].Value.Trim(), $"{hh:00}:{mm:00}");
            else
                DayNotes.Set(sel, raw, "");
            RefreshVisual();
        }

        float ArtDt()
        {
            double nowMs = Environment.TickCount64;
            double d = artTickMs == 0 ? 16.7 : nowMs - artTickMs;
            artTickMs = nowMs;
            return (float)Math.Clamp(d, 0d, 100d);
        }


        private void FillLiquidGlass(Graphics g, GraphicsPath path, Rectangle bounds)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            Theme.PaintBody(g, path, bounds, Left, Top);
        
            if (SystemInformation.HighContrast)
            {
                // 14. prefers-contrast — the material gets a defined edge so
                // it never relies on translucency alone to separate.
                using var hc = new Pen(Color.FromArgb(235, 142, 156, 176), 1.6f);
                g.DrawPath(hc, path);
            }
}


        // A GDI+ image whose owner disposed it does NOT throw
        // ObjectDisposedException - querying it (RawFormat, which DrawImage does
        // internally) throws ArgumentException "Parameter is not valid". Inside
        // the animation pump that is lethal: the exception is swallowed by the
        // ThreadException handler and the NEXT frame throws again ~60 times a
        // second, so nothing ever blits and the island looks frozen/dead.
        // Probe once, cheaply; a dead image becomes "no artwork", not a crash.
        static bool LiveImage(Image? img)
        {
            if (img == null) return false;
            try { var _ = img.RawFormat; return true; }
            catch { return false; }
        }

        bool DrawPauseAwareArt(Graphics g, Image? art, Rectangle box, float radiusFactor)
        {
            if (!LiveImage(art)) return false;
            float k = Math.Clamp(1f - artState.X, 0f, 1f);
            float sc = 1f - 0.10f * k;
            int iw = Math.Max(1, (int)Math.Round(box.Width * sc));
            int ih = Math.Max(1, (int)Math.Round(box.Height * sc));
            var inner = new Rectangle(box.X + (box.Width - iw) / 2,
                box.Y + (box.Height - ih) / 2, iw, ih);
            using var clip = RoundedRegion(inner, Math.Max(1, (int)(inner.Width * radiusFactor)));
            Region? oldClip = g.Clip;
            g.Clip = clip;
            // No ColorMatrix here: media-session thumbnails hit by a color
            // matrix render as neon garbage (premultiplied alpha nonsense).
            // Plain draw + dusk veil keeps the paused feel honest on black.
            g.DrawImage(art!, inner);
            if (k > 0.012f)
            {
                using var dusk = new SolidBrush(Color.FromArgb((int)(140f * k), 5, 7, 11));
                g.FillRectangle(dusk, inner);
            }
            g.Clip = oldClip;
            return true;
        }

        private const double SquircleExponent = 4.0;
        private const int SquircleSamplesPerCorner = 20;

        private static GraphicsPath RoundedRectangle(Rectangle rect, int radius)
        {
            var path = new GraphicsPath();
            int r = Math.Max(1, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2));

            // Below ~6px a superellipse and a circle are visually identical,
            // so skip the extra sampling cost for small glyph-sized corners.
            // Likewise, a fully round square (an avatar) should stay a true
            // circle rather than the slightly-squared-off squircle silhouette.
            bool isFullCircle = rect.Width == rect.Height && r * 2 >= rect.Width;
            if (r <= 6 || isFullCircle)
            {
                int d = r * 2;
                path.AddArc(rect.X, rect.Y, d, d, 180, 90);
                path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
                path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
                path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                return path;
            }

            var pts = new List<PointF>((SquircleSamplesPerCorner + 1) * 4);

            // Walk all four corners going clockwise from top-right, each as a
            // quarter-superellipse around its own center, so the whole pill
            // is one continuous outline with no seams between corner and edge.
            AddSquircleCorner(pts, rect.Right - r, rect.Y + r, r, startDeg: -90);   // top-right
            AddSquircleCorner(pts, rect.Right - r, rect.Bottom - r, r, startDeg: 0);    // bottom-right
            AddSquircleCorner(pts, rect.X + r, rect.Bottom - r, r, startDeg: 90);   // bottom-left
            AddSquircleCorner(pts, rect.X + r, rect.Y + r, r, startDeg: 180);  // top-left

            path.AddPolygon(pts.ToArray());
            return path;
        }

static void AddSquircleCorner(List<PointF> pts, float cx, float cy, int r, double startDeg)
        {
            double startRad = startDeg * Math.PI / 180.0;
            for (int i = 0; i <= SquircleSamplesPerCorner; i++)
            {
                double t = startRad + (Math.PI / 2) * (i / (double)SquircleSamplesPerCorner);
                double cosT = Math.Cos(t), sinT = Math.Sin(t);
                double x = r * Math.Pow(Math.Abs(cosT), 2.0 / SquircleExponent) * Math.Sign(cosT);
                double y = r * Math.Pow(Math.Abs(sinT), 2.0 / SquircleExponent) * Math.Sign(sinT);
                pts.Add(new PointF(cx + (float)x, cy + (float)y));
            }
        }

        // Path builders here are static pure geometry (this file has always
        // called it that way), but the SAVED OPTIONS are instance state. So the
        // instance wrapper resolves them and hands plain numbers to the static
        // builder - which also becomes the single source of truth for where the
        // silhouette edge is, via ShoulderEdgeAt, so border-following painters
        // (timeline ring, rim light) can hug the real curve instead of the old
        // rectangle and float over transparent pixels beside the shoulders.
        private GraphicsPath FlaredNotchPath(Rectangle rect, int radius)
        {
            // floating: rounded by the DIAL — 100 % is the true capsule (all
            // four corners at half-height, no seam), lower percentages are the
            // same squircle corners pulled toward a slab. Every floating shape
            // in the app (glass, rim, clips, ring) walks through this ONE
            // builder, so the dial roundness cannot disagree anywhere.
            if (Floating)
            {
                int full = FloatRadiusFor(rect.Height);
                return RoundedRectangle(rect, full);
            }
            // island: welded to the edge, straight sides, zero flare
            float flare = FlareOn ? PillShoulder : 0f;
            float cardFlare = FlareOn ? CardShoulder : 0f;
            return AttachedNotchPath(rect, radius, flare, PillShoulderY,
                                     cardFlare, PillShoulderSlim / 100f, CardShoulderYLive,
                                     PillShoulderCurve / 100f);
        }

        // The floating corner radius for a body of the given height.
        // USER RULE (tested): the COLLAPSED pill stays a true capsule —
        // "normal rounds" — while the dial shapes the EXPANDED cards. The
        // handover rides the SAME 70..96 band the flare system uses
        // (<=70 pill, >=96 card), so opening the island sweeps the corners
        // continuously from capsule to dialled rounding instead of popping
        // between two shapes mid-morph.
        // Floor 6 px: even a card never goes razor-square (a dead window);
        // ceiling h/2: nothing is rounder than the stadium itself. At 100 %
        // every state is exactly h/2 — the original capsule.
        private int FloatRadiusFor(int h)
        {
            int full = Math.Max(2, h / 2);
            // PILL FAMILY threshold matches the rest of the app's own rule
            // (FitExpanded treats <=92 as the pill family) and lives in the
            // SAME painted-pixel space the shape uses. The old 70 measured
            // against tall floating pills (a 60 px pill paints ~75 px at
            // 125 % scale!) and leaked the card dial's corner into the
            // collapsed capsule — the "not round enough" the dial test
            // caught. Every collapsed float pill, at any dialled height
            // <=70 setting, is now the true capsule again.
            if (h <= 92) return full;                    // resting pill: capsule
            int dialed = Math.Max(6, (int)Math.Round(    // expanded card: the dial
                AppSettings.ClampFloatCorner(appSettings.FloatCornerPct) / 100.0 * (h / 2.0)));
            float k = Math.Clamp((h - 92f) / 26f, 0f, 1f);
            return Math.Max(6, (int)Math.Round(full + (dialed - full) * k));
        }

        private static GraphicsPath AttachedNotchPath(Rectangle rect, int radius,
            float flare, float depth, float flareCard, float slim, float depthCard, float curve)
        {
            var path = new GraphicsPath();
            float left = rect.Left;
            float top = rect.Top;
            float right = rect.Right;
            float bottom = rect.Bottom;

            // Corner radius first: the flare's depth is capped by what is left
            // above it, so the cap and the arcs must come from the SAME number.
            float r0 = Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2f);
            // Width and depth both cross the pill->card band through the helpers
            // in ONE place, so no caller can resolve them its own way. (The path
            // used to combine the two depths here while FlareDepthFor did it
            // again elsewhere - the ring and the glass then ran on two depths.)
            float s = ShoulderWidth(rect.Height, rect.Width, flare, flareCard);
            float dy = ShoulderDepth(rect.Height, r0, BandDepth(rect.Height, depth, depthCard));

            // ── GEOMETRY RULE ── connection = full width at y = top; body sides
            // inset by s; control x's strictly ordered (right > rNear > rFar >
            // right-s) so x travels ONLY inward on the way down: no outward
            // bulge past the screen edge, no concave dent, no reversal. First
            // control point shares y = top (tangent horizontal AT THE EDGE) and
            // the last shares y = top+dy (tangent horizontal into the vertical
            // body line) - one smooth 90° sweep at every resolution.
            ShoulderControls(slim, curve, out float nearK, out float farK, out float farY);
            float rNear = right - nearK * s, rFar = right - farK * s;
            float lNear = left + nearK * s,  lFar = left + farK * s;
            float yFar = top + dy * farY;      // where the curve is still bowing
            float r = Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2f);

            path.StartFigure();
            path.AddLine(left, top, right, top);
            path.AddBezier(right, top, rNear, top, rFar, yFar, right - s, top + dy);
            path.AddLine(right - s, top + dy, right - s, bottom - r);
            path.AddArc(right - s - r * 2, bottom - r * 2, r * 2, r * 2, 0, 90);
            path.AddLine(right - s - r, bottom, left + s + r, bottom);
            path.AddArc(left + s, bottom - r * 2, r * 2, r * 2, 90, 90);
            path.AddLine(left + s, bottom - r, left + s, top + dy);
            path.AddBezier(left + s, top + dy, lFar, yFar, lNear, top, left, top);
            path.CloseFigure();
            return path;
        }

        // Effective flare at a height, pill below the blend band and card above
        // it, capped so it can never eat a third of the width.
        // Measures on a 96-dpi scratch surface: the frame Graphics carries the
        // DeviceDpi/96 transform, so measuring there hands back DEVICE px, and
        // feeding those into a LOGICAL width request is what once ratcheted the
        // pill to full screen. This cannot lie about units.
        static readonly Bitmap MeasureScratch =
            new Bitmap(8, 8, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        static readonly object MeasureGate = new object();
        static Size MeasureLogical(string text, Font font, Size proposed, TextFormatFlags flags)
        {
            lock (MeasureGate)
            {
                using var mg = Graphics.FromImage(MeasureScratch);
                return TextRenderer.MeasureText(mg, text, font, proposed, flags);
            }
        }

        private static int CeilTo(int v, int q) => ((Math.Max(0, v) + q - 1) / q) * q;

        // Grow at once, shrink only after the pill sat calm: stops a lyric line
        // changing every few seconds from twitching the window.
        private static bool SettleWidth(ref int current, int wanted, ref DateTime changedAt, int shrinkDwellMs)
        {
            if (wanted == current) return false;
            if (wanted < current &&
                (DateTime.Now - changedAt).TotalMilliseconds < shrinkDwellMs) return false;
            current = wanted;
            changedAt = DateTime.Now;
            return true;
        }

        private static float ShoulderWidth(float h, float w, float flare, float flareCard)
        {
            // Below the band (pill + peek): the pill flare, exactly as validated.
            // Above it (open cards): the CARD value, which the settings expose as
            // "Top flare — open cards". It used to fall to 0 here, so a card was
            // always straight-sided and the flare knobs appeared to do nothing
            // while a card was open.
            float blend = Math.Clamp((96f - h) / 26f, 0f, 1f);
            float s = flareCard + (flare - flareCard) * blend;
            return Math.Max(0f, Math.Min(s, w / 3f));
        }

        // Depth is a VERTICAL extent, so it is bounded by the shape's height -
        // NOT by 40 % of it, which silently froze the pill's knob at 18 px on a
        // 46 px pill (depth is measured in width-like pixels, so that cap was
        // the wrong unit entirely). The real limit is geometry: the flare must
        // hand over to the straight side above the bottom corner arcs, so the
        // side never disappears and the corner never collapses.
        private static float ShoulderDepth(float h, float r, float depth)
            => Math.Max(0f, Math.Min(depth, h - r - 3f));

        // The pill->card depth handover, in ONE definition (the instance helper
        // FlareDepthFor and the static builder both call this).
        private static float BandDepth(float h, float depthPill, float depthCard)
        {
            float band = Math.Clamp((96f - h) / 26f, 0f, 1f);
            return depthPill * band + depthCard * (1f - band);
        }

        // Fractions of the two shoulder control points, shared by the path and by
        // ShoulderEdgeAt so the two definitions cannot drift apart. nearK < farK < 1
        // for every slim in 0..1: that ordering IS the no-dent guarantee.
        private static void ShoulderControls(float slim, float curve,
            out float nearK, out float farK, out float farY)
        {
            float q = Math.Clamp(slim, 0f, 1f);
            nearK = 0.06f + 0.18f * q;      // 0.06 bold .. 0.24 slim
            farK  = 0.34f + 0.53f * q;      // 0.34 bold .. 0.87 slim
            // fraction of the flare DEPTH where the second knot sits; moves the
            // curve vertically only, so nearK < farK < 1 (the no-dent guarantee)
            // cannot be affected by it.
            farY = 0.10f + 0.85f * Math.Clamp(curve, 0f, 1f);
        }

        // The same cubic read as a NUMBER: how far in from the left edge the
        // silhouette sits at `atY` below the top. Control y's are (0, 0, dy, dy),
        // so the curve parameter equals normalised depth exactly and x evaluates
        // directly - no root finding, no approximation.
        private static float ShoulderEdgeAt(float h, float atY,
            float flare, float depth, float flareCard, float slim, float r, float depthCard, float curve)
        {
            float s = ShoulderWidth(h, h * 3f, flare, flareCard);
            s = Math.Min(s, flare > flareCard ? flare : flareCard);
            float dy = ShoulderDepth(h, r, BandDepth(h, depth, depthCard));
            if (s <= 0f || dy <= 0.01f) return 0f;
            if (atY <= 0f) return 0f;
            if (atY >= dy) return s;
            ShoulderControls(slim, curve, out float nearK, out float farK, out float farY);
            // y is no longer linear in the parameter once the curve knob moves,
            // so t is solved from y by 16 bisection steps (sub-0.05 px) and x
            // follows - the ring, dots and WinX inset then track the SAME curve.
            float yn = Math.Clamp(atY / dy, 0f, 1f), lo = 0f, hi = 1f;
            for (int i = 0; i < 16; i++)
            {
                float mid = (lo + hi) * 0.5f, u = 1f - mid;
                float yy = 3f * u * mid * mid * farY + mid * mid * mid;
                if (yy < yn) lo = mid; else hi = mid;
            }
            float t = (lo + hi) * 0.5f, w = 1f - t;
            return Math.Clamp(s * (3f * w * w * t * nearK + 3f * w * t * t * farK + t * t * t), 0f, s);
        }

        // Painters' helpers: the silhouette inset at a y inside the current window,
        // and the absolute x of the LEFT / RIGHT border there. Anything that has to
        // ride the outline (the timeline ring, the transport row if it ever grows)
        // must come through these instead of adding a constant to rect.Left/Right -
        // the border is a CURVE, a constant offset is a straight, tilted line.
        // The flare depth the CURRENT window gets, resolved exactly like the
        // path resolves it (same band blend, same corner-aware cap). Anything
        // that walks the border must use this, not its own copy of the formula:
        // the call site I left behind here is precisely how a CS1501 got shipped.
        private float FlareDepthFor(float h, float cornerRadius)
            => ShoulderDepth(h, cornerRadius, BandDepth(h, PillShoulderY, CardShoulderYLive));

        // THE CONTENT INSET MUST TELL THE TRUTH: only the NOTCH style has a
        // flared wall to keep away from. Island draws a straight seam and
        // FLOATING draws its capsule — FlaredNotchPath zeroes the flare dials
        // for both — yet this helper still fed the saved notch numbers to
        // every content maths (WinX, band clamps, the queue/lyric rails).
        // Result: raising the shoulder dials while floating squeezed ALL card
        // content toward the middle (the user's own diagnosis). Notch keeps
        // its sampled curve; island and floating report straight walls.
        private float SilhouetteInsetAt(float atY)
            => !FlareOn ? 0f :
               ShoulderEdgeAt(Height, atY, PillShoulder, PillShoulderY,
                              CardShoulder, PillShoulderSlim / 100f,
                              Math.Min(PillCorner, Height / 2f), CardShoulderYLive,
                              PillShoulderCurve / 100f);

        // The widest inset over a band of heights: content drawn between y0 and
        // y1 must clear this much from the window edge or it lands outside the
        // glass (the album tile, the waveform, the page dots).
        private float ContentInsetInBand(float y0, float y1)
        {
            float m = 0f;
            const int steps = 8;
            for (int i = 0; i <= steps; i++)
            {
                float yy = y0 + (y1 - y0) * i / (float)steps;
                m = Math.Max(m, SilhouetteInsetAt(Math.Max(0f, yy)));
            }
            return m;
        }
        // ── CONTENT COORDINATES ── one remap for every painter. Content was
        // laid out against the WINDOW (x = 0 .. PillWidth); with a flare the
        // usable box is the BODY (s .. PillWidth-1-s). The rule below keeps each
        // element's own intent: something in the left half measures from the
        // left body edge, something in the right half from the right one, so a
        // text band narrows symmetrically as the flare grows instead of sliding
        // off the glass or piling onto the page dots.
        private int BodyInsetNow => (int)Math.Round(ContentInsetInBand(0f, Height));
        private int WinX(float contentX)
        {
            int s = BodyInsetNow;
            if (s <= 0) return (int)Math.Round(contentX);
            float half = PillWidth / 2f;
            return contentX <= half
                ? (int)Math.Round(s + contentX)                        // left-anchored
                : (int)Math.Round(PillWidth - 1f - s - (PillWidth - contentX)); // right-anchored
        }

        // floating adds the capsule inset to both walls; the welded styles are
        // exactly the window, as before.
        private float SidePad => Floating ? FloatSide : 0f;
        private float SilhouetteLeftX(float atY) => SidePad + WallInsetAt(atY);
        private float SilhouetteRightX(float atY)
            => PillWidth - 1f - SidePad - WallInsetAt(atY);

        // THE RING'S WALLS must mirror what the path ACTUALLY drew. ISLAND
        // forces the flare to 0 in FlaredNotchPath (straight seam), but the
        // saved notch flare numbers still live — reporting them here made the
        // timeline cut a diagonal from the corner and then run a parallel line
        // at flare px INSIDE the air of a shape that has no flare to follow.
        // That is the island-style timeline defect, so: island walls = the edge
        // plus the constant inset only. Notch keeps its sampled curve untouched;
        // floating is not this fix's scope (its ring rides its own capsule, and
        // SidePad already applies there).
        private float WallInsetAt(float atY)
            => IslandStyleNow == "island" ? 0f : SilhouetteInsetAt(atY);

        private static Region RoundedRegion(Rectangle bounds, int radius)
        {
            int r = Math.Max(1, Math.Min(radius, Math.Min(bounds.Width, bounds.Height) / 2));
            using var path = RoundedRectangle(bounds, r);
            return new Region(path);
        }

        // reminder watcher — rides the 5-second battery tick, fires once per
        // entry per day as an ordinary island toast (+ its cue sound)




        // %LocalAppData%\MyDynamicIsland\crashlog.txt, written from the UI thread and
        // from the watchdog - so still obtainable after a freeze.
        static readonly object WatchdogGate = new object();
        static void WatchdogLog(string what)
        {
            try
            {
                lock (WatchdogGate)
                {
                    string dir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyDynamicIsland");
                    Directory.CreateDirectory(dir);
                    string f0 = Path.Combine(dir, "crashlog.txt");
                    try { if (File.Exists(f0) && new FileInfo(f0).Length > 180_000) File.Delete(f0); } catch { }
                    File.AppendAllText(f0, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {what}\r\n");
                }
            }
            catch { }
        }

        void CheckDayReminders()
        {
            var due = DayNotes.TakeDue(DateTime.Now);
            if (due == null) return;
            string body = due.Note.Length > 0 ? due.Note : "Your calendar reminder";
            ShowSystemActivity("Reminder · " + due.Remind, body, TransientKind.Notification, 6500);
            try
            {
                toastAppIcon?.Dispose(); toastAppIcon = null;
                notificationExpanded = false;
            }
            catch { }
        }

        // Weather badges with actual weather colouring: gold sun with rays
        // (crescent moon at night), layered grey clouds, blue rain, white snow,
        // yellow lightning — all still pure vectors, but reading as little
        // badges rather than line icons.
        private static void DrawWeatherIcon(Graphics g, Rectangle area, string kind, bool day)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float d = Math.Min(area.Width, area.Height);
            float cx = area.X + d / 2f, cy = area.Y + d / 2f;

            void Sun(float scale, float ox, float oy)
            {
                float r = d * 0.19f * scale;
                var sc = new PointF(cx + ox, cy + oy);
                using (var rays = new Pen(Color.FromArgb(255, 236, 168, 92), Math.Max(1.6f, d * 0.055f))
                { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    for (int i = 0; i < 8; i++)
                    {
                        double a = i * Math.PI / 4;
                        g.DrawLine(rays, sc.X + (float)Math.Cos(a) * r * 1.55f, sc.Y + (float)Math.Sin(a) * r * 1.55f,
                            sc.X + (float)Math.Cos(a) * r * 2.15f, sc.Y + (float)Math.Sin(a) * r * 2.15f);
                    }
                using var core = new SolidBrush(Color.FromArgb(255, 246, 196, 84));
                g.FillEllipse(core, sc.X - r, sc.Y - r, r * 2, r * 2);
            }

            void Moon(float ox, float oy)
            {
                float r = d * 0.27f;
                var mc = new PointF(cx + ox, cy + oy);
                using (var moon = new SolidBrush(Color.FromArgb(232, 238, 248)))
                    g.FillEllipse(moon, mc.X - r, mc.Y - r, r * 2, r * 2);
                // crescent: a bite offset toward the light source
                using (var bite = new SolidBrush(Color.FromArgb(0, 0, 0)))
                    g.FillEllipse(bite, mc.X - r * 0.35f - r * 0.92f + r * 0.3f,
                        mc.Y - r * 1.02f, r * 1.7f, r * 1.7f);
                using (var star = new SolidBrush(Color.FromArgb(210, 255, 255, 255)))
                    g.FillEllipse(star, mc.X + r * 0.75f, mc.Y - r * 0.9f, 2.4f, 2.4f);
            }

            void Cloud(float ox, float oy, float scale, Color fill)
            {
                // Real cloud iconography: bumps whose bottoms ALIGN on one
                // flat base line, a taller crown in the middle, soft sides —
                // the old version floated bubbles of near-equal size, which
                // reads as a cluster, never as a cloud.
                float sc = d * 0.70f * scale;
                float x0 = cx + ox - sc / 2f;
                float baseY = cy + oy + sc * 0.20f;
                using var path = new GraphicsPath();
                path.AddEllipse(x0, baseY - sc * 0.40f, sc * 0.42f, sc * 0.42f);                 // left bump
                path.AddEllipse(x0 + sc * 0.21f, baseY - sc * 0.68f, sc * 0.60f, sc * 0.60f);    // crown
                path.AddEllipse(x0 + sc * 0.56f, baseY - sc * 0.38f, sc * 0.44f, sc * 0.44f);   // right bump
                path.AddRectangle(new RectangleF(x0 + sc * 0.04f, baseY - sc * 0.22f, sc * 0.92f, sc * 0.22f));
                using var brush = new SolidBrush(fill);
                g.FillPath(brush, path);
            }


            switch (kind)
            {
                case "sun":
                    if (day) Sun(1f, 0, 0); else Moon(0, 0);
                    break;
                case "partly":
                    if (day) Sun(0.72f, -d * 0.16f, -d * 0.16f); else Moon(0, -d * 0.14f);
                    Cloud(0, day ? d * 0.16f : d * 0.18f, 0.9f, Color.FromArgb(228, 232, 238));
                    break;
                case "cloud":
                    Cloud(0, -d * 0.06f, 0.72f, Color.FromArgb(150, 158, 172));
                    Cloud(0, d * 0.12f, 0.95f, Color.FromArgb(226, 230, 238));
                    break;
                case "fog":
                    Cloud(0, -d * 0.12f, 0.85f, Color.FromArgb(200, 206, 216));
                    using (var bars = new Pen(Color.FromArgb(200, 236, 240, 246), Math.Max(2f, d * 0.055f))
                    { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        for (int i = 0; i < 3; i++)
                            g.DrawLine(bars, cx - d * 0.34f, cy + d * 0.12f + i * d * 0.11f,
                                cx + d * 0.34f, cy + d * 0.12f + i * d * 0.11f);
                    break;
                case "rain":
                    Cloud(0, -d * 0.14f, 0.9f, Color.FromArgb(150, 160, 178));
                    using (var drops = new Pen(Color.FromArgb(96, 176, 240), Math.Max(2f, d * 0.06f))
                    { StartCap = LineCap.Round })
                        for (int i = -1; i <= 1; i++)
                            g.DrawLine(drops, cx + i * d * 0.22f, cy + d * 0.20f,
                                cx + i * d * 0.22f - d * 0.04f, cy + d * 0.38f);
                    break;
                case "snow":
                    Cloud(0, -d * 0.14f, 0.9f, Color.FromArgb(190, 204, 220));
                    using (var flakes = new Pen(Color.FromArgb(245, 250, 255), 1.6f)
                    { StartCap = LineCap.Round })
                        for (int i = -1; i <= 1; i++)
                        {
                            float fx = cx + i * d * 0.22f, fy = cy + d * 0.28f;
                            g.DrawLine(flakes, fx - 2.6f, fy, fx + 2.6f, fy);
                            g.DrawLine(flakes, fx, fy - 2.6f, fx, fy + 2.6f);
                        }
                    break;
                case "storm":
                    Cloud(0, -d * 0.14f, 0.9f, Color.FromArgb(120, 128, 146));
                    using (var boltB = new SolidBrush(Color.FromArgb(255, 214, 90)))
                        g.FillPolygon(boltB, new[]
                        {
                            new PointF(cx + d * 0.05f, cy + d * 0.12f),
                            new PointF(cx - d * 0.12f, cy + d * 0.34f),
                            new PointF(cx, cy + d * 0.30f),
                            new PointF(cx - d * 0.06f, cy + d * 0.50f),
                            new PointF(cx + d * 0.16f, cy + d * 0.22f),
                            new PointF(cx + d * 0.03f, cy + d * 0.26f),
                        });
                    break;
                default:
                    if (day) Sun(1f, 0, 0); else Moon(0, 0);
                    break;
            }
        }


        // --- Incoming call overlay (FaceTime-style) ---
        // Two-stage identity, matching the reference: the banner is a TRUE
        // pill (avatar + name + sub-line + flat red/green circles). Green does
        // the transfer the user asked for — it expands into the bigger card
        // whose lower band is the live transcription. Tapping elsewhere on the
        // banner just tucks it away (90 s cooldown), decline keeps the 5-minute hush.
        private void DrawCallOverlay(Graphics g)
        {
            int w = Math.Max(PillWidth, 200);
            int h = Math.Max(Height, callBannerSize.Height);
            Color accent = TintForApp(string.IsNullOrWhiteSpace(callApp) ? "phone" : callApp);

            if (!callExpanded)
            {
                const int avD = 40, btnD = 34;
                var av = new Rectangle(16, (h - avD) / 2, avD, avD);
                var acceptB = new Rectangle(w - 16 - btnD, (h - btnD) / 2, btnD, btnD);
                var declineB = new Rectangle(acceptB.X - 10 - btnD, acceptB.Y, btnD, btnD);

                if (LiveImage(callerAvatar))
                {
                    using var clip = RoundedRegion(av, avD / 2);
                    Region? prevC = g.Clip; g.Clip = clip; g.DrawImage(callerAvatar!, av); g.Clip = prevC;
                }
                else
                {
                    // the reference's outline disc with a generic person glyph
                    using (var pen = new Pen(Color.FromArgb(215, 235, 235, 240), 1.5f))
                        g.DrawEllipse(pen, av.X + 1, av.Y + 1, avD - 2, avD - 2);
                    using var ink = new SolidBrush(Color.FromArgb(225, 235, 235, 240));
                    float hx = av.X + avD / 2f, hy = av.Y + 13.5f;
                    g.FillEllipse(ink, hx - 4.4f, hy - 4.4f, 8.8f, 8.8f);
                    using var sh = new System.Drawing.Drawing2D.GraphicsPath();
                    sh.AddArc(av.X + 8, av.Bottom - 14.5f, avD - 16, avD - 14, 180, 180);
                    g.SetClip(new Rectangle(av.X + 6, av.Bottom - 8, avD - 12, 8),
                        System.Drawing.Drawing2D.CombineMode.Intersect);
                    g.FillPath(ink, sh);
                    g.ResetClip();
                }

                int tx = av.Right + 12;
                int tw = Math.Max(60, declineB.X - tx - 12);
                DrawTextAt(g, FitOn(g, string.IsNullOrWhiteSpace(callerName) ? "Incoming call" : callerName,
                    12F, FontStyle.Bold, tw), 12F, FontStyle.Bold, Color.White,
                    new Rectangle(tx, h / 2 - 17, tw, 19), false);
                string sub = string.IsNullOrWhiteSpace(callApp) ? "Incoming call" : callApp + " \u00b7 incoming call";
                DrawTextAt(g, FitOn(g, sub, 8.4F, FontStyle.Regular, tw), 8.4F, FontStyle.Regular,
                    Color.FromArgb(150, 152, 162), new Rectangle(tx, h / 2 + 2, tw, 14), false);

                BannerCircle(declineB, Color.FromArgb(255, 59, 48), false);
                BannerCircle(acceptB, Color.FromArgb(52, 199, 89), true);
                callBannerAccept = acceptB;
                callBannerDecline = declineB;

                void BannerCircle(Rectangle r, Color c, bool up)
                {
                    using (var b = new SolidBrush(c)) g.FillEllipse(b, r);
                    using var pen = new Pen(Color.White, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                    int cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
                    if (up)
                    {
                        g.DrawLine(pen, cx - 6.5f, cy - 5, cx + 6.5f, cy + 5);
                        g.DrawLine(pen, cx - 6.5f, cy - 5, cx - 3, cy - 4);
                        g.DrawLine(pen, cx - 6.5f, cy - 5, cx - 6, cy - 1.2f);
                        g.DrawLine(pen, cx + 6.5f, cy + 5, cx + 3, cy + 4);
                        g.DrawLine(pen, cx + 6.5f, cy + 5, cx + 6, cy + 1.2f);
                    }
                    else
                    {
                        g.DrawLine(pen, cx - 6.5f, cy + 4, cx + 6.5f, cy - 4);
                        g.DrawLine(pen, cx - 6.5f, cy - 4, cx - 3, cy - 1);
                        g.DrawLine(pen, cx + 6.5f, cy + 4, cx + 3, cy + 1);
                    }
                }
                return;
            }

            // ---------------- expanded: card + live tape ----------------
            bool tapeBand = CallTapeHeight() > 0;
            int headH = tapeBand ? callSize.Height : Math.Max(h, callSize.Height);
            var (avatarRect, declineRect, acceptRect) = GetCallOverlayRects(w, headH);
            string who = string.IsNullOrWhiteSpace(callerName) ? "Unknown caller" : callerName;

            if (LiveImage(callerAvatar))
            {
                using var clip2 = RoundedRegion(avatarRect, avatarRect.Width / 2);
                Region? previousClip = g.Clip;
                g.Clip = clip2;
                g.DrawImage(callerAvatar!, avatarRect);
                g.Clip = previousClip;
            }
            else
            {
                using (var artBrush = new SolidBrush(Color.FromArgb(
                           46 + accent.R * 25 / 255, 46 + accent.G * 25 / 255, 46 + accent.B * 25 / 255)))
                    g.FillEllipse(artBrush, avatarRect);
                DrawTextAt(g, FirstLetter(who), 16F, FontStyle.Bold, Color.White, avatarRect, true);
            }
            using (var ringP = new Pen(Color.FromArgb(64, accent.R, accent.G, accent.B), 1.6f))
                g.DrawEllipse(ringP, avatarRect.X - 2, avatarRect.Y - 2,
                    avatarRect.Width + 4, avatarRect.Height + 4);

            var textRect = new Rectangle(avatarRect.Right + 14, 0, declineRect.X - avatarRect.Right - 22, headH);
            int cy = headH / 2;
            DrawTextAt(g, who, 13F, FontStyle.Bold, Color.White,
                new Rectangle(textRect.X, cy - 16, textRect.Width, 22), false);
            DrawTextAt(g, (string.IsNullOrWhiteSpace(callApp) ? "Call in progress" : callApp)
                    + " \u00b7 transcript \u00b7 your side",
                8.2F, FontStyle.Regular, Color.FromArgb(150, 152, 162),
                new Rectangle(textRect.X, cy + 8, textRect.Width, 14), false);

            void Pill2(Rectangle r, Color baseCol)
            {
                using var b = new LinearGradientBrush(r,
                    Color.FromArgb(Math.Min(255, baseCol.R + 24), Math.Min(255, baseCol.G + 24),
                                   Math.Min(255, baseCol.B + 24)), baseCol, 90f);
                g.FillEllipse(b, r);
                var inner = new Rectangle(r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2);
                using var rim = new Pen(Color.FromArgb(34, 255, 255, 255), 1f);
                g.DrawEllipse(rim, inner);
            }
            Pill2(declineRect, Color.FromArgb(236, 68, 62));
            Pill2(acceptRect, Color.FromArgb(62, 199, 92));

            using (var iconPen = new Pen(Color.White, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                var dc = new Point(declineRect.X + declineRect.Width / 2, declineRect.Y + declineRect.Height / 2);
                g.DrawLine(iconPen, dc.X - 7, dc.Y + 4, dc.X + 7, dc.Y - 4);
                g.DrawLine(iconPen, dc.X - 7, dc.Y - 4, dc.X - 3, dc.Y - 1);
                g.DrawLine(iconPen, dc.X + 7, dc.Y + 4, dc.X + 3, dc.Y + 1);
            }
            if (tapeBand)
                DrawCallTape(g, w, h);
        }
        Rectangle callBannerAccept = Rectangle.Empty, callBannerDecline = Rectangle.Empty;

        // --- Message reply overlay ---
        private void DrawReplyOverlay(Graphics g)
        {
            int w = Math.Max(PillWidth, 200);
            int h = Math.Max(Height, replySize.Height);

            const int avatarSize = 34;
            var avatarRect = new Rectangle(16, 14, avatarSize, avatarSize);

            if (LiveImage(replyAvatar))
            {
                using var clip = RoundedRegion(avatarRect, avatarSize / 2);
                Region? previousClip = g.Clip;
                g.Clip = clip;
                g.DrawImage(replyAvatar!, avatarRect);
                g.Clip = previousClip;
            }
            else
            {
                using var artBrush = new SolidBrush(Theme.Surface);
                g.FillEllipse(artBrush, avatarRect);
            }

            var headerRect = new Rectangle(avatarRect.Right + 12, 12, w - avatarRect.Right - 28, 40);
            DrawTextAt(g, string.IsNullOrWhiteSpace(replySender) ? "Message" : replySender,
                9.5F, FontStyle.Bold, Color.White,
                new Rectangle(headerRect.X, headerRect.Y, headerRect.Width, 16), false);
            DrawTextAt(g, replyPreview, 8.5F, FontStyle.Regular, Color.FromArgb(190, 190, 198),
                new Rectangle(headerRect.X, headerRect.Y + 17, headerRect.Width, 32), false);

            // Text field track behind the real TextBox control.
            var sendRect = GetReplySendRect(w, h);
            var fieldRect = new Rectangle(16, h - 16 - 34, sendRect.X - 16 - 10 - 16, 34);
            using (var fieldBrush = new SolidBrush(Theme.Surface))
                FillRoundedRectangle(g, fieldBrush, fieldRect, 12);

            // Position the live TextBox to sit exactly inside that track.
            var screenField = new Rectangle(fieldRect.X + 10, fieldRect.Y + 6, fieldRect.Width - 20, fieldRect.Height - 12);
            if (replyBox.Bounds != screenField) replyBox.Bounds = screenField;

            using (var sendBrush = new SolidBrush(Color.FromArgb(104, 182, 211)))
                g.FillEllipse(sendBrush, sendRect);
            using (var sendPen = new Pen(Color.White, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                int cx = sendRect.X + sendRect.Width / 2, cy = sendRect.Y + sendRect.Height / 2;
                g.DrawLine(sendPen, cx - 5, cy + 4, cx, cy - 5);
                g.DrawLine(sendPen, cx, cy - 5, cx + 5, cy + 4);
                g.DrawLine(sendPen, cx, cy - 5, cx, cy + 5);
            }
        }

        private void DrawExpandedMedia(Graphics g)
        {
            // Previously this waited for Width/Height to land within 6px of the
            // exact fullSize target before drawing anything at all. If the size
            // animation got interrupted (e.g. hover state flickering during the
            // resize) it could sit just short of that threshold and never draw

            // the expanded content — which is why info wasn't fully appearing.
            // Instead, scale everything to whatever the current Width/Height
            // actually are, clamped to sane minimums, so content is always
            // visible and simply grows into place along with the pill.
            int w = Math.Max(PillWidth, 200);
            int h = Math.Max(Height, 110);

            const int artSize = 72;
            int left = 20;
            int top = 24;
            var artRect = new Rectangle(left, top, artSize, artSize);
            int artRadius = (int)(artSize * 0.28); // rounder than a plain square, iOS-tile feel

            if (!DrawPauseAwareArt(g, LiveImage(albumArtBox.Image) ? albumArtBox.Image : null, artRect, 0.28f))
            {
                using var artBrush = new SolidBrush(Theme.Surface);
                using var artPath = RoundedRectangle(artRect, artRadius);
                g.FillPath(artBrush, artPath);
                DrawTextAt(g, "♪", 28F, FontStyle.Bold, Color.White, artRect, true);
            }

            // Reserve room on the right of the title row for the small waveform
            // glyph (matches the reference: it sits beside the title, top-right
            // corner, not floating in the middle of the card).
            const int titleLeftGap = 14;
            const int titleRightGap = 18;
            const int waveIconWidth = 32;

            int titleLeft = left + artSize + titleLeftGap;
            // Hard stop: title text may NEVER cross this X, regardless of
            // marquee offset or mid-animation width. Passed straight into
            // DrawScrollingText as an explicit clip edge instead of being
            // re-derived from margins inside that method.
            int titleHardStop = w - waveIconWidth - titleRightGap;
            int titleWidth = Math.Max(1, titleHardStop - titleLeft);

            // 26 -> 29 px and 22 -> same at +31: the 13 pt title needs the
            // extra descent for Arabic glyphs (the same hard-clip the peek
            // suffered, just less visible on the taller card). Nothing moves
            // outward — only the artist row nudges 3 px down inside the
            // column; timeline/controls geometry is untouched.
            Rectangle titleArea = new Rectangle(
                titleLeft,
                top,
                titleWidth,
                29
            );

            Rectangle artistArea = new Rectangle(
                titleLeft,
                top + 31,
                titleWidth,
                22
            );
            // Hard-exclude the art's bounds from the clip region before
            // drawing any of the info-column text. This guarantees the title
            // and artist can never paint over the artwork, independent of
            // whatever the computed text-area coordinates come out to.
            using (var textClip = new Region(new Rectangle(0, 0, w, h)))
            {
                using var artExclude = RoundedRegion(Rectangle.Inflate(artRect, 2, 2), artRadius + 2);
                textClip.Exclude(artExclude);
                Region? previousClip = g.Clip;
                textClip.Intersect(previousClip);
                g.Clip = textClip;

                DrawScrollingText(g,
                    string.IsNullOrWhiteSpace(mediaText) ? "No media playing" : mediaText,
                    13F, FontStyle.Bold, Color.White, titleArea, ref fullMarqueeOffset, titleHardStop);

                DrawTextAt(g, string.IsNullOrWhiteSpace(mediaArtist) ? "Windows media" : mediaArtist,
                    10F, FontStyle.Regular, Color.FromArgb(150, 150, 158), artistArea, false);

                // One line of synced lyrics, held against the real playback
                // position. Blank until the lookup answers, and blank permanently
                // for a track with no synced record — no placeholder text, since
                // "these lyrics don't exist" is not a problem to report.
                //
                // It sits inside the same clip that hard-excludes the artwork and
                // stops at the title's own hard stop, so a long line can cross
                // neither the cover nor the waveform glyph.
                g.Clip = previousClip;
            }

            var waveRect = new Rectangle(w - waveIconWidth - 16, top, waveIconWidth, 22);
            DrawMiniWaveform(g, waveRect, 4);

            Rectangle timelineTrack = GetProgressTrackRect();
            TimeSpan currentPosition = GetCurrentPosition();
            float progress = trackDuration > TimeSpan.Zero
                ? (float)Math.Clamp(currentPosition.TotalSeconds /
                    trackDuration.TotalSeconds, 0d, 1d)
                : 0f;

            using (var trackBrush = new SolidBrush(Theme.Track))
                FillRoundedRectangle(g, trackBrush, timelineTrack, 2);

            if (progress > 0f)
            {
                using var progressBrush = new SolidBrush(Theme.Text);
                FillRoundedRectangle(g, progressBrush,
                    new Rectangle(timelineTrack.X, timelineTrack.Y,
                        Math.Max(3, (int)(timelineTrack.Width * progress)), timelineTrack.Height), 2);
            }

            TimeSpan remaining = trackDuration > currentPosition
                ? trackDuration - currentPosition
                : TimeSpan.Zero;
            var playedRect = new Rectangle(16, timelineTrack.Y - 8,
                Math.Max(1, timelineTrack.X - 24), 20);
            var remainingRect = new Rectangle(timelineTrack.Right + 8, timelineTrack.Y - 8,
                Math.Max(1, w - timelineTrack.Right - 24), 20);
            // list #2: the clock digits now wear the cover's own accent —
            // same family as the progress fill, no more dead-gray pair
            DrawTextAt(g, FormatTime(currentPosition), 7.5F, FontStyle.Bold,
                albumAccentColor, playedRect, false, true);
            DrawTextAt(g, trackDuration > TimeSpan.Zero ? $"-{FormatTime(remaining)}" : "--:--",
                7.5F, FontStyle.Bold, albumAccentColor, remainingRect, false);

            using var controlBrush = new SolidBrush(Theme.ControlInk);
            using var mutedBrush = new SolidBrush(Color.FromArgb(125, 125, 132));

            // Controls row is anchored to the base card height (not the
            // possibly-taller total height while the volume strip is grown
            // in), so it animates into place during the initial expand and
            // then stays put while the strip appears beneath it.
            int controlsBaseH = Math.Min(h, fullSize.Height);
            int controlsY = controlsBaseH - 25;
            int center = w / 2;
            // Clamp how far prev/next sit from center so they can never collide
            // with the queue/mute icons (pinned near the edges) or each other,
            // even while w is still short of fullSize.Width mid-animation.
            int spread = Math.Clamp((w - 170) / 2, 26, 72);

            if (Theme.Frosted) Theme.GlassDot(g, new Rectangle(42 - 19, controlsY - 19, 39, 39), 0f);
            DrawControlFlash(g, 0, 42, controlsY);
            DrawQueueIcon(g, queueOpen ? controlBrush : mutedBrush, 42, controlsY);
            if (Theme.Frosted) Theme.GlassDot(g, new Rectangle(center - spread - 19, controlsY - 19, 39, 39), 0f);
            DrawControlFlash(g, 1, center - spread, controlsY);
            DrawPreviousIcon(g, controlBrush, center - spread, controlsY);

            if (Theme.Frosted)
            {
                // play = a rimless glass disc like the reference — defined by
                // opacity alone; brighter for one frame on press as before
                Theme.GlassDot(g, new Rectangle(center - 22, controlsY - 22, 45, 45), 0.01f);
                if (GetPressFlash(2) > 0.01f)
                    using (var kick = new SolidBrush(Color.FromArgb((int)(34 * GetPressFlash(2)), 255, 255, 255)))
                        g.FillEllipse(kick, center - 21, controlsY - 21, 42, 42);
                using var playGlyphFrost = new SolidBrush(Color.White);
                DrawPlayPauseIcon(g, playGlyphFrost, center, controlsY, isPlaying);
            }
            else
            {
                int playFlashAlpha = Math.Min(255, 232 + (int)(GetPressFlash(2) * 23));
                using (var playBg = new SolidBrush(Color.FromArgb(playFlashAlpha, 255, 255, 255)))
                    g.FillEllipse(playBg, new Rectangle(center - 18, controlsY - 18, 36, 36));

                using (var playGlyphBrush = new SolidBrush(Color.Black))
                    DrawPlayPauseIcon(g, playGlyphBrush, center, controlsY, isPlaying);
            }

            if (Theme.Frosted) Theme.GlassDot(g, new Rectangle(center + spread - 19, controlsY - 19, 39, 39), 0f);
            DrawControlFlash(g, 3, center + spread, controlsY);
            DrawNextIcon(g, controlBrush, center + spread, controlsY);

            if (Theme.Frosted) Theme.GlassDot(g, new Rectangle(w - 42 - 19, controlsY - 19, 39, 39), 0f);
            DrawControlFlash(g, 4, w - 42, controlsY);
            if (mediaWatcher.ActiveSessionCount >= 2)
            {
                // "Open the playing app" - shown as that app's OWN icon when
                // Windows could resolve it, as the launch glyph otherwise.
                Image? playerIcon = appIconBadge.Image;
                if (playerIcon != null)
                {
                    var iconRectCtrl = new Rectangle(w - 42 - 12, controlsY - 12, 24, 24);
                    Region? oldClip = g.Clip;
                    using var clip = RoundedRegion(iconRectCtrl, 7);
                    var combined = (Region)clip.Clone();
                    combined.Intersect(oldClip);
                    g.Clip = combined;
                    g.DrawImage(playerIcon!, iconRectCtrl);
                    combined.Dispose();
                    g.Clip = oldClip;
                }
                else
                {
                    DrawLaunchAppIcon(g, controlBrush, w - 42, controlsY);
                }
            }
            else
            {
                // The mic slot (was shuffle): teal + underline while the
                // lyric extension is open, plain white otherwise.
                DrawMicGlyph(g, MicLive ? UiAccent() : Color.FromArgb(198, 176, 178, 190),
                    w - 42, controlsY);
                if (lyricsOpen)
                    using (var lit = new SolidBrush(UiAccent()))
                    using (var up = RoundedRectangle(new Rectangle(w - 49, controlsY + 13, 14, 3), 1))
                        g.FillPath(lit, up);
            }

            bool volumeStripVisibleNow = ShowVolumeStrip ||
                (volumeStripClosing && sizeAnimationRunning);

            // "Playing Next" extends below the controls row rather than
            // replacing it, so neither ever hides the music info above — the
            // bottom extension it always had. It keeps painting through the
            // frames of its own collapse so the shrink looks like a retract.
            bool queuePanelVisible = queueOpen || (queuePanelClosing && sizeAnimationRunning);
            int panelTop = fullSize.Height;
            if (queuePanelVisible && h > panelTop + 4)
            {
                DrawQueuePanel(g, w, panelTop);
                panelTop = queueOpen
                    ? QueueCardHeight()
                    : Math.Max(panelTop, h - (volumeStripVisibleNow ? VolumeStripHeight : 0));
            }

            // Lyrics extension: same bottom-extension rules as the queue —
            // it keeps painting through the frames of its own collapse.
            bool lyricsPanelVisible = lyricsOpen || (lyricsPanelClosing && sizeAnimationRunning);
            if (lyricsPanelVisible && !queuePanelVisible && h > fullSize.Height + 4)
            {
                DrawLyricsPanel(g, w, fullSize.Height);
                panelTop = lyricsOpen
                    ? LyricCardHeight()
                    : Math.Max(panelTop, h - (volumeStripVisibleNow ? VolumeStripHeight : 0));
            }

            // The volume strip grows in below the foot of content: the base
            // card normally, the extended list when the queue is open.
            if (volumeStripVisibleNow && h > panelTop + 4)
                DrawVolumeStrip(g, w, panelTop);
        }

        // Volume feedback while the card is already expanded: a thin strip
        // that grows in below whatever page is showing, so the card's real
        // content never disappears — the page itself just gets a foot.
        private const int VolumeStripHeight = 40;

        private void DrawSystemActivityPopup(Graphics g)
        {
            if (transientKind == TransientKind.DeviceAudio)
            {
                DrawEarbudConnectCard(g);
                return;
            }

            if (!NotificationShowing)
            {
                const int iconSize = 30;
                var iconRect = new Rectangle(WinX(16), GlassTop + (GlassInnerH - iconSize) / 2, iconSize, iconSize);
                DrawTransientIcon(g, iconRect, transientKind);

                int legacyLeft = iconRect.Right + 12;
                // band = body left margin .. body right margin, so long titles
                // ellipsize inside the glass instead of running under the wing
                int legacyWidth = Math.Max(1, WinX(PillWidth - 18f) - legacyLeft);
                DrawTextAt(g, transientTitle, 9.6F, FontStyle.Bold, Color.White,
                    new Rectangle(legacyLeft, 11, legacyWidth, 21), false);
                DrawTextAt(g, transientDetail, 8.4F, FontStyle.Regular, Color.FromArgb(176, 176, 184),
                    new Rectangle(legacyLeft, 31, legacyWidth, 23), false);
                return;
            }

            // Header strip: identical in both tiers, so opening the banner looks
            // like the strip making room for the body rather than being replaced.
            DrawNotificationStrip(g, NotifCompactHeight);

            if (!notificationExpanded) return;

            int bodyTop = NotifCompactHeight;

            using (var divider = new Pen(Theme.Hair(22), 1f))
                g.DrawLine(divider, 16, bodyTop + 1, PillWidth - 16, bodyTop + 1);

            // App tile: the watcher hands over a display name and joined text,
            // never an icon, so the initial in a rounded tint is the honest
            // stand-in rather than a generic bell pretending to be branding.
            const int tileSize = 26;
            var tile = new Rectangle(16, bodyTop + 12, tileSize, tileSize);
            using (var tileBrush = new SolidBrush(TintForApp(transientTitle)))
                using (var tilePath = RoundedRectangle(tile, 7))
                    g.FillPath(tileBrush, tilePath);
            DrawTextAt(g, FirstLetter(transientTitle), 11.5F, FontStyle.Bold, Color.White, tile, true);

            int headLeft = tile.Right + 10;
            int headWidth = Math.Max(20, PillWidth - headLeft - 52);
            DrawTextAt(g, transientTitle, 9.4F, FontStyle.Bold, Color.White,
                new Rectangle(headLeft, bodyTop + 14, headWidth, 16), false);
            DrawTextAt(g, NotificationWhen, 8F, FontStyle.Regular, Color.FromArgb(150, 150, 158),
                new Rectangle(PillWidth - 46, bodyTop + 16, 30, 14), false, rightAlign: true);

            // The message at full width: three lines at this size, and where it
            // runs out the flags ellipsise on a whole word rather than drawing a
            // half line. Still the only place most of the text fits, which is the
            // whole reason the click exists: the strip shows a clipped beginning.
            var body = new Rectangle(16, bodyTop + 44,
                Math.Max(30, PillWidth - 32), NotifBannerBodyHeight - 52);
            var bodyFont = CachedFont("Segoe UI", 9.2F, FontStyle.Regular);
            TextRenderer.DrawText(g, transientDetail, bodyFont, body,
                Color.FromArgb(226, 226, 232),
                TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.WordBreak
                | TextFormatFlags.PathEllipsis | TextFormatFlags.PreserveGraphicsClipping);
        }

        // ═══ iOS-style toast ═══
        // ask-card sized, a real app icon as the opener, bold sender, wrapped
        // message, a hushed "now/2m" at the right — restrained glass, and
        // the icon falls back to a tinted letter tile when an app sends none
        private void DrawToastCard(Graphics g)
        {
            // Reference photo 2: squircle icon + bold sender line + soft gray
            // body on clean glass — then the one thing a Windows banner never
            // had: a Reply affordance, drawn in the island's own input style.
            int w = PillWidth, h = Height;
            Color tint = TintForApp(transientTitle);

            var st = g.Save();
            using (var np = FlaredNotchPath(
                       new Rectangle(0, 0, Math.Max(1, w - 1), Math.Max(1, h - 1)),
                       Math.Min(PillCorner, h / 2)))
                g.SetClip(np, CombineMode.Intersect);

            using (var wash = new LinearGradientBrush(
                       new Rectangle(0, 0, Math.Max(2, w / 2), Math.Max(2, h)),
                       Color.FromArgb(18, tint.R, tint.G, tint.B), Color.FromArgb(0, 4, 5, 9), 28f))
                g.FillRectangle(wash, 0, 0, Math.Max(2, w / 2), h);

            var iconBox = new Rectangle(16, 14, 42, 42);
            if (LiveImage(toastAppIcon))
            {
                using var clip = RoundedRegion(iconBox, 10);
                Region? prev = g.Clip;
                g.Clip = clip;
                g.DrawImage(toastAppIcon!, iconBox);
                g.Clip = prev;
            }
            else
            {
                using (var tb = new SolidBrush(tint))
                using (var tp = RoundedRectangle(iconBox, 10))
                    g.FillPath(tb, tp);
                DrawTextAt(g, FirstLetter(transientTitle), 16F, FontStyle.Bold,
                    Color.White, iconBox, true);
            }

            int textX = iconBox.Right + 13;
            int textW = Math.Max(30, w - textX - 16);
            DrawTextAt(g, FitOn(g, transientTitle, 12F, FontStyle.Bold, textW), 12F,
                FontStyle.Bold, Color.White, new Rectangle(textX, 12, textW, 20), false);

            bool flashing = DateTime.Now < replyFlashUntil;
            if (flashing && !replyEdit)
            {
                DrawTextAt(g, replyFlash, 9.2F, FontStyle.Bold,
                    replyFlash.StartsWith("\u2713") ? Color.FromArgb(120, 234, 222) : Color.FromArgb(232, 190, 96),
                    new Rectangle(textX, 36, Math.Max(30, textW - 84), 18), false);
            }
            else
            {
                var body = new Rectangle(textX, 34, textW, Math.Max(10, h - (replyEdit ? 96 : 44)));
                TextRenderer.DrawText(g, transientDetail, CachedFont("Segoe UI", 10F, FontStyle.Regular),
                    body, Color.FromArgb(174, 174, 182),
                    TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.WordBreak
                    | TextFormatFlags.PreserveGraphicsClipping | TextFormatFlags.EndEllipsis);
            }

            if (!replyEdit && !flashing)
            {
                var pill = ToastReplyPillRect(w, h);
                using (var pb = new SolidBrush(Color.FromArgb(40, tint.R, tint.G, tint.B)))
                using (var pp = RoundedRectangle(pill, pill.Height / 2))
                    g.FillPath(pb, pp);
                DrawTextAt(g, "Reply", 9F, FontStyle.Bold,
                    SkyMix(tint, Color.White, 0.72f), pill, true);
            }

            if (replyEdit)
            {
                int stripY = h - 46;
                var well = new Rectangle(16, stripY, w - 16 - 46 - 8, 30);
                Theme.Inset(g, well, 9, "default");

                var inner = new Rectangle(well.X + 10, well.Y, well.Width - 16, well.Height);
                if (replyText.Length == 0)
                {
                    DrawTextAt(g, "Type a reply...", 9.5F, FontStyle.Regular,
                        Color.FromArgb(118, 118, 126), new Rectangle(inner.X, inner.Y, inner.Width, inner.Height), false);
                }
                else
                {
                    bool rtl = ContainsRtl(replyText);
                    var flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
                                TextFormatFlags.VerticalCenter |
                                (rtl ? TextFormatFlags.RightToLeft | TextFormatFlags.Right : TextFormatFlags.Left);
                    var stt = g.Save();
                    g.SetClip(inner, CombineMode.Intersect);
                    Size msz = TextRenderer.MeasureText(g, replyText,
                        CachedFont("Segoe UI", 9.5F, FontStyle.Regular), new Size(int.MaxValue, 20),
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                    int rx = inner.X;
                    TextRenderer.DrawText(g, replyText, CachedFont("Segoe UI", 9.5F, FontStyle.Regular),
                        new Rectangle(rx, inner.Y, Math.Max(inner.Width, msz.Width + 10), inner.Height),
                        Color.White, flags);
                    if (DateTime.Now.Millisecond < 500)
                    {
                        using var caret = new SolidBrush(Color.FromArgb(220, 64, 216, 200));
                        float cxp = rtl ? inner.X + 1 : Math.Min((float)inner.Right - 2, rx + msz.Width + 2);
                        g.FillRectangle(caret, cxp, inner.Y + 7, 2, 16);
                    }
                    g.Restore(stt);
                }

                var send = ToastReplySendRect(w, h);
                using (var sb = new SolidBrush(Color.FromArgb(52, 199, 89)))
                    g.FillEllipse(sb, send);
                using var plane = new Pen(Color.White, 1.9f)
                { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                {
                    int scx = send.X + send.Width / 2 + 1, scy = send.Y + send.Height / 2;
                    g.DrawLines(plane, new[]
                    {
                        new PointF(scx - 7, scy - 7), new PointF(scx + 7, scy),
                        new PointF(scx - 7, scy + 7),
                    });
                    g.DrawLine(plane, scx - 7, scy, scx + 1, scy);
                }
                DrawTextAt(g, "Enter sends  \u00b7  Esc steps back", 7.6F, FontStyle.Regular,
                    Color.FromArgb(118, 118, 126), new Rectangle(16, h - 14, w - 32, 12), false);
            }
            g.Restore(st);
        }

        // Chosen flow, state 1: one centered quiet line — round identity, app,
        // first fragment, time. Anywhere on it is a tap toward the full card.
        private void DrawToastMini(Graphics g)
        {
            int w = PillWidth, h = Height;   // the resting pill's own width
            Color tint = TintForApp(transientTitle);

            // identity spine: a 3 px app-coloured pill at the glass lip, so a
            // WhatsApp ping is green-lit and an Outlook ping blue WITHOUT a
            // single extra pixel of chrome.
            using (var spine = new SolidBrush(Color.FromArgb(140, tint.R, tint.G, tint.B)))
            using (var sp = RoundedRectangle(new Rectangle(0, (h - 18) / 2, 3, 18), 1))
                g.FillPath(spine, sp);

            var iconBox = new Rectangle(14, (h - 26) / 2, 26, 26);
            DrawToastAvatar(g, iconBox, toastAppIcon, transientTitle);

            int tx = iconBox.Right + 10;
            int chipW = 42;
            string name = FitOn(g, transientTitle, 8.8F, FontStyle.Bold,
                Math.Max(50, (w - tx - chipW - 30) / 2));
            DrawTextAt(g, name, 8.8F, FontStyle.Bold, Color.White,
                new Rectangle(tx, (h - 22) / 2, w - tx - chipW - 14, 22), false);
            int nameW = TextRenderer.MeasureText(g, name,
                CachedFont("Segoe UI", 8.8F, FontStyle.Bold), new Size(int.MaxValue, 16),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;

            string preview = string.IsNullOrWhiteSpace(transientDetail)
                || transientDetail.StartsWith(transientTitle, StringComparison.OrdinalIgnoreCase)
                    ? "" : transientDetail;
            if (preview.Length > 0)
            {
                int px = tx + nameW + 9;
                int pw = Math.Max(20, w - px - chipW - 8);
                DrawTextAt(g, FitOn(g, preview, 8.4F, FontStyle.Regular, pw), 8.4F,
                    FontStyle.Regular, Color.FromArgb(196, 197, 206),
                    new Rectangle(px, (h - 21) / 2, pw, 21), false);
            }

            DrawTimeChip(g, NotificationWhen, w - 12, h / 2, tint);
        }

        // shared by both toast tiers: a small tinted pill instead of the old
        // loose gray word — time reads as metadata, not as text.
        private void DrawTimeChip(Graphics g, string txt, int rightX, int cy, Color tint)
        {
            var f = CachedFont("Segoe UI", 7.6F, FontStyle.Bold);
            Size sz = TextRenderer.MeasureText(g, txt, f, new Size(90, 16),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int cw = sz.Width + 14, ch2 = 17;
            var r = new Rectangle(rightX - cw, cy - ch2 / 2, cw, ch2);
            using (var bg = new SolidBrush(Color.FromArgb(34, tint.R, tint.G, tint.B)))
            using (var p = RoundedRectangle(r, ch2 / 2))
                g.FillPath(bg, p);
            Color ink = SkyMix(tint, Color.White, 0.72f);
            TextRenderer.DrawText(g, txt, f, r, ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.PreserveGraphicsClipping);
        }

        // Circular identity for the toast family: real logo cropped to a disc,
        // hashed tint + initial otherwise. One rule, any radius.
        private void DrawToastAvatar(Graphics g, Rectangle box, Image? logo, string appName)
        {
            int round = box.Width / 2;
            if (LiveImage(logo))
            {
                using (var clip = RoundedRegion(box, round))
                {
                    Region? prev = g.Clip;
                    g.Clip = clip;
                    g.DrawImage(logo!, box);
                    g.Clip = prev;
                }
            }
            else
            {
                using var tile = new SolidBrush(TintForApp(appName));
                using var path = RoundedRectangle(box, round);
                g.FillPath(tile, path);
                DrawTextAt(g, FirstLetter(appName), box.Height >= 36 ? 15F : 9F,
                    FontStyle.Bold, Color.White, box, true);
            }
        }

        // Pixel-budget trim for the toast family: whole words preferred,
        // ellipsis honest, never a hard clip.
        private static string FitOn(Graphics g, string text, float size, FontStyle style, int maxPx)
        {
            if (maxPx <= 0 || text.Length == 0) return text;
            var fnt = CachedFont("Segoe UI", size, style);
            if (TextRenderer.MeasureText(g, text, fnt, new Size(int.MaxValue, 20),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width <= maxPx)
                return text;
            string cut = text;
            while (cut.Length > 1 && TextRenderer.MeasureText(g, cut + "\u2026", fnt,
                    new Size(int.MaxValue, 20), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width > maxPx)
                cut = cut[..^1];
            return cut.TrimEnd() + "\u2026";
        }

        // The strip that closes each transient and reopens as the banner header.
        private void DrawNotificationStrip(Graphics g, int stripHeight)
        {
            const int glyphSize = 18;
            var glyphRect = new Rectangle(14, (stripHeight - glyphSize) / 2, glyphSize, glyphSize);
            DrawTransientIcon(g, glyphRect, transientKind);

            int whenWidth = 34;
            int textLeft = glyphRect.Right + 10;
            int textWidth = Math.Max(20, PillWidth - textLeft - whenWidth - 14);

            // The message, not the app name: on a phone the app icon identifies
            // the source, and the words are the part you actually came to read.
            string line = string.IsNullOrWhiteSpace(transientDetail) ? transientTitle : transientDetail;
            DrawTextAt(g, line, 9.2F, FontStyle.Regular, Color.White,
                new Rectangle(textLeft, (stripHeight - 22) / 2, textWidth, 22), false);

            DrawTextAt(g, NotificationWhen, 7.8F, FontStyle.Regular, Color.FromArgb(150, 150, 158),
                new Rectangle(PillWidth - whenWidth - 8, (stripHeight - 17) / 2, whenWidth, 17),
                false, rightAlign: true);
        }

        // Deterministic tint so the same app keeps the same colour between
        // popups, and nothing needs an icon that isn't available.
        private static Color TintForApp(string name)
        {
            if (string.IsNullOrEmpty(name)) return Color.FromArgb(90, 90, 98);
            int hash = 0;
            foreach (char c in name) hash = unchecked(hash * 31 + c);
            string[] palette =
            {
                "#2f7cf6", "#34c759", "#ff9f0a", "#ff375f",
                "#af52de", "#5ac8fa", "#ffd60a", "#64d2ff",
            };
            // Masked rather than Math.Abs: for int.MinValue Abs returns the
            // same negative value, which then indexes out of the palette.
            return ColorTranslator.FromHtml(palette[(hash & 0x7fffffff) % palette.Length]);
        }

        private static string FirstLetter(string value) =>
            string.IsNullOrWhiteSpace(value) ? "•"
            : char.ToUpperInvariant(value.TrimStart()[0]).ToString();

        // The earbud-connect moment, laid out like the reference: pair of
        // white buds standing at the left, one full 360° spin as they settle,
        // the device's own name large with a small grey kicker above it.
        private void DrawEarbudConnectCard(Graphics g)
        {
            var iconRect = new Rectangle(12, (Height - 36) / 2, 36, 36);
            float cx = iconRect.X + iconRect.Width / 2f;
            float cy = iconRect.Y + iconRect.Height / 2f;

            double age = (DateTime.Now - transientStartedAt).TotalMilliseconds;
            float t = Math.Clamp((float)(age / 750.0), 0f, 1f);
            float eased2 = 1f - (1f - t) * (1f - t) * (1f - t);   // ease-out cubic
            float angle = 360f * eased2;

            var state = g.Save();
            g.TranslateTransform(cx, cy);
            g.RotateTransform(angle);
            g.TranslateTransform(-cx, -cy);
            using (var brush = new SolidBrush(Theme.ControlInk))
                DrawEarbudPairGlyph(g, brush, cx, cy, 15f);
            g.Restore(state);

            int textLeft = (int)cx + 28;
            int textWidth = Math.Max(30, PillWidth - textLeft - 18);
            DrawTextAt(g, transientDetail, 8.4F, FontStyle.Regular, Color.FromArgb(176, 176, 184),
                new Rectangle(textLeft, 12, textWidth, 16), false);
            DrawTextAt(g, transientTitle, 11.5F, FontStyle.Bold, Color.White,
                new Rectangle(textLeft, 27, textWidth, 24), false);
        }

        // Two earbuds, drawn as round head + short rounded stem, gently
        // tilted apart - reads as "the buds at attention" at 36px.
        private static void DrawEarbudPairGlyph(Graphics g, Brush brush, float cx, float cy, float s)
        {
            for (int side = -1; side <= 1; side += 2)
            {
                float headCx = cx + side * s * 0.36f;
                float headCy = cy - s * 0.34f;
                float headR = s * 0.46f;
                g.FillEllipse(brush, headCx - headR, headCy - headR, headR * 2, headR * 2);

                int stemW = Math.Max(3, (int)(s * 0.30f));
                var stem = new Rectangle(
                    (int)(headCx - stemW / 2f), (int)(headCy + headR * 0.55f),
                    stemW, (int)(s * 0.95f));
                FillRoundedRectangle(g, brush, stem, stemW / 2);
            }
        }

        private static void DrawTransientIcon(Graphics g, Rectangle area, TransientKind kind)
        {
            int cx = area.X + area.Width / 2;
            int cy = area.Y + area.Height / 2;
            using var pen = new Pen(Color.White, 2f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };

            if (kind == TransientKind.Network)
            {
                g.DrawArc(pen, cx - 13, cy - 10, 26, 20, 205, 130);
                g.DrawArc(pen, cx - 8, cy - 5, 16, 12, 205, 130);
                g.FillEllipse(Brushes.White, cx - 2, cy + 6, 4, 4);
                return;
            }

            if (kind == TransientKind.Battery)
            {
                using var batteryPath = RoundedRectangle(new Rectangle(cx - 12, cy - 7, 22, 14), 3);
                g.DrawPath(pen, batteryPath);
                g.FillRectangle(Brushes.White, cx + 11, cy - 3, 3, 6);
                g.FillRectangle(Brushes.White, cx - 9, cy - 4, 8, 8);
                return;
            }

            if (kind == TransientKind.Brightness)
            {
                g.DrawEllipse(pen, cx - 5, cy - 5, 10, 10);
                for (int i = 0; i < 8; i++)
                {
                    double angle = i * Math.PI / 4d;
                    g.DrawLine(pen,
                        cx + (float)Math.Cos(angle) * 9f,
                        cy + (float)Math.Sin(angle) * 9f,
                        cx + (float)Math.Cos(angle) * 13f,
                        cy + (float)Math.Sin(angle) * 13f);
                }
                return;
            }

            if (kind == TransientKind.Device)
            {
                g.DrawArc(pen, cx - 11, cy - 11, 22, 22, 190, 160);
                g.DrawLine(pen, cx - 11, cy + 2, cx - 11, cy + 9);
                g.DrawLine(pen, cx + 11, cy + 2, cx + 11, cy + 9);
                g.DrawLine(pen, cx - 11, cy + 9, cx - 6, cy + 9);
                g.DrawLine(pen, cx + 11, cy + 9, cx + 6, cy + 9);
                return;
            }

            using var bell = new GraphicsPath();
            bell.AddBezier(cx - 9, cy + 5, cx - 8, cy - 8, cx - 5, cy - 10, cx, cy - 10);
            bell.AddBezier(cx, cy - 10, cx + 5, cy - 10, cx + 8, cy - 8, cx + 9, cy + 5);
            g.DrawPath(pen, bell);
            g.DrawLine(pen, cx - 11, cy + 5, cx + 11, cy + 5);
            g.FillEllipse(Brushes.White, cx - 2, cy + 8, 4, 4);
        }

        // The transient HUD, per the reference: NOTHING but the level-aware
        // icon and a slider. No percentage text, no label row - the fill and
        // the speaker's sound-waves are the readout themselves. One renderer
        // serves volume (speaker + waves) and brightness (sun), so the two
        // controls are visually identical.
        private void DrawVolumePopup(Graphics g) => DrawSliderHud(g, true);

        private void DrawSliderHud(Graphics g, bool isVolume)
        {
            int w = PillWidth;
            int h = Height;

            bool muted = false;
            if (isVolume)
            {
                muted = audioMuteCache;
            }

            float shown = Math.Clamp(isVolume
                ? volumeShownLevel
                : Math.Max(0f, brightnessShownLevel), 0f, 1f);

            // — v4 anatomy, straight from the approved mock —
            // glyph: 24px at the left lip, vertically centered
            var iconRect = new Rectangle(12, (h - 24) / 2, 24, 24);
            using var brush = new SolidBrush(Color.White);

            if (isVolume)
            {
                int waves = shown switch { >= 0.70f => 3, >= 0.34f => 2, > 0.02f => 1, _ => 0 };
                DrawSpeakerIcon(g, muted ? SystemBrushes.ControlDark : brush,
                    iconRect.X + iconRect.Width / 2, iconRect.Y + iconRect.Height / 2,
                    muted, 1.05f, waves);
            }
            else
            {
                DrawHudSunIcon(g, brush,
                    iconRect.X + iconRect.Width / 2, iconRect.Y + iconRect.Height / 2, 0.9f);
            }

            // rail: 40% of the pill's width, 4px thick, seated at the right lip
            int railW = Math.Max(60, (int)(w * 0.40f));
            var trackRect = new Rectangle(w - 12 - railW, (h - 4) / 2, railW, 4);

            using (var trackBrush = new SolidBrush(Theme.Surface2))
                FillRoundedRectangle(g, trackBrush, trackRect, 2);

            int fillW = (int)(trackRect.Width * shown);

            // Volume keys change the *setting*; the mute flag just hides it.
            // A muted pill ghosts the stored level in gray so you can see
            // what unmutating will return to.
            if (fillW > 2)
            {
                using var fillBrush = new SolidBrush(
                    muted ? Color.FromArgb(58, 58, 62) : Color.White);
                FillRoundedRectangle(g, fillBrush,
                    new Rectangle(trackRect.X, trackRect.Y, fillW, trackRect.Height), 2);
            }
        }

        // Launch greeting, rebuilt from the reference video frame by frame:
        // card springs open, white ink is WRITTEN left-to-right with a soft
        // pen edge over ~1.4 s, sits for a second exactly as asked, then
        // fades and the spring collapses it. White only - the picture's
        // colours were just about the letter style; the motion came from
        // the video, so the animation is a pencil-drawing effect, not a
        // colourful one.
        private void DrawWelcome(Graphics g)
        {
            double elapsed = (DateTime.Now - welcomeStartAt).TotalMilliseconds;
            double remaining = (welcomeUntil - DateTime.Now).TotalMilliseconds;

            float alphaOut = Math.Clamp((float)(remaining / 500.0), 0f, 1f);
            if (alphaOut <= 0.01f) return;

            float pop = EaseOutBack(Math.Clamp((float)(elapsed / 650.0), 0f, 1f));
            float scale = 0.86f + 0.14f * pop;

            FontFamily? family = null;
            foreach (string name in new[] { "Ink Free", "Segoe Script", "Brush Script MT", "Comic Sans MS" })
            {
                try { family = new FontFamily(name); break; } catch { }
            }
            using (family)
            {
                Color ink = Theme.A((int)(235 * alphaOut), Theme.Text);
                if (family == null)
                {
                    using var plain = new Font("Segoe UI", 40F * scale,
                        FontStyle.Bold | FontStyle.Italic);
                    TextRenderer.DrawText(g, "hello", plain,
                        new Rectangle(0, 0, PillWidth, Height), ink,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                    return;
                }

                using var hello = new GraphicsPath();
                float em = Math.Max(54f, Height * 0.46f * scale);
                using var fmt = new StringFormat
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center
                };
                hello.AddString("hello", family, (int)FontStyle.Italic, em,
                    new PointF(PillWidth / 2f, Height / 2f + em * 0.06f), fmt);

                var b = hello.GetBounds();
                if (b.Width < 10f || b.Height < 10f) return;

                // Pen timing: starts just as the card settles, ease-in-out
                // over 1.38 s so the stroke accelerates and decelerates like
                // a real hand. Before it starts: blank card, as in the video.
                double t = Math.Clamp((elapsed - 320.0) / 1380.0, 0.0, 1.0);
                if (t <= 0.0) return;
                float eased = (float)(t * t * (3.0 - 2.0 * t));
                float head = b.Left - b.Width * 0.06f + eased * (b.Width * 1.12f);

                Region? previous = g.Clip;
                using var textClip = new Region(hello);
                textClip.Intersect(previous);
                Region before = g.Clip;
                g.Clip = textClip;

                // 1) dry ink already laid down behind the pen
                using (var solidInk = new SolidBrush(ink))
                    g.FillRectangle(solidInk, b.Left - 4, b.Top - 4,
                        Math.Max(0f, head - (b.Left - 4)), b.Height + 8);

                // 2) wet, fading edge at the pen tip - this is what sells
                //    "being written" instead of a marching wipe
                if (eased < 1.0)
                {
                    const float tail = 60f;
                    using var wet = new LinearGradientBrush(
                        new RectangleF(head, b.Top - 4, tail, b.Height + 8),
                        ink, Theme.A(0, Theme.Text), 0f);
                    g.FillRectangle(wet, head, b.Top - 4, tail, b.Height + 8);
                }

                g.Clip = before;
            }
        }

        private void DrawVolumeStrip(Graphics g, int w, int panelTop)
        {
            // Same visual language as the standalone tile: icon, animated
            // track with a riding knob, live percentage - the strip version
            // of it lives in the card's bottom row. The geometry helpers are
            // shared with the click handlers, so mute/set land where drawn.
            bool muted = false;
            muted = audioMuteCache;

            var iconRect = GetStripIconRect(panelTop);
            using (var speakerBrush = new SolidBrush(Theme.ControlInk))
                DrawSpeakerIcon(g, speakerBrush,
                    iconRect.X + iconRect.Width / 2, iconRect.Y + iconRect.Height / 2,
                    muted, 0.9f);

            var trackRect = GetStripTrackRect(w, panelTop);
            using (var trackBrush = new SolidBrush(Theme.Track))
                FillRoundedRectangle(g, trackBrush, trackRect, 4);

            float shown = muted ? 0f : Math.Clamp(volumeShownLevel, 0f, 1f);
            int fillW = (int)(trackRect.Width * shown);
            if (fillW > 2)
            {
                using var fillBrush = new SolidBrush(Color.White);
                FillRoundedRectangle(g, fillBrush,
                    new Rectangle(trackRect.X, trackRect.Y, fillW, trackRect.Height), 4);
            }

            const int knob = 14;
            int knobX = Math.Max(trackRect.X,
                Math.Min(trackRect.X + fillW - knob / 2, trackRect.Right - knob));
            using (var knobBrush = new SolidBrush(Color.White))
                g.FillEllipse(knobBrush, knobX, trackRect.Y + (trackRect.Height - knob) / 2,
                    knob, knob);
        }

        // How strong a control's instant click-flash should currently be
        // (1 = just pressed, fading to 0 over PressFlashMs).
        private float GetPressFlash(int controlIndex)
        {
            if (pressedControl != controlIndex) return 0f;
            double elapsed = (DateTime.Now - pressedAt).TotalMilliseconds;
            if (elapsed >= PressFlashMs) return 0f;
            return 1f - (float)(elapsed / PressFlashMs);
        }

        private void DrawControlFlash(Graphics g, int controlIndex, int centerX, int centerY)
        {
            // White control-ripple removed by request. The stamp logic stays
            // (pressedAt still drives the long-press-timed mic), nothing paints.
        }

        // Compact animated "now playing" waveform glyph — a handful of thin
        // bars driven by waveformLevels — used both in the collapsed pill and
        // as the small icon in the top-right of the expanded card.
        private void DrawMiniWaveform(Graphics g, Rectangle area, int barCount = 4)
        {
            using var brush = new SolidBrush(albumAccentColor);
            int barWidth = Math.Max(2, area.Width / (barCount * 2));
            int gap = barWidth;
            int totalWidth = barCount * barWidth + (barCount - 1) * gap;
            int startX = area.X + Math.Max(0, (area.Width - totalWidth) / 2);
            int centerY = area.Y + area.Height / 2;

            for (int i = 0; i < barCount; i++)
            {
                float level = waveformLevels[i % waveformLevels.Length];
                int barHeight = Math.Max(3, (int)(level * (area.Height - 4)));
                int x = startX + i * (barWidth + gap);
                FillRoundedRectangle(g, brush,
                    new Rectangle(x, centerY - barHeight / 2, barWidth, barHeight), 1);
            }
        }

        // Arabic and Hebrew blocks — used to switch TextRenderer into RTL
        // mode. Without this, GDI still lays the string out left-aligned in
        // LTR order, which for Arabic both mis-shapes joined letterforms and
        // pushes the visually-first characters outside the clipped area —
        // that's the "doesn't fully appear" cutoff.
        private static bool ContainsRtl(string value)
        {
            foreach (char c in value)
            {
                if ((c >= '\u0590' && c <= '\u08FF') || (c >= '\uFB1D' && c <= '\uFEFF'))
                    return true;
            }
            return false;
        }

        private static void DrawScrollingText(
    Graphics g,
    string value,
    float size,
    FontStyle style,
    Color color,
    Rectangle area,
    ref float offset,
    int? hardStopX = null,
            string fontFamily = "Segoe UI")
        {
            var font = CachedFont(fontFamily, size, style);
            bool rtl = ContainsRtl(value);
            TextFormatFlags baseFlags =
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPrefix |
                TextFormatFlags.SingleLine |
                TextFormatFlags.PreserveGraphicsClipping;
            if (rtl) baseFlags |= TextFormatFlags.RightToLeft | TextFormatFlags.Right;

            const int leftBuffer = 6;
            const int rightBuffer = 6;
            const float gap = 28f;

            // hardStopX is an absolute X coordinate (in the same space as
            // `area`) that the visible text may never cross, on top of the
            // normal rightBuffer margin. This is what actually stops the
            // marquee from bleeding into the waveform glyph, album art, or
            // the dot beside the pill — margins alone only pad the intended
            // layout box, they don't clamp against a neighboring element
            // that this method has no knowledge of.
            int effectiveRight = area.X + area.Width - rightBuffer;
            if (hardStopX.HasValue)
                effectiveRight = Math.Min(effectiveRight, hardStopX.Value);

            Rectangle clippedArea = new Rectangle(
                area.X + leftBuffer,
                area.Y,
                Math.Max(1, effectiveRight - (area.X + leftBuffer)),
                area.Height);

            int textWidth = TextRenderer.MeasureText(
                g,
                value,
                font,
                new Size(int.MaxValue, area.Height),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix
            ).Width;
            // Small safety margin: GDI's shaped-glyph measurement for joined
            // scripts (Arabic ligatures in particular) can run a couple of
            // pixels past MeasureText's estimate.
            textWidth += 4;

            if (textWidth <= clippedArea.Width)
            {
                TextRenderer.DrawText(
                    g,
                    value,
                    font,
                    clippedArea,
                    color,
                    baseFlags);

                return;
            }

            offset %= textWidth + gap;

            GraphicsState clipState = g.Save();
            g.SetClip(clippedArea, CombineMode.Intersect);

            int x = clippedArea.X - (int)offset;

            Rectangle rect1 = new Rectangle(
                x,
                area.Y,
                textWidth,
                area.Height);

            Rectangle rect2 = new Rectangle(
                x + textWidth + (int)gap,
                area.Y,
                textWidth,
                area.Height);

            TextRenderer.DrawText(
                g,
                value,
                font,
                rect1,
                color,
                baseFlags);

            TextRenderer.DrawText(
                g,
                value,
                font,
                rect2,
                color,
                baseFlags);

            // Fade the text out at both edges instead of hard-cutting it.
            // This overlays a gradient rectangle — opaque at the very edge,
            // fading to fully transparent moving inward — on top of the
            // text we just drew. Since the pill's background here is always
            // flat solid black (see FillLiquidGlass), painting an opaque-
            // black-to-transparent gradient on top reads visually identical
            // to a true per-pixel alpha fade on the text itself, without
            // the cost of a LockBits pass every frame. If the background
            // color behind this text is ever changed to something other
            // than flat black, FadeColor below needs to match it or the
            // fade will show as a mismatched-color band instead of a clean
            // fade-to-background.
            const int fadeWidth = 14; // <-- tune this for a longer/shorter fade
            Color fadeColor = Theme.FadeColor;

            // LinearGradientBrush throws ArgumentException on any rect with
            // a zero width or height. clippedArea.Height can briefly be 0
            // mid-animation (e.g. DrawPeekMedia's second row height is
            // Height - restingSize.Height, which is 0 for a frame or two
            // while the pill is still collapsing/expanding) — skip the
            // fade entirely for that one frame rather than crash.
            int actualFadeWidth = Theme.UseEdgeFade ? Math.Min(fadeWidth, clippedArea.Width / 2) : 0;
            if (actualFadeWidth > 0 && clippedArea.Height > 0)
            {
                using (var leftFade = new LinearGradientBrush(
                    new Rectangle(clippedArea.X, clippedArea.Y, actualFadeWidth, clippedArea.Height),
                    fadeColor, Color.FromArgb(0, fadeColor), 0f))
                {
                    g.FillRectangle(leftFade, clippedArea.X, clippedArea.Y, actualFadeWidth, clippedArea.Height);
                }

                using (var rightFade = new LinearGradientBrush(
                    new Rectangle(clippedArea.Right - actualFadeWidth, clippedArea.Y, actualFadeWidth, clippedArea.Height),
                    Color.FromArgb(0, fadeColor), fadeColor, 0f))
                {
                    g.FillRectangle(rightFade, clippedArea.Right - actualFadeWidth, clippedArea.Y, actualFadeWidth, clippedArea.Height);
                }
            }

            g.Restore(clipState);
        }

        // Spotify-style line handoff: the outgoing lyric lifts and softens as
        // it fades, while the incoming lyric rises from below into full focus.
        // Rendering into a small transparent layer lets the final alpha remain
        // smooth even though TextRenderer itself does not blend text opacity.
        // Per-word karaoke state for one lyric line: measured ONCE when the
        // line changes — widths, character ends, visual slots. Laid out
        // LEFT-TO-RIGHT even for Arabic: the words are placed right-to-left,
        // and each word is drawn with the RTL reading flag only when it
        // actually contains RTL characters, so Latin digits inside an Arabic
        // line stay readable. Joined scripts shape per word, and Arabic only
        // joins within a word, so drawing word-by-word is typographically
        // sound.
        private sealed class KaraokeRun
        {
            public string Text = "";
            public bool Rtl;
            public string[] Words = System.Array.Empty<string>();
            public int[] Widths = System.Array.Empty<int>();
            public int[] Left = System.Array.Empty<int>();
            public int[] WidthEnds = System.Array.Empty<int>();
            public int Total, SpaceW;
        }
        private KaraokeRun karaokeRun = new();
        private float karaokeScroll;

        private static readonly TextFormatFlags KaraokeBaseFlags =
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;

        // Word-level karaoke from line-level stamps — the Spotify trick.
        // The line's real duration is split across its words by character
        // count, squeezed into the first 92% of the window so the glow lands
        // a breath before the next stamp. When the line overflows the column
        // the row no longer free-runs: the scroll FOLLOWS the active word and
        // keeps it in view (that mismatch is what made it look like the glow
        // fell behind). And when the singing stops inside a line's window,
        // the last words fade away instead of hanging there through the
        // instrumental — blank until the next stamp, like a held breath.
        // Instrumental presence: a small beamed pair of notes, tinted toward
        // the album accent, that swells and sways with the SAME loopback
        // loudness driving the waveform bars — so a music-only stretch reads
        // as the song breathing, not as an empty row. `presence` fades it in
        // over the last stretch of the previous line's window.
        private void DrawInstrumentalNote(Graphics g, int x, int w, int y, int h, float presence)
        {
            float lvl = 0f;
            for (int i = 0; i < waveformLevels.Length; i++)
                lvl = Math.Max(lvl, waveformLevels[i]);
            float pop = 1f + 0.18f * Math.Clamp(lvl * 1.4f, 0f, 1f);
            double t = DateTime.Now.TimeOfDay.TotalSeconds;
            float sway = 0.05f * (float)Math.Sin(t * 1.6);

            int a = (int)(((190 + 50 * Math.Clamp(lvl, 0f, 1f)) * Math.Clamp(presence, 0f, 1f)));
            Color col = Color.FromArgb(Math.Min(240, a),
                (albumAccentColor.R + 255) / 2, (albumAccentColor.G + 255) / 2,
                (albumAccentColor.B + 255) / 2);

            float gh = 13f * pop, gw = 15.5f * pop;
            float gx = x + w / 2f - gw / 2f;
            float gy = y + h / 2f - gh / 2f + sway * 10f;

            using var brush = new SolidBrush(col);
            using var pen = new Pen(col, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.FillEllipse(brush, gx, gy + gh - 4.4f, 5.4f, 4.2f);
            g.FillEllipse(brush, gx + gw - 5.4f, gy + gh - 5.9f, 5.4f, 4.2f);
            g.DrawLine(pen, gx + 5.1f, gy + gh - 2.4f, gx + 5.1f, gy);
            g.DrawLine(pen, gx + gw - 0.2f, gy + gh - 3.9f, gx + gw - 0.2f, gy + 1.6f);
            g.DrawLine(pen, gx + 5.1f, gy + 0.7f, gx + gw - 0.2f, gy + 2.3f);
        }

        // One whole lyric line as a single shaped run, autoshrunk to fit
        // the column (9.8 → 8.2 pt), ellipsis only as a true last resort.
        // Arabic goes through GDI's own bidi with the reading flag set once
        // on the full sentence — which is exactly how it gets joined,
        // ordered and right-aligned correctly, where word-splitting could
        // never keep the promise.
        private static void DrawFittedLyric(Graphics g, string text, Rectangle area, float alpha)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            int a = (int)(238 * Math.Clamp(alpha, 0f, 1f));
            if (a <= 8) return;
            var color = Color.FromArgb(a, 242, 242, 248);
            bool rtl = ContainsRtl(text);

            var baseFlags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine
                | TextFormatFlags.VerticalCenter
                | (rtl ? TextFormatFlags.RightToLeft | TextFormatFlags.Right : (TextFormatFlags)0);

            for (float size = 9.8f; size >= 8.2f; size -= 0.4f)
            {
                var font = CachedFont("Segoe UI Semibold", size, FontStyle.Regular);
                Size m = TextRenderer.MeasureText(g, text, font,
                    new Size(area.Width + 40, area.Height), baseFlags);
                if (m.Width <= area.Width)
                {
                    TextRenderer.DrawText(g, text, font, area, color, baseFlags);
                    return;
                }
            }
            TextRenderer.DrawText(g, text,
                CachedFont("Segoe UI Semibold", 8.2f, FontStyle.Regular),
                area, color, baseFlags | TextFormatFlags.EndEllipsis);
        }

        private void DrawKaraokeLyric(
            Graphics g, string text, Rectangle area, int hardStop, float frac,
            double posMs, double lineStartMs, double lineEndMs)
        {
            var font = CachedFont("Segoe UI Semibold", 9.8F, FontStyle.Bold);

            if (karaokeRun.Text != text)
            {
                var run = new KaraokeRun
                {
                    Text = text,
                    Words = text.Split(' ', System.StringSplitOptions.RemoveEmptyEntries),
                };
                run.Rtl = ContainsRtl(text);
                run.Widths = new int[run.Words.Length];
                run.Left = new int[run.Words.Length];
                run.WidthEnds = new int[run.Words.Length];
                run.SpaceW = TextRenderer.MeasureText(g, " ", font,
                    new Size(int.MaxValue, area.Height), KaraokeBaseFlags).Width;
                int x = 0;
                for (int i = 0; i < run.Words.Length; i++)
                {
                    var wf = KaraokeBaseFlags | (ContainsRtl(run.Words[i])
                        ? TextFormatFlags.RightToLeft | TextFormatFlags.Right : (TextFormatFlags)0);
                    run.Widths[i] = TextRenderer.MeasureText(g, run.Words[i], font,
                        new Size(int.MaxValue, area.Height), wf).Width;
                    x += run.Widths[i] + (i > 0 ? run.SpaceW : 0);
                    run.WidthEnds[i] = x;
                }
                run.Total = System.Math.Max(1, x);
                // visual slots: LTR order left-to-right; RTL order starts at
                // the right and walks left (word 0 rightmost)
                int acc = 0;
                for (int i = 0; i < run.Words.Length; i++)
                {
                    if (!run.Rtl) run.Left[i] = acc;
                    else run.Left[i] = run.Total - acc - run.Widths[i];
                    acc += run.Widths[i] + (i > 0 ? run.SpaceW : 0);
                }
                karaokeRun = run;
                karaokeScroll = 0f;

                // arm the acoustic tracker on the same window the glow uses
                voice.BeginLine(WordAligner.NowMs, posMs, lineStartMs, lineEndMs, run.Words.Length);
            }
            var r = karaokeRun;
            if (r.Words.Length == 0) return;

            int right = System.Math.Min(area.Right, hardStop);
            int usable = System.Math.Max(1, right - area.X);

            // Three rulers, best available wins:
            //   1. YouTube Music's actual per-word times (exact, or mapped
            //      proportionally when the two services tokenized the line
            //      differently);
            //   2. the acoustic layer — the width guess refined by where the
            //      VOICE actually hit, ±1 word max;
            //   3. the width ruler itself.
            // Scroll always follows whichever word finally won, so text and
            // glow can disagree by construction no longer.
            float target = System.Math.Clamp(frac / 0.92f, 0f, 0.9999f) * r.Total;
            int active = r.Words.Length - 1;
            for (int i = 0; i < r.Words.Length; i++)
                if (target < r.WidthEnds[i]) { active = i; break; }

            // One ruler, one refiner: the width walk plus the acoustic
            // layer's sung bursts. (The old third source — unofficial
            // YouTube word-times — was removed before publishing: a gray
            // API on the network list is not worth a marginally better
            // guess.)

            // ── the word-times ladder used WordLine; retired with it.
            active = voice.Refine(posMs, active);

            // instrumental hold inside the line's tail: fade words out, then
            // nothing until the next stamp
            float fade = 1f;
            if (frac > 0.82f)
            {
                float k = System.Math.Clamp((frac - 0.82f) / 0.18f, 0f, 1f);
                fade = 1f - k * k * (3f - 2f * k);
            }
            if (fade <= 0.03f) return;

            // scroll follows the active word instead of drifting free
            // Marquee follow, direction-aware. LTR pins the active word
            // ~42% in from the LEFT edge (content slides left); Arabic pins
            // it ~58% across from the left — i.e. ~42% from the RIGHT — so
            // content slides rightward, the way an Arabic reader's eye walks.
            if (r.Total > usable)
            {
                double activeEdge = r.Rtl ? r.Left[active] + r.Widths[active] : r.Left[active];
                double anchor = r.Rtl ? usable * .58 : usable * .42;
                float want = (float)System.Math.Clamp(activeEdge - anchor,
                    0, r.Total - usable);
                karaokeScroll += (want - karaokeScroll) * .12f;
                if (System.Math.Abs(want - karaokeScroll) < 0.5f) karaokeScroll = want;
            }
            else karaokeScroll = 0f;

            var state = g.Save();
            g.IntersectClip(new Rectangle(area.X, area.Y, usable, area.Height));

            // A short Arabic line right-aligns its block inside the column
            // (Arabic typographic default); LTR keeps the left edge.
            int baseX = area.X - (int)karaokeScroll +
                (r.Total <= usable && r.Rtl ? Math.Max(0, usable - r.Total) : 0);
            for (int i = 0; i < r.Words.Length; i++)
            {
                int x = baseX + r.Left[i];
                if (x + r.Widths[i] < area.X || x > right) continue;
                int a = (int)(255 * fade * (i == active ? 1f : i < active ? .78f : .46f));
                Color col = i == active
                    ? Color.FromArgb(Math.Min(255, (int)(255 * fade)), 255, 255, 255)
                    : i < active ? Color.FromArgb(a, 200, 202, 212)
                                 : Color.FromArgb(a, 150, 152, 166);
                var wf = KaraokeBaseFlags | (ContainsRtl(r.Words[i])
                    ? TextFormatFlags.RightToLeft | TextFormatFlags.Right : (TextFormatFlags)0);
                TextRenderer.DrawText(g, r.Words[i], font,
                    new Rectangle(x, area.Y, r.Widths[i] + 10, area.Height), col, wf);
            }

            g.Restore(state);
        }

        private void DrawLyricTransitionLayer(
            Graphics target,
            string value,
            Rectangle area,
            float marqueeOffset,
            int hardStopX,
            float opacity,
            float verticalOffset,
            float softness)
        {
            if (opacity <= 0.001f || string.IsNullOrWhiteSpace(value)) return;

            int width = Math.Max(1, PillWidth);
            int height = Math.Max(1, Height);
            using var layer = new Bitmap(width, height,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var lg = Graphics.FromImage(layer))
            {
                lg.Clear(Color.Transparent);
                lg.SmoothingMode = SmoothingMode.AntiAlias;
                lg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                lg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                lg.CompositingQuality = CompositingQuality.HighQuality;

                float localOffset = marqueeOffset;
                DrawScrollingText(lg, value,
                    9.8F, FontStyle.Regular, Color.FromArgb(238, 238, 244),
                    area, ref localOffset, hardStopX, "Segoe UI Semibold");
            }

            void Composite(float alpha, int y)
            {
                if (alpha <= 0.001f) return;
                var matrix = new System.Drawing.Imaging.ColorMatrix
                {
                    Matrix33 = Math.Clamp(alpha, 0f, 1f)
                };
                using var attributes = new System.Drawing.Imaging.ImageAttributes();
                attributes.SetColorMatrix(matrix,
                    System.Drawing.Imaging.ColorMatrixFlag.Default,
                    System.Drawing.Imaging.ColorAdjustType.Bitmap);
                target.DrawImage(layer,
                    new Rectangle(0, y, width, height),
                    0, 0, width, height,
                    GraphicsUnit.Pixel, attributes);
            }

            int yOffset = (int)Math.Round(verticalOffset);
            float ghostAlpha = opacity * softness * 0.12f;
            Composite(ghostAlpha, yOffset - 1);
            Composite(ghostAlpha, yOffset + 1);
            Composite(opacity, yOffset);
        }

        // Fonts sit on GDI handles behind the scenes. Allocating one (or
        // twelve) inside every 16 ms paint frame is exactly the handle + LOH
        // churn that reads as system-wide lag — so every text painter now
        // pulls from this cache. Keys are immutable tuples; fonts are shared,
        // never disposed (a handful live for the app's whole life).
        static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, float, FontStyle), Font>
            fontCache = new();

        // Classic Segoe UI for every painted string — deliberately NOT the
        // Variable families. All text here renders through GDI (TextRenderer
        // on the per-pixel-alpha layered surface), and Segoe UI Variable is a
        // DirectWrite technology whose GDI fallback re-instantiates glyph
        // faces per MEASURE/DRAW call. The weather card runs dozens of
        // FitOn MeasureText scans every frame — with a Variable family that
        // saturated the pump and read as "unresponsive on the weather card".
        // Segoe UI + smooth AntiAlias keeps the quality win at native GDI
        // speed. (The anti-alias + OLED-black passes of this round stay.)
        static Font CachedFont(string family, float size, FontStyle style) =>
            fontCache.GetOrAdd((family, size, style), k => new Font(k.Item1, k.Item2, k.Item3));

        private static void DrawTextAt(
            Graphics g,
            string value,
            float size,
            FontStyle style,
            Color color,
            Rectangle area,
            bool centered,
            bool rightAlign = false)
        {
            size = (float)(size * FontScale);                       // 15. Dynamic Type
            var font = CachedFont("Segoe UI", size, style);

            // Anti-clip: a line box must never be shorter than the real
            // device-px line height of its font — grow it in place instead
            // of slicing glyphs through the middle at 125/150% scaling.
            int needH = font.Height + 2;
            if (area.Height < needH)
            {
                int grow = needH - area.Height;
                area = new Rectangle(area.X, Math.Max(0, area.Y - grow / 2), area.Width, needH);
            }

            // (old "optical tracking" lived here as a GetHdc/SetTextCharacterExtra
            //  handoff around big text — GDI+ surfaced it at tens of ms per call
            //  and TextRenderer ignored the value anyway. The 219ms/frame was
            //  THIS, not the drawing. Kerning comes from GDI itself.)
            bool rtl = ContainsRtl(value);

            TextFormatFlags flags =
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.PreserveGraphicsClipping;

            if (rtl)
                flags |= TextFormatFlags.RightToLeft;

            if (centered)
                flags |= TextFormatFlags.HorizontalCenter;
            else if (rightAlign || rtl)
                flags |= TextFormatFlags.Right;

            TextRenderer.DrawText(g, value, font, area, color, flags);
        }
        private static void DrawQueueIcon(Graphics g, Brush brush, int centerX, int centerY)
        {
            using var pen = new Pen(brush, 1.9F)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            for (int i = -1; i <= 1; i++)
            {
                int y = centerY + i * 7;
                g.FillEllipse(brush, centerX - 10, y - 1.5f, 3, 3);
                g.DrawLine(pen, centerX - 4, y, centerX + 10, y);
            }
        }

        // Layout for one row of the queue panel — shared by DrawQueuePanel and
        // HandleQueueClick so drawing and hit-testing can never drift apart.
        private (Rectangle row, Rectangle art, Rectangle text, Rectangle right) GetQueueRowRects(int w, int rowTop)
        {
            // stop short of the page rail — the queue is the case that used
            // to slide under the old floating dots
            const int leftPad = 20, rightPad = 20;
            var row = new Rectangle(leftPad, rowTop, Math.Max(1, w - leftPad - rightPad), QueueRowHeight - 6);
            var art = new Rectangle(row.X, row.Y + (row.Height - QueueArtSize) / 2, QueueArtSize, QueueArtSize);
            var right = new Rectangle(row.Right - QueueRightWidth, row.Y, QueueRightWidth, row.Height);
            var text = new Rectangle(art.Right + 12, row.Y, Math.Max(1, right.X - (art.Right + 12) - 10), row.Height);
            return (row, art, text, right);
        }

        private void DrawQueuePanel(Graphics g, int w, int panelTop)
        {
            const int leftPad = 20, rightPad = 20;


            // No rule across the top any more — where the list begins is
            // carried by the "Playing Next" header itself, so the media card
            // and the extension read as one surface.

            var headerFont = CachedFont("Segoe UI", 9.5F, FontStyle.Bold);
            var headerRect = new Rectangle(leftPad, panelTop + 8, w - leftPad - rightPad, 18);
            string header = "Playing Next";
            TextRenderer.DrawText(g, header, headerFont, headerRect,
                Color.FromArgb(190, 190, 198),
                TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter);

            if (queueItems.Count > 0)
            {
                if (QueueNeedsAttention)
                {
                    // Rows are on screen, so the empty state's button cannot be
                    // reached — without this chip a rejected sign-in would be
                    // readable but not fixable from the card.
                    var chip = GetQueueChipRect(w, panelTop);
                    using (var fill = new SolidBrush(Color.FromArgb(58, 52, 40)))
                        using (var path = RoundedRectangle(chip, 8))
                            g.FillPath(fill, path);
                    using (var edge = new Pen(Color.FromArgb(232, 190, 96, 160), 1f))
                        using (var path = RoundedRectangle(chip, 8))
                            g.DrawPath(edge, path);
                    DrawTextAt(g, QueueConnectLabel, 8.2F, FontStyle.Bold,
                        Color.FromArgb(232, 190, 96), chip, true);
                }
                else
                {
                    // The count is the honest version of a scrollbar: it says the
                    // window is a window, without needing the whole list visible.
                    var countFont = CachedFont("Segoe UI", 8.5F, FontStyle.Regular);
                    string count = queueItems.Count + (queueItems.Count == 1 ? " track" : " tracks");
                    var countRect = new Rectangle(headerRect.Right - 130, panelTop + 9, 130, 16);
                    TextRenderer.DrawText(g, count, countFont, countRect,
                        Color.FromArgb(120, 190, 140),
                        TextFormatFlags.NoPadding | TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                }
            }

            if (queueItems.Count == 0)
            {
                DrawQueueEmptyState(g, w, panelTop, leftPad, rightPad);
                return;
            }

            // The list gets everything from the header block to the bottom
            // edge of the extended card (minus the volume strip when one is
            // stacked below it) — rows scroll through that window, three at
            // a time in a settled extension.
            int windowTop = panelTop + QueueHeaderHeight;
            int windowHeight = Math.Max(0, QueueListBottom() - windowTop);

            GraphicsState rowsClipped = g.Save();
            g.SetClip(new RectangleF(leftPad, windowTop,
                Math.Max(1, w - leftPad - rightPad), windowHeight));

            for (int index = 0; index < queueItems.Count; index++)
            {
                int rowTop = windowTop + (int)(index * QueueRowHeight - queueScrollPx);
                if (rowTop + QueueRowHeight <= windowTop) continue;          // scrolled above
                if (rowTop >= windowTop + windowHeight) break;               // below the window

                var item = queueItems[index];
                var (row, art, text, right) = GetQueueRowRects(w, rowTop);

                bool hovered = index == hoveredQueueRow;
                if (hovered)
                {
                    using var halo = new SolidBrush(Theme.Hair(22));
                    using var haloPath = RoundedRectangle(row, 10);
                    g.FillPath(halo, haloPath);
                }

                const int artRadius = 8;
                if (LiveImage(item.Art))
                {
                    using var clip = RoundedRegion(art, artRadius);
                    Region? previousClip = g.Clip;
                    g.Clip = clip;
                    g.DrawImage(item.Art!, art);
                    g.Clip = previousClip;
                }
                else
                {
                    using var artBrush = new SolidBrush(Color.FromArgb(44, 44, 50));
                    using var artPath = RoundedRectangle(art, artRadius);
                    g.FillPath(artBrush, artPath);
                    DrawTextAt(g, "♪", 12F, FontStyle.Bold, Color.FromArgb(150, 150, 158), art, true);
                }

                bool starting = QueueStartPending && item.Uri == queueStartedUri;

                DrawTextAt(g, starting ? "Starting  " + item.Title : item.Title, 10F,
                    FontStyle.Bold, starting ? Color.FromArgb(30, 215, 90) : Color.White,
                    new Rectangle(text.X, text.Y, text.Width, text.Height / 2), false);
                var subLine = new Rectangle(text.X, text.Y + text.Height / 2, text.Width, text.Height / 2);
                if (QueueTapNoteOn(item.Uri))
                {
                    DrawTextAt(g, queueTapNoteText, 8.5F, FontStyle.Regular,
                        Color.FromArgb(232, 190, 96), subLine, false);
                }
                else
                {
                    DrawTextAt(g, item.Subtitle, 8.5F, FontStyle.Regular,
                        Color.FromArgb(150, 150, 158), subLine, false);
                }

                // Right cell: bare until hovered, when the play triangle appears.
                // The durations used to sit here and are gone: a column of numbers
                // competing with the titles for the same glance, and nothing in
                // the panel could act on them.
                if (hovered && !starting && item.Uri.Length > 0)
                {
                    using var glyph = new SolidBrush(Color.White);
                    int s2 = 13;
                    int cx = right.X + right.Width / 2 - 1;
                    int cy = row.Y + row.Height / 2;
                    g.FillPolygon(glyph, new[]
                    {
                        new PointF(cx - s2 / 2f + 1, cy - s2 / 2f),
                        new PointF(cx - s2 / 2f + 1, cy + s2 / 2f),
                        new PointF(cx + s2 / 2f + 1, cy),
                    });
                }
                else if (hovered)
                {
                    // A hovered row with nothing to start still answers the hover,
                    // so the highlight never reads as a dead control.
                    DrawTextAt(g, "·", 14F, FontStyle.Bold,
                        Color.FromArgb(120, 120, 128), right, true);
                }

                // Only between two fully-drawn rows — the window's own edge
                // (card padding or the strip below) is a rule of its own.
                if (index + 1 < queueItems.Count &&
                    row.Bottom + 1 < windowTop + windowHeight)
                    using (var rowSep = new Pen(Theme.Hair(18), 1f))
                        g.DrawLine(rowSep, text.X, row.Bottom, w - rightPad, row.Bottom);
            }

            g.Restore(rowsClipped);
            DrawQueueScrollHint(g, w, panelTop);
        }

        // Only appears when there is more list below the window. Deliberately a
        // 2px bar rather than a chrome scrollbar: the page is 430px wide and a
        // real thumb would eat the row text. It sits at the very edge — two
        // pixels clear of the page-indicator strip beside it.
        private void DrawQueueScrollHint(Graphics g, int w, int panelTop)
        {
            if (QueueScrollMaxPx <= 0f) return;

            int trackTop = panelTop + QueueHeaderHeight;
            int trackHeight = QueueListBottom() - trackTop - 6;
            if (trackHeight <= 12) return;

            float frac = queueScrollPx / QueueScrollMaxPx;
            int thumb = Math.Max(22, trackHeight * QueueWindowRows() / Math.Max(1, queueItems.Count));
            int y = trackTop + (int)((trackHeight - thumb) * frac);

            using var bg = new SolidBrush(Theme.Hair(16));
            using var bgPath = RoundedRectangle(new Rectangle(w - 10, trackTop, 3, trackHeight), 2);
            g.FillPath(bg, bgPath);

            using var fg = new SolidBrush(Theme.OnGlass(90));
            using var fgPath = RoundedRectangle(new Rectangle(w - 10, y, 3, thumb), 2);
            g.FillPath(fg, fgPath);
        }

        // No rows: the exact reason, in colour that matches severity, and the
        // one control that can actually fix it.
        private void DrawQueueEmptyState(Graphics g, int w, int panelTop, int leftPad, int rightPad)
        {
            int lineTop = panelTop + QueueHeaderHeight;

            DrawTextAt(g, QueueStatusLine(queueStatus), 9F, FontStyle.Regular,
                QueueStatusColor(queueStatus),
                new Rectangle(leftPad, lineTop, Math.Max(20, w - leftPad - rightPad), 20), false);

            if (!ShowQueueConnectButton) return;

            var rect = GetQueueCtaRect(w, lineTop + 26);
            using (var fill = new SolidBrush(Color.FromArgb(52, 52, 58)))
                using (var path = RoundedRectangle(rect, 9))
                    g.FillPath(fill, path);
            using (var edge = new Pen(Color.FromArgb(86, 86, 94), 1f))
            using (var path = RoundedRectangle(rect, 9))
                g.DrawPath(edge, path);

            DrawTextAt(g, QueueConnectLabel, 9F, FontStyle.Bold, Color.White, rect, true);
        }

        // Header chip, top-right of the panel: the row list's only control, and
        // deliberately in the header so it can never overlap a row's play target.
        private static Rectangle GetQueueChipRect(int w, int panelTop)
        {
            const int width = 104, height = 22;
            return new Rectangle(w - 20 - width, panelTop + 6, width, height);
        }

        // Shared by the painter and the hit-test so the button can never drift
        // away from where clicks land.
        private static Rectangle GetQueueCtaRect(int w, int top)
        {
            int width = Math.Min(168, Math.Max(120, w - 60));
            return new Rectangle((w - width) / 2, top, width, 30);
        }

        private static Color QueueStatusColor(SpotifyQueueStatus status) => status switch
        {
            // A clean empty queue is not a problem, so it must not read as one:
            // without this arm the default colour is the red reserved for
            // Spotify refusing something.
            SpotifyQueueStatus.Ok => Color.FromArgb(150, 150, 158),
            SpotifyQueueStatus.NotConnected => Color.FromArgb(170, 170, 178),
            SpotifyQueueStatus.Connecting => Color.FromArgb(120, 190, 140),
            SpotifyQueueStatus.NothingPlaying => Color.FromArgb(150, 150, 158),
            SpotifyQueueStatus.RateLimited => Color.FromArgb(150, 150, 158),
            SpotifyQueueStatus.PremiumRequired => Color.FromArgb(232, 190, 96),
            SpotifyQueueStatus.NoClientConfigured => Color.FromArgb(232, 190, 96),
            SpotifyQueueStatus.NetworkError => Color.FromArgb(232, 190, 96),
            SpotifyQueueStatus.ReapprovalNeeded => Color.FromArgb(232, 190, 96),
            _ => Color.FromArgb(236, 128, 122),
        };

        // What the empty panel says. Deliberately one sentence and actionable:
        // the previous single line blamed the media source for what was usually
        // a missing Client ID or an expired token.
        private string QueueStatusLine(SpotifyQueueStatus status) => status switch
        {
            // With rows on screen this line is never painted; it only shows when
            // Spotify answered cleanly and the list really is empty.
            SpotifyQueueStatus.Ok => "Nothing is queued up next yet.",
            SpotifyQueueStatus.Connecting =>
                string.IsNullOrWhiteSpace(queueStatusDetail) ? "Contacting Spotify..." : queueStatusDetail,
            SpotifyQueueStatus.NoClientConfigured =>
                "Add your Spotify app's Client ID in Settings.",
            SpotifyQueueStatus.NotConnected =>
                "Not signed in to Spotify yet.",
            SpotifyQueueStatus.ConnectionDeclined =>
                "Spotify sign-in was cancelled or timed out.",
            SpotifyQueueStatus.PremiumRequired =>
                string.IsNullOrWhiteSpace(queueStatusDetail)
                    ? "The up-next list needs Spotify Premium."
                    : queueStatusDetail,
            SpotifyQueueStatus.NothingPlaying =>
                "Nothing is playing in Spotify right now.",
            SpotifyQueueStatus.RateLimited =>
                "Spotify is rate-limiting; this retries by itself.",
            SpotifyQueueStatus.NetworkError =>
                "No route to Spotify — check your connection.",
            SpotifyQueueStatus.ReapprovalNeeded =>
                "This sign-in predates queue control — press Reconnect.",
            SpotifyQueueStatus.RejectedBySpotify =>
                string.IsNullOrWhiteSpace(queueStatusDetail)
                    ? "Spotify rejected the request."
                    : queueStatusDetail,
            _ => "No queue available for this source",
        };

        private bool HandleQueueClick(Point point)
        {
            int w = Math.Max(PillWidth, 200);
            int panelTop = QueuePanelTopY();

            if (queueItems.Count > 0)
            {
                // The chip lives above the rows, so it is asked first.
                if (QueueNeedsAttention &&
                    GetQueueChipRect(w, panelTop).Contains(point))
                {
                    _ = EnsureSpotifyLoginAndRefreshAsync();
                    return true;
                }

                int top = panelTop + QueueHeaderHeight;
                if (point.Y < top || point.Y >= QueueListBottom()) return false;

                int index = QueueRowIndexAt(point.Y, panelTop);
                if (index < 0 || index >= queueItems.Count) return false;

                PlayQueueRow(queueItems[index]);
                return true;
            }

            if (!ShowQueueConnectButton) return false;
            if (!GetQueueCtaRect(w, panelTop + QueueHeaderHeight + 26).Contains(point))
                return false;

            if (queueStatus == SpotifyQueueStatus.NoClientConfigured)
            {
                // The Client ID has to be typed somewhere the card cannot offer,
                // so this button opens the settings window instead of a handshake
                // that could never finish.
                SettingsRequested?.Invoke();
            }
            else
            {
                _ = EnsureSpotifyLoginAndRefreshAsync();
            }

            RefreshVisual();
            return true;
        }

        // One row, one action: start that track. The panel does not pretend to
        // know it worked — the tag holds for a few seconds and the next list
        // from Spotify is what actually confirms it, by no longer showing the
        // track in the queue.
        private void PlayQueueRow(QueueItem item)
        {
            // Only a row from the display-only SetQueue overload has no uri; a
            // Spotify row always does. Nothing to say in that case — the row has
            // already hidden its play triangle, which is the honest signal.
            if (string.IsNullOrWhiteSpace(item.Uri)) return;

            queueStartedUri = item.Uri;
            queueStartedAt = DateTime.Now;
            queueTapNoteUri = "";
            RefreshVisual();

            _ = StartSpotifyTrackAsync(item);
        }

        private async Task StartSpotifyTrackAsync(QueueItem item)
        {
            try
            {
                var outcome = await spotifyQueue.PlayTrackOutcomeAsync(item.Uri);

                if (outcome == SpotifyQueueService.PlayOutcome.StartedInQueue)
                {
                    // The queue kept its shape: this track starts and the list
                    // behind it stays. Nothing to say out loud.
                    _ = RefreshSpotifyQueueAsync();
                    return;
                }

                if (outcome == SpotifyQueueService.PlayOutcome.StartedOutsideQueue)
                {
                    // It plays, but Spotify is now following the track rather than
                    // the list, so the remaining rows are gone. That was the old
                    // behaviour by accident; saying it is the difference between a
                    // surprise and a bug.
                    queueStartedUri = "";
                    NoteQueueRow(item.Uri,
                        "Played — Spotify stopped following the list after this.");
                    _ = RefreshSpotifyQueueAsync();
                    RefreshVisual();
                    return;
                }

                // The tap did not take: drop the tag immediately rather than
                // letting it lie for the rest of the grace period, and put
                // Spotify's reason on the row it belongs to.
                queueStartedUri = "";
                NoteQueueRow(item.Uri, spotifyQueue.StatusDetail.Length > 0
                    ? spotifyQueue.StatusDetail
                    : "Spotify didn't start that track.");
                SetQueueStatus(spotifyQueue.Status, spotifyQueue.StatusDetail);
                RefreshVisual();
            }
            catch
            {
                queueStartedUri = "";
            }
        }
        // Reply dispatch, honestly scoped: the island cannot inject a message
        // into another app's account — what it CAN do is park the words on the
        // clipboard, raise the app if its window already exists, and for the
        // chat-shaped apps (Enter = send everywhere) complete the send with a
        // paste. Unknown targets keep the clipboard and say so.
        static readonly string[] ChatAppProcesses =
        {
            "WhatsApp", "Teams", "ms-teams", "Discord", "Telegram", "Slack",
            "Signal", "Skype", "Messenger", "Viber", "zoom", "webex",
        };

        void SetReplyFlash(string msg)
        {
            replyFlash = msg;
            replyFlashUntil = DateTime.Now.AddSeconds(5);
            holdUntil = DateTime.Now.AddMilliseconds(6500);
            RefreshVisual();
        }

        void TrySendToastReply()
        {
            string text = replyText.Trim();
            if (text.Length == 0) { replyEdit = false; RefreshVisual(); return; }
            string app = transientTitle ?? "";
            string stem = new string(app.ToLowerInvariant()
                .Where(char.IsLetterOrDigit).ToArray());
            replyEdit = false;
            replyText = "";
            try { Clipboard.SetText(text); } catch { }

            // a || b && c == a || (b && c): the FIRST arm had no minimum
            // length, so any toast titled "Slackware …"/"zoomed_view.mp4"
            // armed the auto-paste. Now: exact match, or a >=4-char stem
            // contained one way or the other.
            string? match = Array.Find(ChatAppProcesses, p =>
            {
                string pl = p.ToLowerInvariant();
                if (stem.Length == 0) return false;
                return stem == pl ||
                       (stem.Length >= 4 && (stem.Contains(pl) || pl.Contains(stem)));
            });
            if (match == null)
            {
                SetReplyFlash("Copied \u2014 paste it into " + app);
                return;
            }
            IntPtr wnd = IntPtr.Zero;
            uint wndPid = 0;
            try
            {
                foreach (var p in Process.GetProcessesByName(match))
                {
                    try
                    {
                        if (p.MainWindowHandle != IntPtr.Zero)
                        { wnd = p.MainWindowHandle; wndPid = (uint)p.Id; break; }
                    }
                    catch { }
                    finally { p.Dispose(); }   // Process objects are disposable
                }
            }
            catch { }
            if (wnd == IntPtr.Zero)
            {
                SetReplyFlash("Copied \u2014 open " + app + " to paste");
                return;
            }
            // The window's current owning pid must still be the process we
            // matched — a recycled handle would otherwise pass the foreground
            // test while typing into the wrong app.
            uint livePid = 0;
            try { GetWindowThreadProcessId(wnd, out livePid); } catch { }
            if (livePid == 0 || (wndPid != 0 && livePid != wndPid))
            {
                SetReplyFlash("Copied \u2014 paste with Ctrl+V");
                return;
            }
            string appName = app;
            _ = Task.Run(async () =>
            {
                try
                {
                    // SetForegroundWindow's refusal (documented when this
                    // process is not the foreground) used to be ignored: the
                    // "reply" then went to whatever the user ACTUALLY had in
                    // focus. Every keystroke below requires OUR window to be
                    // the proven foreground at its instant; anything else
                    // falls back to honest clipboard-only behaviour.
                    SetForegroundWindow(wnd);
                    await Task.Delay(280);
                    if (GetForegroundWindow() != wnd) { FallbackClipboard(); return; }
                    SendKeys.SendWait("^v");
                    await Task.Delay(130);
                    if (GetForegroundWindow() != wnd) { FallbackClipboard(); return; }
                    SendKeys.SendWait("{ENTER}");
                    try { BeginInvoke(new Action(() => { CueSounds.Play("ok"); SetReplyFlash("\u2713 Replied in " + appName); })); }
                    catch { }
                }
                catch
                {
                    try { BeginInvoke(new Action(() => SetReplyFlash("Copied \u2014 paste with Ctrl+V"))); } catch { }
                }
                void FallbackClipboard()
                {
                    try { BeginInvoke(new Action(() => SetReplyFlash("Copied \u2014 " + appName + " didn't take focus; paste with Ctrl+V"))); }
                    catch { }
                }
            });
            RefreshVisual();
        }

        // Layout shared between DrawCallOverlay and this hit-test so the
        // drawn buttons and the clickable areas can never drift apart.
        private static (Rectangle avatar, Rectangle decline, Rectangle accept) GetCallOverlayRects(int w, int h)
        {
            const int avatarSize = 46, btnSize = 46;
            var avatar = new Rectangle(18, (h - avatarSize) / 2, avatarSize, avatarSize);
            var accept = new Rectangle(w - 18 - btnSize, (h - btnSize) / 2, btnSize, btnSize);
            var decline = new Rectangle(accept.X - 12 - btnSize, (h - btnSize) / 2, btnSize, btnSize);
            return (avatar, decline, accept);
        }

        private void HandleCallOverlayClick(Point point)
        {
            if (!callExpanded)
            {
                // Banner stage. Green: answer AND transfer into the card that
                // carries the live tape. Red: decline + the 5-minute source hush.
                // A stray tap elsewhere folds the banner with a short cooldown,
                // never the long hush a decline implies.
                if (callBannerAccept.Contains(point))
                {
                    callExpanded = true;
                    BeginCallTape();
                    holdUntil = DateTime.Now.AddSeconds(240);   // answered: stop auto-fold timers
                    var cbA = onCallAccept;
                    RefreshVisual();
                    cbA?.Invoke();   // brings the real call window forward, if any
                    return;
                }
                if (callBannerDecline.Contains(point))
                {
                    var cbD = onCallDecline;
                    DismissOverlay();
                    cbD?.Invoke();
                    return;
                }
                callCooldownUntil = DateTime.Now.AddSeconds(90);
                DismissOverlay();
                return;
            }
            var (_, decline, accept) = GetCallOverlayRects(PillWidth, Math.Max(Height, callSize.Height));
            if (accept.Contains(point))
            {
                var cb = onCallAccept;
                DismissOverlay();
                cb?.Invoke();
            }
            else if (decline.Contains(point))
            {
                var cb = onCallDecline;
                DismissOverlay();
                cb?.Invoke();
            }
            else
            {
                // Tap elsewhere on the answered card: fold it (transcript saved),
                // short cooldown — the watcher can still re-raise on real evidence.
                callCooldownUntil = DateTime.Now.AddSeconds(90);
                DismissOverlay();
            }
        }

        private void HandleReplyOverlayClick(Point point)
        {
            var send = GetReplySendRect(PillWidth, Height);
            if (send.Contains(point))
                SendReply();
        }

        private static Rectangle GetReplySendRect(int w, int h)
        {
            const int sendSize = 30;
            return new Rectangle(w - 16 - sendSize, h - 16 - sendSize, sendSize, sendSize);
        }

        // -1 = legacy "always show both waves"; 0..3 = level-driven wave count
        // (0 with muted handled by the slash path).
        private static void DrawSpeakerIcon(
            Graphics g, Brush brush, int centerX, int centerY, bool muted,
            float scale = 1f, int waveCount = -1)
        {
            using var pen = new Pen(brush, 1.8F * scale)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            PointF[] speaker =
            {
                new(centerX - 9 * scale, centerY - 4 * scale),
                new(centerX - 5 * scale, centerY - 4 * scale),
                new(centerX + 1 * scale, centerY - 9 * scale),
                new(centerX + 1 * scale, centerY + 9 * scale),
                new(centerX - 5 * scale, centerY + 4 * scale),
                new(centerX - 9 * scale, centerY + 4 * scale)
            };
            g.FillPolygon(brush, speaker);

            if (muted || waveCount == 0)
            {
                if (muted)
                {
                    using var slashPen = new Pen(brush, 2.2f * scale)
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round
                    };
                    g.DrawLine(slashPen, centerX + 5 * scale, centerY - 8 * scale,
                        centerX + 15 * scale, centerY + 8 * scale);
                }
                return;
            }

            int waves = waveCount < 0 ? 2 : Math.Min(waveCount, 3);
            g.DrawArc(pen, centerX - 2 * scale, centerY - 5.5f * scale, 9 * scale, 11 * scale, -58, 116);
            if (waves >= 2)
                g.DrawArc(pen, centerX - 2 * scale, centerY - 9 * scale, 15 * scale, 18 * scale, -56, 112);
            if (waves >= 3)
                g.DrawArc(pen, centerX - 2 * scale, centerY - 12.5f * scale, 21.5f * scale, 25 * scale, -54, 108);
        }

        // Sun glyph for the brightness HUD - same pen vocabulary as the tiny
        // transient icon, sized up to sit beside the slider.
        private static void DrawHudSunIcon(Graphics g, Brush brush, int centerX, int centerY, float scale)
        {
            using var pen = new Pen(brush, 1.9F * scale)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            float core = 5.5f * scale;
            g.FillEllipse(brush, centerX - core, centerY - core, core * 2, core * 2);
            for (int i = 0; i < 8; i++)
            {
                double a = i * Math.PI / 4;
                float r0 = 9f * scale, r1 = 13.5f * scale;
                g.DrawLine(pen,
                    centerX + (float)Math.Cos(a) * r0, centerY + (float)Math.Sin(a) * r0,
                    centerX + (float)Math.Cos(a) * r1, centerY + (float)Math.Sin(a) * r1);
            }
        }

        private static void DrawPreviousIcon(Graphics g, Brush brush, int centerX, int centerY)
        {
            g.FillPolygon(brush, new PointF[]
            {
                new(centerX, centerY - 8.5f),
                new(centerX - 9, centerY),
                new(centerX, centerY + 8.5f)
            });
            g.FillPolygon(brush, new PointF[]
            {
                new(centerX + 9, centerY - 8.5f),
                new(centerX, centerY),
                new(centerX + 9, centerY + 8.5f)
            });
        }

        private static void DrawNextIcon(Graphics g, Brush brush, int centerX, int centerY)
        {
            g.FillPolygon(brush, new PointF[]
            {
                new(centerX - 9, centerY - 8.5f),
                new(centerX, centerY),
                new(centerX - 9, centerY + 8.5f)
            });
            g.FillPolygon(brush, new PointF[]
            {
                new(centerX, centerY - 8.5f),
                new(centerX + 9, centerY),
                new(centerX, centerY + 8.5f)
            });
        }

        // ── the lyrics extension ─────────────────────────────────────────
        // Three lines: previous soft above, current big with a teal sync bar
        // beneath, next waiting below. When playback crosses the next stamp
        // the block handoffs over ~420 ms — the same lift the old single-line
        // display used, kept honest by the real LyricService stamps.
        private void DrawLyricsPanel(Graphics g, int w, int top)
        {
            const int pad = 20;

            TextRenderer.DrawText(g, "Lyrics", CachedFont("Segoe UI", 9.5F, FontStyle.Bold),
                new Rectangle(pad, top + 8, w - pad * 2, 18), Color.FromArgb(190, 190, 198),
                TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter);

            int body = top + LyricHeaderHeight;
            int areaH = LyricsPanelRow * 3;

            if (!lyrics.HasLyrics)
            {
                bool searching = lyricRequestedAt != DateTime.MinValue &&
                                 (DateTime.Now - lyricRequestedAt).TotalSeconds < 10d;
                lyricRetryRect = Rectangle.Empty;
                DrawLyricCentred(g, "Nothing synced for this track", 11F, FontStyle.Bold,
                    Color.FromArgb(225, 255, 255, 255), new Rectangle(pad, body + 20, w - pad * 2, 18));
                DrawLyricCentred(g, searching
                        ? "The lyric service is still answering — words land the moment they do."
                        : "It had no timed lines for this song. Instrumentals, remixes and fresh",
                    8.6F, FontStyle.Regular, Color.FromArgb(150, 150, 160),
                    new Rectangle(pad, body + 44, w - pad * 2, 16));
                DrawLyricCentred(g, "releases are the usual misses — try again a little later.",
                    8.6F, FontStyle.Regular, Color.FromArgb(150, 150, 160),
                    new Rectangle(pad, body + 60, w - pad * 2, 16));
                var retry = new Rectangle(w / 2 - 52, body + 86, 104, 30);
                using (var fill = new SolidBrush(Color.FromArgb(18, 64, 216, 200)))
                using (var fp = RoundedRectangle(retry, 15)) g.FillPath(fill, fp);
                using (var edge = new Pen(Color.FromArgb(110, 64, 216, 200), 1f))
                using (var ep = RoundedRectangle(retry, 15)) g.DrawPath(edge, ep);
                DrawLyricCentred(g, "Try again", 9.5F, FontStyle.Bold, UiAccent(), retry);
                lyricRetryRect = retry;
                return;
            }

            TimeSpan pos = GetCurrentPosition();
            int idx = lyrics.LineAt(pos);
            int count = lyrics.LineCount;
            var bigF = CachedFont("Segoe UI", LyricBigPt, FontStyle.Bold);
            var smallF = CachedFont("Segoe UI", LyricSidePt, FontStyle.Regular);
            int hBig = TextRenderer.MeasureText("Ägج", bigF).Height;
            int hSmall = TextRenderer.MeasureText("Ägج", smallF).Height;

            if (idx < 0)
            {
                lyricRetryRect = Rectangle.Empty;
                DrawLyricCentred(g, "♪", LyricBigPt, FontStyle.Bold,
                    Color.FromArgb(120, 255, 255, 255),
                    new Rectangle(pad, body + (areaH - hBig) / 2, w - pad * 2, hBig));
                return;
            }
            if (idx != lyricShownIdx)
            {
                lyricShownIdx = idx;
                lyricHandoffAt = System.DateTime.Now;
            }

            // handoff, five selectable motions (Settings → Lyrics panel →
            // Line motion). Nothing is ever clipped — every box is as tall as
            // its own rendered text at this device's dpi.
            float e = Math.Min(1f, (float)(System.DateTime.Now - lyricHandoffAt).TotalMilliseconds
                / Math.Max(50, LyricHandoffMs));
            if (LyricMotion == "instant") e = 1f;                   // snap: no travel at all
            float ease = 1f - (float)Math.Pow(1f - e, 3f);
            int moveX = 0, moveY = 0, aStart = 110;
            switch (LyricMotion)
            {
                case "rise":
                    moveY = (int)Math.Round((1f - ease) * LyricRisePx);
                    break;
                case "drift":                                          // farther, softer: from 2.6×
                    moveY = (int)Math.Round((1f - ease) * LyricRisePx * 2.6f);
                    aStart = 20; break;                               // ...starting nearly invisible
                case "fade":                                           // pure crossfade, no travel
                    aStart = 30; break;
                case "slide":                                          // glides in from the side
                    aStart = 80;
                    int reach = Math.Max(26, LyricRisePx * 3);        // RTL lyrics slide from the left
                    moveX = (int)Math.Round((1f - ease) * (IsRtl(lyrics.TextAt(lyricShownIdx)) ? -reach : reach));
                    break;
            }
            int alpha = aStart + (int)((255 - aStart) * ease);

            string cur = lyrics.TextAt(idx);

            string prev = idx > 0 ? lyrics.TextAt(idx - 1) : "";
            string next = idx + 1 < count ? lyrics.TextAt(idx + 1) : "♪";

            int gap = LyricLineGapPx;
            int block = hSmall + gap + hBig + gap + hSmall;
            int y0 = body + Math.Max(2, (areaH - block) / 2);
            int lineW = Math.Max(20, w - pad * 2);

            TextRenderer.DrawText(
                g, prev, smallF, new Rectangle(pad, y0, lineW, hSmall),
                Theme.OnGlass(85), LyricFlags(prev));
            int yCur = y0 + hSmall + gap + moveY;
            TextRenderer.DrawText(
                g, cur, bigF, new Rectangle(pad + moveX, yCur, lineW, hBig),
                Theme.A(alpha, Theme.Text), LyricFlags(cur));
            int yNext = y0 + hSmall + gap + hBig + gap + moveY;
            TextRenderer.DrawText(
                g, next, smallF, new Rectangle(pad + moveX, yNext, lineW, hSmall),
                Theme.OnGlass(Math.Max(40, (aStart + alpha) / 2 + 20)), LyricFlags(next));
            lyricRetryRect = Rectangle.Empty;
        }

        // RTL text (Arabic/Hebrew) gets a right-anchored ellipsis that cuts
        // the tail, like the script itself does; LTR stays left-anchored.
        private static TextFormatFlags LyricFlags(string s)
        {
            var f = TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
            return IsRtl(s) ? f | TextFormatFlags.RightToLeft | TextFormatFlags.Right
                            : f | TextFormatFlags.Left;
        }

        private static bool IsRtl(string? s)
        {
            foreach (char ch in (s ?? ""))
                if (ch >= 0x0590 && ch <= 0x07BF) return true;   // Hebrew..Arabic blocks
            return false;
        }

        private static void DrawLyricCentred(Graphics g, string text, float size,
            FontStyle style, Color color, Rectangle area)
        {
            TextRenderer.DrawText(g, text, CachedFont("Segoe UI", size, style), area, color,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        // Tap prev / current / next to time-jump to that line; the retry chip
        // clears the cache and asks the service once more.
        private bool HandleLyricsClick(System.Drawing.Point point)
        {
            if (lyricRetryRect != Rectangle.Empty && lyricRetryRect.Contains(point))
            {
                lyrics.Clear();
                lyricShownIdx = int.MinValue;
                RequestLyrics();
                RefreshVisual();
                return true;
            }
            if (!lyrics.HasLyrics) return false;
            int idx0 = lyrics.LineAt(GetCurrentPosition());
            if (idx0 < 0) return false;
            int body = fullSize.Height + LyricHeaderHeight;
            int which = -1;
            if (point.Y >= body && point.Y < body + LyricsPanelRow) which = idx0 - 1;
            else if (point.Y >= body + LyricsPanelRow && point.Y < body + LyricsPanelRow * 2) which = idx0;
            else if (point.Y >= body + LyricsPanelRow * 2 && point.Y < body + LyricsPanelRow * 3) which = idx0 + 1;
            if (which < 0 || which >= lyrics.LineCount) return false;
            FlashControl(4);
            _ = mediaWatcher.SeekAsync(lyrics.LineStartAt(which));
            lyricShownIdx = int.MinValue;   // re-run the rise for the tapped line
            return true;
        }

        // Hand-mic glyph matched to the reference: a slim elongated capsule
        // head, a handle as long as the head flowing straight out of it, and
        // no ring or cradle anywhere — the whole thing laid over at the
        // LyricMicTilt angle. Outlined in the same 2 px-stroke hand.
        private static void DrawMicGlyph(Graphics g, Color color, int centerX, int centerY)
        {
            using var pen = new Pen(color, 1.8f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            var saved = g.Save();
            g.TranslateTransform(centerX, centerY);
            g.RotateTransform(LyricMicTilt);

            float cw = LyricMicW;                        // capsule width
            float apex = -LyricMicLen + 1f;              // head top
            using (var head = new GraphicsPath())
            {
                head.AddArc(-cw / 2f, apex, cw, cw, 180, 180);
                head.AddArc(-cw / 2f, apex + LyricMicLen - cw, cw, cw, 0, 180);
                head.CloseFigure();
                g.DrawPath(pen, head);
            }
            g.DrawLine(pen, 0f, apex + LyricMicLen - 0.4f,
                0f, apex + LyricMicLen - 0.4f + LyricMicHandle);  // handle
            g.Restore(saved);
        }

        // Two crossing arrows glyph — standard shuffle iconography, replacing
        // the old mute/speaker button now that volume has its own strip.
        private static void DrawShuffleIcon(Graphics g, Brush brush, int centerX, int centerY)
        {
            using var pen = new Pen(brush, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };

            int left = centerX - 9, right = centerX + 9, top = centerY - 6, bottom = centerY + 6;

            using (var p1 = new GraphicsPath())
            {
                p1.AddBezier(left, top, centerX - 2, top, centerX + 2, bottom, right, bottom);
                g.DrawPath(pen, p1);
            }
            using (var p2 = new GraphicsPath())
            {
                p2.AddBezier(left, bottom, centerX - 2, bottom, centerX + 2, top, right, top);
                g.DrawPath(pen, p2);
            }

            g.FillPolygon(brush, new[]
            {
                new Point(right - 5, top - 3), new Point(right + 2, top), new Point(right - 5, top + 3)
            });
            g.FillPolygon(brush, new[]
            {
                new Point(right - 5, bottom - 3), new Point(right + 2, bottom), new Point(right - 5, bottom + 3)
            });
        }

        private static void DrawPlayPauseIcon(
            Graphics g, Brush brush, int centerX, int centerY, bool playing)
        {
            if (!playing)
            {
                g.FillPolygon(brush, new[]
                {
                    new Point(centerX - 5, centerY - 8),
                    new Point(centerX + 7, centerY),
                    new Point(centerX - 5, centerY + 8)
                });
                return;
            }

            g.FillRectangle(brush, centerX - 6, centerY - 8, 4, 16);
            g.FillRectangle(brush, centerX + 3, centerY - 8, 4, 16);
        }

        private TimeSpan GetCurrentPosition()
        {
            if (!isPlaying)
                return basePosition;

            TimeSpan elapsed = DateTime.Now - basePositionStamp;
            TimeSpan position = basePosition + elapsed;
            return trackDuration > TimeSpan.Zero && position > trackDuration
                ? trackDuration
                : position;
        }

        private static string FormatTime(TimeSpan value)
        {
            if (value < TimeSpan.Zero) value = TimeSpan.Zero;
            return value.TotalHours >= 1
                ? value.ToString(@"h\:mm\:ss")
                : value.ToString(@"m\:ss");
        }

        private static void FillRoundedRectangle(Graphics g, Brush brush,
            Rectangle rectangle, int radius)
        {
            using var path = RoundedRectangle(rectangle, radius);
            g.FillPath(brush, path);
        }

        private void Form1_Load(object sender, EventArgs e)
        {
            // Drain anything the off-thread weather/agenda feed delivered
            // before the handle existed (OnUi queues those) — the first shown
            // frame then already carries the fresh data.
            try
            {
                lock (pendingUi)
                {
                    while (pendingUi.Count > 0) pendingUi.Dequeue()();
                }
            }
            catch { }
        }
    }
}
