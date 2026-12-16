# MyDynamicIsland — audit patch set (2026-11-27)

Patched sources for v1.2.1. Every line was kept in the author's comment voice.
Verification: compiled with `dotnet build` (.NET SDK 8.0.428,
`-p:EnableWindowsTargeting=true`, ref assemblies, compile-only on Linux) —
**0 errors; the only 3 warnings (`restSkip`, `timerWantedPx`,
`lyricCardExtraW`) already exist in the unpatched baseline.** Runtime
behaviour still needs the normal Windows smoke pass (checklist at the bottom).

Per-file unified diffs are in `diffs/`. `MyDynamicIsland.pdb` was left out of
this set on purpose and `*.pdb`/`*.exe` were added to `.gitignore` — a PDB in
the public repo maps your source layout to anyone, and you don't ship it.

---

## SECURITY

### S1 — Ask URLs can no longer be shell commands  (`Form1.cs SubmitAsk`, `AppSettings.cs`, `SettingsForm.cs Collect`)
- Added `AppSettings.IsWebUrlTemplate()` / `SafeAskUrl()`: a template is only
  accepted when it parses as an **absolute http/https URL**; anything else
  (bare exe, `file://`, UNC, multiline junk) settles onto the built-in Google
  default. Same allowlist idea you already wrote for the Spotify redirect.
- `SubmitAsk` runs `AppSettings.SafeAskUrl(appSettings.AiAskUrl)` before
  `Process.Start`.
- `SettingsForm.Collect()` and `Form1.ApplyNewSettings()` pass the snapshot
  through `Sanitize()` (see S5) before it is stored or `Save()`n, and
  `ApplyNewSettings` re-gates `AiAskUrl` itself — three independent gates
  (load, collect, apply) between disk and shell.

### S2 — Keystroke injection is now consent-shaped, not luck-shaped
Both auto-send paths (`SubmitAsk → WaitForBrowserThenSend`,
`TrySendToastReply`) used to `SendKeys` Ctrl+V + ENTER to *whatever was
foreground* after an unchecked delay. Now, before every single keystroke:
- the foreground window must be **the exact expected window at the instant of
  the send** (re-checked after every delay; the `SetForegroundWindow` bool is
  finally consulted — a refused focus fall-backs to "copied, paste with
  Ctrl+V", which is the honest message);
- for the ask flow, the window must belong to a **browser process**
  (`ForegroundIsBrowser`: chrome/msedge/firefox/brave/opera/vivaldi/…);
- for the toast reply flow, **precedence bug fixed** —
  `a || b && c` was `a || (b && c)`, leaving the "display name contains a
  chat app name" arm with no minimum-length floor ("Slackware …", "zoomed…"
  matched). Now: exact match, or a ≥4-char stem contained either way;
- and the found window must still belong to the matched process
  (`GetWindowThreadProcessId` re-check; `Process` objects in that loop are
  now disposed).

### S3 — Media-session AUMID is treated as attacker data  (`Form1.cs OpenSourceApp`)
- `explorer.exe shell:AppsFolder\{aumid}` → `ProcessStartInfo.ArgumentList`
  (one argv entry; quotes/spaces in the value can no longer become extra
  arguments), guarded by `IsPlausibleAumid()` (AUMID charset only).
- The "AUMID is an existing file path" fallback now requires
  `EndsWith(".exe") + Path.IsPathRooted + no quote/control chars`, and runs
  with `UseShellExecute = false` (CreateProcess — no shell parsing of a path
  that literally ends in ".exe", instead of any file the session named).

### S4 — `LooseInstall` can no longer be hijacked by the project path
- The manifest path used to be pasted inside a PowerShell **single-quoted
  literal**: a folder containing `'` closed the quote and ran the rest as
  script. It now travels via `MDI_MANIFEST` **environment variable**, and the
  `-Command` string references only `$env:MDI_MANIFEST`. Args go through
  `ProcessStartInfo.ArgumentList`.
