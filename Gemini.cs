using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.GenAI;
using Google.GenAI.Types;

namespace MyDynamicIsland
{
    // ═════════════════════════════════════════════════════════════════
    // GEMINI ASSISTANT — Phase 1: text connection.
    //
    // Everything Google-facing lives here so the island files never touch
    // SDK types. The API shape used below is strictly the one published in
    // the official googleapis/dotnet-genai README (Client(apiKey:), Models.
    // GenerateContentAsync(model:, contents:, config:), GenerateContentConfig
    // { SystemInstruction = Content { Parts = [Part{Text}] }, Candidates[0].
    // Content.Parts[0].Text, Models.ListAsync pager) — nothing invented.
    //
    // Key security: the API key NEVER enters settings.json (AppSettings
    // carries it only as a transient, [JsonIgnore] paste-through) and never
    // touches any log line (scrubbed twice: here and at WatchdogLog). It is
    // stored per-user, DPAPI-encrypted, in gemini.bin — the proven Spotify
    // blob idiom, same folder, same protection calls.
    // ═════════════════════════════════════════════════════════════════

    internal static class GeminiAuth
    {
        [System.Runtime.InteropServices.StructLayout(
            System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct DATA_BLOB
        {
            public int cbData;
            public System.IntPtr pbData;
        }

        [System.Runtime.InteropServices.DllImport("crypt32.dll", SetLastError = true,
            CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string szDescription,
            ref DATA_BLOB pEntropy, System.IntPtr reserved, System.IntPtr pPrompt,
            int dwFlags, ref DATA_BLOB pDataOut);

        [System.Runtime.InteropServices.DllImport("crypt32.dll", SetLastError = true,
            CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn,
            System.Text.StringBuilder? szDescription, ref DATA_BLOB pEntropy,
            System.IntPtr reserved, System.IntPtr pPrompt, int dwFlags,
            ref DATA_BLOB pDataOut);

        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MyDynamicIsland.Gemini.v1");

        static string Path0 => Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
            "MyDynamicIsland");

        public static string KeyFile => Path.Combine(Path0, "gemini.bin");

        public static void Save(string plain)
        {
            System.IO.Directory.CreateDirectory(Path0);
            byte[] inB = Encoding.UTF8.GetBytes(plain);
            byte[] ent = Entropy;
            var blobIn = new DATA_BLOB { cbData = inB.Length, pbData = System.Runtime.InteropServices.Marshal.AllocHGlobal(inB.Length) };
            var entB = new DATA_BLOB { cbData = ent.Length, pbData = System.Runtime.InteropServices.Marshal.AllocHGlobal(ent.Length) };
            System.Runtime.InteropServices.Marshal.Copy(inB, 0, blobIn.pbData, inB.Length);
            System.Runtime.InteropServices.Marshal.Copy(ent, 0, entB.pbData, ent.Length);
            var blobOut = new DATA_BLOB();
            try
            {
                if (!CryptProtectData(ref blobIn, "mdi-gemini", ref entB, System.IntPtr.Zero,
                        System.IntPtr.Zero, 0, ref blobOut))
                    throw new InvalidOperationException("DPAPI protect failed");
                byte[] outB = new byte[blobOut.cbData];
                System.Runtime.InteropServices.Marshal.Copy(blobOut.pbData, outB, 0, outB.Length);
                System.IO.File.WriteAllBytes(KeyFile, outB);
            }
            finally
            {
                if (blobOut.pbData != System.IntPtr.Zero)
                    Crypt32Free(blobOut.pbData);
                if (blobIn.pbData != System.IntPtr.Zero)
                    System.Runtime.InteropServices.Marshal.FreeHGlobal(blobIn.pbData);
                if (entB.pbData != System.IntPtr.Zero)
                    System.Runtime.InteropServices.Marshal.FreeHGlobal(entB.pbData);
            }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern System.IntPtr LocalFree(System.IntPtr hMem);
        static void Crypt32Free(System.IntPtr p) { try { LocalFree(p); } catch { } }

        public static string? Load()
        {
            try
            {
                if (!System.IO.File.Exists(KeyFile)) return null;
                byte[] inB = System.IO.File.ReadAllBytes(KeyFile);
                if (inB.Length == 0) return null;
                byte[] ent = Entropy;
                var blobIn = new DATA_BLOB { cbData = inB.Length, pbData = System.Runtime.InteropServices.Marshal.AllocHGlobal(inB.Length) };
                var entB = new DATA_BLOB { cbData = ent.Length, pbData = System.Runtime.InteropServices.Marshal.AllocHGlobal(ent.Length) };
                System.Runtime.InteropServices.Marshal.Copy(inB, 0, blobIn.pbData, inB.Length);
                System.Runtime.InteropServices.Marshal.Copy(ent, 0, entB.pbData, ent.Length);
                var blobOut = new DATA_BLOB();
                var desc = new StringBuilder(64);
                try
                {
                    if (!CryptUnprotectData(ref blobIn, desc, ref entB, System.IntPtr.Zero,
                            System.IntPtr.Zero, 0, ref blobOut))
                        return null;
                    byte[] outB = new byte[blobOut.cbData];
                    System.Runtime.InteropServices.Marshal.Copy(blobOut.pbData, outB, 0, outB.Length);
                    return Encoding.UTF8.GetString(outB);
                }
                finally
                {
                    if (blobOut.pbData != System.IntPtr.Zero) Crypt32Free(blobOut.pbData);
                    System.Runtime.InteropServices.Marshal.FreeHGlobal(blobIn.pbData);
                    System.Runtime.InteropServices.Marshal.FreeHGlobal(entB.pbData);
                }
            }
            catch { return null; }
        }

        public static void Forget()
        {
            try { if (System.IO.File.Exists(KeyFile)) System.IO.File.Delete(KeyFile); } catch { }
        }
    }

    internal sealed class GeminiText
    {
        Client? client;

        public string Model { get; set; } = "gemini-3.8-flash";
        // The congestion escape lane: when the user's model is rate-limited
        // even after the patient retries, THIS id carries just that one
        // request (never written to settings). Empty = no fallback.
        public string FallbackModel { get; set; } = "";
        // (empty by default: the guessed "gemini-3.5-flash-lite" id proved
        // invalid on real keys — pressing Check in Settings lists the ids a
        // key CAN see; fill one here in code if a second lane is confirmed.)
        public bool Ready => client != null;

        public void SetKey(string? key)
        {
            storedKeyStatic = key ?? "";
            client = string.IsNullOrWhiteSpace(storedKeyStatic)
                ? null
                : new Client(apiKey: storedKeyStatic);
        }

        // The island's own voice — small, but the system instruction is the
        // one place the assistant's identity lives for BOTH interfaces later.
        // The assistant is NOT offline: it reaches Google over the user's own
        // connection, so it must never claim it cannot connect; the live
        // DEVICE CONTEXT block attached at send-time carries the island's real
        // facts (date/time, battery, cached weather) so on-PC questions get
        // real answers even before the function-calling phase lands.
        public const string Persona =
            "You are the assistant living inside a Windows dynamic island (an iOS-style " +
            "notch at the top of the screen). You run on Google Gemini over the user's " +
            "own internet connection: you are NOT offline — never claim you cannot " +
            "connect or browse. You do have a 'CURRENT DEVICE CONTEXT' block attached to " +
            "each message with live facts (local date and time, battery, weather at the " +
            "user's place) — use it to answer on-PC questions truthfully. Answer in the " +
            "user's language, friendly and concise: 1-3 short sentences, and after a tool " +
            "result just ONE sentence reporting it unless asked for longer; " +
            "plain text, no markdown. You have live TOOLS for this PC: "
            +
            "get_battery_status, get_system_info, get_storage_space, get_volume_info and " +
            "open_application (which the user must confirm — offer it whenever they ask " +
            "to launch something; never claim you cannot act). Call a tool instead of " +
            "guessing; report its result faithfully and never invent values. If a tool " +
            "is denied or fails, say so plainly.";

        static string ComposeSystem(string liveContext) =>
            string.IsNullOrWhiteSpace(liveContext)
                ? Persona
                : Persona + "\n\nCURRENT DEVICE CONTEXT (live, from the island — trust it):\n"
                    + liveContext.Trim();

        static string Scrub(string? text)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(storedKeyStatic))
                return text ?? "";
            return text.Replace(storedKeyStatic, "•••");
        }
        // the scrubber needs the key at exception-render time, not instance scope
        static string storedKeyStatic = "";

        public async Task<string> AskAsync(string question, string liveContext = "")
        {
            var c = client ?? throw new InvalidOperationException("no key");
            var cfg = new GenerateContentConfig
            {
                SystemInstruction = new Content
                {
                    Parts = new List<Part> { new Part { Text = ComposeSystem(liveContext) } }
                },
                Temperature = 0.7f,
            };
            Throttle(cfg);
            var resp = await c.Models.GenerateContentAsync(
                model: Model, contents: question, config: cfg);

            var sb = new StringBuilder();
            if (resp.Candidates is { Count: > 0 })
            {
                var content = resp.Candidates[0].Content;
                if (content?.Parts is { Count: > 0 } parts)
                {
                    foreach (var p in parts)
                        if (!string.IsNullOrEmpty(p.Text)) sb.Append(p.Text);
                }
            }
            if (sb.Length == 0)
                return "(the model returned no text — try again or lower your daily usage)";
            return sb.ToString().Trim();
        }

        // One-shot ask with rate-limit self-defense: on a 429/RESOURCE_EXHAUSTED
        // answer, wait out the per-minute window and retry the SAME model.
        // (It deliberately does NOT swap to a hardcoded "lite" model id — that
        // lane name can be refused outright as an invalid argument, which
        // turned quota tiredness into a nonsense error in the translate panel.)
        public async Task<string> AskResilientAsync(string question, string liveContext = "")
        {
            // auto-lane: saved model first; refused names and crowded lanes
            // slide to the next one down (newest→oldest). Patience windows
            // run only once the ladder itself is exhausted.
            for (int tryN = 0; tryN < 6; tryN++)
            {
                try
                {
                    return await AskAsync(question, liveContext);
                }
                catch (Exception ex) when (client != null && tryN < 5)
                {
                    string m = ex.Message ?? "";
                    bool bad = IsRate(ex) || m.Contains("not found", StringComparison.OrdinalIgnoreCase)
                               || m.Contains("invalid argument", StringComparison.OrdinalIgnoreCase);
                    if (!bad) throw;
                    if (await AdvanceLaneAsync()) continue;
                    if (tryN < 3) { await Task.Delay(tryN == 0 ? 2600 : 9000); continue; }
                    throw;
                }
            }
            return await AskAsync(question, liveContext);
        }

        // ── PHASE-6 TOOLS LOOP ── raw generateContent round-trips with the
        // five declared functions. Verified SDK surface only (Tool /
        // FunctionDeclaration / Part.FunctionCall / FunctionResponse all come
        // from the official README's AOT & types sections). Execution lives
        // OUTSIDE this class: toolRunner decides permission, asks the human,
        // runs, and returns a JSON string; we only relay. Max four rounds so
        // a confused model can never spin the loop.
        public async Task<string> AskWithToolsAsync(string question, string liveContext,
            Func<string, string, Task<string>> toolRunner)
        {
            var c = client ?? throw new InvalidOperationException("no key");
            var cfg = new GenerateContentConfig
            {
                SystemInstruction = new Content
                {
                    Parts = new List<Part> { new Part { Text = ComposeSystem(liveContext) } }
                },
                Temperature = 0.7f,
                Tools = new List<Tool> { new Tool { FunctionDeclarations = BuildDeclarations() } },
            };
            Throttle(cfg);
            var contents = new List<Content>
            {
                new Content { Role = "user", Parts = new List<Part> { new Part { Text = question } } }
            };

            for (int round = 0; round < 4; round++)
            {
                var resp = await c.Models.GenerateContentAsync(
                    model: Model, contents: contents, config: cfg);

                var cand = (resp.Candidates is { Count: > 0 } cs) ? cs[0] : null;
                var parts = cand?.Content?.Parts;
                if (parts == null || parts.Count == 0) return "(the model returned no text)";

                var calls = parts.Where(p => p.FunctionCall != null).ToList();
                if (calls.Count == 0)
                {
                    var sb = new StringBuilder();
                    foreach (var p in parts)
                        if (!string.IsNullOrEmpty(p.Text)) sb.Append(p.Text);
                    return sb.Length > 0 ? sb.ToString().Trim() : "(the model returned no text)";
                }

                // relay the model's turn back, exactly as sent
                contents.Add(cand!.Content!);

                var responses = new List<Part>();
                foreach (var cp in calls)
                {
                    var fc = cp.FunctionCall!;
                    string argsJson = fc.Args is null ? "{}" : JsonSerializer.Serialize(fc.Args);
                    string resultJson;
                    try { resultJson = await toolRunner(fc.Name ?? "", argsJson); }
                    catch (Exception tex) { resultJson = "{\"error\":\"tool runner failed: "
                        + (tex.Message ?? "").Replace("\"", "'").Replace('\n', ' ') + "\"}"; }

                    Dictionary<string, object> payload;
                    try
                    {
                        payload = JsonSerializer.Deserialize<Dictionary<string, object>>(resultJson)
                            ?? new Dictionary<string, object> { ["text"] = resultJson };
                    }
                    catch
                    {
                        payload = new Dictionary<string, object> { ["text"] = resultJson };
                    }
                    responses.Add(new Part
                    {
                        FunctionResponse = new FunctionResponse { Name = fc.Name, Response = payload }
                    });
                }
                contents.Add(new Content { Role = "user", Parts = responses });
            }
            return "(the tools conversation took too long — try again)";
        }

        // ── STREAMING TOOLS LOOP ── same round-trip choreography as
        // AskWithToolsAsync, but text is handed to onText chunk-by-chunk the
        // moment Google emits it (GenerateContentStreamAsync per the official
        // README). Perceived latency drops from "whole generation" to "first
        // token". Function calls still relay faithfully: every streamed part
        // (text + call) is replayed into history before responses.
        public async Task<string> AskStreamedAsync(string question, string liveContext,
            Func<string, string, Task<string>> toolRunner, Action<string> onText,
            Action<string>? onNote = null)
        {
            var c = client ?? throw new InvalidOperationException("no key");
            var cfg = new GenerateContentConfig
            {
                SystemInstruction = new Content
                {
                    Parts = new List<Part> { new Part { Text = ComposeSystem(liveContext) } }
                },
                Temperature = 0.7f,
                MaxOutputTokens = 480,
                Tools = new List<Tool> { new Tool { FunctionDeclarations = BuildDeclarations() } },
            };
            Throttle(cfg);
            var contents = new List<Content>
            {
                new Content { Role = "user", Parts = new List<Part> { new Part { Text = question } } }
            };
            var finalSb = new StringBuilder();

            for (int round = 0; round < 4; round++)
            {
                var modelParts = new List<Part>();
                var calls = new List<FunctionCall>();

                // rate-limit self-defense, invisible when all is well:
                //  try 0  -> the user's own model
                //  retry 1 -> +1.5 s patience, same model
                //  retry 2 -> +4 s more patience, STILL the same model — a
                //             hardcoded alt-model id was rejected by the API
                //             ("invalid argument"), so no lane swapping
                string useModel = Model;
                for (int rateTry = 0; ; rateTry++)
                {
                    try
                    {
                        await foreach (var chunk in c.Models.GenerateContentStreamAsync(
                            model: useModel, contents: contents, config: cfg))
                        {
                            var cand = (chunk.Candidates is { Count: > 0 } cs) ? cs[0] : null;
                            var parts = cand?.Content?.Parts;
                            if (parts == null) continue;
                            foreach (var p in parts)
                            {
                                if (!string.IsNullOrEmpty(p.Text))
                                {
                                    finalSb.Append(p.Text);
                                    try { onText(p.Text); } catch { }
                                }
                                if (p.FunctionCall != null) calls.Add(p.FunctionCall);
                                modelParts.Add(p);
                            }
                        }
                        break;
                    }
                    catch (Exception rx) when (IsRate(rx) && rateTry < 4 && modelParts.Count == 0)
                    {
                        // auto-lane: slide newest→oldest on congestion, with
                        // short patience only after the ladder is exhausted
                        if (await AdvanceLaneAsync())
                        {
                            try { onNote?.Invoke("crowded \u2014 moving to " + Model + "\u2026"); } catch { }
                        }
                        else if (rateTry == 0)
                        {
                            try { onNote?.Invoke("Gemini's lane is crowded \u2014 holding\u2026"); } catch { }
                            await System.Threading.Tasks.Task.Delay(1500);
                        }
                        else if (rateTry < 3)
                        {
                            try { onNote?.Invoke("crowded \u2014 holding a little longer\u2026"); } catch { }
                            await System.Threading.Tasks.Task.Delay(12000);
                        }
                        else throw;
                    }
                }

                if (calls.Count == 0)
                    return finalSb.Length > 0 ? finalSb.ToString().Trim()
                                              : "(the model returned no text)";

                if (modelParts.Count > 0)
                    contents.Add(new Content { Role = "model", Parts = modelParts });

                var responses = new List<Part>();
                foreach (var fcall in calls)
                {
                    string argsJson = fcall.Args is null ? "{}" : JsonSerializer.Serialize(fcall.Args);
                    string resultJson;
                    try { resultJson = await toolRunner(fcall.Name ?? "", argsJson); }
                    catch (Exception tex)
                    {
                        resultJson = "{\"error\":\"tool runner failed: "
                            + ((tex.Message ?? "").Replace("\"", "'").Replace('\n', ' ')) + "\"}";
                    }
                    Dictionary<string, object> payload;
                    try { payload = JsonSerializer.Deserialize<Dictionary<string, object>>(resultJson)
                        ?? new Dictionary<string, object> { ["text"] = resultJson }; }
                    catch { payload = new Dictionary<string, object> { ["text"] = resultJson }; }
                    responses.Add(new Part { FunctionResponse =
                        new FunctionResponse { Name = fcall.Name, Response = payload } });
                }
                contents.Add(new Content { Role = "user", Parts = responses });
            }
            return finalSb.Length > 0 ? finalSb.ToString().Trim()
                : "(the tools conversation took too long — try again)";
        }


        // ── SPEED SWITCH (version-proof) ── Gemini 3.x thinks by default,
        // and hidden thinking IS first-token latency. Push the config to the
        // minimal lane; shape-tolerant so it compiles against ANY pinned SDK:
        //   ThinkingConfig.ThinkingLevel exists (record struct or enum) -> MINIMAL
        //   only ThinkingBudget exists (2.x era)                      -> 0
        //   neither                                                    -> no-op
        static void Throttle(GenerateContentConfig cfg)
        {
            try
            {
                var cfgProp = typeof(GenerateContentConfig).GetProperty("ThinkingConfig");
                if (cfgProp == null) return;
                var tcType = typeof(GenerateContentConfig).Assembly
                    .GetType("Google.GenAI.Types.ThinkingConfig");
                if (tcType is null || cfgProp.PropertyType != tcType) return;
                var tc = Activator.CreateInstance(tcType);
                tcType.GetProperty("IncludeThoughts")?.SetValue(tc, false);
                var lvlProp = tcType.GetProperty("ThinkingLevel");
                bool set = false;
                if (lvlProp != null)
                {
                    var lt = lvlProp.PropertyType;
                    if (lt.IsEnum)
                    {
                        foreach (var nm in new[] { "Minimal", "Min", "Low" })
                            foreach (var e in Enum.GetValues(lt))
                                if (string.Equals(e.ToString(), nm,
                                        StringComparison.OrdinalIgnoreCase))
                        { lvlProp.SetValue(tc, e); set = true; break; }
                    }
                    else
                    {
                        foreach (var nm in new[] { "Minimal", "Low" })
                        {
                            var sp = lt.GetProperty(nm,
                                System.Reflection.BindingFlags.Static |
                                System.Reflection.BindingFlags.Public);
                            if (sp != null && sp.PropertyType == lt)
                            { lvlProp.SetValue(tc, sp.GetValue(null)); set = true; break; }
                        }
                        if (!set)
                        {
                            var fs = lt.GetMethod("FromString",
                                new[] { typeof(string) });
                            if (fs != null)
                                try
                                {
                                    lvlProp.SetValue(tc, fs.Invoke(null,
                                        new object[] { "MINIMAL" }));
                                    set = true;
                                } catch { }
                        }
                    }
                }
                if (!set) tcType.GetProperty("ThinkingBudget")?.SetValue(tc, 0);
                cfgProp.SetValue(cfg, tc);
            }
            catch { }
        }

        static bool IsRate(Exception x)
        {
            string m = (x?.Message ?? "") + (x?.InnerException?.Message ?? "");
            return m.Contains("429") ||
                m.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("rate", StringComparison.OrdinalIgnoreCase) && m.Contains("limit", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("high demand", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("503") ||
                m.Contains("unavailable", StringComparison.OrdinalIgnoreCase);
        }

        static List<FunctionDeclaration> BuildDeclarations() => new()
        {
            new FunctionDeclaration
            {
                Name = "get_battery_status",
                Description = "Live battery reading of this PC: percent, charging state, power status.",
                ParametersJsonSchema = JsonNode.Parse("{}")!
            },
            new FunctionDeclaration
            {
                Name = "get_system_info",
                Description = "This PC's facts: Windows version, computer name, user name, CPU model and core count, total and available RAM GB, uptime.",
                ParametersJsonSchema = JsonNode.Parse("{}")!
            },
            new FunctionDeclaration
            {
                Name = "get_storage_space",
                Description = "Free and total space (GB) of every fixed drive on this PC.",
                ParametersJsonSchema = JsonNode.Parse("{}")!
            },
            new FunctionDeclaration
            {
                Name = "get_volume_info",
                Description = "The default audio output device: name, master volume 0-100, muted.",
                ParametersJsonSchema = JsonNode.Parse("{}")!
            },
            new FunctionDeclaration
            {
                Name = "open_application",
                Description = "Ask the USER to launch an installed application by short name (e.g. calc, notepad, spotify, chrome, excel). The app shows a confirm dialog the user may approve once, always-allow, or deny. Never assume approval.",
                ParametersJsonSchema = JsonNode.Parse(
                    "{\"type\":\"object\",\"properties\":{\"app\":{\"type\":\"string\",\"description\":\"short executable-ish name\"}},\"required\":[\"app\"]}")!
            },
        };

        // Cheap connection probe for Settings: does the key work AND does it
        // see the chosen model? Uses only the README-verified ListAsync pager.
        public async Task<string> ProbeAsync(string key, string model)
        {
            try
            {
                storedKeyStatic = key;   // so Scrub can redact it from any message
                var c = new Client(apiKey: key);
                bool sawModel = false, any = false;
                var names = new List<string>();
                var pager = await c.Models.ListAsync();
                await foreach (var m in pager)
                {
                    any = true;
                    string n = (m.Name ?? "").Replace("models/", "");
                    if (n.Length == 0) continue;
                    if (n.Equals(model, StringComparison.OrdinalIgnoreCase) ||
                        n.EndsWith(model, StringComparison.OrdinalIgnoreCase) ||
                        n.Contains(model, StringComparison.OrdinalIgnoreCase)) { sawModel = true; break; }
                    if (!names.Contains(n) && names.Count < 400) names.Add(n);
                }
                if (!any) return "key works (the model list came back empty though)";
                if (sawModel) return "connection OK";
                // NOT FOUND → be useful: Google's dashboard shows pretty names
                // ("Gemini 3.5 Flash Lite") which are often NOT the api id
                // ("gemini-3.5-flash-lite", "-preview-08-26", ...). List what
                // this key can actually call, lightest lanes first, so the
                // right string can be copied straight into the box.
                var pick = names
                    .OrderBy(x => x.Contains("lite", StringComparison.OrdinalIgnoreCase) ? 0
                               : x.Contains("flash", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                    .ThenBy(x => x.Length)
                    .Take(6).ToList();
                string list = pick.Count > 0 ? " — ids your key can see: " + string.Join(", ", pick) : "";
                return "key works, but '" + model + "' is not one" + list;
            }
            catch (Exception ex)
            {
                return "FAILED: " + Scrub(ex.Message);
            }
        }

        // Ranked model lanes for THIS key (live ListAsync, cached 45 minutes):
        // the user's saved model always leads, then the NEWEST versions
        // first — a plain flash beats its lite sibling three versions up —
        // with lite only as the same-generation tie-break, so self-heal
        // never dumps a request on 2.5 when a 3.5 lane answers.
        private List<string>? laneCache;
        private DateTime laneCacheAt = DateTime.MinValue;

        private static int LaneVer(string n)
        {
            var mt = System.Text.RegularExpressions.Regex.Match(n, @"(\d+)\.(\d+)");
            if (!mt.Success) return 0;
            if (mt.Groups[1].Value.Length != 1 || mt.Groups[2].Value.Length > 2) return 0;
            int mj = int.Parse(mt.Groups[1].Value), mn = int.Parse(mt.Groups[2].Value);
            return mj * 100 + mn;                       // 3.8 → 308, 2.5 → 205
        }

        private async Task<List<string>> LanesAsync(string preferred)
        {
            var c = client ?? throw new InvalidOperationException("no key");
            if (laneCache == null || (DateTime.UtcNow - laneCacheAt).TotalMinutes > 45)
            {
                var raw = new List<string>();
                var pager = await c.Models.ListAsync();
                await foreach (var m in pager)
                {
                    string n = (m.Name ?? "").Replace("models/", "");
                    if (n.Length > 0 && !raw.Contains(n)) raw.Add(n);
                }
                laneCache = raw
                    .OrderByDescending(LaneVer)
                    .ThenBy(x => x.Contains("lite", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                    .ThenBy(x => x.Length)
                    .ToList();
                laneCacheAt = DateTime.UtcNow;
            }
            var lane = laneCache;
            string pref = (preferred ?? "").Trim().ToLowerInvariant();
            int pi = lane.FindIndex(x => x.Equals(pref, StringComparison.OrdinalIgnoreCase));
            if (pi <= 0) return lane;
            var top = lane[pi];
            lane.RemoveAt(pi);
            lane.Insert(0, top);
            return lane;
        }

        // The best lane a refused-by-name saved model should be healed to
        // (used by the island's adopt-and-persist self-heal).
        public async Task<string?> ResolveLeanModelAsync()
        {
            var lane = await LanesAsync("");
            return lane.Count > 0 ? lane[0] : null;
        }

        // Congestion slide: move THIS process to the next lane down. Nothing
        // is persisted — settings keep the premium id, and the next request
        // starts from it again. False when the ladder ran out.
        public async Task<bool> AdvanceLaneAsync()
        {
            var lane = await LanesAsync(Model);
            int i = lane.FindIndex(x => x.Equals(Model, StringComparison.OrdinalIgnoreCase));
            if (i < 0) i = 0;
            if (i + 1 >= lane.Count) return false;
            Model = lane[i + 1];
            return true;
        }
    }
}
