My Dynamic Island
A desktop-first Windows 10/11 island inspired by the macOS notch experience. The pure-black silhouette flows from the top screen edge and expands into focused cards — media, a real chat surface for the AURE assistant, live translation, screen capture, weather, a zoomable calendar, and live activities for downloads and notifications.

Current version: v1.3.0 — grab MyDynamicIsland.exe from Releases. One self-contained file: no install, no admin rights, no .NET download.

What's new in v1.3.0
AURE — the ask card became a chat. Ask from the notch; answers stream inside the same card (question pills right, replies left, history scrolls up with the wheel — your next question types itself in the live bar without closing anything). Copying an answer is one tap on the copy pill.
Translate panel. Round 文A button on the ask bar unfolds (macOS-genie style, from the button itself) into a two-well translator: source text left, result right, spread-out language pills with an in-card pick list, iOS-blue selected state, live N / 800 counter. Powered by your Gemini key.
See the screen. Press Ctrl+Alt+Space while the island is open: it photographs the monitor under your cursor (downscaled, RAM-only), reads it, and offers copy text / translate / what-is-this actions on the spot. Pressed while hidden, the same key just summons the island.
Calendar that travels through time. The planner page swipes (drag sideways or two-finger flick) between day ⇄ month ⇄ year views, with ‹ › arrows to move through months and years. No more being trapped in the current month.
iCal agenda without MSIX. Settings → Calendar feed — paste your private https .ics URL and today's events (with recurrence!) appear on the Today card; events that carry a link get a join › chip.
Automatic model lanes. Congested Gemini lane? The island rides it out and, only when needed, slides to the best working model for that one answer — your saved id stays in charge next time.
Fullscreen awareness. Games and fullscreen video now silently out-rank the island; it steps back and returns ~1 s after you leave.
Still there: the resting pill + hover peek, live volume/brightness on the pill, download live-activity (yours and your browsers'), quiet toast cards, auto-hide with a summon sliver, sound cues, per-monitor DPI (now up to 250 %).
Making it a real Windows app — the whole walkthrough
The plain exe is by design — but Windows gives an app identity (a package), and identity

unlocks what a loose file simply cannot reach: the real notification listener, the

calendar store, system location, a Start-menu tile, and a proper

Apps & features entry with an uninstaller. Any one of the three routes below makes

the island real. A is the one-click path, B the shareable path, C the classic

installer path.

Prerequisites (once, ~5 minutes)
Windows 10 (1809+) or 11, x64.

For routes B (and to build at all): the .NET 8 SDK and the Windows 10/11 SDK (in the Visual Studio Installer → Individual components → check a Windows 11 SDK —

it carries makeappx.exe + signtool.exe). Route C additionally wants

Inno Setup 6 (jrsoftware.org).

Developer Mode ON: Settings → System → For developers → Developer Mode. Needed for the loose/unsigned registration steps; safe to switch off again after install.

Route A — one click, from inside the app (loose package)
1.
Run MyDynamicIsland.exe (from Releases, or publish-app.bat output) — plain exe start.

2.
Settings → System → “Make the island a real Windows app” — or run register-app.ps1 in an admin-free terminal. This registers the msix-package\staging\

folder as a loose package: real identity, no .msix, no certificate to buy.

3.
The app exits; relaunch it from the Start menu tile (“My Dynamic Island”). Identity only exists for launches of the registered package — this step matters.

4.
Confirm success: Settings → System shows notification access Allowed (instead of “unavailable in this build”), and the Today agenda can read Windows' appointment store

even with no iCal link set. Location and the calendar prompts work as normal Windows dialogs.

5.
Updating later: rebuild (publish-app.bat) → press the same button again. Loose packages re-register in place, so an update is one click with no version bookkeeping.

6.
Removing: Settings → Apps & features → My Dynamic Island → Uninstall, or Get-AppxPackage *dynamicisland* | Remove-AppxPackage in PowerShell.

Troubleshooting: 0x80073CF9 → Developer Mode is off; 0x80073CF6/-73CFF → Windows SDK

missing or the staging folder was moved away from AppxManifest.xml (keep git's layout);

paths with apostrophes are handled via out-of-band variables (run the script from the repo root).

Route B — a real signed MSIX (shareable package)
1.
publish-app.bat — builds Published\MyDynamicIsland.exe, the package payload.

2.
powershell -ExecutionPolicy Bypass -File msix\make-msix.ps1 -Sign The script: copies the exe into msix-package\staging\, stamps the identity version

(-Version 1.3.0.0 by default), packs with makeappx, creates (first run) a

self-signed code-signing cert CN=Dynamic Island Dev, and signs + timestamps the

package. Private material (mdi-dev.pfx) and build output never enter git.

3.
Distribute MyDynamicIsland.msix + mdi-dev.cer (never the .pfx). On each target PC: run msix\trust-cert.bat once — it puts the cert where Windows trusts packages —

then double-click the .msix → Install. (Alternative on a dev box: Developer Mode

without the trust step.)

4.
Launch from the Start tile. Everything route A checks, checks the same way here; Windows Update-style in-place upgrade works by installing the newer .msix over it.

5.
Uninstall: Apps & features → My Dynamic Island → Uninstall.

6.
Going public: replace the self-signed cert with a purchased OV/EV code-signing certificate (Azure Trusted Signing works for hobby projects too) and use the same

signtool call from make-msix.ps1; SmartScreen respects it once reputation accrues.

Route C — classic installer (installed, but no identity)
1.
Install Inno Setup 6, then run ISCC.exe installer\dynamic-island.iss → installer\out\dynamic-island-setup-1.3.0.exe.

2.
The setup offers: app folder + Start-menu group, desktop-free by default, an optional “Start the island at Windows sign-in” task (it writes the exact same HKCU Run value

the in-app switch manages), launch-on-finish, and closes the running island cleanly.

3.
Result: a proper Apps & features entry with version and uninstaller. Note: this route alone does not grant package identity — for notifications/calendar APIs, also do A or B.

Which unlocks what
Capability	plain exe	A · loose package	B · MSIX	C · Inno
Media keys, live downloads, volume/brightness HUD, AURE chat, translate, screen capture	✅	✅	✅	✅
Windows notification listener (real toast text + app icons)	👁 toast-watcher fallback	✅	✅	👁 fallback
Calendar appointment store	❌ (works via iCal feed)	✅	✅	❌ (iCal)
System location via Settings consent	best-effort	✅	✅	best-effort
Start tile + Apps & features (uninstall entry)	❌	✅	✅	Apps&features ✓, no tile identity
Install on other PCs	SmartScreen “Run anyway”	needs route B for that	double-click (+trust once, or paid cert)	double-click, unsigned until signed
Security & Privacy
Network footprint — every outbound call, and when it happens:

Endpoint	Why	Only when
generativelanguage.googleapis.com (HTTPS)	AURE answers, translate panel, and the screen-capture read	you asked; captures are downscaled to 1280 px and never stored
api.open-meteo.com (HTTPS)	forecast for the Today page	weather fetch, city known
geocoding-api.open-meteo.com (HTTPS)	typed city → coordinates	you typed a city
api.bigdatacloud.net (HTTPS)	approximate coordinates from IP	auto-location on, no typed city, OS location denied
your iCal URL (HTTPS only)	Today agenda events	typed the feed in Settings; nothing is stored
lrclib.net (HTTPS)	synced lyrics	media track changes, media on
accounts.spotify.com, api.spotify.com (HTTPS)	OAuth PKCE + Playing Next	queue opened with a client id set
https://127.0.0.1:54123/callback	your browser's OAuth return hop, loopback only	during sign-in
api.github.com, github.com	update check + release download	you press tray → Check for updates
No telemetry, no background pings. Location never travels unencrypted; automatic readings are never stored.

What it reads locally: names/sizes of in-flight files in your Downloads folders and the browsers' own download ledger (never contents), the Windows notification stream you opted into, system media sessions, default-audio loopback loudness (visualizer only), the calendar (read-only), and — only on the explicit capture hotkey — one downscaled screenshot of the monitor under your cursor, kept in RAM until the card closes.

What it types: the reply/ask flows only ever send keys to a window re-verified at the instant of typing (foreground must be the same browser window it found, or the words just stay on the clipboard). No blind injection.

Keys: Gemini — DPAPI-encrypted to your Windows account in %LocalAppData%\MyDynamicIsland\gemini.bin, never in settings.json; Spotify (public client id + PKCE) — same protection in spotify-token.json. Settings, notes, tokens and caches all live in AppData, never in the repo.

Build from source
Plain text

dotnet build -c Release          # .NET 8 SDK, Windows 10/11 target (compile-check on Linux: -p:EnableWindowsTargeting=true)
publish-app.bat                  # self-contained single-file exe into Published\
msix\make-msix.ps1 [-Sign]       # the real Windows app (see above)
License
MIT — see LICENSE. Unsigned hobby build; SmartScreen's "More info → Run anyway" dance applies until route B/C with a real certificate.