- The `D:\mdi-pkg` mirror-retry only runs when that drive exists, and says so
  when it doesn't (previously it threw and *replaced* the real error text).

### S5 — `AppSettings` now validates itself once, at the boundary  (`AppSettings.cs`)
- `Load()` calls the new `GuardLoaded()` / public `Sanitize()`: every numeric
  is clamped at deserialization (not by per-read-site convention), strings are
  bounded, **lists are capped** (`AiPresets ≤ 40`, `CallRules ≤ 60`, ≤ 80
  chars per item) so a hand-written settings.json cannot ask the Settings UI
  for ten-thousand HWNDs or a per-tick scan for megabytes of substrings, and
  ask URLs go through the S1 gate. `AiPresetsOrDefault()` additionally drops
  non-web URLs.
- `LyricBigPtF/SidePtF` survive `NaN/Inf` (float.IsFinite guard —
  `Math.Clamp(NaN)` returns NaN and `int.NaN` casts were a paint-path trap).
- `Program.cs`: an exception inside `ApplyNewSettings` (the Save handler) is
  logged through the app's own crash logger instead of leaving the settings
  window open, un-saved, with no trace.

## FUNCTIONAL BUGS

### B1 — Windows-notifications toggle lifecycle  (`Form1.cs ApplySettings`, `WindowsNotificationWatcher.cs`, `ToastCatcher`)
- Re-enabling notifications no longer stacks handlers: `Start()` now
  unsubscribes before subscribing to the listener.
- Every toggle-off **disposes the ToastCatcher** and toggling on disposes the
  previous one before creating the new — previously each cycle leaked another
  1.3 s UI-Automation walker, forever.
- `callerAvatar` / `replyAvatar` are disposed when replaced (was: one leaked
  `Bitmap` per incoming call, only cleaned at exit).

### B2 — The typed planner note is no longer thrown away  (`Form1.cs HandlePlannerClick`)
The comment said "save what was typed" while the code cleared
`plannerEditing/plannerText` **before** calling `SelectDayAt`, whose
`if (plannerEditing) CommitDayNote()` was then permanently false. Now the
commit runs first (guarded to editing state, so a tap when not editing can't
blank a saved day).

### B3 — `SoundCues` is a real setting again  (`SettingsForm.cs`, `Form1.cs ApplyNewSettings`)
The "Sound on key moments" switch was rendered from `c0.SoundCues` and then
never collected, never copied, and never applied. `Collect()` carries it
(`SoundCues = soundSw.Value`) and `ApplyNewSettings` copies it; `CueSounds.Enabled`
follows on every save.

### B4 — Threading/ownership fixes in the audio paths  (`Form1.cs`)
- `loopbackCapture` is **published before `StartRecording()`**, the data
  handler reads the format **from `sender`** (was: first callback could parse
  real audio with a hardcoded 48k/float guess), `bandPeaks = stackalloc`
  is now explicitly cleared (`stackalloc` is not zero-filled), field made
  `volatile`.
- `RefreshDefaultAudioDevice`: the documented single owner (ComWorker) is now
  enforced — a UI-thread pluck (`old = device; device = null;`) used to strand
  an already-subscribed `MMDevice` when two refreshes raced. Claim-with-
  `Interlocked.Exchange` + detach + attach happen as one queued worker action.
- `micSync` start/stop race: a generation counter makes a start that lands
  after a stop destroy the capture it built instead of publishing an ownerless
  hot microphone; `micSync`/`micSyncStart` volatile; error-path captures are
  disposed too.
- `NotificationReceived`: `BeginInvoke` wrapped (a WinRT-threadpool throw was
  a process killer) and the decoded icon disposed on the losing race.
- `WM_DEVICECHANGE` handler: the bare `BeginInvoke` inside `WndProc` is
  wrapped like its siblings.
- `hoverTimer` stopped+disposed on close (was a constructor-local ticking into
  a dead form); `quickMenu` disposed.
