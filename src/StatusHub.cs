// ======================================================================================================================
// rgreat status hub, protocol v1 - THE SAME FILE IN EVERY rgreat MOD THAT SHOWS THE STATE OF WEAPONS (Alternative Weapons Control,
// Alternative Damage Model). The canonical copy is src/StatusHub.cs of https://github.com/rgreat/SeaPower.AlternativeBase ;
// change it there and copy it to the mods with tools/sync.sh, unchanged (the logic and the protocol must not differ between the copies).
//
// What it does: the data layer of the state of weapons. The mods prepare the data (providers), the hub gives every reader the same structured
// result, and a display (StatusPanel.cs; the Weapons tab of Weapons Control) only draws it - no game logic in a display.
//  - Categories, fixed by the protocol (never renumbered; a new one gets the next number): -1 unknown, 0 Ready, 1 Engaging, 2 Reload,
//    3 Damaged, 4 Off (switched off by the mission, or empty), 5 Waiting (a player's order waits: for the launcher, a fire-control channel,
//    the crew), 6 SensorsOff (all the directors switched off), 7 SensorsLost (the directors destroyed, or the search sensors lost),
//    8 PartlyDamaged (a group only: some of its systems damaged).
//  - Providers (AppDomain data "rgreat.status.v1", List<object[]>, replaced by a new list at every registration, never changed in place: the
//    readers keep a snapshot of it while it is the same object): every mod that knows the state of systems registers; the order is the
//    detail, lower first (20 Weapons Control: queues, warm-up, magazines, its judgement of which launcher needs directors; 30 Damage Model:
//    the game's own state). Category(system) takes the answer of the first active provider that answers (>= 0); the next one is asked only
//    when it does not. GameCategory(system) is the game's own state (BaseSystem.Inoperable / IsOn, WeaponSystem._isOffline / _isEmpty /
//    reload / its directors, the order of WeaponSystem.GetStatus): the common part every provider uses for what it has nothing more to say.
//    Entry: [0] string id, [1] int order (10 Game Interface, 20 Weapons Control, 30 Damage Model, 40 Special Effects), [2] Func<bool> active
//    (the mod is ticked in the Mods menu), [3] Func<object, int> category (-1: no answer), [4] Func<object, string> status (the provider's own
//    text of the state, null: the game's), [5] bool full (its answers are drawn in every category, ready and engaging too, with its texts;
//    else only the problem states get a colour). New fields are appended; readers ignore what they do not know.
//  - For drawing: Line(system) - the category, the colour (0 = keep the game's look; ready and engaging only from a full provider) and the
//    text of a system's state (the provider's own, else the game's DisplayState);
//    Group(systems or a WeaponEntry) - the category and colour of a group of systems (all damaged: Damaged, some: PartlyDamaged, none damaged
//    but some off: Off, else no colour).
//  - Color(category): 0xAARRGGBB from the shared palette (AppDomain data "rgreat.status.v1.palette", object[] { int order, uint[] argb },
//    set through SetPalette; the lowest order wins), else the defaults below (the colours of the Weapons tab of Alternative Weapons Control).
//    0 = no colour. IsProblem(category) - the states worth a colour where the game shows none (2..8).
//  - The bottom panel (the game's weapon entries and their tooltips) is painted by one mod only (StatusPanel.cs, the same code in each):
//    every mod that can paint it is a candidate (ClaimPanel(id, order, active); AppDomain data "rgreat.status.v1.panel", List<object[]>
//    { string id, int order, Func<bool> active }, replaced like the providers' list); Panel(id) is true for the active candidate of the lowest order - another one takes over
//    at once when that mod is switched off in the Mods menu.
//  - Only BCL types cross the dlls (List<object[]>, Func<>, uint[], object[]), so the copies in different dlls share the data.
//  - Nothing here throws: a provider that throws is skipped from then on and logged once (LogOutput.log, source 'rgreat status hub').
// ======================================================================================================================
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace Rgreat.Hub
{
    internal static class StatusHub
    {
        public const int Unknown = -1, Ready = 0, Engaging = 1, Reload = 2, Damaged = 3, Off = 4, Waiting = 5, SensorsOff = 6, SensorsLost = 7, PartlyDamaged = 8, Count = 9;

        const string RegistryKey = "rgreat.status.v1", PaletteKey = "rgreat.status.v1.palette", PanelKey = "rgreat.status.v1.panel";

        // the Weapons tab of Alternative Weapons Control: ready, engaging, reload, damaged, off, waiting, sensors off, sensors lost, partly damaged (its amber)
        static readonly uint[] Defaults = { 0xFF4FBF8A, 0xFF4FB3D9, 0xFFD9A441, 0xFFE0675A, 0xFF8A9099, 0xFFD9A441, 0xFF8A9099, 0xFFE0675A, 0xFFD9A441 };

        static BepInEx.Logging.ManualLogSource _log;
        internal static void Log(string msg) { try { if (_log == null) _log = BepInEx.Logging.Logger.CreateLogSource("rgreat status hub"); _log.LogInfo(msg); } catch { } }

        // ------------------------------------------------------------ registry

        static List<object[]> Registry()
        {
            lock (typeof(object))
            {
                var r = AppDomain.CurrentDomain.GetData(RegistryKey) as List<object[]>;
                if (r == null) { r = new List<object[]>(); AppDomain.CurrentDomain.SetData(RegistryKey, r); }
                return r;
            }
        }

        /// <summary>A mod that knows more about the state of a system than the game shows announces itself (again with the same id = replaces its entry).</summary>
        public static void Register(string id, int order, Func<bool> active, Func<object, int> category, Func<object, string> status, bool full = false)
        {
            lock (typeof(object))
            {
                var r = new List<object[]>(Registry());   // copy on write: the readers keep a snapshot while the list stays the same object
                r.RemoveAll(e => e.Length > 0 && string.Equals(e[0] as string, id, StringComparison.Ordinal));
                r.Add(new object[] { id, order, active, category, status, full });
                r.Sort((a, b) => ((int)a[1]).CompareTo((int)b[1]));
                AppDomain.CurrentDomain.SetData(RegistryKey, r);
            }
            Log("provider " + id + " (order " + order + ")");
        }

        static readonly HashSet<string> _bad = new HashSet<string>();

        static List<object[]> _provList;
        static object[][] _provArr = new object[0][];

        /// <summary>The providers in order: a snapshot, taken anew only when a mod registers (the list is replaced then; no allocation per call).</summary>
        static object[][] Providers()
        {
            var r = AppDomain.CurrentDomain.GetData(RegistryKey) as List<object[]>;
            if (r == null) return _provArr;
            if (!ReferenceEquals(r, _provList) || r.Count != _provArr.Length) { lock (r) _provArr = r.ToArray(); _provList = r; }
            return _provArr;
        }

        static bool Usable(object[] e)
        {
            if (e.Length < 4) return false;
            var id = e[0] as string;
            if (id == null || _bad.Contains(id)) return false;
            var active = e[2] as Func<bool>;
            try { return active == null || active(); }
            catch (Exception x) { Fail(id, "active", x); return false; }
        }

        static void Fail(string id, string what, Exception x)
        {
            if (_bad.Add(id)) Log("provider " + id + ": " + what + " failed, skipped from now on: " + x.Message);
        }

        // ------------------------------------------------------------ the state

        /// <summary>The category of a weapon system or a sensor: the answer of the most detailed active provider; -1 when none answers.</summary>
        public static int Category(object system)
        {
            object[] by;
            return Ask(system, out by);
        }

        /// <summary>The provider's own text of the state of a system (e.g. "queued", "warming up"); null: show the game's.</summary>
        public static string Status(object system)
        {
            object[] by;
            Ask(system, out by);
            return TextOf(by, system);
        }

        /// <summary>For drawing one system's line: its category, its colour (0 = the game's look) and the text of its state
        /// (the provider's own, else the game's DisplayState; null when neither).</summary>
        public static void Line(object system, out int category, out uint color, out string text)
        {
            bool own;
            Line(system, out category, out color, out text, out own);
        }

        /// <summary>The same; 'own': the text is the provider's (false: it is the game's DisplayState, which the game's own binding shows already).</summary>
        public static void Line(object system, out int category, out uint color, out string text, out bool own)
        {
            object[] by;
            category = Ask(system, out by);
            bool full = by != null && by.Length > 5 && by[5] is bool && (bool)by[5];
            color = category >= 0 && (full || IsProblem(category)) ? Color(category) : 0;
            text = TextOf(by, system);
            own = text != null;
            if (text == null) text = Get(system, "DisplayState") as string;
        }

        /// <summary>For drawing a group of systems (an IEnumerable of them, or a WeaponEntry of the bottom panel: its WeaponSystems): all damaged -
        /// Damaged, some - PartlyDamaged, none damaged but some off (switched off or empty) - Off; else -1 and no colour.</summary>
        public static void Group(object systemsOrEntry, out int category, out uint color)
        {
            category = Unknown; color = 0;
            var list = systemsOrEntry as IEnumerable;
            if (list == null || systemsOrEntry is string) list = Get(systemsOrEntry, "WeaponSystems") as IEnumerable;
            if (list == null) return;
            int n = 0, bad = 0, off = 0;
            foreach (var s in list)
            {
                if (s == null) continue;
                int c = Category(s);
                if (c < 0) continue;
                n++;
                if (c == Damaged) bad++; else if (c == Off) off++;
            }
            if (n == 0) return;
            category = bad == n ? Damaged : bad > 0 ? PartlyDamaged : off > 0 ? Off : Unknown;
            color = category < 0 ? 0 : Color(category);
        }

        static int Ask(object system, out object[] by)
        {
            by = null;
            if (system == null) return Unknown;
            foreach (var e in Providers())
            {
                if (!Usable(e)) continue;
                var f = e[3] as Func<object, int>;
                if (f == null) continue;
                try { int c = f(system); if (c >= 0) { by = e; return c; } }
                catch (Exception x) { Fail(e[0] as string, "category", x); }
            }
            return Unknown;
        }

        static string TextOf(object[] by, object system)
        {
            if (by == null || by.Length < 5) return null;
            var f = by[4] as Func<object, string>;
            if (f == null) return null;
            try { var s = f(system); return string.IsNullOrEmpty(s) ? null : s; }
            catch (Exception x) { Fail(by[0] as string, "status", x); return null; }
        }

        /// <summary>The states worth a colour where the game shows none: reload, damaged, off, waiting, sensors off / lost.</summary>
        public static bool IsProblem(int category) { return category >= Reload && category < Count; }

        // ------------------------------------------------------------ the palette

        /// <summary>0xAARRGGBB of a category, 0 for none.</summary>
        public static uint Color(int category)
        {
            if (category < 0) return 0;
            var p = AppDomain.CurrentDomain.GetData(PaletteKey) as object[];
            var argb = p != null && p.Length > 1 ? p[1] as uint[] : null;
            if (argb != null && category < argb.Length) return argb[category];
            return category < Defaults.Length ? Defaults[category] : 0;
        }

        /// <summary>The mod whose look is the reference gives its colours, one per category (the lowest order wins).</summary>
        public static void SetPalette(int order, uint[] argb)
        {
            if (argb == null) return;
            lock (typeof(object))
            {
                var p = AppDomain.CurrentDomain.GetData(PaletteKey) as object[];
                if (p != null && p.Length > 1 && p[0] is int && (int)p[0] < order) return;
                AppDomain.CurrentDomain.SetData(PaletteKey, new object[] { order, (uint[])argb.Clone() });
            }
        }

        // ------------------------------------------------------------ the bottom panel

        static List<object[]> Painters()
        {
            lock (typeof(object))
            {
                var r = AppDomain.CurrentDomain.GetData(PanelKey) as List<object[]>;
                if (r == null) { r = new List<object[]>(); AppDomain.CurrentDomain.SetData(PanelKey, r); }
                return r;
            }
        }

        /// <summary>A mod that can paint the game's weapon entries and their tooltips is a candidate (again with the same id = replaces it).</summary>
        public static void ClaimPanel(string id, int order, Func<bool> active)
        {
            lock (typeof(object))
            {
                var r = new List<object[]>(Painters());   // copy on write, as the providers
                r.RemoveAll(e => e.Length > 0 && string.Equals(e[0] as string, id, StringComparison.Ordinal));
                r.Add(new object[] { id, order, active });
                AppDomain.CurrentDomain.SetData(PanelKey, r);
            }
            Log("bottom panel candidate " + id + " (order " + order + ")");
        }

        /// <summary>True when this mod is the one that paints the bottom panel now: the active candidate of the lowest order.</summary>
        public static bool Panel(string id)
        {
            var owner = Owner();
            if (!string.Equals(owner, _lastOwner, StringComparison.Ordinal))
            {
                _lastOwner = owner;
                if (owner == null || string.Equals(owner, id, StringComparison.Ordinal)) Log("bottom panel painted by " + (owner ?? "nobody"));   // once, by the new owner
            }
            return owner != null && string.Equals(owner, id, StringComparison.Ordinal);
        }

        static string _lastOwner = "";
        static List<object[]> _paintList;
        static object[][] _paintArr = new object[0][];

        static string Owner()
        {
            var r = AppDomain.CurrentDomain.GetData(PanelKey) as List<object[]>;
            if (r == null) return null;
            if (!ReferenceEquals(r, _paintList) || r.Count != _paintArr.Length) { lock (r) _paintArr = r.ToArray(); _paintList = r; }
            var all = _paintArr;
            string best = null; int bestOrder = int.MaxValue;
            foreach (var e in all)
            {
                if (e.Length < 3 || !(e[1] is int) || (int)e[1] >= bestOrder) continue;
                var active = e[2] as Func<bool>;
                bool on;
                try { on = active == null || active(); } catch { on = false; }
                if (on) { best = e[0] as string; bestOrder = (int)e[1]; }
            }
            return best;
        }

        // ------------------------------------------------------------ the game's own state (for the providers)

        const BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static readonly Dictionary<Type, Dictionary<string, MemberInfo>> _members = new Dictionary<Type, Dictionary<string, MemberInfo>>();

        static object Get(object o, string name)
        {
            if (o == null) return null;
            var t = o.GetType();
            MemberInfo m;
            lock (_members)
            {
                Dictionary<string, MemberInfo> byName;
                if (!_members.TryGetValue(t, out byName)) _members[t] = byName = new Dictionary<string, MemberInfo>(StringComparer.Ordinal);
                if (!byName.TryGetValue(name, out m))   // no key strings built per call: this runs for every system several times a second
                {
                    for (var x = t; x != null && m == null; x = x.BaseType)
                        m = (MemberInfo)x.GetField(name, All | BindingFlags.DeclaredOnly) ?? x.GetProperty(name, All | BindingFlags.DeclaredOnly);
                    byName[name] = m;
                }
            }
            var f = m as FieldInfo; if (f != null) return f.GetValue(o);
            var p = m as PropertyInfo; if (p != null) return p.GetValue(o, null);
            return null;
        }

        /// <summary>For StatusPanel.cs (the same dll): a field or property of a game object by name (the Inoperable flags it watches to redraw at once).</summary>
        internal static object Member(object o, string name) { return Get(o, name); }

        static bool B(object v) { return v is bool && (bool)v; }
        static float F(object v) { return v is float ? (float)v : 0f; }
        /// <summary>A ReactiveProperty&lt;bool&gt; member's Value.</summary>
        static bool Rv(object o, string name) { return B(Get(Get(o, name), "Value")); }

        static readonly Dictionary<Type, int> _kinds = new Dictionary<Type, int>();

        /// <summary>1 a sensor (SeaPower.SensorSystem), 2 a weapon system (SeaPower.WeaponSystem), 0 neither; cached per type.</summary>
        static int Kind(object o)
        {
            var t = o.GetType();
            int k;
            lock (_kinds)
            {
                if (_kinds.TryGetValue(t, out k)) return k;
                for (var x = t; x != null && k == 0; x = x.BaseType)
                    k = x.FullName == "SeaPower.SensorSystem" ? 1 : x.FullName == "SeaPower.WeaponSystem" ? 2 : 0;
                _kinds[t] = k;
            }
            return k;
        }

        /// <summary>The game's own state of a weapon system or a sensor (-1: neither): what every provider answers when it has nothing more to say.</summary>
        public static int GameCategory(object s)
        {
            if (s == null) return Unknown;
            try { return GameCategoryCore(s); }
            catch (Exception x) { if (!_gameFailed) { _gameFailed = true; Log("game state failed: " + x.Message); } return Unknown; }
        }

        static bool _gameFailed;

        static int GameCategoryCore(object s)
        {
            if (Rv(s, "Inoperable")) return Damaged;
            int kind = Kind(s);
            if (kind == 1) return Rv(s, "IsOn") ? Ready : SensorsOff;
            if (kind != 2) return Unknown;
            if (B(Get(s, "_isOffline")) || B(Get(s, "_isEmpty"))) return Off;
            if (B(Get(s, "_isReloading")) || F(Get(s, "_remainingReloadTime")) > 0f) return Reload;
            var sens = Get(Get(s, "_vwp"), "_associatedSensors") as IList;
            if (sens != null && sens.Count > 0)
            {
                bool on = false, alive = false;
                foreach (var x in sens)
                {
                    if (x == null) continue;
                    if (!Rv(x, "Inoperable")) alive = true;
                    if (Rv(x, "IsOn")) on = true;
                }
                if (!alive) return SensorsLost;   // the game says "Sensors offline" (a destroyed director is switched off)
                if (!on) return SensorsOff;
            }
            if (B(Get(s, "_executingEngageTask")) || B(Get(s, "_isAutoEngaging"))) return Engaging;
            return Ready;
        }
    }
}
