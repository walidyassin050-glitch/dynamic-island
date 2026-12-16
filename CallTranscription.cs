using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Speech.Recognition;
using System.Text;

namespace MyDynamicIsland
{
    // The call card's live transcript strip — your side of the conversation.
    //
    // A desktop app can only ever hear its own microphone: the far side of a
    // WhatsApp/Skype call lives inside that app and Windows does not expose it.
    // So this captures YOU, offline, through the Windows speech recognizer —
    // preferring an Arabic recognizer when the machine has one, English
    // otherwise. A Whisper-class engine doing both sides is a drop-in swap
    // for StartEngine(); the tape, the card growth and the save all stay.
    //
    // The card's height flows through CallTapeHeight() into DecideTargetSize,
    // so the existing spring morph grows it — the tape never animates alone.
    public partial class Form1
    {
        const int TxMaxRows = 4;        // older lines scroll away past this
        const int TxRowH = 16;
        const int TxRowGap = 16;        // rule + breathing above the first row

        bool txActive;
        readonly List<string> txLines = new();
        readonly List<string> txLiveWords = new();
        int txRevealed;
        SpeechRecognitionEngine? txEngine;
        // Assign/detach of the worker-born engine crosses threads: the gate is
        // what keeps a fast Decline from orphaning an engine that was still
        // starting when the card closed.
        readonly object txGate = new();
        float txLevel, txLevelTarget;
        // Rolling voice history for the tape's waveform ribbon (~4 s at the
        // frame-pump cadence). sqrt() on read makes quiet speech visible.
        const int TxHistN = 160;
        readonly float[] txHist = new float[TxHistN];
        int txHistAt, txHistCount;
        DateTime txLastEnergyAt = DateTime.MinValue;
        DateTime txSavedFlashUntil = DateTime.MinValue;
        string txSavedPath = "";
        long txLastTickMs;

        string txHint = ""; DateTime txHintUntil = DateTime.MinValue;
        bool HasTapeUi => txActive || txLines.Count > 0 ||
                          DateTime.Now < txSavedFlashUntil || DateTime.Now < txHintUntil;
        bool TxAnimatingNow => txActive || DateTime.Now < txSavedFlashUntil;

        void BeginCallTape()
        {
            txLines.Clear(); txLiveWords.Clear(); txRevealed = 0;
            System.Array.Clear(txHist, 0, TxHistN); txHistAt = 0; txHistCount = 0;
            txLevel = txLevelTarget = 0f;
            DetachEngine();
            // The card is up — say so immediately — but building a
            // SpeechRecognitionEngine and the mic device open it performs can
            // hold a thread for a solid moment. The tape therefore arms on the
            // audio worker (ComWorker.cs); the UI thread never waits on it.
            txActive = true;
            ComWorker.Post(() =>
            {
            try
            {
                RecognizerInfo? rec = PickRecognizer();
                if (rec == null)
                {
                    txActive = false;
                    // RESPONSIBILITY + FEEDBACK: warn inline, at the moment of
                    // the miss — never pretend silence is success.
                    txHint = "no speech language - add one in Windows Settings > Time & language";
                    txHintUntil = DateTime.Now.AddSeconds(5.5);
                    CueSounds.Play("warn");
                    return;
                }
                var eng = new SpeechRecognitionEngine(rec);
                eng.LoadGrammar(new DictationGrammar());          // free dictation, desktop SDK
                eng.SetInputToDefaultAudioDevice();
                eng.EmulateRecognizeCompleted += (_, e) => { };
                eng.SpeechRecognized += (_, e) =>
                {
                    string t = (e.Result?.Text ?? "").Trim();
                    if (t.Length == 0) return;
                    lock (txLines)
                    {
                        txLiveWords.Add(t);
                        while (txLiveWords.Count > 28) txLiveWords.RemoveAt(0);
                        txRevealed = Math.Min(txRevealed, txLiveWords.Count);
                    }
                    txLevelTarget = Math.Min(1f, txLevelTarget + 0.35f);
                    txLastEnergyAt = DateTime.Now;
                    QueueTapeRefresh();
                };
                // System.Speech exposes no raw energy event — the honest
                // heartbeat it does give: the meter pulses on hypothesised and
                // recognised speech and decays in the tick between words.
                eng.SpeechHypothesized += (_, e) =>
                {
                    txLevelTarget = 0.85f; txLastEnergyAt = DateTime.Now;
                };
                eng.RecognizeAsync(RecognizeMode.Multiple);
                lock (txGate)
                {
                    if (!txActive)          // declined while we were starting
                    {
                        try { eng.Dispose(); } catch { }
                        return;
                    }
                    txEngine = eng;
                }
            }
            catch
            {
                DetachEngine();
                txActive = false;
            }
            });
        }

