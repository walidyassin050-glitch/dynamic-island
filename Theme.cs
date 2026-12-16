using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Win32;
using System.Drawing.Drawing2D;

namespace MyDynamicIsland
{
    // Two materials, each doing what a GDI layered surface can do WELL:
    //
    //  black — the shipped midnight glass: opaque, welded, quiet rim.
    //  frost — TINTED TRANSPARENCY per the reference chips: the desktop
    //          reads through (body at ~60%), a crisp thin light rides ONLY
    //          the top edge (a hard rim catching light, tapering within a
    //          few px), the lower half sits flatter and deeper, dark outline
    //          + bright rim do the separation, drop shadow does the depth.
    //
    // What frost deliberately DOESN'T fake: backdrop blur (no capture — the
    // hide-to-grab dance flickered), broad white waterfalls, or per-panel
    // plates for media/queue/lyrics (they ride the card flat, by request).
    internal static class Theme
    {
        public const string Black = "black", Blur = "blur";

        public static string Name { get; private set; } = Black;
        public static void Set(string name)
        {
            Name = name == Blur ? Blur : Black;
            if (Name == Blur) PrimeWash();
        }
        public static bool Frosted => Name == Blur;

        // ════════════════════════════════════════════════════════════════
        // THE GLASS DIALS — the two looks you asked to be editable:
        //   FROST   = how see-through the tinted body is (GlassStop)
        //   CLOUD   = the light that pools under the top edge (its colour
        //             strength, its thickness, and the hard hairline above it)
        // Defaults compute back to the exact numbers previously hardcoded, so
        // an untouched install is pixel-identical to before these existed.
        // Set from Form1 on boot and on every Save (ApplyMaterialSettings).
        // ════════════════════════════════════════════════════════════════
        public static int GlassStop = 4;        // 1..9 · 4 = today (body 152/170)
        public static int WashStrength = 100;   // 0..200 % · the coloured cloud
        public static int WashThick = 100;      // 0..200 % · how far it reaches down
        public static int Hairline = 100;       // 0..200 % · the hard light line at y=0
        public const int DefaultGlassStop = 4;

        // One scale per family: 1.00 at the default stop.
        // Anchored so the DEFAULT stop (4) reproduces the original hardcoded
        // veil exactly: 0.62 + 0.095*4 = 1.000. Higher stop = more solid glass,
        // lower = more see-through; the plates clamp at 255.
        private static float GlassScale => 0.62f + 0.095f * Math.Clamp(GlassStop, 1, 9);
        private static float WashScale => Math.Clamp(WashStrength, 0, 200) / 100f;
        private static float ThickScale => Math.Clamp(WashThick, 0, 200) / 100f;
        private static float HairScale => Math.Clamp(Hairline, 0, 200) / 100f;
        private static int Al(int baseAlpha, float k)
            => Math.Clamp((int)Math.Round(baseAlpha * k), 0, 255);

        // The one question every painter asks.
        public static Color Text => Color.FromArgb(245, 245, 247);
        public static Color Text2 => Color.FromArgb(190, 190, 198);
        public static Color Sub => Color.FromArgb(150, 150, 158);
        public static Color Faint => Color.FromArgb(118, 118, 126);
        public static Color ControlInk => Color.White;
        // Placards sit ON the OLED-black body: they were tuned for the old
        // grey-blue midnight. Kept distinct enough to read as surfaces, but
        // deep enough that the card still reads BLACK between them (Nusa:
        // plates whisper, they never glow grey).
        public static Color Surface => Color.FromArgb(26, 26, 30);
        public static Color Surface2 => Color.FromArgb(22, 22, 26);
        public static Color Track => Color.FromArgb(64, 64, 70);
        public static Color Hair(int a) => Color.FromArgb(a, 255, 255, 255);
        public static Color OnGlass(int a) => Color.FromArgb(a, 255, 255, 255);
        public static Color Veil(int a) => Color.FromArgb(a, 0, 0, 0);   // pure-black veil: no blue cast on the OLED body
        public static Color A(int a, Color c) => Color.FromArgb(Math.Clamp(a, 0, 255), c.R, c.G, c.B);
        // Midnight wears NO rim. The pale edge-light is a glass trick — it's
        // what reads as the "white outline" hugging the whole island (collapsed
        // AND expanded, since one silhouette rim pass runs every frame). For
        // the pure-black OLED look the user asked for, the midnight rim drops
        // to fully transparent so the body's own #000000 meets the wallpaper
        // directly. Frost is untouched: it needs the rim to separate its
        // see-through glass from the desktop.
        public static Color RimTop => Frosted ? Color.FromArgb(72, 226, 236, 252) : Color.FromArgb(0, 214, 222, 240);
        public static Color RimBot => Frosted ? Color.FromArgb(18, 190, 204, 230) : Color.FromArgb(0, 214, 222, 240);
        public static Color Contrast(Color c) => c;