- `IslandDownload.Finished/Cancelled` are `volatile` like their siblings —
  the watcher timer and the download task set them, the paint thread reads
  them (`Form1.Downloads.cs`).

### B5 — Update path (`Form1.Downloads.cs`) — *noted, not changed*:
`IslandDownloads.Start` uses `FileMode.Create` and truncates an existing
file; the GitHub updater (`CheckGitHubUpdateAsync`) is not wired to an
auto-download, so there is no self-replace surface to break. If you wire the
button later: keep the download to a temp name + `File.Move`, never a running
exe path.

## RENDERING — REVERTED (v2)

v1 of this patch set included render-path "optimizations" (cached DIB composite,
reused fade buffer, cached progress-outline geometry, sky-cache retiming,
binary text-fit, clip-copy disposal). In practice they regressed the island on
real hardware: lag, a white line around the notch, degraded color quality, and
a stuck card on the calendar page.

**Every change that touches pixels, the composite path, or per-frame drawing
has been reverted to your originals, file for file:**

- `Theme.cs` — byte-identical to the original again.
- `Form1.cs` — `RenderLayered`, `RenderLayered`-adjacent helpers,
  `DrawProgressOutline`, `FitOn`, `DrawFadedPop`, `DrawSkyWash` /
  `BuildSkyBitmap`, `TintForApp`, the `DrawWelcome` font probe, and every
  `g.Clip` site match the original. No perf edits remain in any paint path.
- `SettingsForm.cs` — only `Collect()` changed (the `SoundCues` + validation
  fix); the ThemeSwatch clip edits are gone.
- `Form1.Downloads.cs` — only the volatile flag fields remain.

The verification build (`dotnet build`, SDK 8.0.428, EnableWindowsTargeting,
compile-only) passes with 0 errors and the same 3 pre-existing warnings as the
unpatched baseline, and a hunk-by-hunk diff against the originals confirms the
only edits left are the security/logic/lifecycle items above.

**What still stands from the perf list** (no pixel impact): perf.log opt-out
via `MDI_NO_PERF_LOG=1` + size-capped rotation, the loopback format/publish
race fix (waveform values are parsed correctly instead of a fallback guess),
and the disposal/lifetime fixes.

The paint-path optimizations can be retried later — one change at a time,
each validated on your machine before the next. My mistake was bundling them
into a single unverified-on-hardware batch; compile checks cannot catch
compositor regressions.

## Windows smoke-test checklist (v2)

1. Replace the five changed files: `Form1.cs`, `AppSettings.cs`, `SettingsForm.cs`, `Program.cs`, `LooseInstall.cs`, `WindowsNotificationWatcher.cs`, `Form1.Downloads.cs` (+`register-app.ps1`, `.gitignore`). Build. Launch.
2. Visually confirm the island is back to the old look — no line, no pixellation, smooth morphs (it is the original drawing code).
3. Settings → flip **Sound on key moments**, Save, reopen: it persists and cues play/stop accordingly.
4. Notifications off→on: toasts still arrive, no duplicate cards.
5. Planner: type a note, tap another day → note saved (`day-notes.json`); tap a day when not editing → saved note untouched.
6. Ask flow: opens the agent page; if the browser window never takes focus, words stay on the clipboard only.
7. Corrupt-JSON test: `"AiAskUrl": "cmd.exe /c calc {query}"` in settings.json → relaunch → Ask opens Google, value is reset on next Save.
8. Spotify Connect unchanged (`spotify-auth.bin`, DPAPI).

If ANY pixel-level symptom from the v1 report still appears with this v2 set,
say so immediately — it means the cause was not in the reverted code, and the
first suspect shifts to the calendar-page state edits.

## ACCEPTED (documented, deliberately not changed now)

- Plain `Invoke()` from producer threads (ordering matters; separate change).
- SettingsForm static-DPI fields, page-stack disposal polish, wheel forwarder.
- README corrections (token file name, http-vs-https, lyric engine status).