        void DetachEngine()
        {
            SpeechRecognitionEngine? e;
            lock (txGate) { e = txEngine; txEngine = null; }
            if (e == null) return;
            // Dispose stops recognition — and WAITS for it. Off the pump.
            ComWorker.Post(() => { try { e.Dispose(); } catch { } });
        }

        static RecognizerInfo? PickRecognizer()
        {
            var all = SpeechRecognitionEngine.InstalledRecognizers();
            RecognizerInfo? english = null;
            foreach (RecognizerInfo r in all)
            {
                string lang = r.Culture.TwoLetterISOLanguageName;
                if (lang.Equals("ar", StringComparison.OrdinalIgnoreCase)) return r;
                if (lang.Equals("en", StringComparison.OrdinalIgnoreCase) && english == null) english = r;
            }
            return english ?? (all.Count > 0 ? all[0] : null);
        }

        void QueueTapeRefresh()
        { try { BeginInvoke(new Action(RefreshVisual)); } catch { } }

        // The tape's share of the call card. 0 → DrawCallOverlay falls back to
        // the original centred layout, pixel-for-pixel, engine or no engine.
        int CallTapeHeight()
        {
            if (!callExpanded) return 0;   // the banner stage has no tape; the
                                            // green circle transfers to the card that does
            if (!HasTapeUi) return 0;
            int rows;
            lock (txLines)
                rows = txLines.Count + (txLiveWords.Count > 0 ? 1 : 0);
            if (rows == 0) rows = 1;                     // the listening hint row
            // +42: 22 px ribbon + 10 gap + 10 pad (the old +10 had no room
            // for anything but text — the meter lived in a corner). The saved
            // chip floats above the ribbon, so while the flash is up the band
            // grows by its own height — otherwise 3+ transcript lines and the
            // chip would overlap (the spring morphs the extra 26 px cleanly).
            int extra = DateTime.Now < txSavedFlashUntil ? 26 : 0;
            return TxRowGap + Math.Clamp(rows, 1, TxMaxRows) * TxRowH + 42 + extra;
        }

        // Driven by AnimationTick: reveals words at a conversational pace,
        // decays the level between energy events, asks for repaints live.
        void CallTapeTick()
        {
            long now = Environment.TickCount64;
            if (txLastTickMs == 0) { txLastTickMs = now; return; }
            float dt = Math.Clamp((now - txLastTickMs) / 16.7f, 0.2f, 4f);
            txLastTickMs = now;
            bool animating = false;

            lock (txLines)
            {
                if (txLiveWords.Count > 0 && txRevealed < txLiveWords.Count)
                {
                    txRevealed = Math.Min(txLiveWords.Count, txRevealed + Math.Max(1, (int)Math.Round(dt * 0.85f)));
                    animating = true;
                }
            }
            if ((DateTime.Now - txLastEnergyAt).TotalMilliseconds > 140)
                txLevelTarget *= Math.Clamp(1f - 0.12f * dt, 0.5f, 0.95f);
            float before = txLevel;
            txLevel += (txLevelTarget - txLevel) * Math.Clamp(0.22f * dt, 0f, 1f);
            if (Math.Abs(txLevel - before) > 0.004f) animating = true;
            txHist[txHistAt] = txLevel;
            txHistAt = (txHistAt + 1) % TxHistN;
            if (txHistCount < TxHistN) txHistCount++;

            if (animating || DateTime.Now < txSavedFlashUntil) RefreshVisual();
        }