        // Weather keeps its sky wash ONLY on midnight — frost stays honestly
        // tinted and lets the desktop be the scenery, not a painted sky.
        public static bool SkyOK => !Frosted;
        // Edge fades are a trick of opaque surfaces: over a see-through body
        // they'd darken the glass itself, so frost gets clean hard clips.
        public static bool UseEdgeFade => !Frosted;
        public static Color FadeColor => Color.FromArgb(255, 0, 0, 0);

        // Body gradient for the frosted state.
        // frost body: the stop slides both plates together toward opaque
        static Color VeilTop => Color.FromArgb(Al(152, GlassScale), 27, 32, 45);
        static Color VeilBot => Color.FromArgb(Al(170, GlassScale), 8, 10, 16);

        // The wash hue is NOT fixed anymore: it samples the picture that is
        // actually behind the island — the desktop wallpaper itself, from the
        // same registry path the system uses — takes the average of the strip
        // under the notch, and lets the glass wear that colour. The copper in
        // the reference photo becomes whatever photo YOU have on right now;
        // it also self-refreshes (cheaply: every 45 s, off-thread, and on
        // material switch) so changing the wallpaper re-tints the island.
        private static readonly Color WashCopper = Color.FromArgb(166, 104, 87);
        private static volatile int washLiveArgb = WashCopper.ToArgb();
        private static volatile int artWashArgb;   // album-accent override

        // The wash IS the waveform's colour: while cover art drives the
        // accent, the glass wears a brightened copy of it; with no artwork
        // we fall back to the live wallpaper sampler.
        public static void SetWashAccent(Color? c)
        {
            if (c == null) { artWashArgb = 0; return; }
            static int m(int v) => Math.Min(236, v + (255 - v) * 34 / 100);
            artWashArgb = Color.FromArgb(m(c.Value.R), m(c.Value.G), m(c.Value.B)).ToArgb();
        }
        private static DateTime washDueAt = DateTime.MinValue;
        private static string washSeen = "";

        static void RefreshWash()
        {
            if (DateTime.Now < washDueAt) return;
            washDueAt = DateTime.Now.AddSeconds(45);
            _ = Task.Run(() =>
            {
                try
                {
                    string path = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop")?
                        .GetValue("Wallpaper") as string ?? "";
                    Color? c = null;
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    {
                        if (path != washSeen) { washSeen = path; c = SampleWallpaper(path); }
                        else c = SampleWallpaper(path);   // cheap: it is a small downsample, run it
                    }
                    else
                    {
                        c = SolidDesktopColor();
                    }
                    if (c is { } cc && (cc.R | cc.G | cc.B) != 0)
                        washLiveArgb = cc.ToArgb();
                }
                catch { }
            });
        }

        public static void PrimeWash() => washDueAt = DateTime.MinValue;

        // The 44%-wide strip under the top edge is exactly what the island
        // covers — average THAT, not the whole image.
        static Color? SampleWallpaper(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var img = Image.FromStream(fs);
                int sx = (int)(img.Width * 0.28), sw = (int)(img.Width * 0.44);
                int sy = 0, sh = Math.Max(8, (int)(img.Height * 0.16));
                using var small = new Bitmap(24, 8);
                using (var g = Graphics.FromImage(small))
                    g.DrawImage(img, new Rectangle(0, 0, 24, 8), new Rectangle(sx, sy, sw, sh), GraphicsUnit.Pixel);
                long r = 0, gg = 0, b = 0; int n = 0;
                for (int y = 0; y < 8; y++) for (int x = 0; x < 24; x++)
                { var p = small.GetPixel(x, y); r += p.R; gg += p.G; b += p.B; n++; }
                return Lift(Saturate(Color.FromArgb((int)(r / n), (int)(gg / n), (int)(b / n))));
            }
            catch { return null; }
        }

