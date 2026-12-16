using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace MyDynamicIsland
{
    public sealed class AppSettings
    {
        private static readonly string SettingsDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MyDynamicIsland");
        private static readonly string SettingsPath = Path.Combine(SettingsDirectory, "settings.json");

        public bool MediaActivity { get; set; } = true;
        public bool BatteryActivity { get; set; } = true;
        public bool LowBatteryAlerts { get; set; } = true;
        public bool WindowsNotifications { get; set; } = true;
        public bool NetworkChanges { get; set; } = true;
        public bool DeviceChanges { get; set; } = true;
        public bool BrightnessChanges { get; set; } = true;
        public bool WelcomeGreeting { get; set; } = true;

        // ISSUE #4: flips true on the very first launch — until then the
        // island never auto-hides and the welcome tour shows itself once.
        public bool FirstRunDone { get; set; } = false;

        // Auto-hide: after this many seconds of nobody touching/hovering the
        // island and nothing on screen (popups, announcements, open card),
        // the notch slides up past the screen edge until only a 2px sliver
        // remains. Reaching the top edge over its slot brings it back at
        // once, as does any event the island wants to show.
        public bool AutoHide { get; set; } = true;
        // ISSUE #4: five seconds hid the island from brand-new users before they
        // ever learned it existed. First launch also gets a ten-minute
        // no-hide grace (Form1); this is the standing default after that.
        public int AutoHideSeconds { get; set; } = 30;

        // Location privacy. When on (default), weather may use Windows' own
        // location service first, and an HTTPS IP approximation as fallback.
        // When off, ONLY the manually typed city below is ever used — the
        // app sends no location anywhere. Nothing is ever stored from the
        // automatic sources: coordinates live in memory for one forecast
        // request and die with the process.
        public bool AllowAutoLocation { get; set; } = true;

        // ── island geometry — every number here is editable in Settings ──
        // Collapsed = the resting pill; Expanded = the cards it grows into.
        // Collapsed size is in pixels; expanded size is a percentage scale
        // over each card's designed size, so no page ever breaks its layout.
        // Corners are the bottom-radius of the notch silhouette, per state.
        public int IslandWidthCollapsed { get; set; } = 283;    // px, 190-460
        public int IslandHeightCollapsed { get; set; } = 46;    // px, 30-70
        public int IslandWidthExpanded { get; set; } = 100;     // %, 80-160
        public int IslandHeightExpanded { get; set; } = 100;    // %, 70-180
        public int IslandCornerCollapsed { get; set; } = 7;     // px, 0-30
        public int IslandCornerExpanded { get; set; } = 20;     // px, 2-60

        // ── top-edge shoulder flare — "the island grows out of the screen" ──
        // ShoulderPx: how far the MAIN BODY sits in from each side while the
        //   connection at the very top edge keeps the FULL window width. 0 =
        //   the old straight-sided box.
        // ShoulderDepthPx: how deep that flare curve runs before it merges into
        //   the vertical body sides.
        // ShoulderExpandedPx: the same flare once a card is open (0 keeps cards
        //   square-shouldered; the blend in Form1 rides it in as the shape grows).
        public int IslandShoulderPx { get; set; } = 16;            // px, 0-60 (resting pill)
        public int IslandShoulderDepthPx { get; set; } = 18;       // px, 0-40
        public int IslandShoulderExpandedPx { get; set; } = 0;     // px, 0-60 (open cards)
        // How much of the shoulder's narrowing is done by the time the curve is
        // halfway down. 0 = bold wing (tapers at the very bottom), 100 = slim
        // wing (tapers right away, lightest look). 50 reproduces the geometry
        // first shipped. It changes the SHAPE of the shoulder, not its size, so
        // the flare width and depth stay exactly where you set them.
        public int IslandShoulderSlimPct { get; set; } = 50;       // %, 0-100
        // INWARD CURVATURE of the shoulder: how deep down the curve is still
        // bowing before it settles onto the body side. 0 % = the wing reaches the
        // body almost at once (nearly a straight diagonal, minimal cup); 100 % =
        // the curve holds near the screen edge for most of its depth and then
        // sweeps in (deepest concave wing). It moves the curve's CONTROL HEIGHT
        // only, never its x order, so a dent or a reversal is not reachable.
        public int IslandShoulderCurvePct { get; set; } = 47;      // %, 0-100 (47 = first-shipped look)

        public static int ClampWidthCollapsed(int v) => Math.Clamp(v, 190, 460);
        public static int ClampHeightCollapsed(int v) => Math.Clamp(v, 30, 70);
        public static int ClampWidthExpanded(int v) => Math.Clamp(v, 80, 160);
        public static int ClampHeightExpanded(int v) => Math.Clamp(v, 70, 180);
        public static int ClampCornerCollapsed(int v) => Math.Max(0, Math.Min(v, 30));
        // The live path additionally caps a flare at a third of the shape's
        // width, so a big value on a narrow pill stops growing instead of
        // eating the body.
        public static int ClampShoulder(int v) => Math.Clamp(v, 0, 60);
        public static int ClampShoulderDepth(int v) => Math.Clamp(v, 0, 40);
        public static int ClampShoulderSlim(int v) => Math.Clamp(v, 0, 100);
        public static int ClampShoulderCurve(int v) => Math.Clamp(v, 0, 100);
        public static int ClampCornerExpanded(int v) => Math.Clamp(v, 2, 60);

        public static int ClampGlassStop(int v)
        {
            // nearest of the five named stops (clear..prominent) to any typed value
            int[] stops = { 1, 3, 4, 6, 9 };
            int best = 4, bd = int.MaxValue;
            foreach (int s in stops) { int d = Math.Abs(s - v); if (d < bd) { bd = d; best = s; } }
            return best;
        }
        public static int ClampWashPct(int v) => Math.Clamp(v, 0, 200);
        public static int ClampFloatOffset(int v) => Math.Clamp(v, 0, 60);

        // ── lyrics panel tuning — editable live in Settings, no rebuild ──
        public int LyricHeaderPx { get; set; } = 31;
        public int LyricRowPx { get; set; } = 50;
        public int LyricGapPx { get; set; } = 10;
        public float LyricBigPtF { get; set; } = 15.0F;
        public float LyricSidePtF { get; set; } = 9.5F;
        public int LyricHandoffMsV { get; set; } = 720;
        public int LyricRisePxV { get; set; } = 14;
        public string LyricMotionV { get; set; } = "rise";   // rise|drift|fade|slide|instant

        // Animations on/off + global speed (50 = floaty slow-mo … 200 = snappy).
        public bool AnimationsEnabled { get; set; } = true;
        public int AnimationSpeedPct { get; set; } = 100;
        public static int ClampMotionSpeedPct(int v) => Math.Clamp(v, 50, 200);

        // The island's MATERIAL — two looks, applied live from
        // Settings → Island → Island look:
        //   black — the original opaque midnight glass.
        //   blur  — "Frost": tinted see-through graphite glass, crisp top
        //           light line, dark outline, floating shadow.
        // (Retired white/glass values settle onto frost so old configs never
        //  select a material that no longer exists. The swatch preview and
        //  the radios speak to this switch only.)
        public string IslandTheme { get; set; } = "black";

        // ── how the island attaches to the screen ──
        // notch    : welded to the top edge, with the shoulder flare (editable
        //            dials live on the shape page).
        // island   : also welded, but SQUARE-SEAM - the sides run straight up
        //            into the screen edge, no flare.
        // floating : detached, like the iOS Dynamic Island floats over the
        //            wallpaper: a rounded capsule with margin on all four sides
        //            and its own soft shadow.
        public string IslandStyle { get; set; } = "notch";

        // ── GEMINI ASSISTANT (phase 1) ── the model id and the switch live in
        // the json; the API KEY never does — GeminiKeyInput is a transient
        // paste-through consumed by ApplyNewSettings and parked in the DPAPI
        // blob by GeminiAuth. Default ON: with no key stored the island simply
        // keeps the known browser behaviour until one is pasted.
        public bool AssistantEnabled { get; set; } = true;
        public string GeminiModel { get; set; } = "gemini-3.8-flash";
        // apps the user already said "always allow" to (comma list) —
        // open_application skips the confirm card for these ONLY.
        public string TrustedApps { get; set; } = "";
        [System.Text.Json.Serialization.JsonIgnore]
        public string GeminiKeyInput { get; set; } = "";

        // ── the glass and the light: now adjustable, not hardcoded ──
        // GlassTint  1..9  frost SEE-THROUGH-NESS (1 = you read the desktop
        //            straight through it, 9 = near-solid graphite). 4 = before.
        // WashStrength 0..200 % of the coloured CLOUD under the top edge.
        // WashThick    0..200 % how far that cloud reaches down the body.
        // Hairline     0..200 % of the crisp light LINE ON the top edge (0 = off).
        public int GlassTint { get; set; } = 4;          // stop, 1-9
        public int WashStrength { get; set; } = 100;     // %, 0-200
        public int WashThick { get; set; } = 100;        // %, 0-200
        public int HairlinePct { get; set; } = 100;      // %, 0-200

        // FLOATING only: how far the capsule hangs below the screen's top edge,
        // in the same pixel space as the pill width/height. The window grows by
        // this much so every drawing row moves down with the glass - nothing is
        // measured off the screen edge while the shape floats.
        public int FloatOffsetPx { get; set; } = 14;      // px, 0-60

        // The FLOATING pill owns its collapsed dimensions instead of borrowing
        // the welded geometry (user ask: size it freely, independent per style).
        // Defaults equal the factory welded pair, so a first switch to floating
        // changes nothing until the new dials are moved. Form1's CollapsedW/H
        // are the only place they are read, and only while style == floating.
        public int FloatPillW { get; set; } = 283;        // px, 190-460
        public int FloatPillH { get; set; } = 46;         // px, 30-70

        // How ROUND the floating capsule's corners are, as a percentage of the
        // full stadium (100 = today's iOS-like pill: radius = half the height;
        // lower = softer-rounding slab). One source feeds the glass path, the
        // rim, the timeline ring and every clip, so the shape always agrees.
        public int FloatCornerPct { get; set; } = 100;    // %, 15-100
        public static int ClampFloatCorner(int v) => Math.Clamp(v, 15, 100);

        public static string ClampStyle(string v) => v switch
        {
            "floating" => "floating",
            "island" => "island",
            _ => "notch",                      // default = the look you tuned
        };
        public static string ClampTheme(string v) => v switch
        {
            "blur" or "white" or "glass" => "blur",
            _ => "black",
        };

        public static int ClampLyricHeader(int v) => Math.Clamp(v, 20, 70);
        public static int ClampLyricRow(int v) => Math.Clamp(v, 30, 90);
        public static int ClampLyricGap(int v) => Math.Clamp(v, 0, 30);
        public static float ClampLyricBigPt(float v) => Math.Clamp(v, 6F, 30F);
        public static float ClampLyricSidePt(float v) => Math.Clamp(v, 6F, 16F);
        public static int ClampLyricHandoff(int v) => Math.Clamp(v, 0, 2000);
        public static int ClampLyricRise(int v) => Math.Clamp(v, 0, 30);
        public static string ClampLyricMotion(string v) => v switch
        {
            "rise" or "drift" or "fade" or "slide" or "instant" => v,
            _ => "rise",
        };

        // ═════════════════════════════════════════════════════════════════
        // THE ASK-URL GATE. An ask template ends up handed to the shell
        // (Process.Start with UseShellExecute), and ShellExecute happily runs
        // "C:\...\cmd.exe /c start" or opens a file:// path just as glad as it
        // opens a web page. So a template is only ever stored, loaded, or
        // executed if it parses as an ABSOLUTE http/https URL. Anything else —
        // bare exe, UNC, file:, javascript:, garbage — settles onto the
        // built-in default. This mirrors the allowlist already applied to the
        // Spotify redirect (SpotifyCredentialsUsable), which is why the same
        // care belongs here.
        // ═════════════════════════════════════════════════════════════════
        public const string DefaultAskUrl = "https://www.google.com/search?q={query}&udm=50";

        public static bool IsWebUrlTemplate(string? template)
        {
            string t = (template ?? "").Trim();
            if (t.Length == 0 || t.Length > 2_000) return false;
            if (t.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0) return false;
            if (!Uri.TryCreate(t, UriKind.Absolute, out Uri? u)) return false;
            return u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps;
        }

        public static string SafeAskUrl(string? template) =>
            IsWebUrlTemplate(template) ? (template ?? "").Trim() : DefaultAskUrl;

        // A {query} template is also a string the Settings list shows and the
        // notch menu builds.click handlers read, so the list itself gets a
        // hard ceiling — a hand-written settings.json must not be able to ask
        // the UI for ten thousand rows.
        public const int MaxAiPresets = 40;
        public const int MaxCallRules = 60;


        // "Ask anything" deep link: {query} is replaced by the typed words
        // percent-encoded. Default opens Google's AI Mode; swap to
        // https://chatgpt.com/?q={query} , https://www.copilot.microsoft.com/?q={query} ,
        // https://www.perplexity.ai/?q={query} ... - anything that takes a search URL.
        public string AiAskUrl { get; set; } = DefaultAskUrl;

        // The agents "Ask with..." offers on the island and the engine list in
        // Settings. This IS the user's list now — add, remove, rename it all
        // from Settings → Intelligence → Ask engine; the notch and the island
        // read exactly these pairs and nothing else. {query} takes the words.
        public sealed class AiPreset
        {
            public string Name { get; set; } = "";
            public string Url { get; set; } = "";
        }

        public static List<AiPreset> DefaultAiPresets() => new()
        {
            new AiPreset { Name = "Google AI Mode", Url = "https://www.google.com/search?q={query}&udm=50" },
            new AiPreset { Name = "ChatGPT",        Url = "https://chatgpt.com/?q={query}" },
            new AiPreset { Name = "Gemini",         Url = "https://gemini.google.com/?q={query}" },
            new AiPreset { Name = "Claude",         Url = "https://claude.ai/new?q={query}" },
        };

        public List<AiPreset> AiPresets { get; set; } = DefaultAiPresets();

        public List<AiPreset> AiPresetsOrDefault()
        {
            var list = AiPresets ?? new List<AiPreset>();
            list.RemoveAll(p => p == null ||
                string.IsNullOrWhiteSpace(p.Name) || !p.Url.Contains("{query}", StringComparison.Ordinal) ||
                !IsWebUrlTemplate(p.Url));
            return list.Count > 0 ? list : DefaultAiPresets();
        }

        // Today-page weather. Blank = approximate from the public IP; a city
        // name (e.g. "Algiers") is resolved exactly through Open-Meteo's
        // geocoder and wins over the IP — VPNs and distant ISP gateways make
        // IP guessing wrong, this setting makes it deliberate.
        public string WeatherCity { get; set; } = "";

        // --- Spotify "Playing Next" ---
        // A Client ID is not a secret: it only names YOUR application, and
        // because this app is distributed as a plain exe, the authorization
        // code exchange that keeps it usable is locked to one exact redirect
        // URI. That is why the two values below have to be a matched pair: the
        // URI you register in the dashboard and the one written here must be
        // byte-identical, or Spotify refuses the exchange and nothing loads.
        // For a public release: paste YOUR registered (public) Client ID
        // once here. A Client ID is an identifier, not a secret — the PKCE
        // exchange below is what keeps it safe — so committing it is the
        // design Spotify expects for desktop apps. Every user then connects
        // with one click on the queue; the field in Settings stays as the
        // escape hatch for anyone who registers their own app.
        public const string EmbeddedSpotifyClientId = "27b76f34eb4a4ed4ac3d40e88c08c65e";
        public string SpotifyClientId { get; set; } = EmbeddedSpotifyClientId;

        // Defaults to the canonical IPv4 loopback form. `localhost` also works
        // but resolves to ::1 first, which is a second thing that can go wrong,
        // so the default deliberately avoids relying on the hosts file.
        public string SpotifyRedirectUri { get; set; } = DefaultSpotifyRedirect;

        public const string DefaultSpotifyRedirect = "http://127.0.0.1:54123/callback";

        // True only when the saved values could actually complete a handshake:
        // a Client ID (not the placeholder text), a loopback redirect, and a
        // non-privileged port.
        public bool SpotifyCredentialsUsable()
        {
            string id = (SpotifyClientId ?? "").Trim();
            if (id.Length < 16 || id.Replace("-", "").Length != id.Length) return false;
            if (!Uri.TryCreate((SpotifyRedirectUri ?? "").Trim(), UriKind.Absolute, out Uri? u))
                return false;
            if (!string.Equals(u.Scheme, "http", StringComparison.OrdinalIgnoreCase)) return false;
            if (!(u.Host == "127.0.0.1" || string.Equals(u.Host, "localhost",
                    StringComparison.OrdinalIgnoreCase))) return false;
            return !u.IsDefaultPort && u.Port > 1024;
        }

        // The line the settings window shows when what is typed in cannot work.
        public string SpotifyCredentialProblem()
        {
            string id = (SpotifyClientId ?? "").Trim();
            if (id.Length == 0) return "No client ID yet.";
            if (id.Contains(" ", StringComparison.Ordinal))
                return "Remove the spaces — copy only the Key from the app page.";
            if (id.Length < 16) return "A Spotify Client ID is 32 characters.";

            string raw = (SpotifyRedirectUri ?? "").Trim();
            if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? u))
                return "The redirect isn't a URL: " + raw;
            if (!string.Equals(u.Scheme, "http", StringComparison.OrdinalIgnoreCase))
                return "The redirect must start with http://";
            if (!(u.Host == "127.0.0.1" || string.Equals(u.Host, "localhost",
                    StringComparison.OrdinalIgnoreCase)))
                return "The redirect host must be 127.0.0.1 or localhost";
            if (u.IsDefaultPort)
                return "The redirect needs an explicit port, e.g. " + DefaultSpotifyRedirect;
            if (u.Port <= 1024)
                return "Ports below 1025 need admin rights to listen on.";
            return "";
        }

        // call detection — see CallWatcher.cs; empty rules = standard list
        public bool SoundCues { get; set; } = true;
        public bool CallsAutoDetect { get; set; } = true;
        public bool CallDetectNotifications { get; set; } = true;
        public List<string> CallRules { get; set; } = new();

        // One validation pass for everything that arrives from disk. Until now
        // every scalar was made safe at its READ site by convention (Form1
        // re-clamps geometry, painters clamp colors) — true, but a convention
        // is not a boundary, and the two values that were never convention-
        // checked are exactly the two that get executed: AiAskUrl and the
        // preset URLs. This makes the model itself trustworthy the moment it
        // is deserialized, so any new consumer inherits the guarantee.
        private void GuardLoaded()
        {
            IslandWidthCollapsed = ClampWidthCollapsed(IslandWidthCollapsed);
            IslandHeightCollapsed = ClampHeightCollapsed(IslandHeightCollapsed);
            IslandWidthExpanded = ClampWidthExpanded(IslandWidthExpanded);
            IslandHeightExpanded = ClampHeightExpanded(IslandHeightExpanded);
            IslandCornerCollapsed = ClampCornerCollapsed(IslandCornerCollapsed);
            IslandCornerExpanded = ClampCornerExpanded(IslandCornerExpanded);
            IslandShoulderPx = ClampShoulder(IslandShoulderPx);
            IslandShoulderDepthPx = ClampShoulderDepth(IslandShoulderDepthPx);
            IslandShoulderExpandedPx = ClampShoulder(IslandShoulderExpandedPx);
            IslandShoulderSlimPct = ClampShoulderSlim(IslandShoulderSlimPct);
            IslandShoulderCurvePct = ClampShoulderCurve(IslandShoulderCurvePct);
            GlassTint = ClampGlassStop(Math.Clamp(GlassTint, 1, 9));
            WashStrength = ClampWashPct(WashStrength);
            WashThick = ClampWashPct(WashThick);
            HairlinePct = ClampWashPct(HairlinePct);
            FloatOffsetPx = ClampFloatOffset(FloatOffsetPx);
            FloatPillW = ClampWidthCollapsed(FloatPillW);     // floating-only size,
            FloatPillH = ClampHeightCollapsed(FloatPillH);    // same honest bounds
            FloatCornerPct = ClampFloatCorner(FloatCornerPct);
            AnimationSpeedPct = ClampMotionSpeedPct(AnimationSpeedPct);

            LyricHeaderPx = ClampLyricHeader(LyricHeaderPx);
            LyricRowPx = ClampLyricRow(LyricRowPx);
            LyricGapPx = ClampLyricGap(LyricGapPx);
            LyricBigPtF = ClampLyricBigPt(
                float.IsFinite(LyricBigPtF) ? LyricBigPtF : 15.0F);
            LyricSidePtF = ClampLyricSidePt(
                float.IsFinite(LyricSidePtF) ? LyricSidePtF : 9.5F);
            LyricHandoffMsV = ClampLyricHandoff(LyricHandoffMsV);
            LyricRisePxV = ClampLyricRise(LyricRisePxV);
            LyricMotionV = ClampLyricMotion(LyricMotionV);

            IslandTheme = ClampTheme(IslandTheme);
            IslandStyle = ClampStyle(IslandStyle);
            GeminiModel = ClampGeminiModel(GeminiModel);
            TrustedApps = (TrustedApps ?? "").Trim();
            if (TrustedApps.Length > 320) TrustedApps = TrustedApps[..320];

            // Gemini model id: a short token that goes into an SDK call path —
            // keep it to letters/digits/dot/dash/underscore, blank -> default.
            // Never a URL or a path, so a hand-edited json can't steer anything.
            // (USER-QUALITY PASS: dashboard names typed the human way — "Gemini
            // 3.5 Flash Lite" — are NORMALIZED to the api id shape
            // "gemini-3.5-flash-lite" instead of being silently reset, which
            // made the box appear to snap back to the default on reopen.)
            static string ClampGeminiModel(string v)
            {
                v = (v ?? "").Trim().ToLowerInvariant();
                v = v.Replace(' ', '-');
                while (v.Contains("--", StringComparison.Ordinal))
                    v = v.Replace("--", "-");
                v = v.Trim('-', ' ');
                if (v.Length == 0 || v.Length > 64) return "gemini-3.8-flash";
                foreach (char ch in v)
                    if (!(char.IsLetterOrDigit(ch) || ch == '-' || ch == '.' || ch == '_'))
                        return "gemini-3.8-flash";
                return v;
            }

            // Strings that reach an executor or a text field.
            AiAskUrl = SafeAskUrl(AiAskUrl);
            WeatherCity = (WeatherCity ?? "").Trim();
            if (WeatherCity.Length > 120) WeatherCity = WeatherCity[..120];
            SpotifyClientId = (SpotifyClientId ?? "").Trim();
            SpotifyRedirectUri = (SpotifyRedirectUri ?? "").Trim();

            // Lists: capped, blank-stripped, length-limited before they ever
            // reach a control factory or a per-tick scan.
            if (AiPresets == null) AiPresets = DefaultAiPresets();
            AiPresets.RemoveAll(p => p == null);
            if (AiPresets.Count > MaxAiPresets) AiPresets = AiPresets.GetRange(0, MaxAiPresets);
            foreach (AiPreset p in AiPresets)
            {
                p.Name = (p.Name ?? "").Trim();
                if (p.Name.Length > 80) p.Name = p.Name[..80];
                p.Url = (p.Url ?? "").Trim();
            }
            AiPresets.RemoveAll(p => !IsWebUrlTemplate(p.Url) ||
                !p.Url.Contains("{query}", StringComparison.Ordinal) || p.Name.Length == 0);

            if (CallRules == null) CallRules = new();
            CallRules.RemoveAll(string.IsNullOrEmpty);
            if (CallRules.Count > MaxCallRules) CallRules = CallRules.GetRange(0, MaxCallRules);
            for (int i = 0; i < CallRules.Count; i++)
            {
                string r = (CallRules[i] ?? "").Trim();
                CallRules[i] = r.Length > 80 ? r[..80] : r;
            }
            CallRules.RemoveAll(r => r.Length == 0);
        }

        public static AppSettings Load()
        {
            try
            {
                if (!File.Exists(SettingsPath)) return new AppSettings();
                AppSettings s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath))
                    ?? new AppSettings();
                s.GuardLoaded();
                return s;
            }
            catch
            {
                return new AppSettings();
            }
        }

        // ApplyRequested hands the SAME object SettingsForm collected, and
        // other writers may touch the file while the island runs. Calling the
        // guard again costs microseconds and keeps every consumer's trust.
        public void Sanitize() => GuardLoaded();

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(SettingsDirectory);
                File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this,
                    new JsonSerializerOptions { WriteIndented = true }));
            }
            catch
            {
            }
        }
    }
}