        void EndCallTape()
        {
            bool had = HasTapeUi;
            txActive = false;
            DetachEngine();
            if (!had) return;

            string body; int count;
            lock (txLines)
            {
                if (txLiveWords.Count > 0 && txRevealed > 0)
                {
                    txLines.Add(string.Join(" ", txLiveWords.GetRange(0, Math.Min(txRevealed, txLiveWords.Count))));
                    txLiveWords.Clear(); txRevealed = 0;
                }
                count = txLines.Count;
                var sb = new StringBuilder();
                sb.AppendLine("MyDynamicIsland — call transcript (your side)")
                  .Append("caller: ").AppendLine(string.IsNullOrWhiteSpace(callerName) ? "Unknown" : callerName)
                  .AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm")).AppendLine();
                foreach (string l in txLines) sb.AppendLine("me: " + l);
                body = sb.ToString();
                txLines.Clear();
            }

            if (count == 0) { txSavedFlashUntil = DateTime.MinValue; return; }
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "MyDynamicIsland", "transcripts");
                Directory.CreateDirectory(dir);
                txSavedPath = Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd-HHmmss") + "-me.txt");
                File.WriteAllText(txSavedPath, body);
            }
            catch { txSavedPath = ""; }
            txSavedFlashUntil = DateTime.Now.AddSeconds(1.9);
        }

        // Bottom band of the call card: hairline rule, up to four scrolled
        // lines with the live one at the bottom carrying a pulsing caret, and
        // a nine-step mic meter glowing along the right edge.
        void DrawCallTape(Graphics g, int w, int h)
        {
            int bandTop = callSize.Height;
            const int ribbonH = 22;
            int ribbonY = h - ribbonH - 10;
            // the tape is its own slab — the kit's "default" stop — floating
            // beneath the caller row instead of a bare hairline division
            Theme.Inset(g, new Rectangle(10, bandTop + 2, Math.Max(24, w - 20),
                Math.Max(36, h - bandTop - 6)), 14, "default");
            bool saved = DateTime.Now < txSavedFlashUntil;

            using (var rule = new Pen(Theme.Hair(20), 1f))
                g.DrawLine(rule, 16, bandTop + 5, w - 16, bandTop + 5);

            List<string> done; string live;
            lock (txLines)
            {
                done = new List<string>(txLines);
                live = txRevealed > 0 ? string.Join(" ", txLiveWords.GetRange(0, Math.Min(txRevealed, txLiveWords.Count))) : "";
            }
            bool hint = done.Count == 0 && live.Length == 0;
            if (hint && txActive)
            {
                float pulse2 = 0.5f + 0.5f * (float)Math.Sin(DateTime.Now.Ticks / 9000.0);
                using (var ear = new SolidBrush(Color.FromArgb((int)(90 + 120 * pulse2), 64, 216, 200)))
                    g.FillEllipse(ear, 16, bandTop + TxRowGap + 4, 6, 6);
                TextRenderer.DrawText(g, "listening \u2014 your side of the call, offline",
                    CachedFont("Segoe UI", 8.6F, FontStyle.Italic),
                    new Rectangle(30, bandTop + TxRowGap - 2, w - 60, 18),
                    Color.FromArgb(122, 124, 134), TextFormatFlags.NoPadding);
            }

            if (!hint)
            {
                var tail = new List<string>();
                if (live.Length > 0) tail.Add("\x1" + live);
                for (int k = done.Count - 1; k >= 0 && tail.Count < TxMaxRows; k--) tail.Add(done[k]);

                // Lines stack upward from just above the ribbon. The old "me"
                // label is gone: the accent bullet (which breathes with the
                // live level on the newest line) carries the speaker identity.
                int y = ribbonY - 8 - (saved ? 26 : 0);
                for (int t = 0; t < tail.Count; t++)
                {
                    string raw = tail[t];
                    bool isLive = raw.StartsWith("\u0001", StringComparison.Ordinal);
                    string text = isLive ? raw.Substring(1) : raw;
                    y -= TxRowH;
                    var font = isLive ? CachedFont("Segoe UI", 9.5F, FontStyle.Bold)
                                      : CachedFont("Segoe UI", 8.6F, FontStyle.Regular);
                    bool rtl = IsRtl(text);
                    var flags = TextFormatFlags.NoPadding | TextFormatFlags.Left |
                                TextFormatFlags.SingleLine |
                                (rtl ? TextFormatFlags.RightToLeft | TextFormatFlags.Right : (TextFormatFlags)0);
                    // bullet — teal, alpha rides the live meter while speaking
                    int aa = isLive ? (int)(150 + 105 * Math.Clamp(txLevel * 2.2f, 0f, 1f)) : 120;
                    using (var dot = new SolidBrush(Color.FromArgb(aa, 64, 216, 200)))
                        g.FillEllipse(dot, 16, y + (TxRowH - (isLive ? 6 : 5)) / 2, isLive ? 6 : 5, isLive ? 6 : 5);
                    TextRenderer.DrawText(g, text, font,
                        new Rectangle(30, y, Math.Max(20, w - 30 - 24), TxRowH),
                        isLive ? Color.FromArgb(242, 243, 248) : Color.FromArgb(154, 157, 168),
                        flags);
                }
            }

            // ===== the voice ribbon: sqrt-scaled envelope of the last ~4 s,
            // mirrored around its axis, teal gradient fill + crisp top edge,
            // decaying to nothing at the left. Replaces the LED ladder. =====
            DrawTapeRibbon(g, 16, ribbonY, Math.Max(40, w - 32), ribbonH);

            if (!txActive && DateTime.Now < txHintUntil)
            {
                var hf = CachedFont("Segoe UI", 8.5F, FontStyle.Bold);
                Size hsz = TextRenderer.MeasureText(txHint, hf);
                var hpill = new Rectangle((w - hsz.Width) / 2 - 9, ribbonY - 34, hsz.Width + 18, hsz.Height + 4);
                using var hp = RoundedRectangle(hpill, (hpill.Height - 2) / 2);
                using (var hb = new SolidBrush(Color.FromArgb(236, 32, 22, 12)))
                    g.FillPath(hb, hp);
                using (var he = new Pen(Color.FromArgb(150, 255, 159, 10), 1f))
                    g.DrawPath(he, hp);
                TextRenderer.DrawText(g, txHint, hf, hpill, Color.FromArgb(255, 200, 60),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            if (saved)
            {
                string msg = txSavedPath.Length > 0
                    ? "\u2713  saved \u00b7 " + Path.GetFileName(txSavedPath) : "transcript captured";
                var f = CachedFont("Segoe UI", 8.5F, FontStyle.Bold);
                Size sz = TextRenderer.MeasureText(g, msg, f, new Size(600, 20),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                var pill = new Rectangle((w - sz.Width) / 2 - 10, ribbonY - 34, sz.Width + 20, sz.Height + 6);
                using (var pb = new SolidBrush(Color.FromArgb(20, 64, 216, 200)))
                using (var pp = RoundedRectangle(pill, pill.Height / 2))
                    g.FillPath(pb, pp);
                using (var pe = new Pen(Color.FromArgb(150, 64, 216, 200), 1f))
                using (var pp = RoundedRectangle(pill, pill.Height / 2))
                    g.DrawPath(pe, pp);
                TextRenderer.DrawText(g, msg, f, pill, Color.FromArgb(126, 236, 224),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }

        void DrawTapeRibbon(Graphics g, int x, int y, int w, int hgt)
        {
            float mid = y + hgt / 2f;
            int n = Math.Max(2, Math.Min(txHistCount, w));
            if (txHistCount < 2) return;

            var top = new PointF[n];
            var bot = new PointF[n];
            for (int i = 0; i < n; i++)
            {
                int idx = (txHistAt - n + i + TxHistN * 2) % TxHistN;
                float v = (float)Math.Sqrt(Math.Clamp(txHist[idx], 0f, 1f));
                // fade the oldest third toward the axis so the ribbon "grows"
                float age = i / (float)n;
                v *= age < 0.35f ? age / 0.35f : 1f;
                float px = x + w * (i / (float)(n - 1));
                top[i] = new PointF(px, mid - v * (hgt / 2f - 1f));
                bot[i] = new PointF(px, mid + v * (hgt / 2f - 1f));
            }

            using (var axis = new Pen(Theme.Hair(22), 1f))
                g.DrawLine(axis, x, mid, x + w, mid);

            var poly = new PointF[2 * n];
            for (int i = 0; i < n; i++) poly[i] = top[i];
            for (int i = 0; i < n; i++) poly[n + i] = bot[n - 1 - i];
            using (var fillP = new GraphicsPath())
            {
                fillP.AddPolygon(poly);
                using var wash = new LinearGradientBrush(new Rectangle(0, (int)y, 1, hgt),
                    Color.FromArgb(165, 64, 216, 200), Color.FromArgb(88, 43, 160, 212), 90f);
                g.FillPath(wash, fillP);
            }
            using var edge = new Pen(Color.FromArgb(205, 96, 232, 218), 1.4f)
            { LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
            g.DrawLines(edge, top);
        }
    }
}