        static Color? SolidDesktopColor()
        {
            try
            {
                var v = (string?)Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors")?.GetValue("Background") ?? "";
                var parts = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 && int.TryParse(parts[0], out int r) && int.TryParse(parts[1], out int g) && int.TryParse(parts[2], out int b))
                    return Lift(Saturate(Color.FromArgb(r, g, b)));
            }
            catch { }
            return null;
        }

        // A flat average reads muddy; push it toward its own hue and up in
        // brightness until it works as LIGHT, not as paint.
        static Color Saturate(Color c)
        {
            int mx = Math.Max((int)c.R, Math.Max((int)c.G, Math.Max((int)c.B, 1)));
            return Color.FromArgb((int)(c.R * (0.55f + 0.45f * c.R / mx)),
                                  (int)(c.G * (0.55f + 0.45f * c.G / mx)),
                                  (int)(c.B * (0.55f + 0.45f * c.B / mx)));
        }
        static Color Lift(Color c)
        {
            int r = c.R, g = c.G, b = c.B;
            int lum = (r + g + b) / 3;
            int k = 150 - lum;                      // aim for a bright light band
            if (k > 0) { r = Math.Min(255, r + k); g = Math.Min(255, g + k); b = Math.Min(255, b + k); }
            return Color.FromArgb((byte)r, (byte)g, (byte)b);
        }

        public static void PaintBody(Graphics g, GraphicsPath path, Rectangle bounds, int rx, int ry)
        {
            Region? old = g.Clip;
            if (Frosted)
            {
                using var lg = new LinearGradientBrush(bounds, VeilTop, VeilBot, LinearGradientMode.Vertical);
                g.FillPath(lg, path);
                g.SetClip(path, CombineMode.Replace);   // NOTHING paints beyond the border
                TopLight(g, bounds);
                g.Clip = old;
            }
            else
            {
                // OLED black (Nusa benchmark): the old top stop (16,18,27)
                // was a visible dark BLUE-GREY — the "washed-out black" the
                // comparison to Nusa exposed. This is a whisper of a grade
                // only: (6,6,9) at the very top easing to PURE #000000 by
                // the belly, so the surface reads genuinely black while the
                // faintest lift plus the rim still define the shape.
                using var fill = new LinearGradientBrush(bounds,
                    Color.FromArgb(6, 6, 9), Color.FromArgb(0, 0, 0), LinearGradientMode.Vertical);
                g.FillPath(fill, path);
            }
        }

        // The reference's lighting, tamed: ONE crisp hairline riding the very
        // top edge, then a gentle light wash that gives up within the top
        // fifth of the body (the softness asked for — minus the old waterfall
        // — minus anything outside the shape, which is what square-faded the
        // bottom corners). A whisper of shade closes the bottom edge.
        static void TopLight(Graphics g, Rectangle b)
        {
            // the hairline is pure light, so it rides Hairline % alone; at 0 %
            // it is simply absent (the shape still reads, the glass just stops
            // catching the edge)
            using var lit = new SolidBrush(Color.FromArgb(Al(88, HairScale), 255, 255, 255));
            if (HairScale > 0.01f) g.FillRectangle(lit, 0, 0, b.Width, 1.5f);
            int wash = Math.Max(6, (int)(Math.Max(18, b.Height / 5) * ThickScale));
            int washA = Al(52, WashScale);
            if (washA > 0)
            {
                RefreshWash();                        // time-gated; never blocks paint
                var warm = Color.FromArgb(artWashArgb != 0 ? artWashArgb : washLiveArgb);
                using (var lg = new LinearGradientBrush(new Rectangle(0, 0, b.Width, wash),
                           Color.FromArgb(washA, warm), Color.FromArgb(0, warm), 90f))
                    g.FillRectangle(lg, 0, 0, b.Width, wash);
            }
            using var bot = new Pen(Color.FromArgb(70, 0, 0, 0), 1.5f);
            g.DrawLine(bot, 0, b.Height - 1f, b.Width, b.Height - 1f);
        }

        // iOS-27 lesson: the darker outline is what keeps tinted glass
        // legible on plain wallpapers; frost wears both rings.
        public static void EdgeOutline(Graphics g, GraphicsPath silhouette)
        {
            if (!Frosted) return;
            try
            {
                var st = g.Save();
                g.SetClip(silhouette, CombineMode.Replace);   // strokes only bite inward
                using var dark = new Pen(Color.FromArgb(120, 6, 8, 12), 2f);
                g.DrawPath(dark, silhouette);
                g.Restore(st);
            }
            catch { }
        }

        // Reference transport button: NO rim at all — a glass disc whose edge
        // is defined purely by opacity against what lies under it: 1% top,
        // 4% bottom — the dialled-in values.
        public static void GlassDot(Graphics g, Rectangle r, float lift, bool solid = false)
        {
            if (solid)
            {
                using var gb = new SolidBrush(Color.FromArgb(52, 199, 89));
                g.FillEllipse(gb, r);
                return;
            }
            Color top = Color.FromArgb((int)(255 * (0.01f + lift)), 255, 255, 255);
            Color bot = Color.FromArgb((int)(255 * (0.04f + lift)), 235, 243, 255);
            using var lg = new LinearGradientBrush(r, top, bot, LinearGradientMode.Vertical);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.FillEllipse(lg, r);
        }

        // Floating input panels (ask field, reply well) stay plates — media,
        // queue and lyrics deliberately DON'T use this; the user asked them
        // flat on the card like midnight.
        public static void Inset(Graphics g, Rectangle r, int radius, string variant)
        {
            if (r.Width < 6 || r.Height < 6) return;
            float fillA, rimA;
            switch (variant)
            {
                case "ultra-clear": fillA = .07f; rimA = .10f; break;
                case "clear":       fillA = .10f; rimA = .16f; break;
                case "tinted":      fillA = .30f; rimA = .30f; break;
                case "prominent":   fillA = .44f; rimA = .55f; break;
                default:            fillA = .15f; rimA = .22f; break;
            }
            Color fill1, fill2, edge;
            if (Frosted)
            {   // a plate of thicker glass over the lens
                fill1 = Color.FromArgb((int)(255 * (fillA + .18f)), 255, 255, 255);
                fill2 = Color.FromArgb((int)(255 * (fillA + .04f)), 235, 244, 255);
                edge = Color.FromArgb((int)(255 * (rimA * .9f)), 158, 172, 198);
            }
            else
            {   // midnight: whisper-quiet, behaviour unchanged
                fill1 = Color.FromArgb((int)(255 * (fillA * .38f)), 255, 255, 255);
                fill2 = Color.FromArgb((int)(255 * (fillA * .15f)), 255, 255, 255);
                edge = Color.FromArgb((int)(255 * (rimA * .22f)), 255, 255, 255);
            }
            using var path = Rounded(r, radius);
            using (var lg = new LinearGradientBrush(r, fill1, fill2, LinearGradientMode.Vertical))
                g.FillPath(lg, path);
            var state = g.Save();
            g.SetClip(path, CombineMode.Replace);
            int band = Math.Max(6, r.Height / 3);
            using (var up = new LinearGradientBrush(new Rectangle(r.X, r.Y, r.Width, band),
                       Color.FromArgb((int)(255 * rimA * .42f), 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f))
                g.FillRectangle(up, r.X, r.Y, r.Width, band);
            using var dn = new SolidBrush(Color.FromArgb((int)(255 * rimA * .10f), 10, 14, 26));
            g.FillRectangle(dn, r.X, r.Bottom - 2, r.Width, 2);
            g.Restore(state);
            using var edgePen = new Pen(edge, 1f);
            g.DrawPath(edgePen, path);
        }

        static GraphicsPath Rounded(Rectangle r, int rad)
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
    }
}
