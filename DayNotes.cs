using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace MyDynamicIsland
{
    // Per-day notes & reminders for the calendar page. One tiny JSON file in
    // AppData next to settings.json, a dictionary keyed by local date
    // ("2026-11-04"). Reminders are "HH:mm"; FiredOn stops the same reminder
    // barking twice in one day. Thread-safe because the reminder check rides
    // the 5-second battery timer beside paint-driven reads.
    internal sealed class DayEntry
    {
        public string Note { get; set; } = "";
        public string Remind { get; set; } = "";     // "HH:mm" or ""
        public string FiredOn { get; set; } = "";    // date key already fired
    }

    internal static class DayNotes
    {
        static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyDynamicIsland");
        static readonly string Path0 = Path.Combine(Dir, "day-notes.json");
        static readonly Dictionary<string, DayEntry> Data = Load();
        static readonly object Gate = new();

        static Dictionary<string, DayEntry> Load()
        {
            try
            {
                if (!File.Exists(Path0)) return new();
                return JsonSerializer.Deserialize<Dictionary<string, DayEntry>>(
                    File.ReadAllText(Path0),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? new Dictionary<string, DayEntry>();
            }
            catch { return new Dictionary<string, DayEntry>(); }
        }

        public static string Key(DateTime d) => d.ToString("yyyy-MM-dd");

        public static bool Has(DateTime d)
        {
            lock (Gate) return Data.ContainsKey(Key(d));
        }

        public static bool AnyOnOrAfter(DateTime from)
        {
            lock (Gate)
            {
                foreach (var kv in Data)
                    if (kv.Value.Remind.Length > 0 &&
                        string.CompareOrdinal(kv.Key, Key(from)) >= 0) return true;
            }
            return false;
        }

        public static DayEntry? Get(DateTime d)
        {
            lock (Gate) return Data.TryGetValue(Key(d), out var e) ? e : null;
        }

        public static void Set(DateTime d, string note, string remind)
        {
            lock (Gate)
            {
                var key = Key(d);
                if (note.Length == 0 && remind.Length == 0) Data.Remove(key);
                else Data[key] = new DayEntry { Note = note, Remind = remind, FiredOn = (Data.TryGetValue(key, out var old) ? old.FiredOn : "") };
                Persist();
            }
        }

        public static void Remove(DateTime d)
        {
            lock (Gate) { Data.Remove(Key(d)); Persist(); }
        }

        // Fires at most once per entry per day; returns the entry that is due.
        public static DayEntry? TakeDue(DateTime now)
        {
            lock (Gate)
            {
                string key = Key(now), hm = now.ToString("HH:mm");
                foreach (var kv in Data)
                {
                    if (kv.Key != key || kv.Value.Remind.Length == 0) continue;
                    if (string.CompareOrdinal(kv.Value.Remind, hm) > 0) continue;   // not yet
                    if (kv.Value.FiredOn == key) continue;                          // already told today
                    kv.Value.FiredOn = key;   // late-first-time still fires once
                        Persist();
                    return kv.Value;
                }
            }
            return null;
        }

        static void Persist()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(Path0, JsonSerializer.Serialize(Data,
                    new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }
    }
}
