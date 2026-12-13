using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx;
using BepInEx.Configuration;

namespace AlternativeDamageModel
{
    /// <summary>
    /// A set of game-play settings: every setting of the profile sections plus the [HullIntegrityPerShip] lines.
    /// Keys are "Section/Key"; values are the .cfg's text.
    /// </summary>
    public sealed class Profile
    {
        public string Name;
        public bool BuiltIn;
        public string Parent;   // the profile this one was made from: its values stand in for the keys this file lacks (null / not found: the Base Game profile)
        public SortedDictionary<string, string> Values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public SortedDictionary<string, string> Ships = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public SortedDictionary<string, string> Modules = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // [SystemTypeIntegrity]: module type = its Integrity

        public Profile Copy(string name)
        {
            var p = new Profile { Name = name, BuiltIn = false, Parent = BuiltIn ? Name : Parent };
            foreach (var kv in Values) p.Values[kv.Key] = kv.Value;
            foreach (var kv in Ships) p.Ships[kv.Key] = kv.Value;
            foreach (var kv in Modules) p.Modules[kv.Key] = kv.Value;
            return p;
        }

        /// <summary>Same values (numbers compared as numbers, lists without their spaces).</summary>
        public bool SameAs(Profile o)
        {
            if (o == null) return false;
            foreach (var kv in Values)
            {
                string v;
                if (!o.Values.TryGetValue(kv.Key, out v) || !AdmPlugin.SameValue(kv.Value, v)) return false;
            }
            foreach (var kv in o.Values) if (!Values.ContainsKey(kv.Key)) return false;
            return SameMap(Ships, o.Ships) && SameMap(Modules, o.Modules);
        }

