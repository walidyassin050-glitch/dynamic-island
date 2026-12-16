using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MyDynamicIsland
{
    // Settings rebuilt in Apple's own grammar: inset grouped cards, colour
    // tiles, pill switches, value rows with chevrons — and drill-down pages
    // that slide in and out with the iOS push/pop motion. Same constructor /
    // Collect() contract as the old dialog: Program.cs, Form1.cs and every
    // AppSettings field are untouched; the options themselves are identical,
    // only the ergonomics changed from one long scroll to iPhone-style pages.
    internal sealed class SettingsForm : Form
    {
        // ── palette — iOS dark settings on the island's glass ───────────
        static readonly Color GlassBack = Color.FromArgb(8, 9, 12);       // page background
        static readonly Color CardBack = Color.FromArgb(28, 28, 30);      // inset grouped card
        static readonly Color RowHilite = Color.FromArgb(40, 40, 43);     // pressed/hover row
        static readonly Color Well = Color.FromArgb(16, 17, 23);
        static readonly Color InkWhite = Color.FromArgb(245, 245, 247);
        static readonly Color InkGray = Color.FromArgb(142, 142, 147);    // iOS secondary
        static readonly Color InkFaint = Color.FromArgb(110, 110, 115);
        static readonly Color SepLine = Color.FromArgb(61, 61, 66);       // hairline inset divider
        static readonly Color Accent = Color.FromArgb(10, 136, 255);      // iOS blue
        static readonly Color IosGreen = Color.FromArgb(48, 176, 59);     // switch on
        static readonly Color OffTrack = Color.FromArgb(72, 72, 74);      // switch off
        static readonly Color GoodGreen = Color.FromArgb(96, 200, 130);
        static readonly Color WarnAmber = Color.FromArgb(232, 190, 96);
        static readonly Color BadRed = Color.FromArgb(236, 128, 122);

        // icon-tile hues — Apple's saturated tile colours, not the old muted set
        static readonly Color TileTeal = Color.FromArgb(0, 170, 160);
        static readonly Color TileGreen = Color.FromArgb(52, 185, 74);
        static readonly Color TileRed = Color.FromArgb(236, 78, 68);
        static readonly Color TilePurple = Color.FromArgb(158, 90, 220);
        static readonly Color TileSlate = Color.FromArgb(120, 126, 140);
        static readonly Color TileBlue = Color.FromArgb(30, 120, 230);
        static readonly Color TileSky = Color.FromArgb(60, 165, 225);
        static readonly Color TileIndigo = Color.FromArgb(105, 95, 220);
        static readonly Color TileAmber = Color.FromArgb(230, 155, 40);
        static readonly Color TileViolet = Color.FromArgb(175, 95, 230);

        // ── DPI: every hand-drawn pixel passes through S() ──────────────
        // The window positions itself by hand, so one honest ratio is all it
        // needs: geometry scales with the screen, the GDI fonts already do on
        // their own — when only one of the two grows, text loses its top and
        // bottom to the rect it is clipped in. S() fixes the rects; TxtH()
        // makes row heights follow the text instead of the other way round.
        static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, float, FontStyle), Font>
            fonts = new();
        static readonly float Dpr = ReadDpi();
        static float ReadDpi()
        {
            try
            {
                using var g = Graphics.FromHwnd(IntPtr.Zero);
                float f = g.DpiX / 96f;
                return f < 1f ? 1f : f;
            }
            catch { return 1f; }
        }
        static int S(int v) => (int)Math.Round(v * Dpr);
        static int TxtH(string t, Font f) => TextRenderer.MeasureText(t.Length > 0 ? t : "g", f).Height;
        static int WrapH(string t, Font f, int w) => TextRenderer.MeasureText(t, f, new Size(w, 0),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPadding).Height;

        static readonly Font FCap = CachedFont("Segoe UI", 10.3F, FontStyle.Regular);
        static readonly Font FDet = CachedFont("Segoe UI", 8.5F, FontStyle.Regular);

        // header repainted its own Font objects on every WM_PAINT — cache them
        static Font CachedFont(string fam, float size, FontStyle style) =>
            fonts.GetOrAdd((fam, size, style), k => new Font(k.Item1, k.Item2, k.Item3));

        // ── values live in the switches / text boxes (same fields as before) ──
        ToggleSwitch mediaSw = new(), batterySw = new(), lowBatSw = new(),
            welcomeSw = new(), notifSw = new(), networkSw = new(), deviceSw = new(),
            brightnessSw = new(), autoHideSw = new(), allowLocSw = new();
        // Non-modal replace of the old ShowDialog→OK handshake: Save fires
        // this with the collected settings, then closes. Close ✕ / Esc just
        // discards — nothing but Save ever reaches Form1.
        public Action<AppSettings>? ApplyRequested;
        // Phase-1 connection probe, wired by Program to the island.
        public System.Func<string, string, System.Threading.Tasks.Task<string>>? GeminiProbe;
        // Fires right after a PROBE SUCCESS so the island takes the key
        // immediately — forgetting Save is no longer a silent dead end.
        public System.Action<string, string>? GeminiAdopted;

        TextBox askUrlBox = new(), weatherCityBox = new(),
            spotifyIdBox = new(), spotifyRedirectBox = new();
        // ── gemini (phase 1) ── the key box is a paste-through: collected
        // into AppSettings.GeminiKeyInput (JsonIgnore) and applied to the
        // DPAPI blob by Form1 — it NEVER lands in settings.json.
        TextBox geminiKeyBox = new() { UseSystemPasswordChar = true },
            geminiModelBox = new(), gtrustBox = new();
        bool assistantApp = true;
        ToggleSwitch? assistantSw;
        int autoHideVal = 5;                       // was the inline seconds box
        // island geometry — editable in Settings, applied live by Form1
        int icW = 283, icH = 46, icR = 7, ieW = 100, ieH = 100, ieR = 20;
        // floating-only collapsed pill size (Form1 swaps to these while the
        // floating style is active; the welded dials above never change).
        int fpW = 283, fpH = 46;
        int isS = 16, isD = 18, ieS = 0, isM = 50, isC = 47;   // flare px, depth px, card px, slim %, curve %
        // the user's own AI agents — this list IS the "Ask with…" menu
        readonly List<AppSettings.AiPreset> aiLive = new();
        // lyrics panel tuning, live from Settings (mirrors AppSettings.Lyric*)
        int lHeader = 31, lBand = 50, lGap = 10, lHandoff = 720, lRise = 14;
        float lBig = 15F, lSide = 9.5F;
        string lMotion = "rise";
        RowView lyricRow = null!;
        // motion draft state (Settings side of the island's MotionOn/MotionSpeed)
        int mSpeed = 100; bool mOn = true; ToggleSwitch motionSw = new();
        // island material + its row/page
        string themeApp = "black"; RowView themeRow = null!;
        string styleApp = "notch"; RowView styleRow = null!;
        // glass transparency + top-light drafts (mirror AppSettings, saved on Save)
        int glassApp = 4, washApp = 100, thickApp = 100, hairApp = 100, flopApp = 14;
        // floating corner roundness, % of the full stadium (Form1 reads it
        // only while the floating style is chosen; see FloatRadiusFor)
        int fcrApp = 100;
        RowView glassRow = null!;
        // calls & transcript (mirrors AppSettings.Call*)
        ToggleSwitch callsSw = new(), ringSw = new(), soundSw = new();
        readonly List<string> callLive = new();
        RowView callsRow = null!;
        RowView shapeColRow = null!, shapeExpRow = null!;
        RowView spotifyStatusRow = null!;
        RowView secsRow = null!, askRow = null!, cityRow = null!, connRow = null!;

        // ── column system: everything positions itself inside PagePanel.ColW,
        // the page's content width (full client for pages/column mode, the
        // right pane in wide two-column mode). Static CardW caps card width for
        // the current window mode; colX() centres inside any container width.
        static int CardW = S(436) - S(34);
        static int ClientW = S(436);
        static bool Wide;
        static int NavW = S(252);
        static int ColW(Control? c) => c is PagePanel p && p.ColW2 > 0 ? p.ColW2 : ClientW;
        static int ColX(Control? owner)
        {
            int w = ColW(owner);
            int card = Math.Min(CardW, w - S(28));
            return Math.Max(S(14), (w - card) / 2);
        }
        static int ColWid(Control? owner) => Math.Min(CardW, ColW(owner) - S(28));
        static readonly int RowH = S(50);              // iOS single-line row
        static readonly int RowH2 = S(64);             // caption + detail line
        static readonly int CardRad = S(11);

        static readonly int IconX = S(15), IconW = S(29), TextX = IconX + IconW + S(12);
        static readonly int SwW = S(51), SwH = S(31);  // the pill
        static int Pad(int textH) => textH + S(26);          // top 10 / gap 3 / bottom 13

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);
        [DllImport("user32.dll")]
        static extern bool ShowScrollBar(IntPtr hWnd, int wBar, bool show);
        [DllImport("user32.dll")]
        static extern bool ReleaseCapture();
        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

        // The whole window is painted into one off-screen buffer before Windows
        // shows it (WS_EX_COMPOSITED) — same trick the old dialog used to make
        // wheel-scrolling a stack of child controls feel instant.
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x02000000;   // WS_EX_COMPOSITED
                return cp;
            }
        }

        public SettingsForm(AppSettings current, string notificationStatus, string spotifyStatus = "")
        {
            DoubleBuffered = true;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            // opens like any other app window: taskbar entry, Alt+Tab,
            // no always-on-top; Program.cs keeps exactly one of these alive
            ShowInTaskbar = true;
            TopMost = false;
            KeyPreview = true;
            BackColor = GlassBack;

            // opens near-full like a real app settings window; only drops to
            // the phone column when the desktop genuinely can't fit two panes
            var scr = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
            int wantW = Math.Min(S(1280), Math.Max(S(436), (int)(scr.Width * 0.84)));
            Wide = wantW >= S(700);
            int wantH = Wide ? (int)(scr.Height * 0.90) : S(944);
            wantW = Math.Min(wantW, scr.Width - S(12));
            wantH = Math.Max(S(540), Math.Min(wantH, scr.Height - S(12)));
            if (Wide && wantW < S(660)) Wide = false;         // two panes need room
            if (!Wide) { wantW = Math.Min(wantW, S(436)); wantH = Math.Min(wantH, S(944)); }
            ClientSize = new Size(wantW, wantH);
            ClientW = wantW;
            NavW = Wide ? Math.Min(S(252), wantW * 3 / 10) : 0;
            CardW = Wide ? Math.Max(S(300), Math.Min(S(600), wantW - NavW - S(17) * 4)) : S(436) - S(34);
            Font = new Font("Segoe UI", 9.5F);
            Text = "Dynamic Island Settings";   // taskbar / Alt+Tab label

            // Win11 can round a borderless window natively; the region clip
            // below is the Win10-safe fallback (and harmless on Win11).
            try { int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }
            Region = new Region(RoundedPath(new Rectangle(0, 0, ClientSize.Width, ClientSize.Height), S(18)));

            BuildHeader();
            BuildFooter();
            BuildPages(current, notificationStatus, spotifyStatus);

            // Esc: step back out of a page first, close only at the root —
            // Apple's on-screen chevron in key form.
            KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Escape)
                {
                    e.SuppressKeyPress = true;
                    if (pageStack.Count > 1) Pop();
                    else Close();
                }
            };
        }

        // ── header: fused mini-notch, then the centred title stack ──────
        void BuildHeader()
        {
            var head = new Panel { Bounds = new Rectangle(0, 0, ClientSize.Width, S(96)) };
            head.Paint += HeaderPaint;
            head.MouseDown += (_, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    ReleaseCapture();
                    _ = SendMessage(Handle, 0xA1 /*WM_NCLBUTTONDOWN*/, (IntPtr)2 /*HTCAPTION*/, IntPtr.Zero);
                }
            };
            var minB = new CaptionButton(false)
            { Bounds = new Rectangle(ClientSize.Width - S(92), 0, S(46), S(32)) };
            minB.Click += (_, _) => WindowState = FormWindowState.Minimized;
            head.Controls.Add(minB);
            var closeB = new CaptionButton(true)
            { Bounds = new Rectangle(ClientSize.Width - S(46), 0, S(46), S(32)) };
            closeB.Click += (_, _) => Close();
            head.Controls.Add(closeB);
            Controls.Add(head);
        }

        // Win11-style caption boxes for the borderless window — flat glass,
        // grey hover for minimise, the red hover everyone expects from ✕.
        sealed class CaptionButton : Control
        {
            readonly bool close;
            bool hov, down;
            public CaptionButton(bool close)
            {
                this.close = close;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.OptimizedDoubleBuffer, true);
                BackColor = GlassBack;
                Cursor = Cursors.Hand;
                TabStop = false;
            }
            protected override void OnMouseEnter(EventArgs e) { hov = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { hov = down = false; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
            protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.Clear(GlassBack);
                if (hov)
                    using (var hoverB = new SolidBrush(down
                               ? Color.FromArgb(close ? 150 : 26, close ? 27 : 220, close ? 22 : 240)
                               : (close ? Color.FromArgb(196, 43, 28) : Color.FromArgb(46, 46, 50))))
                        g.FillRectangle(hoverB, ClientRectangle);
                using var pen = new Pen(Color.FromArgb(220, 255, 255, 255), Math.Max(1f, (float)S(1)))
                { StartCap = LineCap.Round, EndCap = LineCap.Round };
                int cx = Width / 2, cy = Height / 2;
                if (close)
                {
                    int a = S(5);
                    g.DrawLine(pen, cx - a, cy - a, cx + a, cy + a);
                    g.DrawLine(pen, cx + a, cy - a, cx - a, cy + a);
                }
                else g.DrawLine(pen, cx - S(5), cy, cx + S(5), cy);
            }
        }

        void HeaderPaint(object? sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(GlassBack);

            int pw = S(132), px = (ClientSize.Width - pw) / 2;
            var pill = new Rectangle(px, 0, pw, S(36));
            using (var black = new SolidBrush(Color.FromArgb(3, 3, 4)))
            {
                // fused to the edge: the rounding is bottom-only, so a
                // squared strip closes the top corners of the path.
                using (var p = RoundedPath(new Rectangle(px, 0, pw, S(36)), S(12)))
                    g.FillPath(black, p);
                g.FillRectangle(black, px, 0, pw, S(14));
            }

            var art = new Rectangle(pill.X + S(12), S(8), S(16), S(16));
            using (var ab = new SolidBrush(Accent))
            using (var ap = RoundedPath(art, S(4))) g.FillPath(ab, ap);
            using (var ink = new SolidBrush(Color.FromArgb(215, 255, 255, 255)))
                g.FillRectangle(ink, art.Right + S(8), S(12), S(46), S(3));
            using (var dim = new SolidBrush(Color.FromArgb(110, 255, 255, 255)))
                g.FillRectangle(dim, art.Right + S(8), S(17), S(26), S(3));
            int bx = pill.Right - S(24);
            int[] hh = { 6, 12, 4, 9 };
            for (int i = 0; i < hh.Length; i++)
            {
                using var bar = new SolidBrush(Color.FromArgb(150, 255, 255, 255));
                g.FillRectangle(bar, bx + i * S(4), S(19) - S(hh[i]), S(2), S(hh[i]));
            }

            var t = CachedFont("Segoe UI", 15F, FontStyle.Bold);
            TextRenderer.DrawText(g, "Settings", t,
                new Rectangle(0, S(40), ClientSize.Width, S(30)), InkWhite,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            var sub = CachedFont("Segoe UI", 9F, FontStyle.Regular);
            TextRenderer.DrawText(g, "everything applies the moment you save", sub,
                new Rectangle(0, S(70), ClientSize.Width, S(20)), InkGray,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        // ── page system: the iOS push / pop ─────────────────────────────
        Panel host = null!;
        readonly List<IosPage> pageStack = new();
        System.Windows.Forms.Timer? navTimer;

        void BuildPages(AppSettings c, string notifStatus, string spotifyStatus)
        {
            host = new Panel { Bounds = new Rectangle(0, S(96), ClientSize.Width, ClientSize.Height - S(96) - S(64)) };
            Controls.Add(host);

            var root = BuildRootPage(c, notifStatus, spotifyStatus);
            root.Bounds = host.ClientRectangle;
            pageStack.Add(root);
            host.Controls.Add(root);
        }

        void Push(IosPage page)
        {
            var from = pageStack[^1];
            page.Bounds = new Rectangle(host.Width, 0, host.Width, host.Height);
            host.Controls.Add(page);
            host.Controls.SetChildIndex(page, 0);   // index 0 = front in WinForms
            pageStack.Add(page);
            Animate(from, page, push: true);
        }

        void Pop()
        {
            if (pageStack.Count < 2) return;
            var page = pageStack[^1];
            var back = pageStack[^2];
            pageStack.RemoveAt(pageStack.Count - 1);
            Animate(back, page, push: false);
        }

        // 240 ms cubic slide: the incoming page arrives from the right while
        // its parent retreats a quarter-width and dims its header — exactly
        // the navigation transition the mockup had, drawn by hand.
        void Animate(IosPage parent, IosPage child, bool push)
        {
            navTimer?.Dispose();
            navTimer = new System.Windows.Forms.Timer { Interval = 16 };
            var sw = new System.Diagnostics.Stopwatch();
            sw.Start();
            const int dur = 240;
            int w = host.Width;
            navTimer.Tick += (_, _) =>
            {
                float k = Math.Min(1f, (float)sw.ElapsedMilliseconds / dur);
                float e = push ? 1 - (float)Math.Pow(1 - k, 3) : (float)Math.Pow(k, 3);
                child.Left = push ? (int)Math.Round(w * (1 - e)) : (int)Math.Round(w * e);
                parent.Left = push ? (int)Math.Round(-w * 0.25f * e) : (int)Math.Round(-w * 0.25f * (1 - e));
                if (k >= 1f)
                {
                    navTimer!.Stop();
                    navTimer.Dispose();
                    navTimer = null;
                    if (!push) host.Controls.Remove(child);
                }
            };
            navTimer.Start();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) navTimer?.Dispose();
            base.Dispose(disposing);
        }

        // A page: a title strip that only paints from the second page down
        // (the root carries its own big "Settings" heading), and a scrolling
        // body that shows no chrome — the wheel anywhere inside belongs to it.
        sealed class IosPage : Panel
        {
            public readonly PagePanel Body;
            readonly string title;
            readonly Action? onBack;

            public IosPage(string title, Action? back)
            {
                this.title = title; this.onBack = back;
                DoubleBuffered = true;
                BackColor = GlassBack;
                var strip = new Panel { Dock = DockStyle.Top, Height = S(42), BackColor = GlassBack };
                strip.Paint += (_, e) =>
                {
                    if (title.Length == 0) return;
                    var g = e.Graphics;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    // back chevron, iOS blue — this is the hit-target too
                    using (var pen = new Pen(Accent, 2.1f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        g.DrawLines(pen, new[] { new PointF(S(20), S(14)), new PointF(S(13), S(21)), new PointF(S(20), S(28)) });
                    }
                    TextRenderer.DrawText(g, "Settings", CachedFont("Segoe UI", 10F, FontStyle.Regular),
                        new Rectangle(S(24), 0, S(120), strip.Height), Accent,
                        TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
                    TextRenderer.DrawText(g, title, CachedFont("Segoe UI", 11.5F, FontStyle.Bold),
                        new Rectangle(0, 0, strip.Width, strip.Height), InkWhite,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                };
                strip.MouseDown += (_, ev) =>
                {
                    if (ev.Button == MouseButtons.Left && ev.X < S(96) && title.Length > 0) onBack?.Invoke();
                };
                strip.MouseMove += (_, ev) =>
                    strip.Cursor = (ev.X < S(96) && title.Length > 0) ? Cursors.Hand : Cursors.Default;
                Body = new PagePanel { Dock = DockStyle.Fill };
                Controls.Add(Body);
                Controls.Add(strip);
            }
        }

        // ── the pages: root + five drill-downs — Apple's grammar, your ──
        //    exact option set. Anything that needs more than a flip gets
        //    its own pushed page; a setting that is a flip stays a switch.
        IosPage BuildRootPage(AppSettings c, string notifStatus, string spotifyStatus)
        {
            InitShared(c, notifStatus, spotifyStatus);
            var page = new IosPage("", null);
            var b = page.Body;

            if (!Wide)
            {
                int y = S(10);
                b.AddContent(new Label
                {
                    Text = "Dynamic Island", AutoSize = false, BackColor = GlassBack, ForeColor = InkWhite,
                    Font = CachedFont("Segoe UI", 20F, FontStyle.Bold),
                    Bounds = new Rectangle(ColX(b), y, ColWid(b), S(36)),
                });
                y += S(46);
                var promo = new Card(b, y);
                promo.AddInfo("island", TileIndigo, "Make the notch yours",
                    "Every switch below applies the moment you save.");
                y = promo.Bottom + S(22);
                AddIslandSection(b, ref y);
                AddShapeSection(b, ref y);
            AddMotionSection(b, ref y);
                AddEventsSection(b, ref y);
                AddIntelligenceSection(b, ref y);
                AddSpotifySection(b, ref y);
                b.ContentHeight = y + S(10);
                return page;
            }

            // ── wide: iPad-Settings kind of window: a nav column and the
            //    selected group's cards, each its own scroll canvas ──────────
            int y0 = S(12);
            var navc = new Card(b, y0) { Width = NavW };
            navc.Left = S(17);
            void Nav(string key, string g, Color t, string label)
            {
                var r = navc.AddNav(g, t, label, () => NavVal(key), () => NavCol(key), () => ShowSection(key));
                r.CompactValue = true;
                navRows.Add(r);
            }
            Nav("island", "music", TileTeal, "Island");
            Nav("shape", "island", TileSlate, "Shape");
            Nav("motion", "sparkle", TilePurple, "Motion");
            Nav("events", "bell", TileBlue, "System events");
            Nav("clever", "lens", TileViolet, "Intelligence");
            Nav("spotify", "key", TileGreen, "Spotify");

            int hostX = S(17) + NavW + S(14);
            secHost = new Panel { Bounds = new Rectangle(hostX, y0, ClientW - hostX - S(20), ClientSize.Height - S(160) - y0 - S(16)), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Bottom | AnchorStyles.Right };
            b.AddContent(secHost);
            AddView("island", v => { int y = S(8); AddIslandSection(v, ref y); v.ContentHeight = y + S(10); });
            AddView("shape", v => { int y = S(8); AddShapeSection(v, ref y); v.ContentHeight = y + S(10); });
            AddView("motion", v => { int y = S(8); AddMotionSection(v, ref y); v.ContentHeight = y + S(10); });
            AddView("events", v => { int y = S(8); AddEventsSection(v, ref y); v.ContentHeight = y + S(10); });
            AddView("clever", v => { int y = S(8); AddIntelligenceSection(v, ref y); v.ContentHeight = y + S(10); });
            AddView("spotify", v => { int y = S(8); AddSpotifySection(v, ref y); v.ContentHeight = y + S(10); });

            ShowSection("island");
            b.ContentHeight = Math.Max(navc.Bottom + S(20), secHost.Bottom + S(6)) + S(10);
            return page;
        }

        void AddView(string key, Action<PagePanel> build)
        {
            var v = new PagePanel { Dock = DockStyle.Fill, Visible = false };
            v.ColW2 = secHost.Width;
            secHost.Controls.Add(v);
            build(v);
            views[key] = v;
        }

        string activeSection = "island";
        Panel secHost = null!;
        readonly Dictionary<string, PagePanel> views = new();
        readonly List<RowView> navRows = new();
        string spotifyStatusInit = "";

        void ShowSection(string key)
        {
            activeSection = key;
            foreach (var kv in views)
            {
                kv.Value.Visible = kv.Key == key;
                if (kv.Key == key) kv.Value.BringToFront();
            }
            foreach (var r in navRows) r.InvalidateValue();
        }

        string NavVal(string k) => k switch
        {
            "island" => OnCount() + " on",
            // the root row must show the size the island ACTUALLY wears —
            // floating reports its own pair, welded the classic one.
            "shape" => (styleApp == "floating" ? $"{fpW}×{fpH} · floating"
                        : $"{icW}×{icH} · r{icR}" + (isS > 0 ? $" · flare {isS}/{isM}%/{isC}%" : "")),
            "events" => notifPageBad ? "check" : "ready",
            "clever" => AskEngineLabel(),
            "spotify" => ConnShort(),
            _ => "",
        };
        Color NavCol(string k) =>
            (k == "events" && notifPageBad) || (k == "spotify" && ConnColor() == BadRed) ? WarnAmber :
            k == "spotify" && ConnColor() == GoodGreen ? GoodGreen : InkGray;
        int OnCount()
        {
            int n = 0;
            if (mediaSw.Value) n++; if (batterySw.Value) n++; if (lowBatSw.Value) n++;
            if (welcomeSw.Value) n++; if (autoHideSw.Value) n++;
            return n;
        }

        // values every section reads, primed once per window build
        void InitShared(AppSettings c, string notifStatus, string spotifyStatus)
        {
            autoHideVal = Math.Clamp(c.AutoHideSeconds, 1, 600);
            icW = AppSettings.ClampWidthCollapsed(c.IslandWidthCollapsed);
            icH = AppSettings.ClampHeightCollapsed(c.IslandHeightCollapsed);
            fpW = AppSettings.ClampWidthCollapsed(c.FloatPillW);
            fpH = AppSettings.ClampHeightCollapsed(c.FloatPillH);
            icR = AppSettings.ClampCornerCollapsed(c.IslandCornerCollapsed);
            isS = AppSettings.ClampShoulder(c.IslandShoulderPx);
            isD = AppSettings.ClampShoulderDepth(c.IslandShoulderDepthPx);
            ieS = AppSettings.ClampShoulder(c.IslandShoulderExpandedPx);
            glassApp = AppSettings.ClampGlassStop(c.GlassTint);
            washApp = AppSettings.ClampWashPct(c.WashStrength);
            thickApp = AppSettings.ClampWashPct(c.WashThick);
            hairApp = AppSettings.ClampWashPct(c.HairlinePct);
            flopApp = AppSettings.ClampFloatOffset(c.FloatOffsetPx);
            fcrApp = AppSettings.ClampFloatCorner(c.FloatCornerPct);
            isM = AppSettings.ClampShoulderSlim(c.IslandShoulderSlimPct);
            isC = AppSettings.ClampShoulderCurve(c.IslandShoulderCurvePct);
            ieW = AppSettings.ClampWidthExpanded(c.IslandWidthExpanded);
            ieH = AppSettings.ClampHeightExpanded(c.IslandHeightExpanded);
            ieR = AppSettings.ClampCornerExpanded(c.IslandCornerExpanded);
            lHeader = AppSettings.ClampLyricHeader(c.LyricHeaderPx);
            lBand = AppSettings.ClampLyricRow(c.LyricRowPx);
            lGap = AppSettings.ClampLyricGap(c.LyricGapPx);
            lBig = AppSettings.ClampLyricBigPt(c.LyricBigPtF);
            lSide = AppSettings.ClampLyricSidePt(c.LyricSidePtF);
            lHandoff = AppSettings.ClampLyricHandoff(c.LyricHandoffMsV);
            lRise = AppSettings.ClampLyricRise(c.LyricRisePxV);
            lMotion = AppSettings.ClampLyricMotion(c.LyricMotionV);
            mOn = c.AnimationsEnabled;
            themeApp = AppSettings.ClampTheme(c.IslandTheme);
            styleApp = AppSettings.ClampStyle(c.IslandStyle);
            mSpeed = AppSettings.ClampMotionSpeedPct(c.AnimationSpeedPct);
            askUrlBox.Text = string.IsNullOrWhiteSpace(c.AiAskUrl) ? new AppSettings().AiAskUrl : c.AiAskUrl.Trim();
            aiLive.Clear();
            foreach (var p in c.AiPresetsOrDefault())
                aiLive.Add(new AppSettings.AiPreset { Name = p.Name, Url = p.Url });
            callLive.Clear();
            foreach (var r0 in c.CallRules)
                if (!string.IsNullOrWhiteSpace(r0)) callLive.Add(r0.Trim());
            weatherCityBox.Text = c.WeatherCity ?? "";
            assistantApp = c.AssistantEnabled;
            geminiModelBox.Text = string.IsNullOrWhiteSpace(c.GeminiModel)
                ? "gemini-3.8-flash" : c.GeminiModel;
            geminiKeyBox.Text = "";       // never echo a stored key back out
            gtrustBox.Text = c.TrustedApps ?? "";
            spotifyIdBox.Text = string.IsNullOrWhiteSpace(c.SpotifyClientId) ? AppSettings.EmbeddedSpotifyClientId : c.SpotifyClientId.Trim();
            spotifyRedirectBox.Text = string.IsNullOrWhiteSpace(c.SpotifyRedirectUri) ? AppSettings.DefaultSpotifyRedirect : c.SpotifyRedirectUri.Trim();
            notifPageStatus = notifStatus;
            notifPageBad = notifStatus.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
                           notifStatus.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                           notifStatus.Contains("unavailable", StringComparison.OrdinalIgnoreCase);
            spotifyStatusInit = string.IsNullOrWhiteSpace(spotifyStatus)
                ? Collect().SpotifyCredentialProblem() : spotifyStatus;
            c0 = c;
        }

        void AddIslandSection(PagePanel b, ref int y)
        {
            y = Head(b, "Island — what the notch itself does", y);
            var island = new Card(b, y);
            island.AddToggle("music", TileTeal, "Media — now playing, controls, queue",
                "GMTC sessions, album art, the draggable timeline.", c0.MediaActivity, out mediaSw);
            island.AddToggle("battery", TileGreen, "Battery charge on the Today pill",
                "Percentage + capsule collapsed, power popups on plug changes.", c0.BatteryActivity, out batterySw);
            island.AddToggle("alert", TileRed, "Low-battery alerts", "", c0.LowBatteryAlerts, out lowBatSw);
            island.AddToggle("sparkle", TilePurple, "Say hello when the island starts",
                "The iPhone-boot greeting at launch.", c0.WelcomeGreeting, out welcomeSw);
themeRow = island.AddNav("sparkle", TileIndigo, "Island look (theme)",
                () => ThemeWord(themeApp), () => InkGray, () => GoTo("theme"));
            styleRow = island.AddNav("island", TileViolet, "Island style — how it sits on the screen",
                () => StyleWord(styleApp), () => InkGray, () => GoTo("style"));
            glassRow = island.AddNav("layers", TileTeal, "Liquid glass & top light",
                () => GlassWord(glassApp) + " · " + washApp + "/" + thickApp + "/" + hairApp + "%",
                () => InkGray, () => GoTo("glass"));
            island.AddToggle("eyewash", TileSlate, "Auto-hide when idle",
                "Glides up to the screen edge; wake it with the top edge or any popup.", c0.AutoHide, out autoHideSw);
            secsRow = island.AddNav("clock", TileSlate, "Hide after",
                () => SecsText(), () => InkGray, () => GoTo("hide"));
            y = island.Bottom + S(4);
            y = Foot(b, "The island tucks into the screen edge after that much quiet — the seconds decide how patient it is.", y);
        }

        void AddShapeSection(PagePanel b, ref int y)
        {
            y = Head(b, "Island shape — make the notch fit your screen", y);
            var shape = new Card(b, y);
            shapeColRow = shape.AddNav("island", TileSlate, "Collapsed pill — size & corner",
                // floating shows (and edits) its OWN pill size — same dials,
                // separate values, welded untouched.
                () => styleApp == "floating"
                        ? $"{fpW} × {fpH} px · floating's own size"
                        : $"{icW} × {icH} px · corner {icR} · flare {isS} px · {isM}% slim · {isC}% curve",
                () => InkGray, () => GoTo("shapecol"));
            shapeExpRow = shape.AddNav("island", TileIndigo, "Expanded cards — scale & corner",
                () => $"{ieW}% × {ieH}% · corner {ieR}", () => InkGray, () => GoTo("shapeexp"));
            lyricRow = shape.AddNav("music", TileSky, "Lyrics panel — sizes & motion",
                () => $"{lBig:0.#}/{lSide:0.#} pt · {MotionWord(lMotion)}", () => InkGray, () => GoTo("lyrics"));
            y = shape.Bottom + S(22);
        }

        void AddMotionSection(PagePanel b, ref int y)
        {
            y = Head(b, "Motion — animations speed & feel", y);
            var motion = new Card(b, y);
            motion.AddToggle("sparkle", TilePurple, "Island animations",
                "Morph bounces, page slides, panel cascades, paused-art dim. Off snaps everything instantly.",
                mOn, out motionSw);
            motion.AddStepper("Animation speed", 50, 200, 10, "%",
                () => mSpeed, v => mSpeed = v, () => { });
            motion.AddToggle("music", TileTeal, "Sound on key moments",
                "A tiny two-tone when a download lands or a call card rings. Never on taps.",
                c0.SoundCues, out soundSw);
            y = motion.Bottom + S(4);
            y = Foot(b, "100% is the shipped feel — lower floats more, higher snaps quicker. Applies the moment you save.", y);
        }

        void AddEventsSection(PagePanel b, ref int y)
        {
            y = Head(b, "System events — popups that borrow the notch", y);
            var events = new Card(b, y);
            events.AddToggle("bell", TileBlue, "Windows notifications → island", "", c0.WindowsNotifications, out notifSw);
            events.AddNav("lens", TileBlue, "Access + privacy tester",
                () => notifPageBad ? Trunc(notifPageStatus, 22) : "Allowed",
                () => notifPageBad ? WarnAmber : GoodGreen, () => GoTo("notif"));
            events.AddToggle("wifi", TileSky, "Network connect / disconnect", "", c0.NetworkChanges, out networkSw);
            events.AddToggle("device", TileIndigo, "Device connect popups",
                "Buds, pads, displays — whatever plug event.", c0.DeviceChanges, out deviceSw);
            events.AddToggle("sun", TileAmber, "Brightness change popups", "", c0.BrightnessChanges, out brightnessSw);
            callsRow = events.AddNav("alert", TileRed, "Calls & live transcript",
                () => callLive.Count == 0 ? "standard list" : $"{callLive.Count} watched",
                () => callsSw.Value ? GoodGreen : InkGray,
                () => GoTo("calls"));
            y = events.Bottom + S(22);
        }

        void AddIntelligenceSection(PagePanel b, ref int y)
        {
            y = Head(b, "Intelligence — the search page’s two wires", y);
            var clever = new Card(b, y);
            askRow = clever.AddNav("lens", TileViolet, "Assistant — Ask Gemini",
                () => AskEngineLabel(), () => InkGray, () => GoTo("ask"));
            clever.AddToggle("pin", TileSlate, "Automatic location for weather",
                "Windows location first, then an HTTPS IP check. Off: only the typed city is ever used — and nothing automatic is stored.",
                c0.AllowAutoLocation, out allowLocSw);
            cityRow = clever.AddNav("cloud", TileSky, "Typed city always wins",
                () => string.IsNullOrWhiteSpace(weatherCityBox.Text) ? "Automatic" : Trunc(weatherCityBox.Text, 20),
                () => string.IsNullOrWhiteSpace(weatherCityBox.Text) ? InkGray : InkWhite,
                () => GoTo("city"));
            askUrlBox.TextChanged += (_, _) => askRow.InvalidateValue();
            weatherCityBox.TextChanged += (_, _) => cityRow.InvalidateValue();
            y = clever.Bottom + S(22);
        }

        void AddSpotifySection(PagePanel b, ref int y)
        {
            y = Head(b, "Spotify — Playing Next", y);
            var spotify = new Card(b, y);
            connRow = spotify.AddNav("key", TileGreen, "Connection",
                () => ConnShort(), () => ConnColor(), () => GoTo("spotify"));
            y = spotify.Bottom + S(4);
            y = Foot(b, "Up-next is Premium-gated by Spotify. The fields stay the escape hatch for anyone who registers their own app.", y);
        }

        static readonly AppSettings cDefault = new();
        AppSettings c0 = new();
        readonly Dictionary<string, IosPage> pages = new();
        IosPage BuildPage(string key) => key switch
        {
            "hide" => PageHide(),
            "lyrics" => PageLyrics(),
            "shapecol" => PageShapeCol(),
            "shapeexp" => PageShapeExp(),
            "ask" => PageAsk(),
            "city" => PageCity(),
            "notif" => PageNotif(),
            "spotify" => PageSpotify(),
            "calls" => PageCalls(),
            "theme" => PageTheme(),
            "style" => PageStyle(),
            "glass" => PageGlass(),
            _ => throw new InvalidOperationException(key),
        };
        void GoTo(string key)
        {
            if (!pages.TryGetValue(key, out var p) || p.IsDisposed)
            {
                p = BuildPage(key);
                pages[key] = p;
            }
            else if (pageStack.Contains(p))
            {
                // already on the stack — unwind back to it, never double-push
                while (pageStack.Count > 1 && !ReferenceEquals(pageStack[^1], p))
                {
                    host.Controls.Remove(pageStack[^1]);
                    pageStack.RemoveAt(pageStack.Count - 1);
                }
                if (ReferenceEquals(pageStack[^1], p)) return;
            }
            Push(p);
        }

        IosPage PageShapeCol()
        {
            var page = new IosPage("Collapsed pill", Pop);
            var b = page.Body;
            int y = S(12);

            // In floating the pill carries its OWN size: the preview shows
            // (and the Width/Height dials drive) fpW/fpH, since a detached
            // capsule is framed by nothing and dials differently from the
            // welded shape. One float-only rebuild at page entry — and the
            // style can only change by leaving and re-entering this page,
            // so the capture is always fresh. Flare/corner rows keep the
            // welded values (a capsule ignores both by design).
            bool isF = styleApp == "floating";

            var prev = new ShapePreview(() => isF ? (fpW, fpH, icR) : (icW, icH, icR),
                () => isF ? $"floating capsule {fpW} × {fpH} px — its own size"
                          : isS > 0 ? $"{icW} px · flare {isS}×{isD} → body {icW - 2 * isS} px"
                              : $"{icW} × {icH} px",
                pill: true, shoulder: () => isF ? 0 : isS, shoulderY: () => isD, slim: () => isM, curve: () => isC)
            { Bounds = new Rectangle(0, y, b.ColW2, S(120)) };
            b.AddContent(prev);
            y += S(130);

            var card = new Card(b, y);
            var srW = card.AddStepper(isF ? "Width — floating pill" : "Width", 190, 460, 5, "px",
                () => isF ? fpW : icW, v => { if (isF) fpW = v; else icW = v; },
                () => { prev.Invalidate(); shapeColRow.InvalidateValue(); });
            var srH = card.AddStepper(isF ? "Height — floating pill" : "Height", 30, 70, 1, "px",
                () => isF ? fpH : icH, v => { if (isF) fpH = v; else icH = v; },
                () => { prev.Invalidate(); shapeColRow.InvalidateValue(); });
            var srR = card.AddStepper("Bottom corner", 0, 30, 1, "px", () => icR, v => icR = v,
                () => { prev.Invalidate(); shapeColRow.InvalidateValue(); });
            // The flare lives here because this page already has the live
            // silhouette you are shaping: 0 px is the old straight-sided box.
            var srS = card.AddStepper("Top flare — shoulders", 0, 60, 1, "px", () => isS, v => isS = v,
                () => { prev.Invalidate(); shapeColRow.InvalidateValue(); });
            // Depth is vertical: on the pill it can run to (height − corner − 3),
            // i.e. ~36 px at 46 px tall, and on a card to 40 % of that card.
            // 0 = a wing that only kisses the corner; big = a long taper.
            var srD = card.AddStepper("Top flare — depth", 0, 40, 1, "px", () => isD, v => isD = v,
                () => { prev.Invalidate(); shapeColRow.InvalidateValue(); });
            var srE = card.AddStepper("Top flare — open cards", 0, 60, 1, "px", () => ieS, v => ieS = v,
                () => { prev.Invalidate(); shapeColRow.InvalidateValue(); });
            // Wing THICKNESS only: 0 % is a bold shoulder (bulk still beside the
            // body at half depth), 100 % is slim (body pulled in almost at the
            // edge). Width and depth above are untouched, so the flare never
            // changes size while you tune how heavy it looks.
            var srM = card.AddStepper("Top flare — slimness", 0, 100, 5, "%", () => isM, v => isM = v,
                () => { prev.Invalidate(); shapeColRow.InvalidateValue(); });
            // INWARD CURVATURE: 0 % hugs the body almost at the screen edge
            // (short, shallow wing); 100 % keeps flowing near the edge and
            // sweeps in late (deep cup). Same wing size either way.
            var srC = card.AddStepper("Top flare — inward curve", 0, 100, 5, "%", () => isC, v => isC = v,
                () => { prev.Invalidate(); shapeColRow.InvalidateValue(); });
            y = card.Bottom + S(4);
            y = Foot(b, "Exact screen pixels for the resting pill — watch the preview above bend as you step. The top edge stays welded to the screen; the corner rounds the bottom.", y);

            var acts = new Card(b, y);
            acts.AddAction(isF ? "Reset the floating pill to 283 × 46"
                              : "Reset to 283 × 46 · corner 7 · flare 16/18", () =>
            {
                // The capsule reset only touches the floating pair; the
                // welded reset stays exactly the factory ritual.
                if (isF) { fpW = 283; fpH = 46; }
                else { icW = 283; icH = 46; icR = 7; isS = 16; isD = 18; ieS = 0; isM = 50; isC = 47; }
                prev.Invalidate(); shapeColRow.InvalidateValue();
                srW.Invalidate(); srH.Invalidate(); srR.Invalidate();
                srS.Invalidate(); srD.Invalidate(); srE.Invalidate(); srM.Invalidate(); srC.Invalidate();
            });
            y = acts.Bottom + S(22);
            b.ContentHeight = y + S(10);
            return page;
        }

        IosPage PageShapeExp()
        {
            var page = new IosPage("Expanded cards", Pop);
            var b = page.Body;
            int y = S(12);

            var prev = new ShapePreview(() => (478 * ieW / 100, 172 * ieH / 100, ieR),
                () => $"100% card → {478 * ieW / 100} × {172 * ieH / 100} px", pill: false,
                baseW: 478, baseH: 172)
            { Bounds = new Rectangle(0, y, b.ColW2, S(172)) };
            b.AddContent(prev);
            y += S(182);

            var card = new Card(b, y);
            var srW = card.AddStepper("Width scale", 80, 160, 5, "%", () => ieW, v => ieW = v,
                () => { prev.Invalidate(); shapeExpRow.InvalidateValue(); });
            var srH = card.AddStepper("Height scale", 70, 180, 5, "%", () => ieH, v => ieH = v,
                () => { prev.Invalidate(); shapeExpRow.InvalidateValue(); });
            var srR = card.AddStepper("Bottom corner", 2, 60, 2, "px", () => ieR, v => ieR = v,
                () => { prev.Invalidate(); shapeExpRow.InvalidateValue(); });
            y = card.Bottom + S(4);
            y = Foot(b, "The cards each arrive at their own designed size (media 478×172, Today 460×190, calls, replies, toasts…); these percentages scale every one of them together, so no card\'s internal layout breaks. The corner is the bottom radius all of them share.", y);

            var acts = new Card(b, y);
            acts.AddAction("Reset to 100% × 100% · corner 20", () =>
            {
                ieW = 100; ieH = 100; ieR = 20;
                prev.Invalidate(); shapeExpRow.InvalidateValue();
                srW.Invalidate(); srH.Invalidate(); srR.Invalidate();
            });
            y = acts.Bottom + S(22);
            b.ContentHeight = y + S(10);
            return page;
        }

        IosPage PageHide()
        {
            var page = new IosPage("Hide after", Pop);
            var b = page.Body;

            ChipButton[] chips =
            {
                new() { Text = "5 s", Tag = 5 }, new() { Text = "10 s", Tag = 10 },
                new() { Text = "20 s", Tag = 20 }, new() { Text = "30 s", Tag = 30 },
                new() { Text = "1 min", Tag = 60 }, new() { Text = "2 min", Tag = 120 },
                new() { Text = "5 min", Tag = 300 }, new() { Text = "10 min", Tag = 600 },
            };
            foreach (var chip in chips)
            {
                chip.AutoWidth();
                chip.On = (int)chip.Tag! == autoHideVal;
            }
            var dial = new DialPanel { Size = new Size(S(200), S(200)) };
            foreach (var chip in chips)
            {
                var captured = chip;
                captured.Click += (_, _) => dial.Value = (int)captured.Tag!;
            }
            dial.ValueChanged += v =>
            {
                autoHideVal = v;
                secsRow.InvalidateValue();
                foreach (var chip in chips) chip.On = (int)chip.Tag! == v;
            };
            b.AddContent(dial);

            var stepper = new ChipButton[]
            {
                new() { Text = "−", Width = S(44) }, new() { Text = "−10", Width = S(52) },
                new() { Text = "+10", Width = S(52) }, new() { Text = "+", Width = S(44) },
            };
            stepper[0].Click += (_, _) => dial.Nudge(-1);
            stepper[1].Click += (_, _) => dial.Nudge(-10);
            stepper[2].Click += (_, _) => dial.Nudge(10);
            stepper[3].Click += (_, _) => dial.Nudge(1);
            foreach (var sb in stepper) b.AddContent(sb);

            // one place function, run now and again whenever the column changes
            void Place()
            {
                int W = b.Width > 0 ? b.Width : b.ColW2;
                int y = S(14);
                dial.Location = new Point((W - dial.Width) / 2, y);
                y = dial.Bottom + S(6);
                int total = 0; foreach (var sb in stepper) total += sb.Width + S(8);
                total -= S(8);
                int sx = (W - total) / 2;
                foreach (var sb in stepper) { sb.Location = new Point(sx, y); sx += sb.Width + S(8); }
                y += stepper[0].Height + S(14);
                int cyy = y, i0 = 0, avail = W - S(34);
                while (i0 < chips.Length)
                {
                    int probe = 0, n = i0;
                    while (n < chips.Length)
                    {
                        int add = chips[n].Width + (n > i0 ? S(8) : 0);
                        if (probe + add > avail) break;
                        probe += add; n++;
                    }
                    int cx = (W - probe) / 2;              // centre each run
                    for (int k = i0; k < n; k++)
                    {
                        chips[k].Location = new Point(cx, cyy);
                        cx += chips[k].Width + S(8);
                    }
                    cyy += S(38);
                    i0 = n > i0 ? n : i0 + 1;
                }
                placeFoot(cyy + S(4));
            }
            void placeFoot(int fromY)
            {
                int yy = fromY;
                yy = Foot(b, "Between 1 and 600 seconds. The wake zone never moves: brush the top edge, or let any popup drag the island back down.", yy);
                b.ContentHeight = yy + S(10);
            }
            b.Realign = Place;
            dial.Value = autoHideVal;
            Place();
            return page;
        }

        static readonly (string Key, string Name, string Desc)[] Motions =
        {
            ("rise", "Rise", "Lines push up into place as they gain their voice — the classic panel motion."),
            ("drift", "Drift", "The same journey, farther and softer: 2.6× the distance, starting nearly invisible."),
            ("fade", "Fade", "Pure crossfade with no travel — the calmest option, reads well for Arabic."),
            ("slide", "Slide", "The pair glides in from the side; RTL lines come from the left, LTR from the right."),
            ("instant", "Instant", "No motion at all — the line simply switches. Handoff length is ignored."),
        };
        static string MotionWord(string k) => Array.Find(Motions, mo => mo.Key == k).Name ?? "Rise";

        IosPage PageLyrics()
        {
            var page = new IosPage("Lyrics panel", Pop);
            var b = page.Body;
            int y = S(12);

            var sizeCard = new Card(b, y);
            sizeCard.AddStepper("Header strip", 20, 70, 1, "px", () => lHeader, v => lHeader = v, () => lyricRow.InvalidateValue());
            sizeCard.AddStepper("Row band (per line)", 30, 90, 2, "px", () => lBand, v => lBand = v, () => lyricRow.InvalidateValue());
            sizeCard.AddStepper("Gap between lines", 0, 30, 1, "px", () => lGap, v => lGap = v, () => lyricRow.InvalidateValue());
            sizeCard.AddStepper("Current line size", 12, 60, 1, "pt", () => (int)Math.Round(lBig * 2), v => lBig = v / 2F,
                () => lyricRow.InvalidateValue(), v => (v / 2F).ToString("0.#") + " pt");
            sizeCard.AddStepper("Prev / next size", 12, 32, 1, "pt", () => (int)Math.Round(lSide * 2), v => lSide = v / 2F,
                () => lyricRow.InvalidateValue(), v => (v / 2F).ToString("0.#") + " pt");
            y = sizeCard.Bottom + S(4);
            y = Foot(b, "Text sizes step in half-points — the exact numbers that used to hide in Form1.cs, now editable without a rebuild. Save applies instantly.", y);

            y = Head(b, "Line motion", y);
            var motionCard = new Card(b, y);
            var desc = new Label
            {
                AutoSize = false, BackColor = GlassBack, ForeColor = InkGray,
                Font = CachedFont("Segoe UI", 8.5F, FontStyle.Regular),
                Bounds = new Rectangle(ColX(b) + S(6), y + motionCard.Height + S(6), ColWid(b) - S(12), S(30)),
            };
            b.AddContent(desc);
            var radios = new List<RowView>();
            foreach (var (mk, mname, mdesc) in Motions)
            {
                string captured = mk;
                var r = motionCard.AddNav("sparkle", TileSlate, mname,
                    () => lMotion == captured ? "✓" : "",
                    () => lMotion == captured ? GoodGreen : InkGray,
                    () =>
                    {
                        lMotion = captured;
                        lyricRow.InvalidateValue();
                        foreach (var rr in radios) rr.InvalidateValue();
                        desc.Text = Array.Find(Motions, mo => mo.Key == lMotion).Desc;
                    });
                r.CompactValue = true;
                radios.Add(r);
            }
            desc.Text = Array.Find(Motions, mo => mo.Key == lMotion).Desc;
            y = motionCard.Bottom + S(40);   // desc sits right under the card, counted in the gap

            var feelCard = new Card(b, y);
            feelCard.AddStepper("Handoff length", 60, 2000, 60, "ms", () => lHandoff, v => lHandoff = v, () => { });
            feelCard.AddStepper("Rise / travel", 0, 30, 1, "px", () => lRise, v => lRise = v, () => { });
            y = feelCard.Bottom + S(22);
            b.ContentHeight = y + S(10);
            return page;
        }

        IosPage PageAsk()
        {
            var page = new IosPage("Ask engine", Pop);
            var b = page.Body;
            int y = S(12);

            // (the browser-engine / agent-picker system is RETIRED — Gemini
            // answers inside the island now, so the Ask page IS the Gemini card)

            // ── GEMINI BRAIN (phase 1) ── key (masked, DPAPI on Save, never
            // in the json), model id, the in-island switch, a live connection
            // probe and a wipe. The Ask page already owns "which brain
            // answers?" — this is that answer, now inside the island.
            y = Head(b, "Gemini — the mind inside the island", y);
            var gc = new Card(b, y);
            gc.AddField("API key (paste — stored encrypted, never in the file)",
                geminiKeyBox, 8.5F);
            gc.AddField("Model id", geminiModelBox, 10F);
            gc.AddField("Apps allowed without asking (comma list)", gtrustBox, 8.5F);
            gc.AddToggle("lens", TileViolet, "Answer inside the island",
                "ON: asks open as an answer card here. OFF (or no key): the browser flow.",
                assistantApp, out var gsw);
            assistantSw = gsw;
            var gnote = gc.AddInfo("alert", TileSlate, "Connection",
                "Check before saving — nothing leaves this PC except to Google.");
            gc.AddAction("Check key + model", () =>
            {
                string k = (geminiKeyBox.Text ?? "").Trim();
                string m = (geminiModelBox.Text ?? "").Trim();
                if (k.Length == 0) { gnote.SetDetail("Paste the key into the box first.", WarnAmber); return; }
                var probe = GeminiProbe;
                if (probe == null) { gnote.SetDetail("Island not reachable — restart it.", WarnAmber); return; }
                gnote.SetDetail("Checking…", InkGray);
                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    string res;
                    try { res = await probe(k, m); }
                    catch (System.Exception ex) { res = "FAILED: " + ex.Message; }
                    try { BeginInvoke(new System.Action(() =>
                        {
                            bool bad = res.StartsWith("FAILED");
                            if (!bad)
                            {
                                try { GeminiAdopted?.Invoke(k, m); } catch { }
                                gnote.SetDetail(res + " — adopted by the island ✓", GoodGreen);
                            }
                            else gnote.SetDetail(res, WarnAmber);
                        })); }
                    catch { }
                });
            });
            gc.AddAction("Forget the stored key", () =>
            {
                geminiKeyBox.Text = "!!FORGET!!";
                gnote.SetDetail("The key will be wiped from this PC on Save.", WarnAmber);
            });
            y = gc.Bottom + S(4);
            y = Foot(b, "A free AI Studio key works: aistudio.google.com -> API keys. The model id must be one your key can see — Check confirms it.", y);

            b.ContentHeight = y + S(10);
            return page;
        }

        // Rebuild the ask page in place after any list change. The persistent
        // URL box is unhitched first so the old page can dispose with it; the
        // fresh copy re-adopts the very same TextBox instance.
        void ReloadAskPage()
        {
            askRow.InvalidateValue();
            if (!pages.TryGetValue("ask", out var cur)) return;
            int idx = pageStack.IndexOf(cur);
            if (idx <= 0) { pages.Remove("ask"); return; }
            bool wasTop = idx == pageStack.Count - 1;
            askUrlBox.Parent?.Controls.Remove(askUrlBox);
            pageStack.RemoveAt(idx);
            host.Controls.Remove(cur);
            pages.Remove("ask");
            pageStack[0].Left = 0;   // the root: nothing left between it and the camera
            cur.Dispose();
            if (wasTop) GoTo("ask");
        }

        IosPage PageCalls()
        {
            var page = new IosPage("Calls & transcript", Pop);
            var b = page.Body;
            int y = S(12);

            var sense = new Card(b, y);
            sense.AddToggle("alert", TileRed, "Detect calls — mic live + name match", "",
                c0.CallsAutoDetect, out callsSw);
            sense.AddToggle("bell", TileViolet, "Ring card from call notifications", "",
                c0.CallDetectNotifications, out ringSw);
            y = sense.Bottom + S(18);

            y = Head(b, "Watch words — app names or site words", y);
            var rules = new Card(b, y);
            if (callLive.Count == 0)
                rules.AddInfo("key", TileSlate, "Standard list in force",
                    "Teams, Skype, Zoom, Webex, WhatsApp, Discord, Telegram, Meet, Messenger, Viber, Signal, Phone.");
            foreach (var w in callLive)
            {
                var captured = w;
                var r = rules.AddNav("key", TileSlate, captured, () => "", () => InkGray, () => { });
                r.ShowDelete = true;
                r.Deleted += () => { callLive.RemoveAll(x => x == captured); ReloadCallsPage(); };
            }
            y = rules.Bottom + S(18);

            var add = new Card(b, y);
            var ruleBox = new TextBox();
            add.AddField("e.g. gotomeeting  ·  web.whatsapp  ·  Chime", ruleBox, 9.5F);
            var note = add.AddInfo("lens", TileViolet, "How words are matched",
                "Lowercase-ish is fine — it is matched against the app's process name AND the window / browser-tab title (so 'meet' catches meet.google.com in a tab).");
            add.AddAction("Watch it", () =>
            {
                string w = (ruleBox.Text ?? "").Trim().ToLowerInvariant();
                if (w.Length == 0) { note.SetDetail("Type a word first.", WarnAmber); return; }
                if (callLive.Exists(x => x == w)) { note.SetDetail($"“{w}” is already watched.", WarnAmber); return; }
                callLive.Add(w); ReloadCallsPage();
            });
            y = add.Bottom + S(18);

            y = Foot(b, "Call detected → the card opens with the live transcript tape (your mic picks up you — and the other side over speaker). It closes and saves to %LocalAppData%\\MyDynamicIsland\\transcripts when the mic goes quiet. Needs a Windows speech language (Settings → Time & language → Speech).", y);
            b.ContentHeight = y + S(10);
            return page;
        }

        void ReloadCallsPage()
        {
            callsRow.InvalidateValue();
            if (!pages.TryGetValue("calls", out var cur)) return;
            int idx = pageStack.IndexOf(cur);
            if (idx <= 0) { pages.Remove("calls"); return; }
            bool wasTop = idx == pageStack.Count - 1;
            pageStack.RemoveAt(idx);
            host.Controls.Remove(cur);
            pages.Remove("calls");
            pageStack[0].Left = 0;
            cur.Dispose();
            if (wasTop) GoTo("calls");
        }

        IosPage PageCity()
        {
            var page = new IosPage("Weather city", Pop);
            var b = page.Body;
            int y = S(12);

            var card = new Card(b, y);
            card.AddField("City name (blank = automatic)", weatherCityBox, 10F);
            var autoPage = card.AddToggle("pin", TileSlate, "Automatic location",
                "Windows location first, then an HTTPS IP check.", allowLocSw.Value, out var autoPageSw);
            // keep the page switch and the root switch in step — one setting,
            // two copies of the same pill.
            autoPageSw.ValueChanged += v => allowLocSw.Value = v;
            allowLocSw.ValueChanged += v => autoPageSw.Value = v;
            y = card.Bottom + S(4);
            y = Foot(b, "A typed city (e.g. \"Algiers\") is resolved exactly through Open-Meteo's geocoder and always wins over the IP guess — VPNs and distant gateways make the guess wrong, this makes it deliberate.", y);
            b.ContentHeight = y + S(10);
            return page;
        }

        IosPage PageNotif()
        {
            var page = new IosPage("Notifications", Pop);
            var b = page.Body;
            int y = S(12);

            var card = new Card(b, y);
            card.AddInfo(notifPageBad ? "alert" : "bell", notifPageBad ? TileAmber : TileBlue,
                "Windows permission", notifPageStatus, notifPageBad ? WarnAmber : GoodGreen);
            var identity = card.AddInfo("key", TileSlate, "Real-app identity",
                "Not registered - notifications arrive through the on-screen catcher (banners only).");
            card.AddAction("Make it a real app (tile + full access)", () =>
            {
                identity.SetDetail("Registering...", InkGray);
                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    string msg = await LooseInstall.InstallAsync();
                    try { b.BeginInvoke(new Action(() => identity.SetDetail(msg,
                        msg.StartsWith("Installed") ? GoodGreen : WarnAmber))); } catch { }
                });
            });
            card.AddToggle("bell", TileBlue, "Show notifications on the island", "", notifSw.Value, out var shownSw);
            shownSw.ValueChanged += v => notifSw.Value = v;
            notifSw.ValueChanged += v => shownSw.Value = v;
            y = card.Bottom + S(4);
            y = Foot(b, "Anything Windows lets through the privacy gate lands on the notch for five seconds. Banners the island sends itself are never re-shown — no loops.", y);

            var acts = new Card(b, y);
            acts.AddAction("Open Windows notification privacy settings", () =>
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                        "explorer.exe", "ms-settings:privacy-notifications") { UseShellExecute = true });
                }
                catch { }
            });
            string[][] simFeed =
            {
                new[] { "WhatsApp", "Yassine: are we still on for tonight? The plan changed a bit" },
                new[] { "Outlook", "Q3 budget review moved to Friday 10:30 — conference room B" },
                new[] { "Spotify", "Your Premium trial ends in 3 days — tap to renew" },
                new[] { "Realtek Audio", "Headphones connected — default output switched" },
            };
            int simN = 0;
            // ISSUE #13: IslandDownloads.StartDemo had no caller — the tester
            // the README advertises now exists: it drives the download page with
            // its real Pause/Cancel controls.
            acts.AddAction("Simulate a download (live-activity tester)", () =>
                IslandDownloads.StartDemo());
            acts.AddAction("Simulate a notification (toast tester)", () =>
            {
                var n = simFeed[simN % simFeed.Length];
                simN++;
                Form1.SimulateNotification(n[0], n[1]);
            });
            y = acts.Bottom + S(22);
            b.ContentHeight = y + S(10);
            return page;
        }

        IosPage PageSpotify()
        {
            var page = new IosPage("Spotify — Playing Next", Pop);
            var b = page.Body;
            int y = S(12);

            var status = new Card(b, y);
            string initial = Collect().SpotifyCredentialProblem();
            if (initial.Length == 0)
                initial = Collect().SpotifyCredentialsUsable()
                    ? "Usable. Open the island's Playing Next and press Connect." : "Client ID or redirect is not usable.";
            spotifyStatusRow = status.AddInfo("key", SpotifyTile(initial), "Credential check", initial);
            y = status.Bottom + S(18);

            var card = new Card(b, y);
            card.AddField("Client ID", spotifyIdBox, 8.5F);
            card.AddField("Redirect URI — must match the dashboard exactly", spotifyRedirectBox, 8F);
            y = card.Bottom + S(4);
            y = Foot(b, "developer.spotify.com/dashboard → create app → register this exact redirect → paste the Key. The pair must be byte-identical or Spotify refuses the exchange.", y);

            var acts = new Card(b, y);
            acts.AddAction("Re-check credentials", Recheck);
            y = acts.Bottom + S(22);

            spotifyIdBox.TextChanged += (_, _) => connRow.InvalidateValue();
            spotifyRedirectBox.TextChanged += (_, _) => connRow.InvalidateValue();
            b.ContentHeight = y + S(10);
            return page;
        }

        static Color SpotifyTile(string status) =>
            status.StartsWith("Usable", StringComparison.Ordinal) ? TileGreen : TileAmber;

        // shared bits every page draws through
        int Head(PagePanel b, string text, int y)
        {
            b.AddContent(new Label
            {
                Text = text.ToUpperInvariant(), AutoSize = false, BackColor = GlassBack, ForeColor = InkFaint,
                Font = CachedFont("Segoe UI", 8.2F, FontStyle.Bold),
                Bounds = new Rectangle(ColX(b) + S(6), y, ColWid(b) - S(12), S(17)),
            });
            return y + S(21);
        }

        int Foot(PagePanel b, string text, int y)
        {
            var f = new Label
            {
                Text = text, AutoSize = false, BackColor = GlassBack, ForeColor = InkGray,
                Font = CachedFont("Segoe UI", 8.5F, FontStyle.Regular),
                Bounds = new Rectangle(ColX(b) + S(6), y, ColWid(b) - S(12), S(20)),
            };
            int th = TextRenderer.MeasureText(text, f.Font,
                new Size(f.Width, 200), TextFormatFlags.WordBreak).Height;
            f.Height = Math.Max(S(20), th);          // never clip a wrapped note
            b.AddContent(f);
            return y + f.Height + S(16);
        }

        string SecsText() => autoHideVal >= 60
            ? (autoHideVal % 60 == 0 ? autoHideVal / 60 + " min" : autoHideVal + " s")
            : autoHideVal + " s";
        static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
        // name first from the user's list, then a guess from the host, else Custom
        string AskEngineLabel() =>
            GeminiAuth.Load() != null ? "Gemini · in-island" : "set a key";
        static string EngineName(string url) =>
            url.Contains("google.com", StringComparison.OrdinalIgnoreCase)
                ? (url.Contains("udm=50", StringComparison.OrdinalIgnoreCase) ? "Google AI Mode" : "Google")
                : url.Contains("chatgpt.com", StringComparison.OrdinalIgnoreCase) ? "ChatGPT"
                : url.Contains("claude.ai", StringComparison.OrdinalIgnoreCase) ? "Claude"
                : url.Contains("gemini.google.com", StringComparison.OrdinalIgnoreCase) ? "Gemini"
                : url.Contains("copilot", StringComparison.OrdinalIgnoreCase) ? "Copilot"
                : url.Contains("perplexity", StringComparison.OrdinalIgnoreCase) ? "Perplexity"
                : url.Contains("duckduckgo", StringComparison.OrdinalIgnoreCase) ? "DuckDuckGo"
                : url.Contains("grok.com", StringComparison.OrdinalIgnoreCase)
                  || url.Contains("x.com", StringComparison.OrdinalIgnoreCase) ? "Grok"
                : "Custom";
        string ConnShort()
        {
            var d = Collect();
            if (d.SpotifyClientId.Length == 0) return "No client ID";
            string why = d.SpotifyCredentialProblem();
            if (why.Length != 0) return Trunc(why, 22);
            return d.SpotifyCredentialsUsable() ? "Usable" : "Not usable";
        }
        Color ConnColor()
        {
            var d = Collect();
            if (d.SpotifyClientId.Length == 0 || d.SpotifyCredentialProblem().Length != 0) return WarnAmber;
            return d.SpotifyCredentialsUsable() ? GoodGreen : BadRed;
        }

        static readonly (string Key, string Name, string Desc)[] Themes =
        {
            ("black", "Midnight",  "The original. Opaque black glass, quiet rim light, the sky-tinted weather card — always perfectly readable."),
            ("blur",  "Frost",     "Tinted see-through glass: the desktop reads through a cool graphite veil, one crisp light line rides the top edge, dark outline, floating shadow. Weather stays flat and neutral — no sky paint."),
        };

        static string ThemeWord(string k) => Array.Find(Themes, x => x.Key == k).Name ?? "Midnight";

        // ── the three ways the island meets the screen ──
        static readonly (string Key, string Name, string Desc)[] Styles =
        {
            ("notch", "Notch",
             "Welded to the top edge, growing OUT of it: the body sits in from each side and smooth shoulder curves carry the screen edge into it. The shoulder dials live on the shape page."),
            ("island", "Island",
             "Also welded, but a square seam: the sides run straight up into the screen edge with no flare at all. The calmest of the three."),
            ("floating", "Floating",
             "Detached, like iOS: the body hangs just below the screen edge with clear space on all four sides. The resting pill is always a true capsule; the corner dial below the styles rounds the EXPANDED cards, from full stadium at 100 % down to a softer slab."),
        };
        static string StyleWord(string k) => Array.Find(Styles, x => x.Key == k).Name ?? "Notch";

        IosPage PageStyle()
        {
            var page = new IosPage("Island style", Pop);
            var bdy = page.Body;
            int y = S(12);
            var prev = new StylePreview(() => styleApp, () => flopApp, () => fcrApp)
            { Bounds = new Rectangle(ColX(bdy), y, ColWid(bdy), S(124)) };
            bd_add(bdy, prev);
            y = prev.Bottom + S(14);
            var card = new Card(bdy, y);
            var desc = new Label
            {
                AutoSize = false, BackColor = GlassBack, ForeColor = InkGray,
                Font = CachedFont("Segoe UI", 8.5F, FontStyle.Regular),
                Bounds = new Rectangle(ColX(bdy) + S(6), 0, ColWid(bdy) - S(12), S(44)),
            };
            bd_add(bdy, desc);
            var rows = new List<RowView>();
            foreach (var (sk, sname, sdesc) in Styles)
            {
                string captured = sk;
                var r = card.AddNav("island", captured == "floating" ? TileViolet : captured == "island" ? TileBlue : TileIndigo,
                    sname, () => styleApp == captured ? "✓" : "",
                    () => styleApp == captured ? GoodGreen : InkGray,
                    () =>
                    {
                        styleApp = captured;
                        styleRow.InvalidateValue();
                        desc.Text = Array.Find(Styles, x => x.Key == captured).Desc;
                        desc.Height = Math.Max(S(20), WrapH(desc.Text, desc.Font, desc.Width));
                        desc.Top = card.Bottom + S(4);
                        prev.Invalidate(); bdy.Invalidate();
                        foreach (var rr in rows) rr.InvalidateValue();
                    });
                r.CompactValue = true;
                rows.Add(r);
            }
            desc.BringToFront();
            desc.Text = Array.Find(Styles, x => x.Key == styleApp).Desc;
            desc.Height = Math.Max(S(20), WrapH(desc.Text, desc.Font, desc.Width));
            desc.Top = card.Bottom + S(6);
            y = desc.Bottom + S(24);

            // The roundness dial for the detached cards: 100 % = the iOS
            // capsule everywhere, lower = the EXPANDED CARDS get softer,
            // less round corners while the resting pill always stays the
            // classic capsule. It lives on THIS page (not the welded shape
            // page) because it is a property of the floating style alone.
            // The preview follows it live; the island applies it on Save.
            var fcard = new Card(bdy, y);
            fcard.AddStepper("Cards — corner roundness  (pill stays capsule)", 15, 100, 5, "%",
                () => fcrApp, v => fcrApp = v, () => prev.Invalidate());
            y = fcard.Bottom + S(4);
            y = Foot(bdy, "Notch keeps your tuned shoulders, Island drops the flare entirely, Floating detaches the body from the edge — its pill is always a true capsule, and the dial above rounds the expanded cards. Saved with everything else - it changes when Save lands.", y);
            bdy.ContentHeight = y + S(10);
            return page;
        }

        static void bd_add(PagePanel b, Control c) => b.AddContent(c);

        // The three attachments, side by side, drawn with the real geometry.
        sealed class StylePreview : Control
        {
            readonly Func<string> style;
            readonly Func<int>? gap;
            readonly Func<int>? cornerPct;
            public StylePreview(Func<string> s, Func<int>? gap = null, Func<int>? cornerPct = null)
            { style = s; this.gap = gap; this.cornerPct = cornerPct;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.OptimizedDoubleBuffer, true);
                BackColor = GlassBack; TabStop = false;
            }
            GraphicsPath Capsule(RectangleF r, int pct = 100)
            {
                float half = r.Height / 2f;
                pct = Math.Clamp(pct, 15, 100);
                float rad = Math.Max(Math.Min(6f, half), Math.Min(half, half * pct / 100f));
                var p = new GraphicsPath();
                p.AddArc(r.X, r.Y, rad * 2, rad * 2, 180, 90);
                p.AddArc(r.Right - rad * 2, r.Y, rad * 2, rad * 2, 270, 90);
                p.AddArc(r.Right - rad * 2, r.Bottom - rad * 2, rad * 2, rad * 2, 0, 90);
                p.AddArc(r.X, r.Bottom - rad * 2, rad * 2, rad * 2, 90, 90);
                p.CloseFigure();
                return p;
            }
            static GraphicsPath Notched(RectangleF r, float flare, float depth, float slim, float curve)
            {
                float nk = 0.06f + 0.18f * slim, fk = 0.34f + 0.53f * slim, fy = 0.10f + 0.85f * curve;
                float L = r.Left, R = r.Right, T = r.Top, B = r.Bottom, rad = Math.Min(6f, r.Height / 3f);
                var p = new GraphicsPath();
                if (flare <= 0.5f || depth <= 0.5f)
                {
                    p.StartFigure();
                    p.AddLine(L, T, R, T);
                    p.AddLine(R, T, R, B - rad);
                    p.AddArc(R - rad * 2, B - rad * 2, rad * 2, rad * 2, 0, 90);
                    p.AddLine(R - rad, B, L + rad, B);
                    p.AddArc(L, B - rad * 2, rad * 2, rad * 2, 90, 90);
                    p.CloseFigure();
                    return p;
                }
                depth = Math.Min(depth, r.Height - rad - 2);
                p.StartFigure();
                p.AddLine(L, T, R, T);
                p.AddBezier(R, T, R - nk * flare, T, R - fk * flare, T + depth * fy, R - flare, T + depth);
                p.AddLine(R - flare, T + depth, R - flare, B - rad);
                p.AddArc(R - flare - rad * 2, B - rad * 2, rad * 2, rad * 2, 0, 90);
                p.AddLine(R - flare - rad, B, L + flare + rad, B);
                p.AddArc(L + flare, B - rad * 2, rad * 2, rad * 2, 90, 90);
                p.AddLine(L + flare, B - rad, L + flare, T + depth);
                p.AddBezier(L + flare, T + depth, L + fk * flare, T + depth * fy, L + nk * flare, T, L, T);
                p.CloseFigure();
                return p;
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(GlassBack);
                int pad = S(12), hgt = S(40), top0 = S(14);
                int wid = (Width - pad * 4) / 3;
                string cur = style();
                string[] keys = { "notch", "island", "floating" };
                string[] names = { "Notch", "Island", "Floating" };
                for (int i = 0; i < 3; i++)
                {
                    int x = pad + i * (wid + pad);
                    var r = new RectangleF(x, top0, wid, hgt);
                    bool sel = cur == keys[i];
                    using (var edge = new SolidBrush(Color.FromArgb(3, 3, 4)))
                        g.FillRectangle(edge, new RectangleF(r.X - 2, 0, r.Width + 4, top0 + 1));
                    using (var lit = new Pen(Color.FromArgb(70, 255, 255, 255), 1f))
                        g.DrawLine(lit, r.X - 6, top0 + 0.5f, r.Right + 6, top0 + 0.5f);
                    GraphicsPath p;
                    GraphicsPath? p2 = null;
                    bool floatCap = keys[i] == "floating";
                    float nameY = r.Bottom;
                    if (floatCap)
                    {
                        int hang = gap != null ? Math.Max(2, (int)Math.Round(gap() * 0.55f)) : S(12);
                        r = new RectangleF(x, top0 + Math.Min(hang, S(8)), wid, hgt * 0.46f);
                        // THE RULE the island ships: the resting pill is ALWAYS
                        // the full capsule; the dial shapes the CARDS. So the
                        // preview stacks a perfect capsule over a card sample
                        // whose corners track the dial live. Heights are kept
                        // compact so all three column captions still line up.
                        p = Capsule(r, 100);
                        var rc = new RectangleF(r.X + wid * 0.05f, r.Bottom + S(4),
                            wid * 0.90f, hgt * 0.36f);
                        p2 = Capsule(rc, cornerPct != null ? cornerPct() : 100);
                        nameY = rc.Bottom;
                        // (no shadow ellipse: the app removed the floating
                        // drop-shadow by request — the preview must not
                        // promise a shape the island no longer draws)
                    }
                    else p = Notched(r, keys[i] == "notch" ? 12f : 0f, keys[i] == "notch" ? 12f : 0f, 1f, 0.15f);
                    using (var body = new SolidBrush(Color.FromArgb(10, 12, 18)))
                    {
                        g.FillPath(body, p);
                        if (p2 != null) g.FillPath(body, p2);
                    }
                    using (var rim = new Pen(sel ? Accent : Color.FromArgb(110, 160, 190, 220), sel ? 2f : 1f))
                    {
                        g.DrawPath(rim, p);
                        if (p2 != null) g.DrawPath(rim, p2);
                    }
                    TextRenderer.DrawText(g, names[i], CachedFont("Segoe UI", 8.2F, sel ? FontStyle.Bold : FontStyle.Regular),
                        new Rectangle(x - S(6), (int)nameY + S(10), wid + S(12), S(16)),
                        sel ? InkWhite : InkGray, TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
                }
            }
        }

        // ── iOS 27 glass grammar, native ── the web kit's five named
        // transparency stops (ultra-clear .. prominent) drive ONE scale in
        // Theme.GlassStop, exactly as --ios-glass-transparency does there; the
        // three light dials take the place of the kit's preview + slider, drawn
        // by Theme itself so the preview IS the app, not a mock-up.
        static string GlassWord(int stop) => stop switch
        {
            1 => "Ultra clear", 3 => "Clear", 4 => "Default", 6 => "Tinted",
            9 => "Prominent", _ => "Default",
        };
        static readonly (int Stop, string Name, string Desc)[] GlassStops =
        {
            (1, "Ultra clear", "Barely there: the desktop reads straight through the island."),
            (3, "Clear",       "Light tint, maximum see-through."),
            (4, "Default",     "The shipped frost - cool graphite veil, the desktop showing through softly."),
            (6, "Tinted",      "More body, less window."),
            (9, "Prominent",   "Near-solid glass; the rim light and outline do the separation."),
        };

        IosPage PageGlass()
        {
            var page = new IosPage("Liquid glass & top light", Pop);
            var bd = page.Body;
            int yy = S(12);
            var prev = new GlassSwatch(() => themeApp, () => glassApp, () => washApp,
                                      () => thickApp, () => hairApp)
            { Bounds = new Rectangle(ColX(bd), yy, ColWid(bd), S(126)) };
            bd.AddContent(prev);
            yy = prev.Bottom + S(8);

            var descl = new Label
            {
                AutoSize = false, BackColor = GlassBack, ForeColor = InkGray,
                Font = CachedFont("Segoe UI", 8.5F, FontStyle.Regular),
                Bounds = new Rectangle(ColX(bd) + S(6), 0, ColWid(bd) - S(12), S(32)),
            };
            bd.AddContent(descl);

            var cardS = new Card(bd, yy);
            var chips = new List<ChipButton>();
            var row = new FlowLayoutPanel
            {
                Location = new Point(S(8), S(8)), Size = new Size(ColW(bd) - S(16), S(68)),
                BackColor = GlassBack, FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true, AutoSize = false, Margin = Padding.Empty,
                Padding = Padding.Empty,
            };
            foreach (var (st, nm, ds) in GlassStops)
            {
                int captured = st;
                var ch = new ChipButton(nm, captured) { On = glassApp == captured };
                chips.Add(ch);
                ch.Click += (_, _) =>
                {
                    glassApp = captured;
                    foreach (var o in chips) o.On = ReferenceEquals(o, ch);
                    descl.Text = Array.Find(GlassStops, x => x.Stop == captured).Desc;
                    descl.Height = Math.Max(S(20), WrapH(descl.Text, descl.Font, descl.Width));
                    descl.Top = cardS.Bottom + S(4);
                    prev.Invalidate(); glassRow.InvalidateValue(); bd.Invalidate();
                };
                row.Controls.Add(ch);
            }
            cardS.Embed(row, S(84));
            yy = cardS.Bottom + S(4);
            descl.BringToFront();
            descl.Text = Array.Find(GlassStops, x => x.Stop == glassApp).Desc;
            descl.Height = Math.Max(S(20), WrapH(descl.Text, descl.Font, descl.Width));
            descl.Top = cardS.Bottom + S(4);
            yy = descl.Bottom + S(16);

            // The light, separately from the material: the COLOURED CLOUD under
            // the edge, how far it reaches, and the crisp LINE on the edge.
            // 0 % removes that layer outright - nothing else moves or dims.
            var cardL = new Card(bd, yy);
            cardL.AddStepper("Top light — cloud colour", 0, 200, 5, "%", () => washApp, v => washApp = v,
                () => prev.Invalidate());
            cardL.AddStepper("Top light — cloud reach", 0, 200, 5, "%", () => thickApp, v => thickApp = v,
                () => prev.Invalidate());
            cardL.AddStepper("Top light — edge line", 0, 200, 5, "%", () => hairApp, v => hairApp = v,
                () => prev.Invalidate());
            // The FLOATING gap is a LOCKED look now: 14 px below the edge was
            // the chosen value and the stepper is removed by request. flopApp
            // still loads on open (558) and still collects on save (1854), so
            // the user's current settings.json gap survives untouched and no
            // other control can drift it. The preview keeps hanging by it.
            yy = cardL.Bottom + S(4);
            // TEMP calendar-freeze read-out (delete with the probes): the row
            // shows what the page last reported. Rows are static text, so the
            // "Reset glass & light" action below doubles as a REFRESH press.
            var probeRow = cardL.AddInfo("calendar", TileSlate, "Calendar probe", Form1.PlannerProbe);
            yy = cardL.Bottom + S(4);
            var acts = new Card(bd, yy);
            acts.AddAction("Reset glass & light   (also refreshes the probe row)", () =>
            {
                probeRow.SetDetail(Form1.PlannerProbe + "  ·  taps " + Form1.PlannerTaps, InkGray);
                glassApp = 4; washApp = 100; thickApp = 100; hairApp = 100;   // the floating gap is deliberately NOT reset — locked look
                foreach (var o in chips) o.On = o.Text == "Default";
                descl.Text = Array.Find(GlassStops, x => x.Stop == glassApp).Desc;
                descl.Height = Math.Max(S(20), WrapH(descl.Text, descl.Font, descl.Width));
                descl.Top = cardS.Bottom + S(4);
                prev.Invalidate(); glassRow.InvalidateValue();
            });
            yy = acts.Bottom + S(22);
            yy = Foot(bd, "Frost is a material: the stop drives the body veil. These three dials drive the light that pools under the top edge. Saved with everything else - the island changes the moment Save lands.", yy);
            bd.ContentHeight = yy + S(10);
            return page;
        }

        // Live preview of the two dials' subject: the same veil + light numbers
        // Theme.PaintBody/TopLight use, over a busy background so see-through is
        // legible as see-through.
        sealed class GlassSwatch : Control
        {
            readonly Func<string> mat;
            readonly Func<int> stop, wash, thick, hair;
            public GlassSwatch(Func<string> m, Func<int> s, Func<int> w, Func<int> t, Func<int> h)
            {
                mat = m; stop = s; wash = w; thick = t; hair = h;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.OptimizedDoubleBuffer, true);
                BackColor = GlassBack; TabStop = false;
            }
            static int Al(int a, float k) => Math.Clamp((int)Math.Round(a * k), 0, 255);
            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(GlassBack);
                var rect = new Rectangle(S(10), S(10), Width - S(20), S(96));
                // "desktop" behind the glass
                using (var bg = new LinearGradientBrush(rect,
                           Color.FromArgb(214, 96, 132, 190), Color.FromArgb(214, 232, 128, 92), 24f))
                    g.FillRectangle(bg, rect);
                using (var s1 = new SolidBrush(Color.FromArgb(190, 250, 235, 120)))
                    g.FillEllipse(s1, rect.X + rect.Width / 2 - S(24), rect.Y + S(6), S(52), S(52));
                using (var pen = new Pen(Color.FromArgb(120, 255, 255, 255), 1f))
                    for (int i = 0; i < 5; i++)
                        g.DrawLine(pen, rect.X, rect.Y + S(18) * i, rect.Right, rect.Y + S(18) * i);

                bool frozen = mat() == Theme.Blur;
                float gs = 0.62f + 0.095f * Math.Clamp(stop(), 1, 9);  // == Theme.GlassScale
                Color a = frozen ? Color.FromArgb(Al(152, gs), 27, 32, 45) : Color.FromArgb(16, 18, 27);
                Color b2 = frozen ? Color.FromArgb(Al(170, gs), 8, 10, 16) : Color.FromArgb(4, 5, 10);
                using (var body = new LinearGradientBrush(rect, a, b2, LinearGradientMode.Vertical))
                    g.FillRectangle(body, rect);

                float ws = Math.Clamp(wash(), 0, 200) / 100f;
                float ts = Math.Clamp(thick(), 0, 200) / 100f;
                float hs = Math.Clamp(hair(), 0, 200) / 100f;
                int band = Math.Max(6, (int)(Math.Max(S(18), rect.Height / 5) * ts));
                int wa = Al(52, ws);
                if (wa > 0)
                {
                    var warm = Color.FromArgb(196, 158, 128);
                    using var cl = new LinearGradientBrush(new Rectangle(rect.X, rect.Y, rect.Width, band),
                        Color.FromArgb(wa, warm), Color.FromArgb(0, warm), 90f);
                    g.FillRectangle(cl, rect.X, rect.Y, rect.Width, band);
                }
                if (hs > 0.01f)
                    using (var lit = new SolidBrush(Color.FromArgb(Al(110, hs), 255, 255, 255)))
                        g.FillRectangle(lit, rect.X, rect.Y, rect.Width, S(2));
                if (frozen)
                    using (var edgePen = new Pen(Color.FromArgb(120, 6, 8, 12), 1f))
                        g.DrawRectangle(edgePen, rect.X, rect.Y, rect.Width - 1, rect.Height - 1);
                using (var lbl = new SolidBrush(InkGray))
                    TextRenderer.DrawText(g,
                        GlassWord(stop()) + "  ·  " + wash() + "% / " + thick() + "% / " + hair() + "%",
                        CachedFont("Segoe UI", 8.2F, FontStyle.Regular),
                        new Rectangle(0, Height - S(16), Width, S(15)), InkGray,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
            }
        }
        IosPage PageTheme()
        {
            var page = new IosPage("Island look", Pop);
            var b = page.Body;
            int y = S(12);
            var prev = new ThemeSwatch(() => themeApp) { Bounds = new Rectangle(ColX(b), y, ColWid(b), S(120)) };
            b.AddContent(prev);
            y = prev.Bottom + S(18);
            var card = new Card(b, y);
            var desc = new Label
            {
                AutoSize = false, BackColor = GlassBack, ForeColor = InkGray,
                Font = CachedFont("Segoe UI", 8.5F, FontStyle.Regular),
                Bounds = new Rectangle(ColX(b) + S(6), 0, ColWid(b) - S(12), S(46)),
            };
            b.AddContent(desc);   // page canvas: never clipped, always below the card
            var radios = new List<RowView>();
            foreach (var (tk, tname, tdesc) in Themes)
            {
                string captured = tk;
                var r = card.AddNav("sparkle", captured == "blur" ? TileBlue : TileIndigo,
                    tname,
                    () => themeApp == captured ? "✓" : "",
                    () => themeApp == captured ? GoodGreen : InkGray,
                    () =>
                    {
                        themeApp = captured;
                        themeRow.InvalidateValue();
                        desc.Text = Array.Find(Themes, x => x.Key == themeApp).Desc;
                        desc.Height = Math.Max(S(20), WrapH(desc.Text, desc.Font, desc.Width));
                        desc.Top = card.Bottom + S(4);
                        prev.Invalidate(); b.Invalidate();
                        foreach (var rr in radios) rr.InvalidateValue();
                    });
                r.CompactValue = true;
                radios.Add(r);
            }
            desc.BringToFront();
            desc.Text = Array.Find(Themes, x => x.Key == themeApp).Desc;
            desc.Height = Math.Max(S(20), WrapH(desc.Text, desc.Font, desc.Width));
            desc.Top = card.Bottom + S(6);
            y = desc.Bottom + S(24);
            y = Foot(b, "Midnight is the shipped material. The setting is saved with everything else — the island swaps the moment Save lands.", y);
            b.ContentHeight = y + S(10);
            return page;
        }



        // mini live swatch strip at the top of the theme page
        sealed class ThemeSwatch : Control
        {
            readonly Func<string> which;
            public ThemeSwatch(Func<string> w)
            {
                which = w;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.OptimizedDoubleBuffer, true);
                BackColor = GlassBack; TabStop = false;
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(GlassBack);
                int names_i = 0;
                foreach (var (k, n2, _) in Themes)
                {
                    bool sel = which() == k;
                    var rect = new Rectangle(S(10) + names_i * S(134), S(14), S(126), S(80));
                    var old = g.Clip;
                    using (var cp = new GraphicsPath())
                    {
                        cp.AddRectangle(new Rectangle(rect.X, 0, rect.Width - S(4), rect.Height));
                        g.Clip = new Region(cp);
                        Color a = k == "black" ? Color.FromArgb(16, 18, 27) : Color.FromArgb(150, 24, 30, 44);
                        Color b2 = k == "black" ? Color.FromArgb(4, 5, 10) : Color.FromArgb(176, 8, 10, 16);
                        using var lg = new LinearGradientBrush(rect, a, b2, 90f);
                        g.FillRectangle(lg, rect);
                        if (k != "black")
                        {   // the crisp light line + the colour bleeding through
                            using var lit = new SolidBrush(Color.FromArgb(120, 255, 255, 255));
                            g.FillRectangle(lit, rect.X + S(6), rect.Y + 1, rect.Width - S(12), S(1));
                            using var glow = new SolidBrush(Color.FromArgb(58, 120, 160, 220));
                            g.FillEllipse(glow, rect.X + S(14), rect.Bottom - S(30), S(44), S(18));
                            using var glow2 = new SolidBrush(Color.FromArgb(44, 90, 220, 160));
                            g.FillEllipse(glow2, rect.Right - S(58), rect.Bottom - S(40), S(40), S(22));
                        }
                    }
                    g.Clip = old;
                    using (var edgePen = new Pen(sel ? Accent : Color.FromArgb(70, 255, 255, 255), sel ? 2f : 1f))
                        g.DrawRectangle(edgePen, rect.X, 0, rect.Width - S(4), rect.Height);
                    TextRenderer.DrawText(g, n2, CachedFont("Segoe UI", 8.2F, sel ? FontStyle.Bold : FontStyle.Regular),
                        new Rectangle(rect.X - S(4), rect.Bottom + S(6), rect.Width + S(8), S(16)),
                        sel ? InkWhite : InkGray, TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
                    names_i++;
                }
            }
        }

        string notifPageStatus = "";
        bool notifPageBad;

        // ── footer ──────────────────────────────────────────────────────
        void BuildFooter()
        {
            var bar = new Panel
            {
                Bounds = new Rectangle(0, ClientSize.Height - S(64), ClientSize.Width, S(64)),
                BackColor = GlassBack,
            };

            var save = new Button
            {
                Text = "Save", Size = new Size(S(100), S(36)),
                Location = new Point(ClientSize.Width - S(17) - S(100) - S(84) - S(8), S(14)),
                FlatStyle = FlatStyle.Flat, BackColor = Accent, ForeColor = Color.White,
                Font = CachedFont("Segoe UI", 10F, FontStyle.Bold),
            };
            save.FlatAppearance.BorderSize = 0;
            save.FlatAppearance.MouseOverBackColor = Color.FromArgb(64, 152, 255);
            save.FlatAppearance.MouseDownBackColor = Color.FromArgb(8, 110, 210);
            save.Region = new Region(RoundedPath(new Rectangle(0, 0, S(100), S(36)), S(10)));
            save.Click += (_, _) =>
            {
                // Same gate as the old dialog: a half-typed Spotify pair
                // gets answered where it can be fixed — pushed open on the
                // Spotify page, not with a silent close.
                var draft = Collect();
                string why = draft.SpotifyClientId.Length > 0 ? draft.SpotifyCredentialProblem() : "";
                if (why.Length == 0 && draft.SpotifyClientId.Length > 0 && !draft.SpotifyCredentialsUsable())
                    why = "Client ID or redirect is not usable.";
                if (why.Length != 0)
                {
                    SetSpotifyStatus(why, BadRed);
                    GoTo("spotify");
                    return;
                }
                var settings = Collect();
                SetSpotifyStatus("Saved.", GoodGreen);
                ApplyRequested?.Invoke(settings);
                Close();
            };

            var close = new Button
            {
                Text = "Close", Size = new Size(S(84), S(36)),
                Location = new Point(ClientSize.Width - S(17) - S(84), S(14)),
                FlatStyle = FlatStyle.Flat, BackColor = CardBack, ForeColor = InkGray,
                Font = CachedFont("Segoe UI", 10F, FontStyle.Regular),
            };
            close.FlatAppearance.BorderColor = SepLine;
            close.Click += (_, _) => Close();
            close.Region = new Region(RoundedPath(new Rectangle(0, 0, S(84), S(36)), S(10)));

            bar.Controls.Add(save);
            bar.Controls.Add(close);
            Controls.Add(bar);
        }

        // Sanitize() before this object leaves the form: the same validation
        // Load() applies to disk content (clamps, list caps, ask templates
        // restricted to absolute http/https URLs) now also covers what was
        // just typed in this window — Collect used to hand Form1 an
        // unvalidated snapshot, and Form1 executes the ask template.
        public AppSettings Collect()
        {
            if (assistantSw != null) assistantApp = assistantSw.Value;   // snapshot the toggle
            var s = new AppSettings
            {
                MediaActivity = mediaSw.Value,
                BatteryActivity = batterySw.Value,
                LowBatteryAlerts = lowBatSw.Value,
                WelcomeGreeting = welcomeSw.Value,
                WindowsNotifications = notifSw.Value,
                NetworkChanges = networkSw.Value,
                DeviceChanges = deviceSw.Value,
                BrightnessChanges = brightnessSw.Value,
                AutoHide = autoHideSw.Value,
                AutoHideSeconds = Math.Clamp(autoHideVal, 1, 600),
                AiAskUrl = string.IsNullOrWhiteSpace(askUrlBox.Text)
                    ? new AppSettings().AiAskUrl : askUrlBox.Text.Trim(),
                WeatherCity = weatherCityBox.Text.Trim(),
                AssistantEnabled = assistantApp,
                GeminiModel = geminiModelBox.Text.Trim(),
                GeminiKeyInput = (geminiKeyBox.Text ?? "").Trim(),
                TrustedApps = (gtrustBox.Text ?? "").Trim(),
                AllowAutoLocation = allowLocSw.Value,
                IslandShoulderPx = AppSettings.ClampShoulder(isS),
                IslandShoulderDepthPx = AppSettings.ClampShoulderDepth(isD),
                IslandShoulderExpandedPx = AppSettings.ClampShoulder(ieS),
                IslandShoulderSlimPct = AppSettings.ClampShoulderSlim(isM),
                IslandShoulderCurvePct = AppSettings.ClampShoulderCurve(isC),
                GlassTint = AppSettings.ClampGlassStop(glassApp),
                WashStrength = AppSettings.ClampWashPct(washApp),
                WashThick = AppSettings.ClampWashPct(thickApp),
                HairlinePct = AppSettings.ClampWashPct(hairApp),
                FloatOffsetPx = AppSettings.ClampFloatOffset(flopApp),
                FloatCornerPct = AppSettings.ClampFloatCorner(fcrApp),
                IslandWidthCollapsed = AppSettings.ClampWidthCollapsed(icW),
                IslandHeightCollapsed = AppSettings.ClampHeightCollapsed(icH),
                FloatPillW = AppSettings.ClampWidthCollapsed(fpW),
                FloatPillH = AppSettings.ClampHeightCollapsed(fpH),
                IslandWidthExpanded = AppSettings.ClampWidthExpanded(ieW),
                IslandHeightExpanded = AppSettings.ClampHeightExpanded(ieH),
                IslandCornerCollapsed = AppSettings.ClampCornerCollapsed(icR),
                IslandCornerExpanded = AppSettings.ClampCornerExpanded(ieR),
                LyricHeaderPx = lHeader, LyricRowPx = lBand, LyricGapPx = lGap,
                LyricBigPtF = lBig, LyricSidePtF = lSide,
                LyricHandoffMsV = lHandoff, LyricRisePxV = lRise, LyricMotionV = lMotion,
                AnimationsEnabled = motionSw.Value,
                AnimationSpeedPct = AppSettings.ClampMotionSpeedPct(mSpeed),
                IslandTheme = AppSettings.ClampTheme(themeApp),
                IslandStyle = AppSettings.ClampStyle(styleApp),
                SpotifyClientId = spotifyIdBox.Text.Trim(),
                SpotifyRedirectUri = string.IsNullOrWhiteSpace(spotifyRedirectBox.Text)
                    ? AppSettings.DefaultSpotifyRedirect : spotifyRedirectBox.Text.Trim(),
                AiPresets = aiLive.ConvertAll(p => new AppSettings.AiPreset { Name = p.Name, Url = p.Url }),
                // The toggle was rendered from c0.SoundCues and then dropped:
                // Collect never carried it, so "Sound on key moments" reverted
                // on reopen and never reached CueSounds.Enabled.
                SoundCues = soundSw.Value,
                CallsAutoDetect = callsSw.Value,
                CallDetectNotifications = ringSw.Value,
                CallRules = callLive.ConvertAll(r => r.Trim()),
            };
            s.Sanitize();
            return s;
        }

        void Recheck()
        {
            var draft = Collect();
            string why = draft.SpotifyClientId.Length == 0 ? "No client ID yet — or none needed."
                : draft.SpotifyCredentialProblem();
            if (why.Length == 0 && !draft.SpotifyCredentialsUsable()) why = "Client ID or redirect is not usable.";
            SetSpotifyStatus(why.Length != 0 ? why : "Usable. Open the island's Playing Next and press Connect.",
                why.Length != 0 ? WarnAmber : GoodGreen);
            connRow.InvalidateValue();
        }

        void SetSpotifyStatus(string text, Color color)
        {
            // the row exists only once the Spotify page has been opened; the
            // root's Connection pill always mirrors the same verdict.
            spotifyStatusRow?.SetDetail(text, color);
            connRow?.InvalidateValue();
        }

        // ── shapes + components ─────────────────────────────────────────
        static GraphicsPath RoundedPath(Rectangle r, int rad)
        {
            int d = Math.Max(2, rad * 2);
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // ── the scroller ─────────────────────────────────────────────────
        // WinForms' built-in AutoScroll repositions and erases EVERY child on
        // every wheel notch — that is the flicker and the lag. Instead the
        // page owns one inner canvas that carries all content, and the page
        // scrolls by moving that single panel: one SetWindowPos per frame, no
        // per-label erases. A 16 ms ease timer turns notches into the smooth
        // glide a settings list should have.
        sealed class PagePanel : Panel
        {
            // width this page's column centres its cards inside (client width
            // for pushed pages; the content pane's width inside the wide root)
            public int ColW2 = ClientW;

            readonly Panel canvas;
            readonly Thumb thumbPill;
            int contentHeight;
            float pos, target;   // scroll offsets, float for the easing
            System.Windows.Forms.Timer? glide;

            public PagePanel()
            {
                DoubleBuffered = true;
                BackColor = GlassBack;
                canvas = new Panel { BackColor = GlassBack, Location = new Point(0, 0) };
                thumbPill = new Thumb();
                Controls.Add(canvas);
                Controls.Add(thumbPill);
                thumbPill.BringToFront();   // child added later sits behind
            }

            // every content the builders add goes through AddContent, landing
            // on the canvas where scrolling it is a single negative Top
            public void AddContent(Control c) => canvas.Controls.Add(c);

            public int ContentHeight
            {
                get => contentHeight;
                set
                {
                    contentHeight = value;
                    canvas.Height = Math.Max(value, Height);
                    ClampTarget();
                    Apply();
                }
            }

            int MaxScroll => Math.Max(0, canvas.Height - Height);
            void ClampTarget() => target = Math.Clamp(target, 0, MaxScroll);

            void Apply()
            {
                int p = (int)Math.Round(pos);
                canvas.Location = new Point(0, -p);
                thumbPill.SetScroll(Width, Height, contentHeight, p);
            }

            // pages that park widgets by absolute x (dial, chips, previews)
            // re-place them here once the page has its final width
            public Action? Realign;
            protected override void OnSizeChanged(EventArgs e)
            {
                base.OnSizeChanged(e);
                canvas.Width = Width;
                ContentHeight = contentHeight;   // reclamp + reapply with new width
                Realign?.Invoke();
            }
            protected override void OnMouseWheel(MouseEventArgs e)
            {
                target += -Math.Sign(e.Delta) * WheelStep();
                ClampTarget();
                Glide();
                base.OnMouseWheel(e);
            }
            int WheelStep() => S(72);
            void Glide()
            {
                if (glide == null)
                {
                    glide = new System.Windows.Forms.Timer { Interval = 16 };
                    glide.Tick += (_, _) =>
                    {
                        pos += (target - pos) * 0.28f;
                        if (Math.Abs(target - pos) < 0.4f) { pos = target; glide!.Stop(); }
                        Apply();
                    };
                }
                glide.Start();
            }

            // the wheel message dies wherever the cursor rests — this reroutes
            // notches from any child (cards, switches, text wells) to the page
            protected override void WndProc(ref Message m)
            {
                const int WM_MOUSEWHEEL = 0x020A;
                if (m.Msg == WM_MOUSEWHEEL)
                {
                    int steps = unchecked((short)((m.WParam.ToInt64() >> 16) & 0xFFFF));
                    if (steps != 0)
                    {
                        target -= steps / 120f * WheelStep() * 1.6f;
                        ClampTarget();
                        Glide();
                        return;
                    }
                }
                base.WndProc(ref m);
            }

            WheelForwarder? wheelFilter;
            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                wheelFilter ??= new WheelForwarder(this);
            }
            protected override void Dispose(bool disposing)
            {
                if (disposing) { glide?.Dispose(); wheelFilter?.Detach(); }
                wheelFilter = null;
                base.Dispose(disposing);
            }

            // WinForms hands the wheel to whichever control sits under the
            // cursor; without this a notch over a card or text well would be
            // eaten there instead of gliding the page.
            sealed class WheelForwarder : IMessageFilter
            {
                const int WM_MOUSEWHEEL = 0x020A;
                readonly PagePanel panel;
                public WheelForwarder(PagePanel p) { panel = p; Application.AddMessageFilter(this); }
                public void Detach() => Application.RemoveMessageFilter(this);
                public bool PreFilterMessage(ref Message m)
                {
                    if (m.Msg != WM_MOUSEWHEEL) return false;
                    var target = Control.FromChildHandle(m.LParam);
                    if (target == null || ReferenceEquals(target, panel)) return false;
                    for (Control? c = target; c != null; c = c.Parent)
                        if (ReferenceEquals(c, panel))
                        {
                            SendMessage(panel.Handle, WM_MOUSEWHEEL, m.WParam, IntPtr.Zero);
                            return true;
                        }
                    return false;
                }
                [DllImport("user32.dll")]
                static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
            }

            // the iOS hairline scroll indicator, as its own little control so
            // it never scrolls away with the content
            sealed class Thumb : Control
            {
                public Thumb()
                {
                    SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                        | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
                    BackColor = Color.Transparent;
                    Width = S(8);
                    TabStop = false;
                }
                public void SetScroll(int pageW, int viewH, int content, int offset)
                {
                    Visible = content > viewH && content > 0;
                    if (!Visible) { Invalidate(); return; }
                    int track = viewH - S(12);
                    int len = Math.Max(S(30), track * viewH / content);
                    int y = S(6) + (int)((long)(track - len) * offset / Math.Max(1, content - viewH));
                    Bounds = new Rectangle(pageW - S(8) + S(2), y, S(3), len);
                }
                protected override void OnPaint(PaintEventArgs e)
                {
                    var g = e.Graphics;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using var b = new SolidBrush(Color.FromArgb(52, 255, 255, 255));
                    g.FillRectangle(b, 0, 0, Width, Height);
                }
            }
        }

        // one inset grouped card: rows stack themselves down the card, and the
        // first/last rows clip to the rounded corners like iOS's own lists.
        sealed class Card : Panel
        {
            int cursor;
            public Card(PagePanel parent, int y)
            {
                DoubleBuffered = true;
                BackColor = GlassBack;
                Width = ColWid(parent);
                Location = new Point(ColX(parent), y);
                Height = 1;
                parent.AddContent(this);
            }
            // Public door for hand-built content (the glass chips row): same
            // placement maths as the internal Stack, which stays private so the
            // existing AddToggle/AddNav/... helpers keep their behaviour.
            public void Embed(Control r, int height)
            {
                r.Height = height;
                Stack(r);
            }

            void Stack(Control r)
            {
                r.Top = cursor; r.Width = Width;
                Controls.Add(r);
                cursor += r.Height;
                Height = cursor;
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using var back = new SolidBrush(CardBack);
                using var path = RoundedPath(new Rectangle(0, 0, Width, Math.Max(Height, 1)), CardRad);
                e.Graphics.FillPath(back, path);
            }

            public RowView AddToggle(string glyph, Color tile, string caption, string hint,
                bool initial, out ToggleSwitch sw)
            {
                var r = new RowView(this, glyph, tile, caption, hint, initial);
                sw = r.TheSw;
                Stack(r);
                return r;
            }
            public RowView AddNav(string glyph, Color tile, string caption,
                Func<string> value, Func<Color> color, Action onClick)
            {
                var r = new RowView(this, glyph, tile, caption, value, color);
                r.RowClicked += onClick;
                Stack(r);
                return r;
            }
            public RowView AddInfo(string glyph, Color tile, string caption, string hint, Color? hintColor = null)
            {
                var r = new RowView(this, glyph, tile, caption, hint, hintColor);
                Stack(r);
                return r;
            }
            public RowView AddField(string caption, TextBox holder, float font)
            {
                var r = new RowView(this, caption, holder, font);
                Stack(r);
                return r;
            }
            public StepperRow AddStepper(string caption, int min, int max, int step, string unit,
                Func<int> get, Action<int> set, Action after, Func<int, string>? label = null)
            {
                var r = new StepperRow(caption, min, max, step, unit, get, set, after, label);
                Stack(r);
                return r;
            }
            public RowView AddAction(string caption, Action onClick)
            {
                var r = new RowView(this, caption);
                r.RowClicked += onClick;
                Stack(r);
                return r;
            }
        }

        // one full-width list cell, drawn entirely by hand: tile, caption,
        // detail line, and the trailing element — pill switch, value+chevron,
        // or nothing. iOS lights the whole cell while you press it, so we do.
        sealed class RowView : Control
        {
            enum Kind { Toggle, Nav, Info, Field, Action }
            readonly Kind kind;
            readonly string glyph, caption; string detail;
            readonly Color tint;
            Color? hintColor;
            public readonly ToggleSwitch TheSw;
            readonly Func<string>? valueFn;
            readonly Func<Color>? colorFn;
            bool pressed;
            public bool CompactValue;   // nav rows: let the caption breathe, value column shrinks
            public bool ShowDelete;     // agent rows: a second hit zone deletes, not selects
            public event Action? Deleted;
            public event Action? RowClicked;

            public RowView(Card owner, string glyph, Color tile, string caption, string hint, bool initial)
            {
                kind = Kind.Toggle; this.glyph = glyph; tint = tile; this.caption = caption; detail = hint;
                Height = hint.Length > 0
                    ? Math.Max(RowH2, Pad(TxtH(caption, FCap) + WrapH(hint, FDet, CardW - TextX - S(20))))
                    : Math.Max(RowH, TxtH(caption, FCap) + S(14));
                TheSw = new ToggleSwitch { FaceBack = CardBack, Value = initial };
                TheSw.Changed += () => Invalidate();
                Controls.Add(TheSw);
            }
            public RowView(Card owner, string glyph, Color tile, string caption,
                Func<string> value, Func<Color> color)
            {
                kind = Kind.Nav; this.glyph = glyph; tint = tile; this.caption = caption; detail = "";
                TheSw = null!;
                valueFn = value; colorFn = color;
                Height = Math.Max(RowH, TxtH(caption, FCap) + S(14));
            }
            public RowView(Card owner, string glyph, Color tile, string caption, string hint, Color? hintColor)
            {
                kind = Kind.Info; this.glyph = glyph; tint = tile; this.caption = caption; detail = hint;
                TheSw = null!;
                this.hintColor = hintColor ?? InkGray;
                Height = Math.Max(RowH2 + S(6),
                    Pad(TxtH(caption, FCap) + WrapH(hint, FDet, CardW - TextX - S(20))));
            }
            public RowView(Card owner, string caption, TextBox holder, float font)
            {
                kind = Kind.Field; this.caption = caption; glyph = ""; tint = Color.Transparent; detail = "";
                TheSw = null!;
                holder.BorderStyle = BorderStyle.None;
                holder.BackColor = Well;
                holder.ForeColor = InkWhite;
                holder.Font = CachedFont("Segoe UI", font, FontStyle.Regular);
                int fh = TextRenderer.MeasureText("Ag", holder.Font).Height;
                fieldWell = new Panel { BackColor = Well, Bounds = new Rectangle(S(15), S(36), CardW - S(30), fh + S(8)) };
                var inner = new Panel { BackColor = Well, Bounds = new Rectangle(S(8), S(4), CardW - S(30) - S(16), fh) };
                fieldInner = inner;
                inner.Controls.Add(holder);
                holder.Dock = DockStyle.Fill;
                fieldWell.Controls.Add(inner);
                Controls.Add(fieldWell);
                Height = S(36) + fh + S(8) + S(10);
            }
            public RowView(Card owner, string caption)
            {
                kind = Kind.Action; this.caption = caption; glyph = ""; detail = "";
                TheSw = null!;
                tint = Color.Transparent;
                Height = Math.Max(RowH, TxtH(caption, CachedFont("Segoe UI", 10.2F, FontStyle.Regular)) + S(14));
            }
            Panel? fieldWell, fieldInner;
            protected override void OnResize(EventArgs e)
            {
                base.OnResize(e);
                if (TheSw != null) TheSw.Location = new Point(Width - S(15) - TheSw.Width, (Height - TheSw.Height) / 2);
                if (fieldWell != null)
                {
                    fieldWell.Width = Width - S(30);
                    fieldInner!.Width = fieldWell.Width - S(16);
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                // clip to the card's rounded body so first/last rows bend with it
                using (var clip = RoundedPath(new Rectangle(0, -Top, Parent!.Width, Parent.Height), CardRad))
                {
                    g.SetClip(clip);
                    g.Clear(GlassBack);
                    using (var back = new SolidBrush(pressed ? RowHilite : CardBack))
                        g.FillRectangle(back, ClientRectangle);
                }
                // hairline divider, inset to the text column — no rule above row 1
                if (Top > 0)
                    using (var sep = new Pen(SepLine, 1f))
                        g.DrawLine(sep, TextX, 0, Width, 0);   // hairline stays a hairline at any dpi

                if (kind == Kind.Field)
                {
                    TextRenderer.DrawText(g, caption, CachedFont("Segoe UI", 8.6F, FontStyle.Regular),
                        new Rectangle(S(15), S(8), Width - S(30), S(24)), InkGray,
                        TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
                    return;
                }
                if (kind == Kind.Action)
                {
                    TextRenderer.DrawText(g, caption, CachedFont("Segoe UI", 10.2F, FontStyle.Regular),
                        new Rectangle(0, 0, Width, Height), Accent,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    return;
                }

                // tile + glyph — the colour chip gives the list its iOS rhythm
                var tileR = new Rectangle(IconX, (Height - IconW) / 2, IconW, IconW);
                using (var tb = new SolidBrush(tint))
                using (var tp = RoundedPath(tileR, S(7)))
                    g.FillPath(tb, tp);
                int gi = S(5);
                Glyphs.Draw(g, glyph, new Rectangle(tileR.X + gi, tileR.Y + gi, tileR.Width - gi * 2, tileR.Height - gi * 2));

                bool two = detail.Length > 0 && kind != Kind.Nav;
                int capH = TxtH(caption.Length > 0 ? caption : "g", FCap);
                int capTop = two ? S(9) : (Height - capH) / 2;
                int w = Width - TextX - (kind == Kind.Toggle ? S(74)
                    : kind == Kind.Nav ? (CompactValue ? S(34) : S(96)) : S(20));
                TextRenderer.DrawText(g, caption, FCap,
                    new Rectangle(TextX, capTop, Math.Max(S(40), w), capH), InkWhite,
                    TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
                if (two)
                {
                    int detY = capTop + capH + S(3);
                    TextRenderer.DrawText(g, detail, FDet,
                        new Rectangle(TextX, detY, Width - TextX - S(20), Math.Max(S(16), Height - detY - S(8))),
                        hintColor ?? InkGray,
                        TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.WordBreak);
                }

                if (kind == Kind.Nav && valueFn != null)
                {
                    string v = valueFn();
                    Color vc = colorFn != null ? colorFn() : InkGray;
                    int valX = (CompactValue ? Width - S(66) : Width - S(96) - S(18)) - (ShowDelete ? S(34) : 0);
                    int valW = CompactValue ? S(48) : S(96);
                    if (ShowDelete)
                    {
                        int dx = Width - S(28), dy = Height / 2, da = S(5);
                        using var xp = new Pen(Color.FromArgb(140, 140, 146), Math.Max(1.5f, 1.6f * Dpr))
                        { StartCap = LineCap.Round, EndCap = LineCap.Round };
                        g.DrawLine(xp, dx - da, dy - da, dx + da, dy + da);
                        g.DrawLine(xp, dx + da, dy - da, dx - da, dy + da);
                    }
                    TextRenderer.DrawText(g, v, CachedFont("Segoe UI", 9.8F, FontStyle.Regular),
                        new Rectangle(valX, 0, valW, Height), vc,
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
                        TextFormatFlags.EndEllipsis);
                    if (!CompactValue)
                    {
                        using var chev = new Pen(Color.FromArgb(118, 118, 124), 1.9f)
                        { StartCap = LineCap.Round, EndCap = LineCap.Round };
                        int cxx = Width - S(22) + S(2), cyy = Height / 2, ca = S(5);
                        g.DrawLines(chev, new[] { new PointF(cxx - S(2), cyy - ca), new PointF(cxx + S(3), cyy), new PointF(cxx - S(2), cyy + ca) });
                    }
                }
            }

            public void InvalidateValue() => Invalidate();
            public void SetDetail(string text, Color color)
            {
                detail = text; hintColor = color; Invalidate();
            }

            protected override void OnMouseLeave(EventArgs e) { pressed = false; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnMouseDown(MouseEventArgs e) { pressed = true; Invalidate(); base.OnMouseDown(e); }
            protected override void OnMouseUp(MouseEventArgs e)
            {
                bool inside = ClientRectangle.Contains(e.Location);
                pressed = false; Invalidate();
                base.OnMouseUp(e);
                if (!inside) return;
                if (kind == Kind.Nav && ShowDelete && e.X >= Width - S(48))
                { Deleted?.Invoke(); return; }
                switch (kind)
                {
                    case Kind.Toggle: TheSw.Value = !TheSw.Value; break;
                    default: RowClicked?.Invoke(); break;
                }
            }
        }

        // the pill — Apple's switch: 51×31, white knob, green that grows in.
        // An idle switch runs no timer at all, same as the old one.
        sealed class ToggleSwitch : Control
        {
            readonly System.Windows.Forms.Timer tick = new() { Interval = 16 };
            bool value;
            float anim;

            public Color FaceBack = CardBack;
            public event Action? Changed;
            public event Action<bool>? ValueChanged;

            public bool Value
            {
                get => value;
                set
                {
                    if (this.value == value) return;
                    this.value = value;
                    tick.Start();
                    Invalidate();
                    Changed?.Invoke();
                    ValueChanged?.Invoke(value);
                }
            }

            public ToggleSwitch()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
                Cursor = Cursors.Hand;
                TabStop = false;
                Size = new Size(SwW, SwH);
                tick.Tick += (_, _) =>
                {
                    float target = Value ? 1f : 0f;
                    anim += (target - anim) * 0.32f;
                    if (Math.Abs(target - anim) < 0.012f)
                    {
                        anim = target;
                        tick.Stop();
                    }
                    Invalidate();
                };
            }

            protected override bool ShowFocusCues => false;
            protected override void OnMouseDown(MouseEventArgs e) { Value = !Value; Focus(); }

            static Color Mix(Color a, Color b, float t) => Color.FromArgb(
                (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(FaceBack);

                // iOS keeps a hairline ring on the off track
                using (var track = new SolidBrush(Mix(OffTrack, IosGreen, anim)))
                using (var p = RoundedPath(new Rectangle(0, S(1), Width, Height - S(2)), (Height - S(2)) / 2))
                    g.FillPath(track, p);
                if (anim < 0.05f)
                    using (var ring = new Pen(Color.FromArgb(90, 120, 120, 126), 1f))
                    using (var rp = RoundedPath(new Rectangle(S(1), S(2), Width - S(2), Height - S(4)), (Height - S(4)) / 2))
                        g.DrawPath(ring, rp);

                int d = Height - S(8);
                int x = S(4) + (int)Math.Round(anim * (Width - d - S(8)));
                using var shadow = new SolidBrush(Color.FromArgb(70, 0, 0, 0));
                g.FillEllipse(shadow, x + S(1), S(5), d, d);
                using var knob = new SolidBrush(Color.White);
                g.FillEllipse(knob, x, S(4), d, d);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) tick.Dispose();
                base.Dispose(disposing);
            }
        }

        // caption … [−] value [+], the iOS stepper cell. Click the keys, or
        // turn the wheel over the row; the owning card clips the corners.
        sealed class StepperRow : Control
        {
            readonly string caption, unit;
            Func<int, string>? label;   // optional value formatter (half-points and friends)
            readonly int min, max, step;
            readonly Func<int> get; readonly Action<int> set; readonly Action? after;
            int pressSide;   // −1 minus, +1 plus, 0 none

            public StepperRow(string caption, int min, int max, int step, string unit,
                Func<int> get, Action<int> set, Action after, Func<int, string>? label = null)
            {
                this.caption = caption; this.min = min; this.max = max; this.step = step;
                this.unit = unit; this.get = get; this.set = set;
                this.after = after; this.label = label;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.OptimizedDoubleBuffer, true);
                Height = Math.Max(RowH, TxtH(caption, FCap) + S(14));
                Cursor = Cursors.Hand;
                TabStop = false;
            }

            int Bd => S(26);
            Rectangle PlusRect() => new(Width - S(16) - Bd, (Height - Bd) / 2, Bd, Bd);
            Rectangle ValRect()
            {
                var p = PlusRect();
                return new Rectangle(p.X - S(8) - S(62), 0, S(62), Height);
            }
            Rectangle MinusRect()
            {
                var v = ValRect();
                return new Rectangle(v.X - S(8) - Bd, (Height - Bd) / 2, Bd, Bd);
            }

            void Bump(int dir)
            {
                int v = Math.Clamp(get() + dir * step, min, max);
                if (v == get()) return;
                set(v);
                after?.Invoke();
                Invalidate();
                Parent?.Invalidate();
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                if (PlusRect().Contains(e.Location)) pressSide = 1;
                else if (MinusRect().Contains(e.Location)) pressSide = -1;
                Invalidate();
            }
            protected override void OnMouseUp(MouseEventArgs e)
            {
                int side = pressSide;
                pressSide = 0; Invalidate();
                if (side != 0) Bump(side);
                else if (ValRect().Contains(e.Location)) { }
            }
            protected override void OnMouseLeave(EventArgs e) { pressSide = 0; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnMouseWheel(MouseEventArgs e) { Bump(e.Delta > 0 ? 1 : -1); }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var clip = RoundedPath(new Rectangle(0, -Top, Parent!.Width, Parent.Height), CardRad))
                {
                    g.SetClip(clip);
                    g.Clear(GlassBack);
                    using var back = new SolidBrush(CardBack);
                    g.FillRectangle(back, ClientRectangle);
                }
                if (Top > 0)
                    using (var sep = new Pen(SepLine, 1f))
                        g.DrawLine(sep, S(16), 0, Width, 0);

                int capH = TxtH(caption, FCap);
                TextRenderer.DrawText(g, caption, FCap,
                    new Rectangle(S(16), (Height - capH) / 2, Width - S(16) * 4, capH), InkWhite,
                    TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);

                string v = label != null ? label(get()) : $"{get()} {unit}";
                var vf = CachedFont("Segoe UI", 10F, FontStyle.Bold);
                TextRenderer.DrawText(g, v, vf, ValRect(), InkGray,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

                DrawKey(g, MinusRect(), pressSide == -1, plus: false);
                DrawKey(g, PlusRect(), pressSide == 1, plus: true);
            }

            void DrawKey(Graphics g, Rectangle r, bool down, bool plus)
            {
                using (var b = new SolidBrush(down ? Color.FromArgb(64, 64, 68) : Color.FromArgb(52, 52, 57)))
                    g.FillEllipse(b, r);
                using var pen = new Pen(Color.White, Math.Max(1.6f, S(2)))
                { StartCap = LineCap.Round, EndCap = LineCap.Round };
                int cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2, a = S(6);
                g.DrawLine(pen, cx - a, cy, cx + a, cy);
                if (plus) g.DrawLine(pen, cx, cy - a, cx, cy + a);
            }
        }

        // A mini screen edge with the island hanging off it, redrawn straight
        // from the live values: the honest sales pitch for both shape pages.
        sealed class ShapePreview : Control
        {
            readonly Func<(int w, int h, int r)> dims;
            readonly Func<string> caption;
            readonly bool pill;
            readonly int baseW, baseH;
            // Live top-edge flare so the preview draws what the island will
            // draw. Null = straight sides (every existing call site unaffected).
            readonly Func<int>? shoulder;
            readonly Func<int>? shoulderY;
            readonly Func<int>? slim;
            readonly Func<int>? curve;

            public ShapePreview(Func<(int, int, int)> dims, Func<string> caption, bool pill,
                int baseW = 0, int baseH = 0, Func<int>? shoulder = null, Func<int>? shoulderY = null,
                Func<int>? slim = null, Func<int>? curve = null)
            {
                this.dims = dims; this.caption = caption; this.pill = pill;
                this.baseW = baseW; this.baseH = baseH;
                this.shoulder = shoulder; this.shoulderY = shoulderY; this.slim = slim; this.curve = curve;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.OptimizedDoubleBuffer, true);
                BackColor = GlassBack;
                TabStop = false;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(GlassBack);

                // faint "desktop" glow so the black silhouette reads
                using (var desk = new LinearGradientBrush(new Rectangle(0, S(8), Width, Height - S(8)),
                           Color.FromArgb(18, 26, 40), Color.FromArgb(10, 12, 18), LinearGradientMode.Vertical))
                    g.FillRectangle(desk, 0, S(8), Width, Height - S(8) - S(18));
                // the screen edge itself
                using (var edge = new SolidBrush(Color.FromArgb(3, 3, 4)))
                    g.FillRectangle(edge, 0, 0, Width, S(8));
                using (var lit = new Pen(Color.FromArgb(40, 255, 255, 255), 1f))
                    g.DrawLine(lit, 0, S(8), Width, S(8));

                var (w, h, r) = dims();
                int dw = Math.Max(S(20), S(w)), dh = Math.Max(S(14), S(h));
                double k;
                if (!pill && baseW > 0 && baseH > 0)
                {
                    // Honest fixed scale: one designed pixel stays one preview
                    // pixel-ratio forever, so the width knob widens and the
                    // height knob deepens — never one editing the other. The
                    // dashed ghost is the card's 100% designed outline.
                    k = Math.Min((Width - 2 * S(30)) / (double)S(baseW),
                                  (Height - S(46)) / (double)S(baseH));
                }
                else
                {
                    k = Math.Min(1.0, (Width - S(30)) / (double)dw);
                    k = Math.Min(k, (Height - S(36)) / (double)dh);
                    if (pill) k = Math.Min(k, 1.6);       // never cartoon-grow the pill
                }
                dw = (int)(dw * k); dh = (int)(dh * k);
                int dr = Math.Min((int)(S(r) * k), Math.Min(dw, dh) / 2);

                // the 100% ghost sits behind, centred on the same hung-from-edge baseline
                if (!pill && baseW > 0 && baseH > 0)
                {
                    int bw = S(baseW) > 0 ? Math.Max(S(20), (int)(S(baseW) * k)) : 0;
                    int bh = Math.Max(S(14), (int)(S(baseH) * k));
                    int br = Math.Min((int)(S(20) * k), Math.Min(bw, bh) / 2);
                    int bx = (Width - bw) / 2;
                    var ghostPen = new Pen(Color.FromArgb(74, 255, 255, 255), 1f)
                    { DashStyle = DashStyle.Dash };
                    g.DrawPath(ghostPen, Silhouette(bx, S(4), bw, bh, br, 0, 0, 0.5f, 0.47f));
                    ghostPen.Dispose();
                }

                int x = (Width - dw) / 2, top = S(4);
                using var shapeB = new SolidBrush(Color.FromArgb(3, 3, 4));
                int fl = 0, fd = 0, sl = 50, cv = 47;
                try
                {
                    if (shoulder != null) fl = (int)Math.Round(Math.Max(0, shoulder()) * k);
                    if (shoulderY != null) fd = (int)Math.Round(Math.Max(0, shoulderY()) * k);
                    if (slim != null) sl = Math.Clamp(slim(), 0, 100);
                    if (curve != null) cv = Math.Clamp(curve(), 0, 100);
                }
                catch { fl = 0; fd = 0; sl = 50; cv = 47; }   // a preview must never throw
                fl = Math.Min(fl, dw / 3); fd = Math.Min(fd, (int)(dh * 0.40f));
                using var path = Silhouette(x, top, dw, dh, dr, fl, fd, sl / 100f, cv / 100f);
                g.FillPath(shapeB, path);
                using var rim = new Pen(Color.FromArgb(26, 255, 255, 255), 1f);
                var body = new Rectangle(x, top, dw, dh);
                g.DrawRectangle(rim, body.X, body.Y, body.Width - 1, body.Height - 1);

                // content hints so the card reads as "island", not just a blob
                if (!pill && dh > S(60))
                {
                    using var ghost = new SolidBrush(Color.FromArgb(22, 255, 255, 255));
                    g.FillRectangle(ghost, x + dw / 2 - S(26), top + dh - S(16), S(52), S(3));
                    using var art = new SolidBrush(Color.FromArgb(34, 255, 255, 255));
                    using var ap = RoundedPath(new Rectangle(x + S(10), top + dh / 2 - S(10), S(22), S(22)), S(5));
                    g.FillPath(art, ap);
                    g.FillRectangle(ghost, x + S(40), top + dh / 2 - S(5), dw - S(60), S(3));
                    g.FillRectangle(ghost, x + S(40), top + dh / 2 + S(3), (dw - S(60)) / 2, S(3));
                }

                TextRenderer.DrawText(g, caption(), CachedFont("Segoe UI", 8.6F, FontStyle.Regular),
                    new Rectangle(0, Height - S(18), Width, S(16)), InkGray,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }

            // top edge welded to the screen, bottom corners rounded by r
            static GraphicsPath Silhouette(int x, int top, int w, int h, int r, int flare, int depth, float slim, float curve)
            {
                var path = new GraphicsPath();
                if (flare <= 0)
                {
                    // the original straight-sided silhouette, untouched
                    if (r < 2) { path.AddRectangle(new Rectangle(x, top, w, h)); return path; }
                    path.StartFigure();
                    path.AddLine(x, top, x + w, top);
                    path.AddLine(x + w, top, x + w, top + h - r);
                    path.AddArc(x + w - r * 2, top + h - r * 2, r * 2, r * 2, 0, 90);
                    path.AddLine(x + w - r, top + h, x + r, top + h);
                    path.AddArc(x, top + h - r * 2, r * 2, r * 2, 90, 90);
                    path.CloseFigure();
                    return path;
                }
                // Same fractions as Form1.AttachedNotchPath, so what this preview
                // draws is what the island paints: the top edge keeps the full
                // width, the body sits `flare` in from each side, and each
                // shoulder's control x values march strictly inward (W >
                // W-0.15f > W-0.62f > W-f) => no bulge past the edge, no dent,
                // horizontal tangent at the screen edge, then a vertical side.
                float s = Math.Min(flare, w / 3f), dy = Math.Max(1, depth);
                // Same fractions as Form1.ShoulderControls (private there, so
                // duplicated rather than exposed): nearK < farK < 1 keeps the
                // control x's ordered, i.e. the preview shows a flare that can
                // only travel inward, exactly like the real silhouette.
                float q = Math.Clamp(slim, 0f, 1f);
                float nearK = 0.06f + 0.18f * q;
                float farK = 0.34f + 0.53f * q;
                // same far-Y the island's path uses: control HEIGHT only, so the
                // x march (and the no-dent guarantee) is untouched by this knob.
                float farY = 0.10f + 0.85f * Math.Clamp(curve, 0f, 1f);
                float L = x, R = x + w, b = bottom(top, h), rr = Math.Max(1, r);
                path.StartFigure();
                path.AddLine(L, top, R, top);
                path.AddBezier(R, top, R - nearK * s, top, R - farK * s, top + dy * farY, R - s, top + dy);
                path.AddLine(R - s, top + dy, R - s, b - rr);
                path.AddArc(R - s - rr * 2, b - rr * 2, rr * 2, rr * 2, 0, 90);
                path.AddLine(R - s - rr, b, L + s + rr, b);
                path.AddArc(L + s, b - rr * 2, rr * 2, rr * 2, 90, 90);
                path.AddLine(L + s, b - rr, L + s, top + dy);
                path.AddBezier(L + s, top + dy, L + farK * s, top + dy * farY, L + nearK * s, top, L, top);
                path.CloseFigure();
                return path;
            }

            static float bottom(int top, int h) => top + h;
        }

        // rounded pill button — presets, stepper keys. Flat iOS chip look:
        // grey when idle, teal-washed when selected.
        sealed class ChipButton : Control
        {
            bool on, hover2, down2;
            public bool On
            {
                get => on;
                set { on = value; Invalidate(); }
            }
            public ChipButton()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
                BackColor = GlassBack;
                Height = S(30);
                Cursor = Cursors.Hand;
                Font = CachedFont("Segoe UI", 9.2F, FontStyle.Bold);
                TabStop = false;
            }
            public ChipButton(string text, int tag) : this()
            {
                Text = text; Tag = tag;
                AutoWidth();
            }
            public void AutoWidth() =>
                Width = Math.Max(S(34), TextRenderer.MeasureText(Text, Font).Width + S(30));
            protected override void OnMouseEnter(EventArgs e) { hover2 = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { hover2 = down2 = false; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnMouseDown(MouseEventArgs e) { down2 = true; Invalidate(); base.OnMouseDown(e); }
            protected override void OnMouseUp(MouseEventArgs e) { down2 = false; Invalidate(); base.OnMouseUp(e); }
            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(GlassBack);
                var r = new Rectangle(0, 0, Width, Height);
                Color back = down2 ? Color.FromArgb(58, 58, 62)
                    : On ? Color.FromArgb(18, 66, 64)
                    : hover2 ? Color.FromArgb(44, 44, 48) : CardBack;
                using (var b = new SolidBrush(back))
                using (var p = RoundedPath(r, Height / 2)) g.FillPath(b, p);
                if (On)
                    using (var pn = new Pen(TileTeal, 1.4f))
                    using (var pp = RoundedPath(r, Height / 2)) g.DrawPath(pn, pp);
                TextRenderer.DrawText(g, Text, Font, r, On ? Color.FromArgb(90, 220, 212) : InkWhite,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); AutoWidth(); }
        }

        // the seconds dial: a 250° ring you can drag or wheel, big number in
        // the middle. The one control in this window that begs to be touched.
        sealed class DialPanel : Control
        {
            int value = 5;
            bool dragging;
            public event Action<int>? ValueChanged;
            const float StartDegrees = 145f, SweepDegrees = 250f;

            public DialPanel()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.OptimizedDoubleBuffer, true);
                BackColor = GlassBack;
                Cursor = Cursors.Hand;
                TabStop = false;
            }
            public int Value
            {
                get => value;
                set
                {
                    int v = Math.Clamp(value, 1, 600);
                    if (v == this.value) return;
                    this.value = v;
                    Invalidate();
                    ValueChanged?.Invoke(v);
                }
            }
            public void Nudge(int d) => Value = value + d;

            void SetFromAngle(Point p)
            {
                float cx = Width / 2f, cy = Height / 2f;
                double a = Math.Atan2(p.Y - cy, p.X - cx) * 180 / Math.PI;   // -180..180
                double t = (a - StartDegrees + 720) % 360;
                if (t > SweepDegrees) t = t - SweepDegrees < (360 - SweepDegrees) / 2 ? SweepDegrees : 0;
                Value = 1 + (int)Math.Round(t / SweepDegrees * 599);
            }
            protected override void OnMouseDown(MouseEventArgs e) { dragging = true; SetFromAngle(e.Location); Capture = true; }
            protected override void OnMouseMove(MouseEventArgs e)
            {
                if (dragging) SetFromAngle(e.Location);
            }
            protected override void OnMouseUp(MouseEventArgs e) { dragging = false; Capture = false; }
            protected override void OnMouseWheel(MouseEventArgs e)
            {
                Nudge(e.Delta > 0 ? (value >= 300 ? 30 : value >= 60 ? 5 : 1)
                                  : -(value > 300 ? 30 : value > 60 ? 5 : 1));
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(GlassBack);
                int r0 = S(16), wRing = Math.Max(2, S(9));
                var ring = new Rectangle(r0, r0, Width - r0 * 2, Height - r0 * 2);
                using (var ghost = new Pen(Color.FromArgb(46, 46, 50), wRing) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawArc(ghost, ring, StartDegrees, SweepDegrees);
                float frac = (value - 1) / 599f;
                if (frac > 0.003f)
                    using (var lit = new Pen(TileTeal, wRing) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        g.DrawArc(lit, ring, StartDegrees, SweepDegrees * frac);

                // knob at the head of the arc
                double ang = (StartDegrees + SweepDegrees * frac) * Math.PI / 180;
                int kx = (int)(ring.X + ring.Width / 2f + Math.Cos(ang) * ring.Width / 2f);
                int ky = (int)(ring.Y + ring.Height / 2f + Math.Sin(ang) * ring.Height / 2f);
                int kd = S(19);
                using (var ks = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
                    g.FillEllipse(ks, kx - kd / 2 + S(1), ky - kd / 2 + S(1), kd, kd);
                using var knobB = new SolidBrush(Color.White);
                g.FillEllipse(knobB, kx - kd / 2, ky - kd / 2, kd, kd);

                string big = value >= 60 && value % 60 == 0 ? (value / 60).ToString() : value.ToString();
                string unit = value >= 60 && value % 60 == 0 ? "min" : "seconds";
                var bigF = CachedFont("Segoe UI", 30F, FontStyle.Bold);
                int bh = TxtH(big, bigF);
                TextRenderer.DrawText(g, big, bigF,
                    new Rectangle(0, Height / 2 - bh + S(2), Width, bh + S(4)), InkWhite,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.Bottom | TextFormatFlags.NoPadding);
                TextRenderer.DrawText(g, unit, CachedFont("Segoe UI", 8.5F, FontStyle.Bold),
                    new Rectangle(0, Height / 2 + S(4), Width, S(16)), InkFaint,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                TextRenderer.DrawText(g, "1 s", CachedFont("Segoe UI", 7.6F, FontStyle.Regular),
                    new Rectangle(ring.X - S(6), ring.Bottom - S(4), S(40), S(16)), InkFaint,
                    TextFormatFlags.Left | TextFormatFlags.Top);
                TextRenderer.DrawText(g, "600 s", CachedFont("Segoe UI", 7.6F, FontStyle.Regular),
                    new Rectangle(ring.Right - S(46), ring.Bottom - S(4), S(46), S(16)), InkFaint,
                    TextFormatFlags.Right | TextFormatFlags.Top);
            }
        }

        // monochrome glyph vocabulary — copied from the old dialog, two
        // additions (clock, pin) and the knockout ink retuned to the new card.
        static class Glyphs
        {
            static readonly Color Paper = Color.FromArgb(28, 28, 30);

            public static void Draw(Graphics g, string kind, Rectangle box)
            {
                // every glyph is authored in a 19px box; the transform scales
                // and places it, so any dpi gets a centred, proportionate icon
                var saved = g.Save();
                float k = Math.Max(0.8f, box.Width / 19f);
                g.TranslateTransform(box.X, box.Y);
                g.ScaleTransform(k, k);
                var a = new Rectangle(0, 0, 19, 19);
                using var white = new SolidBrush(Color.FromArgb(235, 255, 255, 255));
                using var pen = new Pen(Color.FromArgb(235, 255, 255, 255), 1.6f)
                { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                float cx = a.X + a.Width / 2f, cy = a.Y + a.Height / 2f;

                switch (kind)
                {
                    case "music":
                        g.FillEllipse(white, a.X + 2, a.Bottom - 6, 5, 4);
                        g.FillRectangle(white, a.X + 5.6f, a.Y + 2, 1.6f, a.Height - 7);
                        g.FillEllipse(white, a.Right - 7, a.Bottom - 5, 5, 4);
                        g.FillRectangle(white, a.Right - 1.6f, a.Y + 2, 1.6f, a.Height - 6);
                        g.FillRectangle(white, a.X + 5.6f, a.Y + 2, a.Width - 7, 2.4f);
                        break;
                    case "battery":
                        using (var body = RoundedPathF(new RectangleF(a.X + 1, cy - 4, a.Width - 5, 8), 2.5f))
                            g.DrawPath(pen, body);
                        g.FillRectangle(white, a.Right - 2.4f, cy - 1.6f, 2, 3.2f);
                        g.FillRectangle(white, a.X + 3, cy - 1.8f, (a.Width - 8) * 0.6f, 3.6f);
                        break;
                    case "alert":
                        g.FillPolygon(white, new[]
                        {
                            new PointF(cx, a.Y + 1), new PointF(a.Right - 1, a.Bottom - 2),
                            new PointF(a.X + 1, a.Bottom - 2),
                        });
                        using (var punch = new SolidBrush(Paper))
                        {
                            g.FillRectangle(punch, cx - .9f, a.Y + 6, 1.9f, 4.6f);
                            g.FillRectangle(punch, cx - .9f, a.Bottom - 4.4f, 1.9f, 1.9f);
                        }
                        break;
                    case "sparkle":
                        Star(g, white, cx, cy, 8, 2.6f);
                        Star(g, white, a.X + 1.5f, a.Bottom - 3, 3.4f, 1.2f);
                        break;
                    case "eyewash":
                        g.DrawArc(pen, a.X + 1, cy - 6, a.Width - 2, 12, 35, 110);
                        g.DrawArc(pen, a.X + 1, cy - 6, a.Width - 2, 12, 205, 110);
                        g.FillEllipse(white, cx - 2, cy - 2, 4, 4);
                        g.DrawLine(pen, a.X + .5f, a.Bottom - .5f, a.Right - .5f, a.Y + .5f);
                        break;
                    case "bell":
                        using (var dome = new GraphicsPath())
                        {
                            dome.AddBezier(cx - 5.5f, cy + 3, cx - 5, cy - 5, cx - 3, cy - 6.5f, cx, cy - 6.5f);
                            dome.AddBezier(cx, cy - 6.5f, cx + 3, cy - 6.5f, cx + 5, cy - 5, cx + 5.5f, cy + 3);
                            g.DrawPath(pen, dome);
                        }
                        g.DrawLine(pen, a.X + 1.5f, cy + 3, a.Right - 1.5f, cy + 3);
                        g.FillEllipse(white, cx - 1.3f, cy + 5, 2.6f, 2.6f);
                        break;
                    case "wifi":
                        g.DrawArc(pen, cx - 8, cy - 6, 16, 13, 215, 130);
                        g.DrawArc(pen, cx - 4.5f, cy - 2, 9, 8, 225, 110);
                        g.FillEllipse(white, cx - 1.4f, cy + 5, 2.8f, 2.8f);
                        break;
                    case "device":
                        using (var lp = RoundedPathF(new RectangleF(a.X + 2, cy - 5.5f, 5, 11), 2.2f))
                            g.DrawPath(pen, lp);
                        using (var rp = RoundedPathF(new RectangleF(a.Right - 7, cy - 5.5f, 5, 11), 2.2f))
                            g.DrawPath(pen, rp);
                        g.DrawLine(pen, a.X + 4.5f, cy - 5.5f, a.X + 4.5f, a.Y + 1);
                        g.DrawLine(pen, a.Right - 4.5f, cy - 5.5f, a.Right - 4.5f, a.Y + 1);
                        break;
                    case "sun":
                        g.FillEllipse(white, cx - 3, cy - 3, 6, 6);
                        for (int i = 0; i < 8; i++)
                        {
                            double q = i * Math.PI / 4;
                            g.DrawLine(pen, cx + (float)Math.Cos(q) * 5.4f, cy + (float)Math.Sin(q) * 5.4f,
                                cx + (float)Math.Cos(q) * 8.2f, cy + (float)Math.Sin(q) * 8.2f);
                        }
                        break;
                    case "lens":
                        g.DrawEllipse(pen, a.X + 1, a.Y + 1, a.Width - 7, a.Height - 7);
                        g.DrawLine(pen, cx + 1.6f, cy + 1.6f, a.Right - .5f, a.Bottom - .5f);
                        break;
                    case "cloud":
                        using (var c = new GraphicsPath())
                        {
                            c.AddEllipse(a.X, cy - 1, 8, 8);
                            c.AddEllipse(a.X + 4, cy - 5, 9, 9);
                            c.AddEllipse(a.X + 8, cy - 1, 8, 8);
                            c.AddRectangle(new RectangleF(a.X + 3, cy + 1, a.Width - 8, 4));
                            g.FillPath(white, c);
                        }
                        break;
                    case "key":
                        g.DrawEllipse(pen, a.X + .5f, cy - 4, 8, 8);
                        g.DrawLine(pen, a.X + 8, cy, a.Right - .5f, cy);
                        g.DrawLine(pen, a.Right - 4, cy, a.Right - 4, cy + 4);
                        g.DrawLine(pen, a.Right - .5f, cy, a.Right - .5f, cy + 3);
                        break;
                    case "redirect":
                        g.DrawLine(pen, a.X + 1, a.Y + 1, a.X + 1, cy + 3);
                        g.DrawLine(pen, a.X + 1, cy + 3, a.Right - 5, cy + 3);
                        g.DrawLine(pen, a.Right - 7, cy - 1, a.Right - 1, cy + 3);
                        g.DrawLine(pen, a.Right - 7, cy + 7, a.Right - 1, cy + 3);
                        break;
                    case "pin":
                        g.DrawArc(pen, cx - 5, a.Y + 1, 10, 10, 180, 180);
                        g.DrawLine(pen, cx - 5, a.Y + 6, a.X + 1, a.Bottom - .5f);
                        g.DrawLine(pen, cx + 5, a.Y + 6, a.Right - .5f, a.Bottom - .5f);
                        g.FillEllipse(white, cx - 1.7f, a.Y + 4, 3.4f, 3.4f);
                        break;
                    case "clock":
                        g.DrawEllipse(pen, a.X + 1, a.Y + 1, a.Width - 2, a.Height - 2);
                        g.DrawLine(pen, cx, cy - 4.5f, cx, cy + 1);
                        g.DrawLine(pen, cx, cy, cx + 3.6f, cy + 2.4f);
                        break;
                    case "island":
                        using (var ip = RoundedPathF(new RectangleF(a.X, a.Y, a.Width, a.Height), 5))
                        using (var b = new SolidBrush(Color.FromArgb(4, 4, 6)))
                            g.FillPath(b, ip);
                        break;
                }
                g.Restore(saved);
            }

            static void Star(Graphics g, Brush br, float cx, float cy, float r, float waist)
            {
                g.FillPolygon(br, new[]
                {
                    new PointF(cx, cy - r), new PointF(cx + waist, cy - waist),
                    new PointF(cx + r, cy), new PointF(cx + waist, cy + waist),
                    new PointF(cx, cy + r), new PointF(cx - waist, cy + waist),
                    new PointF(cx - r, cy), new PointF(cx - waist, cy - waist),
                });
            }

            static GraphicsPath RoundedPathF(RectangleF r, float rad)
            {
                float d = Math.Max(2, rad * 2);
                var p = new GraphicsPath();
                p.AddArc(r.X, r.Y, d, d, 180, 90);
                p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                p.CloseFigure();
                return p;
            }
        }

    }
}