        static bool SameMap(SortedDictionary<string, string> a, SortedDictionary<string, string> b)
        {
            if (a.Count != b.Count) return false;
            foreach (var kv in a)
            {
                string v;
                if (!b.TryGetValue(kv.Key, out v) || !AdmPlugin.SameValue(kv.Value, v)) return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Settings profiles. The .cfg holds the values in use and [General] Profile = the name of the profile they came from.
    ///  - System (built-in, read-only): every Profiles/*.cfg next to the dll; Base Game and Advanced always exist. These files are
    ///    the defaults (edit them for a release); the code's Bind defaults are only a fallback for a missing file or key. While a
    ///    built-in profile is in use, the .cfg follows its file at every start (a new release with changed defaults is taken over).
    ///  - The player's own: StreamingAssets/user/AlternativeDamageControl/Profiles/name.cfg.
    /// When the values in use no longer match a built-in profile (changed in the game's settings window, in the .cfg or by a
    /// configuration manager), they are kept as the profile "Custom"; a player's own profile is simply saved with them.
    /// A profile of the player's own follows the defaults a release changes for the settings it still keeps at the old default
    /// (TakeChangedDefaults): installing a release with new built-in values reaches the copies too, the player's own edits stay.
    /// And a profile file of the player's own stores only what differs from its parent (WriteProfileFile): everything else follows
    /// the parent live, its defaults included, so a later release that changes them reaches the profile with no migration at all.
    /// </summary>
    public partial class AdmPlugin
    {
        public const string BaseGameName = "Base Game", AdvancedName = "Advanced", CustomName = "Custom";
        static readonly string[] ProfileSections = { "HullIntegrity", "SideEffects", "Systems", "FireAndFlooding", "DamageControlTeams", "Sinking", "Collisions" };
        readonly List<ConfigEntryBase> _profileEntries = new List<ConfigEntryBase>();
        readonly List<ConfigEntryBase> _globalEntries = new List<ConfigEntryBase>();

        static string Key(ConfigDefinition d) { return d.Section + "/" + d.Key; }

        public static bool SameValue(string a, string b)
        {
            a = (a ?? "").Trim(); b = (b ?? "").Trim();
            float x, y;
            if (float.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out x) && float.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out y))
                return Math.Abs(x - y) < 1e-4f;
            return string.Equals(a.Replace(" ", ""), b.Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Sorts the bound settings into profile ones and global ones (UI, logging). Called once, after binding.</summary>
        void CollectEntries()
        {
            _profileEntries.Clear(); _globalEntries.Clear();
            foreach (var kv in Pcfg) _profileEntries.Add(kv.Value);
            foreach (var kv in Cfg) if (kv.Value != _profileEntry) _globalEntries.Add(kv.Value);
        }

        // ------------------------------------------------------------ files

        static string ModProfilesDir
        {
            get
            {
                try { return Path.Combine(Path.GetDirectoryName(typeof(AdmPlugin).Assembly.Location) ?? "", "Profiles"); }
                catch { return null; }
            }
        }

        static string UserProfilesDir { get { return Path.Combine(UserDir ?? Path.Combine(Paths.ConfigPath, "AlternativeDamageModel"), "Profiles"); } }

        /// <summary>Profiles of the player's own from the old place (BepInEx/config/AlternativeDamageModel/Profiles), moved once.</summary>
        static void MoveOldProfiles()
        {
            try
            {
                string oldRoot = Path.Combine(Paths.ConfigPath, "AlternativeDamageModel"), old = Path.Combine(oldRoot, "Profiles");
                if (!Directory.Exists(old) || string.Equals(Path.GetFullPath(old), Path.GetFullPath(UserProfilesDir), StringComparison.OrdinalIgnoreCase)) return;
                Directory.CreateDirectory(UserProfilesDir);
                foreach (var f in Directory.GetFiles(old, "*.cfg"))
                {
                    string to = Path.Combine(UserProfilesDir, Path.GetFileName(f));
                    if (!File.Exists(to)) File.Move(f, to); else File.Delete(f);
                }
                try { Directory.Delete(old); Directory.Delete(oldRoot); } catch { }   // only when empty
            }
            catch (Exception e) { Trace("MoveOldProfiles: " + e.Message); }
        }

        /// <summary>
        /// The built-in (system) profiles: every Profiles/*.cfg next to the dll, plus Base Game and Advanced (from the code when
        /// their files are missing). Alphabetical.
        /// </summary>
        public static List<string> SystemProfiles()
        {
            var list = new List<string>();
            try
            {
                string dir = ModProfilesDir;
                if (dir != null && Directory.Exists(dir))
                    foreach (var f in Directory.GetFiles(dir, "*.cfg")) list.Add(Path.GetFileNameWithoutExtension(f));
            }
            catch (Exception e) { Trace("SystemProfiles: " + e.Message); }
            foreach (var n in new[] { BaseGameName, AdvancedName })
                if (!list.Exists(x => string.Equals(x, n, StringComparison.OrdinalIgnoreCase))) list.Add(n);
            list.Sort(StringComparer.OrdinalIgnoreCase);
            _system = list;
            return new List<string>(list);   // a copy: callers add the player's own to it
        }
        static List<string> _system;

        /// <summary>The name as the system profile spells it, or null when 'name' is not a system profile.</summary>
        static string SystemName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var list = _system ?? SystemProfiles();
            foreach (var n in list) if (string.Equals(n, name.Trim(), StringComparison.OrdinalIgnoreCase)) return n;
            return null;
        }

        /// <summary>
        /// Why a name cannot be a key of [HullIntegrityPerShip] / [SystemTypeIntegrity] (BepInEx refuses these characters in a key:
        /// = \n \t \ " ' [ ]), or null when it can.
        /// </summary>
        public static string BadKey(string key)
        {
            key = key ?? "";
            if (key.Trim().Length == 0) return "empty";
            foreach (char ch in "=\n\t\\\"'[]") if (key.IndexOf(ch) >= 0) return Loc.F("not allowed: {0}", ch == '\n' ? Loc.T("line break") : ch == '\t' ? Loc.T("tab") : ch.ToString());
            return null;
        }

        /// <summary>A per-ship / per-type line into the values in use; a key BepInEx refuses is left out (never stops the rest).</summary>
        void PutLine(Dictionary<ConfigDefinition, string> orphans, string section, string key, string value)
        {
            if (BadKey(key) != null) { Warn("[" + section + "] '" + key + "' left out (" + BadKey(key) + ")."); return; }
            try { orphans[new ConfigDefinition(section, key)] = value; }
            catch (Exception e) { Warn("[" + section + "] '" + key + "' left out (" + e.Message + ")."); }
        }

        public static bool IsBuiltIn(string name) { return SystemName(name) != null; }

        /// <summary>Why a name cannot be used for a profile of the player's own, or null when it can.</summary>
        public static string BadName(string name)
        {
            name = (name ?? "").Trim();
            if (name.Length == 0) return Loc.T("Type a name.");
            if (name.Length > 40) return Loc.T("40 characters at most.");
            if (IsBuiltIn(name)) return Loc.F("\"{0}\" is a built-in profile.", name);
            foreach (char ch in Path.GetInvalidFileNameChars()) if (name.IndexOf(ch) >= 0) return Loc.F("Not allowed in a name: {0}", ch.ToString());
            if (name.IndexOf(';') >= 0 || name.IndexOf('#') >= 0 || name.IndexOf('[') >= 0 || name.IndexOf(']') >= 0) return Loc.T("Not allowed in a name: ; # [ ]");
            return null;
        }

        static string UserFile(string name) { return Path.Combine(UserProfilesDir, name.Trim() + ".cfg"); }

        /// <summary>The names to choose from: the system profiles (alphabetical), then the player's own (alphabetical).</summary>
        public static List<string> ProfileNames()
        {
            var list = SystemProfiles();
            var own = new List<string>();
            try
            {
                if (Directory.Exists(UserProfilesDir))
                    foreach (var f in Directory.GetFiles(UserProfilesDir, "*.cfg"))
                    {
                        string n = Path.GetFileNameWithoutExtension(f);
                        if (!IsBuiltIn(n)) own.Add(n);
                    }
            }
            catch (Exception e) { Trace("ProfileNames: " + e.Message); }
            own.Sort(StringComparer.OrdinalIgnoreCase);
            list.AddRange(own);
            return list;
        }

        static readonly HashSet<string> _missingWarned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// A profile by name; null when there is no such profile. Built-in ones come from Profiles/name.cfg next to the dll (the
        /// files are the defaults); a value missing there (or no file) falls back to the code's default, with a warning in the log.
        /// </summary>
        public Profile LoadProfile(string name) { return LoadProfile(name, 0); }

        Profile LoadProfile(string name, int depth)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (IsBuiltIn(name))
            {
                var p = new Profile { Name = SystemName(name), BuiltIn = true };
                var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string dir = ModProfilesDir, bf = dir == null ? null : Path.Combine(dir, p.Name + ".cfg");
                foreach (var e in _profileEntries) p.Values[Key(e.Definition)] = TomlTypeConverter.ConvertToString(e.DefaultValue, e.SettingType);
                if (bf != null) ReadProfileFile(bf, p, read);
                var missing = new List<string>();
                foreach (var e in _profileEntries) if (!read.Contains(Key(e.Definition))) missing.Add(Key(e.Definition));
                if (missing.Count > 0 && _missingWarned.Add(p.Name))
                    Warn(bf == null || !File.Exists(bf)
                        ? "Built-in profile file missing: " + (bf ?? p.Name + ".cfg") + " - the code's defaults are used."
                        : "Built-in profile " + p.Name + ".cfg has no " + string.Join(", ", missing.ToArray()) + " - the code's defaults are used for them.");
                return p;
            }
            string file = UserFile(name);
            if (!File.Exists(file)) return null;
            var own = new Profile { Name = Path.GetFileNameWithoutExtension(file), BuiltIn = false };
            own.Parent = ReadParentName(file);
            // a file without the [Profile] section (its parent was lost): made from Advanced, which is written back at the next save
            if (string.IsNullOrEmpty(own.Parent) && !string.Equals(own.Name, AdvancedName, StringComparison.OrdinalIgnoreCase)) own.Parent = AdvancedName;
            // the keys this file lacks (a setting added in a newer release) come from the profile it was made from; if that one is gone - from the game's (Base Game)
            Profile basis = null;
            if (!string.IsNullOrEmpty(own.Parent) && depth < 3 && !string.Equals(own.Parent, own.Name, StringComparison.OrdinalIgnoreCase)) basis = LoadProfile(own.Parent, depth + 1);
            if (basis == null) basis = LoadProfile(BaseGameName, depth + 1);
            if (basis != null)
            {
                foreach (var kv in basis.Values) own.Values[kv.Key] = kv.Value;
                foreach (var kv in basis.Ships) own.Ships[kv.Key] = kv.Value;
                foreach (var kv in basis.Modules) own.Modules[kv.Key] = kv.Value;
            }
            else foreach (var e in _profileEntries) own.Values[Key(e.Definition)] = TomlTypeConverter.ConvertToString(e.DefaultValue, e.SettingType);
            var fileKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ReadProfileFile(file, own, fileKeys);
            TakeChangedDefaults(own, file, fileKeys);
            return own;
        }

        /// <summary>The "Parent = name" line of a profile file's [Profile] section, or null.</summary>
        static string ReadParentName(string file)
        {
            try
            {
                string section = "";
                foreach (var raw in File.ReadAllLines(file))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("[") && line.EndsWith("]")) { section = line.Substring(1, line.Length - 2).Trim(); continue; }
                    if (!string.Equals(section, "Profile", StringComparison.OrdinalIgnoreCase)) continue;
                    int eq = line.IndexOf('=');
                    if (eq > 0 && line.Substring(0, eq).Trim().Equals("Parent", StringComparison.OrdinalIgnoreCase)) { string v = line.Substring(eq + 1).Trim(); return v.Length == 0 ? null : v; }
                }
            }
            catch { }
            return null;
        }

        /// <summary>The "Version = x.y.z" line of a profile file's [Profile] section: the release that last saved the file (null: none did, an older one wrote it).</summary>
        static string ReadProfileVersion(string file)
        {
            try
            {
                string section = "";
                foreach (var raw in File.ReadAllLines(file))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("[") && line.EndsWith("]")) { section = line.Substring(1, line.Length - 2).Trim(); continue; }
                    if (!string.Equals(section, "Profile", StringComparison.OrdinalIgnoreCase)) continue;
                    int eq = line.IndexOf('=');
                    if (eq > 0 && line.Substring(0, eq).Trim().Equals("Version", StringComparison.OrdinalIgnoreCase)) { string v = line.Substring(eq + 1).Trim(); return v.Length == 0 ? null : v; }
                }
            }
            catch { }
            return null;
        }

        /// <summary>Is 'stamp' older than 'version' ("2.4.0"): component-wise numbers; a missing stamp is the oldest.</summary>
        static bool OlderThan(string stamp, string version)
        {
            if (string.IsNullOrEmpty(stamp)) return true;
            string[] a = stamp.Trim().Split('.'), b = version.Split('.');
            for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
            {
                int x = 0, y = 0;
                if (i >= a.Length || !int.TryParse(a[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out x)) return true;
                if (i >= b.Length || !int.TryParse(b[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out y)) return false;
                if (x != y) return x < y;
            }
            return false;
        }

        /// <summary>The built-in profile a player's own was made from: its Parent chain, at most 3 deep, as the values' fallback walks it.</summary>
        static string RootBuiltInName(string parent)
        {
            for (int depth = 0; !string.IsNullOrEmpty(parent) && depth < 3; depth++)
            {
                if (IsBuiltIn(parent)) return SystemName(parent);
                string f = UserFile(parent);
                if (!File.Exists(f)) return null;
                parent = ReadParentName(f);
            }
            return null;
        }

        /// <summary>A default a release changed: from that version on, in that built-in profile, the key held 'Was' and now holds 'Now'.</summary>
        sealed class ChangedDefault
        {
            public readonly string Since, Profile, Key, Was, Now;
            public ChangedDefault(string since, string profile, string key, string was, string now) { Since = since; Profile = profile; Key = key; Was = was; Now = now; }
        }

        /// <summary>The defaults the releases change (a row per change; a key the profiles have not seen before needs no row: the copies take it from the parent).</summary>
        static readonly ChangedDefault[] ChangedDefaults =
        {
            new ChangedDefault("2.4.0", AdvancedName, "FireAndFlooding/FireSpreadPercent", "2.5", "1.0"),      // one spread per ~17 min of a severe fire instead of every ~7
            new ChangedDefault("2.4.0", AdvancedName, "DamageControlTeams/FireWound", "1.0", "0.5"),           // a team fighting the fire takes half the damage
            new ChangedDefault("2.4.0", AdvancedName, "DamageControlTeams/DCTeamEffectiveness", "0.5", "1.0"), // one team gets done as much as in the game
            new ChangedDefault("2.4.0", AdvancedName, "DamageControlTeams/WorkInjuryPower", "1.0", "5.0"),     // the strength is in % of full health now: 5% instead of the earlier 10%
        };
        static readonly HashSet<string> _migratedTold = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// A profile of the player's own pins the values it was saved with; when a release changes a default of the built-in
        /// profile it was made from, its copies would keep the old one forever (2.4.0 halved the Advanced defaults of the fire
        /// spread and the fire wounds - profiles turned "Custom" by an edit in the window never saw it). A value that is still
        /// the old default takes the new one: only for the file's own keys (what the file lacks follows the parent anyway),
        /// only in copies of the profile the change belongs to, and only while the file was last saved before the change
        /// ([Profile] Version; the stampless files of the older releases always are). Anything the player changed himself
        /// (no longer the old default) is his and stays. The file is not rewritten here: the next save of the profile stamps it.
        /// </summary>
        void TakeChangedDefaults(Profile p, string file, HashSet<string> fileKeys)
        {
            if (fileKeys == null || p == null || p.BuiltIn || fileKeys.Count == 0) return;
            string stamp = ReadProfileVersion(file), root = RootBuiltInName(p.Parent);
            if (root == null) return;
            foreach (var c in ChangedDefaults)
            {
                string v;
                if (!string.Equals(c.Profile, root, StringComparison.OrdinalIgnoreCase) || !OlderThan(stamp, c.Since) ||
                    !fileKeys.Contains(c.Key) || !p.Values.TryGetValue(c.Key, out v) || !SameValue(v, c.Was)) continue;
                p.Values[c.Key] = c.Now;
                if (_migratedTold.Add(p.Name + "/" + c.Key + "/" + c.Since))
                    Trace("Profile \"" + p.Name + "\": " + c.Key + " " + c.Was + " -> " + c.Now + " (" + c.Profile + "'s default changed in " + c.Since + ").");
            }
        }

        /// <summary>A setting in a format of an older build (converted by ConvertOld).</summary>
        static bool IsOld(string section, string key)
        {
            return string.Equals(section, OldPerModuleSection, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(section, "FireAndFlooding", StringComparison.OrdinalIgnoreCase) && string.Equals(key, "FireSpreadChance", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Older formats into the current one: [SystemsPerType] multipliers become [SystemTypeIntegrity] integrities (x the game's
        /// modules.ini value); FireSpreadChance (x the game's) becomes FireSpreadPercent. Returns the key it set, or null.
        /// </summary>
        static string ConvertOld(Profile p, string section, string key, string value)
        {
            Factor f;
            if (!Factor.TryParse(value, out f) || f.V < 0f) return null;
            if (string.Equals(section, OldPerModuleSection, StringComparison.OrdinalIgnoreCase))
            {
                float gi = ModuleNames.GameIntegrity(key);
                if (gi <= 0f || f.V <= 0f) return null;
                p.Modules[ModuleNames.ToKey(key)] = new Factor(f.V * gi).ToString();
                return PerModuleSection + "/" + key;
            }
            const string fire = "FireAndFlooding/FireSpreadPercent";
            if (!p.Values.ContainsKey(fire)) return null;
            p.Values[fire] = new Factor(Math.Min(100f, f.V * GameFireSpreadPct)).ToString();
            return fire;
        }

        /// <summary>A plain ini: [Section] / Key = Value, '#' comments; [HullIntegrityPerShip] lines are the per-ship values.</summary>
        void ReadProfileFile(string file, Profile p, HashSet<string> read = null)
        {
            try
            {
                if (!File.Exists(file)) return;
                string section = "";
                bool shipsSeen = false, modsSeen = false;
                foreach (var raw in File.ReadAllLines(file))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    if (line.StartsWith("[") && line.EndsWith("]")) { section = line.Substring(1, line.Length - 2).Trim(); continue; }
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                    if (IsOld(section, k))
                    {
                        if (string.Equals(section, OldPerModuleSection, StringComparison.OrdinalIgnoreCase) && !modsSeen) { p.Modules.Clear(); modsSeen = true; }
                        string conv = ConvertOld(p, section, k, v);
                        if (conv != null && read != null) read.Add(conv);
                        continue;
                    }
                    if (string.Equals(section, PerShipSection, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!shipsSeen) { p.Ships.Clear(); shipsSeen = true; }
                        Factor f;
                        if (BadKey(k) != null) { Trace("Profile " + file + ": [" + PerShipSection + "] '" + k + "' ignored (" + BadKey(k) + ")."); continue; }
                        if (Factor.TryParse(v, out f) && f.V > 0f) p.Ships[k] = f.ToString();
                        continue;
                    }
                    if (string.Equals(section, PerModuleSection, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!modsSeen) { p.Modules.Clear(); modsSeen = true; }
                        Factor f;
                        if (BadKey(k) != null) { Trace("Profile " + file + ": [" + PerModuleSection + "] '" + k + "' ignored (" + BadKey(k) + ")."); continue; }
                        if (Factor.TryParse(v, out f) && f.V > 0f) p.Modules[k] = f.ToString();
                        continue;
                    }
                    if (string.Equals(section, "Profile", StringComparison.OrdinalIgnoreCase)) continue;   // Parent, Version: read by ReadParentName / ReadProfileVersion
                    string key = section + "/" + k;
                    if (p.Values.ContainsKey(key)) { p.Values[key] = v; if (read != null) read.Add(key); }   // only settings that exist
                }
            }
            catch (Exception e) { Warn("Profile " + file + " could not be read: " + e.Message); }
        }

        /// <summary>
        /// Writes a profile of the player's own. Only the settings that differ from its parent's are stored (the parent is loaded
        /// whole, its own chain walked): the rest follows it - the file stays the player's own deltas, not a frozen snapshot of the
        /// values it was born with, and a release that changes a parent's default reaches every profile made from it by itself.
        /// </summary>
        void WriteProfileFile(string file, Profile p)
        {
            Profile parent = !p.BuiltIn && !string.IsNullOrEmpty(p.Parent) ? LoadProfile(p.Parent) : null;   // its values are not stored here: they follow it
            var sb = new StringBuilder();
            sb.Append("## Alternative Damage Model - settings profile \"").Append(p.Name).Append("\"").AppendLine();
            sb.Append("## Chosen in the game: Unit Status -> Damage Control -> the gear next to (i), or [General] Profile in AlternativeDamageModel.cfg.").AppendLine();
            sb.Append("## Edits made here while the game runs are picked up at once when this profile is in use.").AppendLine();
            if (!p.BuiltIn && !string.IsNullOrEmpty(p.Parent))
                sb.AppendLine().Append("[Profile]").AppendLine().Append("## The profile this one was made from: its values are used for every setting this file does not have - and this file stores only the settings that differ from it, so the parent's new defaults reach this profile too.").AppendLine().Append("## Version = the release that last saved the file: a setting an older release left here at the parent's then-default is taken from the parent (TakeChangedDefaults) while it still is that old value.").AppendLine().Append("Parent = ").Append(p.Parent).AppendLine().Append("Version = ").Append(PluginVersion).AppendLine();
            foreach (var sec in ProfileSections)
            {
                sb.AppendLine().Append('[').Append(sec).Append(']').AppendLine();
                foreach (var e in _profileEntries)
                {
                    if (e.Definition.Section != sec) continue;
                    string v;
                    if (!p.Values.TryGetValue(Key(e.Definition), out v)) continue;
                    string pv;
                    if (parent != null && parent.Values.TryGetValue(Key(e.Definition), out pv) && SameValue(v, pv)) continue;   // the parent's own value: not stored, it follows
                    sb.Append(e.Definition.Key).Append(" = ").Append(v).AppendLine();
                }
            }
            sb.AppendLine().Append('[').Append(PerShipSection).Append(']').AppendLine();
            foreach (var c in PerShipComment) sb.Append(c).AppendLine();
            foreach (var kv in p.Ships) sb.Append(kv.Key).Append(" = ").Append(kv.Value).AppendLine();
            sb.AppendLine().Append('[').Append(PerModuleSection).Append(']').AppendLine();
            foreach (var kv in p.Modules) sb.Append(kv.Key).Append(" = ").Append(kv.Value).AppendLine();
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
        }

        // ------------------------------------------------------------ the values in use

        /// <summary>The values in use (the .cfg) as a profile named after [General] Profile.</summary>
        public Profile CurrentValues()
        {
            var p = new Profile { Name = _profileEntry.Value, BuiltIn = IsBuiltIn(_profileEntry.Value) };
            // the profile of the player's own keeps the one it was made from (saving it from the settings window used to drop the [Profile] section)
            if (!p.BuiltIn) { try { string f = UserFile(p.Name); if (File.Exists(f)) p.Parent = ReadParentName(f); } catch { } if (string.IsNullOrEmpty(p.Parent)) p.Parent = AdvancedName; }
            foreach (var e in _profileEntries) p.Values[Key(e.Definition)] = e.GetSerializedValue();
            var orphans = PerShipLines();
            if (orphans != null)
                foreach (var kv in orphans)
                    if (string.Equals(kv.Key.Section, PerShipSection, StringComparison.OrdinalIgnoreCase) && kv.Key.Key != PerShipExample)
                    {
                        Factor f;
                        if (Factor.TryParse(kv.Value, out f) && f.V > 0f) p.Ships[kv.Key.Key.Trim()] = f.ToString();
                    }
                    else if (string.Equals(kv.Key.Section, PerModuleSection, StringComparison.OrdinalIgnoreCase))
                    {
                        Factor f;
                        if (Factor.TryParse(kv.Value, out f) && f.V > 0f) p.Modules[kv.Key.Key.Trim()] = f.ToString();
                    }
            return p;
        }

        public string ActiveProfileName { get { return _profileEntry.Value; } }

        /// <summary>Puts a profile's values into use (the .cfg) under that name, at once (ships at sea too).</summary>
        void ApplyValues(Profile p, string name)
        {
            _reloading = true;
            try
            {
                foreach (var e in _profileEntries)
                {
                    string v;
                    if (!p.Values.TryGetValue(Key(e.Definition), out v)) continue;
                    try { e.SetSerializedValue(v); }
                    catch (Exception ex) { Warn("Profile " + p.Name + ": " + Key(e.Definition) + " = '" + v + "' ignored (" + ex.Message + ")."); }
                }
                var orphans = PerShipLines();
                if (orphans != null)
                {
                    foreach (var kv in new List<KeyValuePair<ConfigDefinition, string>>(orphans))
                        if (string.Equals(kv.Key.Section, PerShipSection, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(kv.Key.Section, PerModuleSection, StringComparison.OrdinalIgnoreCase)) orphans.Remove(kv.Key);
                    foreach (var kv in p.Ships) PutLine(orphans, PerShipSection, kv.Key, kv.Value);
                    foreach (var kv in p.Modules) PutLine(orphans, PerModuleSection, kv.Key, kv.Value);
                }
                _profileEntry.Value = name;
            }
            finally { _reloading = false; }
            ReadSettings();
            SaveConfig();
            RescaleLiveHulls();
        }

        /// <summary>
        /// The values in use against their profile, after they were changed outside the settings window (start, .cfg edited, a
        /// configuration manager): a built-in profile that no longer matches becomes Custom (saved); a profile of the player's own
        /// is saved with the new values.
        /// </summary>
        void SyncProfile()
        {
            try
            {
                var cur = CurrentValues();
                string name = _profileEntry.Value;
                if (string.IsNullOrEmpty(name) || BadName(name) != null && !IsBuiltIn(name)) name = CustomName;
                var prof = LoadProfile(name);
                if (prof != null && prof.SameAs(cur)) return;
                if (prof == null || prof.BuiltIn)
                {
                    // a built-in profile with other values: they are the player's own now
                    string own = prof == null ? name : CustomName;
                    var oc = cur.Copy(own); oc.Parent = prof == null ? null : prof.Name;
                    WriteProfileFile(UserFile(own), oc);
                    if (_profileEntry.Value != own) { _reloading = true; try { _profileEntry.Value = own; } finally { _reloading = false; } SaveConfig(); }
                    Trace("Settings differ from profile " + (prof == null ? "?" : prof.Name) + ": kept as profile \"" + own + "\".");
                }
                else { var pc = cur.Copy(prof.Name); pc.Parent = prof.Parent; WriteProfileFile(UserFile(prof.Name), pc); }
            }
            catch (Exception e) { Warn("Profile check failed: " + e.Message); }
        }

        // ------------------------------------------------------------ for the settings window

        public static AdmPlugin Instance { get { return _inst; } }
        public IList<ConfigEntryBase> ProfileEntries { get { return _profileEntries; } }
        public IList<ConfigEntryBase> GlobalEntries { get { return _globalEntries; } }

        /// <summary>
        /// The window's OK / Apply: 'values' come into use. Picked from a built-in profile and unchanged: that profile. Changed, or
        /// from a built-in one: saved as 'saveAs' (Custom when null). Returns the name of the profile now in use.
        /// </summary>
        public string Commit(string selected, Profile values, Dictionary<ConfigEntryBase, string> globals)
        {
            string name = selected;
            var prof = LoadProfile(selected);
            if (prof == null || !prof.SameAs(values))
            {
                if (prof == null) name = BadName(selected) == null ? selected.Trim() : CustomName;
                else if (prof.BuiltIn) name = CustomName;
                WriteProfileFile(UserFile(name), values.Copy(name));
            }
            if (globals != null)
            {
                _reloading = true;
                try
                {
                    foreach (var kv in globals)
                        try { kv.Key.SetSerializedValue(kv.Value); } catch (Exception e) { Warn(Key(kv.Key.Definition) + ": " + e.Message); }
                }
                finally { _reloading = false; }
            }
            ApplyValues(values, name);
            Trace("Settings profile \"" + name + "\" in use.");
            return name;
        }

        /// <summary>Saves the values as a profile of the player's own (Save as).</summary>
        public string SaveProfileAs(string name, Profile values)
        {
            string bad = BadName(name);
            if (bad != null) return bad;
            name = name.Trim();
            try { WriteProfileFile(UserFile(name), values.Copy(name)); }
            catch (Exception e) { return "Could not save: " + e.Message; }
            // saved over the profile in use: these values are in use now (the file and the values in use stay the same)
            if (string.Equals(name, _profileEntry.Value, StringComparison.OrdinalIgnoreCase))
            {
                var p = LoadProfile(name);
                if (p != null) ApplyValues(p, p.Name);
            }
            return null;
        }

        public string RenameProfile(string from, string to)
        {
            if (IsBuiltIn(from)) return Loc.T("Built-in profiles cannot be renamed.");
            string bad = BadName(to);
            if (bad != null) return bad;
            to = to.Trim();
            try
            {
                string a = UserFile(from), b = UserFile(to);
                if (!File.Exists(a)) return Loc.T("Profile not found.");
                if (File.Exists(b) && !string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return Loc.T("A profile with this name exists.");
                var p = LoadProfile(from);
                File.Delete(a);
                WriteProfileFile(b, p.Copy(to));
                if (string.Equals(_profileEntry.Value, from, StringComparison.OrdinalIgnoreCase))
                {
                    _reloading = true; try { _profileEntry.Value = to; } finally { _reloading = false; }
                    SaveConfig();
                }
                return null;
            }
            catch (Exception e) { return "Could not rename: " + e.Message; }
        }

        public string DeleteProfile(string name)
        {
            if (IsBuiltIn(name)) return Loc.T("Built-in profiles cannot be deleted.");
            try
            {
                string f = UserFile(name);
                if (File.Exists(f)) File.Delete(f);
                if (string.Equals(_profileEntry.Value, name, StringComparison.OrdinalIgnoreCase))
                {
                    var adv = LoadProfile(AdvancedName);
                    ApplyValues(adv, AdvancedName);
                }
                return null;
            }
            catch (Exception e) { return "Could not delete: " + e.Message; }
        }

        public static string ProfileFolder { get { return UserProfilesDir; } }
    }
}
