using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace AlternativeDamageModel
{
    /// <summary>
    /// Damage control teams as people (game logic, no UI):
    ///  - how many a ship has: by displacement, from the [DamageControlTeams] tables (NumberOfDCTeams in the ship's ini still wins);
    ///  - transfers: a team sent to a section, or sent back to the reserve, walks there - muster time + the distance between the
    ///    section (its place along the hull) and the middle of the ship at TransferSpeed; rounded to 10 s. A walking team is in no
    ///    section and cannot be given orders;
    ///  - health: every team has health (a part of its maximum, which grows with the ship's displacement). A hit that knocks a team
    ///    out of its section wounds it and it walks to the reserve; a fire in the section it does not fight wounds it too; in the
    ///    reserve it recovers. At 0 it is dead. A wounded team works slower;
    ///  - fatigue: working builds it up, the reserve takes it away; a tired team works at half speed;
    ///  - the Auto DC "recall all teams every minute" is skipped while transfers are on (it would keep the teams walking).
    /// The game itself keeps only counts per section (DamageControlTeamsNumbers[0..4]) and the reserve ([5]); teams on the move,
    /// recovering or dead are kept here and are in none of those counts. The game's own knock-out timers are taken over.
    /// </summary>
    static class DcTeams
    {
        public static Func<bool> IsEnabled = () => false;     // Alternative Damage Control on: transfers, knock-outs, our counts
        public static Func<bool> IsTracking = () => false;    // the mod on: the team objects follow the game's counts (numbers for the UI)
        public static Action<string> Trace = s => { };
        public static Action<string> Info = s => { };

        // settings (AdmPlugin)
        public static float Speed = 50f, Muster = 60f, Effectiveness = 0.5f;
        public static float HealthMul = 1f;       // [DamageControlTeams] TeamHealth: x the maximum health; 0 = no wounds
        public static float RegenRate = 0.5f;     // % of the full health a second in the reserve
        public static bool WorkInjuries = true;   // [DamageControlTeams] WorkInjuries: teams get hurt at work in a burning / flooded section
        public static float WorkChance = 1f, WorkPower = 1f;   // x the chance, x the strength of such an injury
        public const float InjFire = 0.20f, InjWater = 0.05f, InjLeak = 0.05f, InjEngine = 0.05f;   // chance a minute (0..1) at fire 100%, water 100%, a leak in the section, a broken engine
        public const float InjStrength = 0.10f;   // of the team's full health
        public static float FireWound = 1f;       // % of the full health a second at fire 100% (a team that does not fight it)
        public static float WoundChance = 1f;     // x the chance of a wound
        public static float ReserveWoundChance = 1f;   // x the chance of a wound of a team resting in the reserve (on top of WoundChance)
        public static float HitWound = 1f;        // x the warhead power of the hit = the wound in points
        public static float StunTime = 90f, StunSpread = 0f, StunChance = 1f;   // [DamageControlTeams] HealTime / HealTimeSpread: seconds a team hit by a weapon stays in the reserve concussed (+- spread)
        static readonly System.Random Rnd = new System.Random();
        public static bool AnyIntegrity = true;   // a hit on a section wounds its teams at any integrity (not only the game's under 50%)
        public static bool AutoRest = true;       // Auto DC: wounded (under 33% health) and exhausted teams go to the reserve and come back after the rest (RestPull)
        public static Func<object, bool> Heavy = c => false;   // the ship is in a bad way: a rest is cut short (health 50%, fresh instead of full)
        public const float RestHealth = 0.33f, HeavyHealth = 0.5f;
        public static bool ReserveHits = true;    // hits on the central compartment (the resting place) wound the teams in the reserve
        public static float FatigueRecover = 100f; // % of the build-up speed the reserve takes fatigue away at
        public static float FatigueMin = 0f;      // minutes of work until tired; 0 = off
        public static float ExhaustedMin = 120f;  // minutes of work until exhausted (the second level); not above FatigueMin = no second level
        public static float SpeedRested = 1f, SpeedTired = 0.75f, SpeedExhausted = 0.25f;   // work speed of a rested / tired / exhausted team; linear between the levels
        public const float MinWoundEff = 0.25f;   // a wounded team works at its health, but not below this
        const float DefaultHit = 25f;             // warhead power taken when the hit's own is unknown (the median of the game's ammunition)

        /// <summary>Transfers take time (TransferSpeed or MusterTime not 0): walking teams, no recall, the optimised Auto DC.</summary>
        public static bool TransfersOn { get { return Speed > 0f || Muster > 0f; } }
        public static int[][] WarTable = Parse("0=1, 500=2, 1500=3, 5000=4, 20000=5");
        public static int[][] SubTable = Parse("0=1, 1000=2, 5000=3, 8000=4");
        public static int[][] CivTable = Parse("0=1, 20000=2");

        public enum St { Pool, Moving, InSection, Injured, Dead }

        public sealed class Team
        {
            public St State;
            public int Section = -1;     // InSection: where; Moving: where to (-1 = the reserve)
            public int From = -1;        // Moving: where from (-1 = the reserve)
            public double Until, Total;  // Moving / Injured: when it is over, and how long it takes in all
            public float Health = 1f;    // 0..1 of the maximum; 0 = dead
            public double Fatigue;       // seconds of work in a row (at most twice the limit); the reserve takes it away at FatigueRecover % of that speed
            public double Arrived;       // InSection: when it got there (Auto DC does not pull a team that has just arrived)
            public int Task, Doing;      // InSection: the task given by hand (DcControl, 0 = by priority) and what it did last tick
            public bool Back;            // Moving: turned back (Cancel Transfer) - no muster in its time
            public double Stun;          // concussion: seconds left in the reserve (Pool only counts it down); Auto DC does not send a concussed team
            public bool Rest;            // AutoRest: sent to rest (wounded / exhausted); Auto DC uses it again only when the rest is over
        }

        sealed class Ship { public readonly List<Team> Teams = new List<Team>(); public int Timers; public double LastT = -1; public double InjAcc; public readonly List<KeyValuePair<int, float>> Pending = new List<KeyValuePair<int, float>>(); }
        static readonly ConditionalWeakTable<object, StrongBox<float>> Disp = new ConditionalWeakTable<object, StrongBox<float>>();
        static readonly ConditionalWeakTable<object, Ship> Ships = new ConditionalWeakTable<object, Ship>();

        // game members
        static bool _ok, _bypass;
        static PropertyInfo _teams, _defaults, _gameTime, _length;
        static MethodInfo _set, _send;
        static FieldInfo _timers, _sinking, _count, _obp, _lastRecall, _base;
        static Fld<bool> _gSinking; static Fld<object> _gBase; static Fld<List<double>> _gTimers;   // fast access in the tick (Fast.cs)
        static Prop<int[]> _gTeams; static StaticNum _nTime; static Prop<bool> _gDestroyed;
        static PropertyInfo _destroyed;

        public static bool Init(Assembly asm)
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            try
            {
                var t = asm.GetType("SeaPower.Compartments");
                _teams = t.GetProperty("DamageControlTeamsNumbers", all);
                _defaults = t.GetProperty("DamageControlTeamDefaultsNumber", all);
                _set = t.GetMethod("SetDamageControlTeamsNumbers", all);
                _send = t.GetMethod("SendDCTeamToCompartment", all);
                _timers = t.GetField("_damageControlTeamsDisabledTimers", all);
                _sinking = t.GetField("_isSinking", all);
                _count = t.GetField("_compartmentsCount", all);
                _obp = t.GetField("_obp", all);
                _lastRecall = t.GetField("_dcTeamsLastRecall", all);
                _base = t.GetField("_baseObject", all);
                var tBo = asm.GetType("SeaPower.ObjectBase");
                _destroyed = tBo == null ? null : tBo.GetProperty("IsDestroyed", all);
                _gameTime = asm.GetType("SeaPower.GameTime").GetProperty("missionElapsedTime", all);
                _length = asm.GetType("SeaPower.ObjectBaseParameters").GetProperty("_length", all);
                _ok = _teams != null && _defaults != null && _set != null && _send != null && _timers != null && _sinking != null && _count != null && _gameTime != null;
                if (_ok)
                {
                    _gSinking = new Fld<bool>(_sinking); _gTimers = new Fld<List<double>>(_timers); _gTeams = new Prop<int[]>(_teams); _nTime = new StaticNum(_gameTime);
                    if (_base != null) _gBase = new Fld<object>(_base);
                    if (_destroyed != null) _gDestroyed = new Prop<bool>(_destroyed);
                }
            }
            catch (Exception e) { Trace("DcTeams.Init: " + e); _ok = false; }
            return _ok;
        }

        // ------------------------------------------------------------ tables "tons=teams, ..."

        public static int[][] Parse(string text)
        {
            var list = new List<int[]>();
            foreach (var part in (text ?? "").Split(','))
            {
                var kv = part.Split('=');
                int tons, n;
                if (kv.Length == 2 && int.TryParse(kv[0].Trim(), out tons) && int.TryParse(kv[1].Trim(), out n) && n > 0) list.Add(new[] { tons, n });
            }
            list.Sort((a, b) => a[0].CompareTo(b[0]));
            if (list.Count == 0) list.Add(new[] { 0, 1 });
            return list.ToArray();
        }

        static int Lookup(int[][] table, float tons)
        {
            int n = table[0][1];
            foreach (var row in table) if (tons >= row[0]) n = row[1];
            return n;
        }

        /// <summary>Called from Compartments.Init (AdmPlugin.ApplyHull): the ship's number of teams, all in the reserve.</summary>
        public static void SetCount(object comp, float displacement, bool isSub, bool isCiv, int iniOverride)
        {
            try { Disp.GetOrCreateValue(comp).Value = displacement; } catch { }
            if (!_ok || iniOverride > 0) return;   // NumberOfDCTeams in the ship's ini: the game's value stays
            int n = Lookup(isSub ? SubTable : isCiv ? CivTable : WarTable, displacement);
            try
            {
                _defaults.SetValue(comp, n, null);
                _set.Invoke(comp, new object[] { 5, n });
            }
            catch (Exception e) { Trace("DcTeams.SetCount: " + e.Message); }
        }

        /// <summary>The mod's number of teams for a ship (tables; NumberOfDCTeams in its ini wins); -1 = leave it.</summary>
        public static int ModCount(float displacement, bool isSub, bool isCiv, int iniOverride)
        {
            if (iniOverride > 0) return iniOverride;
            return Lookup(isSub ? SubTable : isCiv ? CivTable : WarTable, displacement);
        }

        /// <summary>The game's number of teams (Compartments.Init): civilian 1; submarine 1, over 5000 t 2; others 1, over 7000 t 2, over 24000 t 3.</summary>
        public static int GameCount(float displacement, bool isSub, bool isCiv, int iniOverride)
        {
            if (iniOverride > 0) return iniOverride;
            if (isCiv) return 1;
            if (isSub) return displacement > 5000f ? 2 : 1;
            return displacement > 24000f ? 3 : displacement > 7000f ? 2 : 1;
        }

        /// <summary>
        /// A ship at sea gets another number of teams (settings changed, Alternative Damage Control switched): teams added to the
        /// reserve, or taken from the reserve first, then from the sections (last section first).
        /// </summary>
        public static void Retarget(object comp, int total, string who = null)
        {
            if (!_ok || comp == null || total < 1) return;
            int cur = Convert.ToInt32(_defaults.GetValue(comp, null));
            if (cur == total) return;
            var counts = Counts(comp);
            if (counts == null || counts.Length < 6) return;
            int diff = total - cur;
            if (diff > 0) Set(comp, 5, counts[5] + diff);
            else
            {
                int take = -diff;
                int fromPool = Math.Min(take, counts[5]);
                if (fromPool > 0) { Set(comp, 5, counts[5] - fromPool); take -= fromPool; }
                for (int i = 4; i >= 0 && take > 0; i--)
                {
                    counts = Counts(comp);
                    int t = Math.Min(take, counts[i]);
                    if (t > 0) { Set(comp, i, counts[i] - t); take -= t; }
                }
            }
            _defaults.SetValue(comp, total, null);
            Ship s;
            if (Ships.TryGetValue(comp, out s)) Reconcile(comp, s);
            Info("DC teams" + (who != null ? " of " + who : "") + ": " + cur + " -> " + total + (IsEnabled() ? " (the mod's table)" : " (the game's rule)"));
        }

        /// <summary>Alternative Damage Control switched off: teams on the move arrive, knocked-out and lost ones are back in the reserve.</summary>
        public static void ReleaseAll(object comp)
        {
            Ship s;
            if (!_ok || comp == null || !Ships.TryGetValue(comp, out s)) return;
            foreach (var t in s.Teams)
            {
                var counts = Counts(comp);
                if (counts == null) return;
                if (t.State == St.Moving && t.Section >= 0 && t.Section < 5) { Set(comp, t.Section, counts[t.Section] + 1); t.State = St.InSection; t.Arrived = Now(); }
                else if (t.State == St.Moving || t.State == St.Injured || t.State == St.Dead) { Set(comp, 5, counts[5] + 1); t.State = St.Pool; t.Section = -1; }
                t.Health = 1f; t.Fatigue = 0;
            }
        }

        /// <summary>Multiplier of every damage control work rate (Repair* methods, after the crew's rate is read).</summary>
        public static float WorkMul = 1f;       // set around one section's repair calls (DcControl): teams working amid a fire they do not fight
        public static float FireWorkEff = 1f;   // [FireAndFlooding] FireWorkEfficiency / 100 (1 = off)
        public static float Eff(float v) { return IsEnabled() ? v * Effectiveness * WorkMul * ShipMul : v; }
        /// <summary>The same without the engine penalty: the repair of systems.</summary>
        public static float EffSys(float v) { return IsEnabled() ? v * Effectiveness * WorkMul : v; }
        public static float EngineEff = 1f;     // [Systems] NoEngineTeamEffectiveness / 100: the teams' effectiveness (except systems repair) while the ship's engine is out of order (the Engine module, not the propulsion); 1 = off
        public static Func<object, bool> EngineOut = c => false;
        public static float ShipMul = 1f;       // of the ship that is ticking now (Tick): its engine penalty
        /// <summary>The engine penalty of a ship's teams: EngineEff while none of its engines works, else 1.</summary>
        public static float EngineMulOf(object comp)
        {
            if (comp == null || EngineEff >= 1f || !IsEnabled()) return 1f;
            try { return EngineOut(comp) ? EngineEff : 1f; } catch { return 1f; }
        }

        // ------------------------------------------------------------ health and fatigue

        public static bool HealthOn { get { return HealthMul > 0f; } }
        public static float FatigueLimit { get { return FatigueMin * 60f; } }
        public static float ExhaustedLimit { get { return ExhaustedMin * 60f > FatigueMin * 60f ? ExhaustedMin * 60f : 0f; } }   // 0 = no second level

        /// <summary>The work speed the fatigue allows: rested at 0, tired at the first level, exhausted at the second; linear between.</summary>
        public static float FatigueMul(double f)
        {
            return Math.Max(SpeedExhausted, FatigueCurve(f));   // fatigue never takes the speed below the exhausted one
        }

        static float FatigueCurve(double f)
        {
            float t1 = FatigueLimit, t2 = ExhaustedLimit;
            if (t1 <= 0f) return 1f;
            if (f <= 0) return SpeedRested;
            if (f < t1) return SpeedRested + (SpeedTired - SpeedRested) * (float)(f / t1);
            if (t2 <= 0f) return SpeedTired;
            if (f < t2) return SpeedTired + (SpeedExhausted - SpeedTired) * (float)((f - t1) / (t2 - t1));
            return SpeedExhausted;
        }

        /// <summary>0 = fresh, 1 = tired, 2 = exhausted.</summary>
        public static int FatigueLevel(double f)
        {
            if (!IsEnabled() || FatigueMin <= 0f) return 0;
            if (ExhaustedLimit > 0f && f >= ExhaustedLimit) return 2;
            return f >= FatigueLimit ? 1 : 0;
        }

        /// <summary>
        /// The ship's team health in points, 1..100 by displacement (x TeamHealth, rounded to whole points, at least 1): 100 is a ship with a crew of 1000 and more (about 100000 t and up),
        /// below that it falls with the crew, which grows roughly as the square root of displacement: 1000 t = 10, 4000 t = 20, 10000 t = 32, 30000 t = 55.
        /// A hit wounds a team by the warhead power of the ammunition (the game's ammunition: 0..196, half of it under 25).
        /// </summary>
        public static float MaxHp(object comp)
        {
            StrongBox<float> d;
            float tons = comp != null && Disp.TryGetValue(comp, out d) && d.Value > 0f ? d.Value : 1000f;
            return MaxHpFor(tons);
        }

        /// <summary>The team health of a ship of the given displacement (tons), with the Max health multiplier.</summary>
        public static float MaxHpFor(float tons) { return MaxHpFor(tons, HealthMul); }

        /// <summary>The same with the multiplier given (the settings window's table: values not applied yet).</summary>
        public static float MaxHpFor(float tons, float mul)
        {
            double hp = 100.0 * Math.Pow(Math.Max(1.0, tons) / 100000.0, 0.5);
            hp = Math.Max(1.0, Math.Min(100.0, hp)) * mul;
            return (float)Math.Max(1.0, Math.Round(hp));
        }

        /// <summary>
        /// The chance that a hit of the given power wounds a team of the given health (before the limit of 100%): power / 12 / sqrt(health) x WoundChance, in percent -
        /// a 90 mm shell (power 3) against health 100 (a big ship): 2.5%; a 356 mm (25): 21%; a 381 mm (32): 27%; against health 2 (a patrol boat) about 7 times that.
        /// </summary>
        public static double WoundOdds(float power, float hp) { return WoundOdds(power, hp, WoundChance); }

        public static double WoundOdds(float power, float hp, double wc)
        {
            if (wc <= 0.0 || hp <= 0f || power <= 0f) return 0.0;
            return power / 12.0 / Math.Sqrt(Math.Max(1f, hp)) * wc;
        }

        /// <summary>The average wound of a team that is wounded by a hit, as a part of its full health (0..1): 0.2 x power^0.6 / health^0.3 x HitWound, at most the whole.
        /// Against health 100: 90 mm about 10%, 152 mm AP 17%, 356 mm 36%, 381 mm 41%.</summary>
        public static double WoundMean(float power, float hp, double hitWound)
        {
            if (hp <= 0f || power <= 0f || hitWound <= 0.0) return 0.0;
            return Math.Min(1.0, 0.2 * Math.Pow(power, 0.6) / Math.Pow(Math.Max(1f, hp), 0.3) * hitWound);
        }

        // the power of the last hit on a ship's compartments (Blastzone.ProcessCompartmentHit, ReserveHits): a team knocked out takes it as a wound
        static readonly ConditionalWeakTable<object, StrongBox<float>> LastHit = new ConditionalWeakTable<object, StrongBox<float>>();
        public static void NoteHit(object comp, float power)
        {
            if (comp == null || power <= 0f) return;
            var b = LastHit.GetOrCreateValue(comp);
            if (power > b.Value) b.Value = power;
        }

        /// <summary>
        /// The wound of a team hit by a warhead of this power, as a part of its full health (0 = not wounded). The chance is 5.4% x power^1.83 / R^1.05 x WoundChance (R = health^0.8; q = power / R; the bigger the ship, the smaller;
        /// the bigger the warhead, the larger - even the weakest hit has a small chance); the wound is a random part of the power (x HitWound), at most the whole.
        /// </summary>
        static float WoundOf(object comp, float power) { double odds; return WoundOf(comp, power, out odds); }

        /// <summary>
        /// A team wounded by a weapon may be concussed: HealTime +- HealTimeSpread seconds in the reserve (counted there, next to its health). The chance is the share of the
        /// team's health that the wound takes: wound / health before the wound / 2 x ConcussionChance, at most 100% (a fresh team wounded by 20%: 10%; a team with 40% left
        /// wounded by 20%: 25%). Call it after the wound is taken off the health. wound &lt; 0 = not known (the game's knock-out without health): always concussed.
        /// </summary>
        static string No(Ship s, Team t) { return "#" + (s.Teams.IndexOf(t) + 1); }

        static bool Concuss(Team t, float wound = -1f, string who = "")
        {
            if (StunTime <= 0f) return false;
            if (wound >= 0f)
            {
                double before = Math.Max(0.01, Math.Min(1.0, (double)t.Health) + wound);
                double chance = Math.Min(1.0, wound / before / 2.0 * StunChance);
                bool yes = Rnd.NextDouble() < chance;
                Trace("DC team " + who + " concussion: wound " + (wound * 100f).ToString("0", CultureInfo.InvariantCulture) + "% of " + (before * 100.0).ToString("0", CultureInfo.InvariantCulture) + "% health, chance " +
                      (chance * 100.0).ToString("0", CultureInfo.InvariantCulture) + "% -> " + (yes ? "concussed" : "not concussed"));
                if (!yes) return false;
            }
            double sec = StunTime + (StunSpread > 0f ? (Rnd.NextDouble() * 2.0 - 1.0) * StunSpread : 0.0);
            t.Stun = Math.Max(0.0, sec);
            return t.Stun > 0.0;
        }

        /// <summary>The same; odds is the chance that was rolled (for the trace statistics).</summary>
        static float WoundOf(object comp, float power, out double odds) { return WoundOf(comp, power, out odds, 1.0); }

        /// <summary>The same with one more multiplier of the chance (the reserve: ReserveWoundChance).</summary>
        static float WoundOf(object comp, float power, out double odds, double chanceMul)
        {
            odds = 0.0;
            float max = MaxHp(comp);
            if (max <= 0f || power <= 0f) return 0f;
            // the chance of a wound: WoundOdds (over 100% = sure); the wound is a random value around the mean (WoundMean): uniform up to twice the mean,
            // or, when twice the mean is over the whole, from (twice the mean - 1) to the whole
            odds = WoundOdds(power, max) * chanceMul;
            if (Rnd.NextDouble() >= odds) return 0f;
            double mean = WoundMean(power, max, HitWound), hi = Math.Min(1.0, 2.0 * mean), lo = Math.Max(0.0, 2.0 * mean - 1.0);
            return (float)(lo + Rnd.NextDouble() * (hi - lo));
        }

        /// <summary>Hits on a section (Blastzone, ReserveHits) waiting for the next tick: with AnyIntegrity they wound the section's teams.</summary>
        public static void QueueHit(object comp, int section, float power)
        {
            Ship s;
            if (!_ok || comp == null || !AnyIntegrity || !HealthOn || !IsEnabled() || section < 0 || section > 4) return;
            if (!Ships.TryGetValue(comp, out s)) { WoundStats.NoShip++; return; }
            if (s.Pending.Count > 40) { WoundStats.Overflow++; return; }
            WoundStats.Queued++;
            s.Pending.Add(new KeyValuePair<int, float>(section, power));
        }

        /// <summary>One queued hit: a random team working in the section gets the roll for a wound; wounded, it walks to the reserve (dead at 0).</summary>
        static void ApplySectionHit(object comp, Ship s, int section, float power, double now)
        {
            // the teams that can be hit: those working in the section and those on their way that are passing it just now
            var here = s.Teams.FindAll(x => x.State == St.InSection && x.Section == section);
            int working = here.Count;
            here.AddRange(s.Teams.FindAll(x => x.State == St.Moving && SectionOnTheWay(x, now) == section));
            WoundStats.SecHits++;
            if (here.Count == 0) { WoundStats.SecNoTeam++; Trace("Hit on section " + (section + 1) + ": power " + power.ToString("0.#", CultureInfo.InvariantCulture) + ", no team working there"); return; }
            var t = here[Rnd.Next(here.Count)];
            bool walking = t.State == St.Moving;
            double odds;
            float wound = WoundOf(comp, power, out odds);
            WoundStats.Rolled(false, odds, wound);
            Trace("Hit on section " + (section + 1) + ": power " + power.ToString("0.#", CultureInfo.InvariantCulture) + ", team health scale " + MaxHp(comp).ToString("0") + ", chance " + (odds * 100.0).ToString("0.#", CultureInfo.InvariantCulture) +
                  "%, teams there " + working + (here.Count > working ? " + " + (here.Count - working) + " on the way" : "") + " -> " + (wound > 0f ? "wound " + (wound * 100f).ToString("0.#", CultureInfo.InvariantCulture) + "%" + (walking ? " (a team on the way)" : "") : "missed"));
            if (wound <= 0f) return;
            Wound(comp, s, t, section, wound, walking, now);
        }

        /// <summary>A wound (part of the full health) on a team in a section or on its way: it keeps working weaker, or is concussed and walks to the reserve, or dies.</summary>
        static void Wound(object comp, Ship s, Team t, int section, float wound, bool walking, double now, bool concuss = true)
        {
            t.Health -= wound;
            bool dead = t.Health <= 0f;
            bool stunned = !dead && concuss && Concuss(t, wound, No(s, t));
            if (!dead && !stunned)
            {
                // wounded, not concussed: the team keeps working (or walking), only weaker (its health)
                Trace("DC team " + No(s, t) + " wounded (section " + section + (walking ? ", on the way" : "") + "), health " + t.Health.ToString("0.00", CultureInfo.InvariantCulture) + ", goes on");
                return;
            }
            if (!walking)
            {
                var counts = Counts(comp);
                if (counts != null && section < counts.Length && counts[section] > 0) Set(comp, section, counts[section] - 1);
            }
            Leave(t);
            if (dead) { t.State = St.Dead; t.Health = 0f; Trace("DC team " + No(s, t) + " dead (section " + section + (walking ? ", on the way" : "") + ")"); }
            else
            {
                t.State = St.Injured;
                t.Total = InjuredTime(comp, section);
                t.Until = now + t.Total;
                Trace("DC team " + No(s, t) + " wounded and concussed (section " + section + (walking ? ", on the way" : "") + "), health " + t.Health.ToString("0.00", CultureInfo.InvariantCulture));
            }
            t.Section = -1; t.From = section;
        }

        /// <summary>The section a team on its way is in just now (the straight line from where it left to where it goes; the reserve is the central section).</summary>
        static int SectionOnTheWay(Team t, double now)
        {
            int from = t.From < 0 ? 2 : t.From, to = t.Section < 0 ? 2 : t.Section;
            double f = t.Total > 0.0 ? 1.0 - (t.Until - now) / t.Total : 1.0;
            f = Math.Max(0.0, Math.Min(1.0, f));
            return (int)Math.Round(from + (to - from) * f);
        }

        static float TakeHit(object comp)
        {
            StrongBox<float> b;
            if (!LastHit.TryGetValue(comp, out b) || b.Value <= 0f) return DefaultHit;
            float v = b.Value; b.Value = 0f;
            return v;
        }

        /// <summary>A hit on the central compartment with this chance (%) wounds one team resting in the reserve (ReserveHits).</summary>
        public static void ReserveHit(object comp, float chancePct, float power)
        {
            if (!_ok || comp == null || !ReserveHits || !HealthOn || !IsEnabled() || chancePct <= 0f) return;
            Ship s;
            if (!Ships.TryGetValue(comp, out s)) return;
            var pool = s.Teams.FindAll(x => x.State == St.Pool);
            WoundStats.ResHits++;
            if (pool.Count == 0) { WoundStats.ResNoPool++; return; }
            if (Rnd.NextDouble() * 100.0 >= chancePct) { WoundStats.ResChanceMiss++; return; }
            var t = pool[Rnd.Next(pool.Count)];
            double odds;
            float wound = WoundOf(comp, power, out odds, ReserveWoundChance);
            WoundStats.Rolled(true, odds, wound);
            t.Health -= wound;
            if (wound > 0f) Concuss(t, wound, No(s, t));
            Trace("Hit on the central compartment: power " + power.ToString("0.#", CultureInfo.InvariantCulture) + ", chance to reach the reserve " + chancePct.ToString("0") + "%, wound chance " + (odds * 100.0).ToString("0.#", CultureInfo.InvariantCulture) +
                  "% -> " + (wound > 0f ? "wound " + (wound * 100f).ToString("0.#", CultureInfo.InvariantCulture) + "%" : "missed"));
            if (t.Health <= 0f)
            {
                var counts = Counts(comp);
                if (counts != null && counts.Length > 5 && counts[5] > 0) Set(comp, 5, counts[5] - 1);
                Leave(t);
                t.State = St.Dead; t.Health = 0f; t.Section = -1; t.From = -1;
                Trace("DC team " + No(s, t) + " dead in the reserve (central compartment hit)");
            }
            else if (wound > 0f) Trace("DC team " + No(s, t) + " in the reserve wounded, health " + t.Health.ToString("0.00", CultureInfo.InvariantCulture));
        }

        public static bool Wounded(Team t) { return Wounded(t.Health); }
        public static bool Tired(Team t) { return Tired(t.Fatigue); }
        public static bool Wounded(float health) { return IsEnabled() && HealthOn && health < 0.995f; }
        public static bool Tired(double fatigue) { return FatigueLevel(fatigue) >= 1; }

        /// <summary>How well a team works now: its health (not below MinWoundEff) and, when tired, half of that.</summary>
        public static float EffOf(float health, double fatigue)
        {
            if (!IsEnabled()) return 1f;
            float e = Wounded(health) ? Math.Max(MinWoundEff, health) : 1f;
            return FatigueMin > 0f ? e * FatigueMul(fatigue) : e;
        }

        public static float TeamEff(Team t)
        {
            if (t == null || !IsEnabled()) return 1f;
            float e = Wounded(t) ? Math.Max(MinWoundEff, t.Health) : 1f;
            if (FatigueMin <= 0f) return e;
            return e * FatigueMul(t.Fatigue);   // wounds and fatigue are separate multipliers
        }

        /// <summary>" (Wounded)" / " (Tired)" / " (Wounded, Tired)" for the teams that work slower because of it; "" when none.</summary>
        public static string Status(Team t) { return StatusOf(t.Health, t.Fatigue); }

        public static string StatusOf(float health, double fatigue)
        {
            bool w = Wounded(health);
            int lv = FatigueLevel(fatigue);
            string f = lv == 2 ? Loc.T("Exhausted") : lv == 1 ? Loc.T("Tired") : "";
            return w && f.Length > 0 ? Loc.T("Wounded") + ", " + f : w ? Loc.T("Wounded") : f;
        }

        /// <summary>Team health and fatigue, every tick: fire wounds, reserve recovery, work builds fatigue.</summary>
        static readonly bool[] _fought = new bool[5];
        static void Condition(object comp, Ship s, double dt)
        {
            float lim = FatigueLimit;
            int heavy = -1;
            // a section where at least one team fights the fire: the fire wounds none of the teams there
            var fought = _fought; Array.Clear(fought, 0, 5);   // reused (main thread): no array every physics tick
            foreach (var f in s.Teams) if (f.State == St.InSection && f.Doing == DcControl.TaskFire && f.Section >= 0 && f.Section < 5) fought[f.Section] = true;
            // injuries at work: every second, the teams that work in a burning / flooded section may be hurt
            if (WorkInjuries && HealthOn && WorkChance > 0f)
            {
                s.InjAcc += dt;
                if (s.InjAcc >= 1.0) { WorkInjure(comp, s, s.InjAcc); s.InjAcc = 0.0; }
            }
            foreach (var t in s.Teams)
            {
                if (t.State == St.Pool)
                {
                    if (t.Stun > 0.0) t.Stun = Math.Max(0.0, t.Stun - dt);
                    if (HealthOn && t.Health < 1f) t.Health = Math.Min(1f, t.Health + RegenRate / 100f * (float)dt);
                    if (t.Fatigue > 0) t.Fatigue = Math.Max(0, t.Fatigue - dt * FatigueRecover / 100.0);
                    if (AutoRest)
                    {
                        if (heavy < 0) { bool h = false; try { h = Heavy(comp); } catch { } heavy = h ? 1 : 0; }
                        if (!t.Rest) { if ((HealthOn && t.Health < RestHealth) || (heavy == 0 && FatigueLevel(t.Fatigue) >= 2)) t.Rest = true; }
                        else
                        {
                            // a ship in a bad way: no rest for fatigue - a team rests only to be treated, back at health 50% whatever its fatigue;
                            // otherwise full health, no fatigue
                            bool done = heavy == 1 ? (!HealthOn || t.Health >= HeavyHealth) : (!HealthOn || t.Health >= 0.995f) && t.Fatigue <= 0;
                            if (done) { t.Rest = false; Trace("DC team rested" + (heavy == 1 ? " (shortened: the ship is in a bad way - no rest for fatigue)" : "")); }
                        }
                    }
                }
                else if (t.State == St.Moving)
                {
                    if (lim > 0f) t.Fatigue = Math.Min(ExhaustedLimit > 0f ? ExhaustedLimit : 2.0 * lim, t.Fatigue + dt);   // walking tires as work does
                }
                else if (t.State == St.InSection)
                {
                    if (lim > 0f && t.Doing != DcControl.TaskNone && t.Doing != DcControl.TaskIdle) t.Fatigue = Math.Min(ExhaustedLimit > 0f ? ExhaustedLimit : 2.0 * lim, t.Fatigue + dt);
                    if (HealthOn && FireWound > 0f && t.Section >= 0 && t.Section < 5 && !fought[t.Section])
                    {
                        float fire = DcControl.FireLevel(comp, t.Section);
                        if (fire > 0f)
                        {
                            t.Health -= FireWound / 100f * fire * (float)dt;
                            WoundStats.FireLoss += FireWound / 100f * fire * dt;
                            if (t.Health <= 0f)
                            {
                                var counts = Counts(comp);
                                if (counts != null && t.Section < counts.Length && counts[t.Section] > 0) Set(comp, t.Section, counts[t.Section] - 1);
                                int sec = t.Section;
                                Leave(t);
                                t.State = St.Dead; t.Health = 0f; t.From = sec; t.Section = -1;
                                Trace("DC team burnt (section " + sec + ")");
                            }
                        }
                    }
                }
            }
        }

        static readonly float[] _injP = new float[5];
        static readonly List<Team> _injTeams = new List<Team>();

        /// <summary>
        /// Injuries at work: each team that works in a section (any task, also putting the fire out) has, per minute, a chance of
        /// WorkChance x (20% x fire + 5% x water + 5% if a hole leaks there + 5% while the ship's engine is out of order); hurt, it loses InjStrength x WorkPower
        /// of its full health (then as any wound: a concussion sends it to the reserve, at 0 it dies). Called every second of game time with the time since the last call.
        /// </summary>
        static void WorkInjure(object comp, Ship s, double dt)
        {
            try
            {
                bool engine = false;
                try { engine = EngineOut(comp); } catch { }
                var inj = _injTeams; inj.Clear();
                foreach (var t in s.Teams) if (t.State == St.InSection && t.Section >= 0 && t.Section < 5 && t.Doing != DcControl.TaskNone && t.Doing != DcControl.TaskIdle) inj.Add(t);
                if (inj.Count == 0) return;
                var pm = _injP; for (int i = 0; i < 5; i++) pm[i] = -1f;
                double now = Now();
                foreach (var t in inj)
                {
                    int sec = t.Section;
                    if (pm[sec] < 0f)
                    {
                        float fire, water; bool leak;
                        pm[sec] = SectionEffects.Readout(comp, sec, out fire, out water, out leak)
                            ? (InjFire * fire + InjWater * water + (leak ? InjLeak : 0f) + (engine ? InjEngine : 0f)) * WorkChance : 0f;
                    }
                    float perMin = Math.Min(1f, pm[sec]);
                    if (perMin <= 0f) continue;
                    double p = 1.0 - Math.Pow(1.0 - perMin, dt / 60.0);
                    WoundStats.WorkRolls++;
                    if (Rnd.NextDouble() >= p) continue;
                    float wound = Math.Min(t.Health, InjStrength * WorkPower);
                    if (WorkPower > 0f && wound <= 0f) wound = InjStrength * WorkPower;
                    if (wound <= 0f) continue;
                    WoundStats.WorkHurt++; WoundStats.WorkLoss += wound;
                    Trace("Work injury: team " + No(s, t) + " in section " + (sec + 1) + ", chance " + (perMin * 100f).ToString("0.#", CultureInfo.InvariantCulture) + "% a minute -> hurt " + (wound * 100f).ToString("0.#", CultureInfo.InvariantCulture) + "%");
                    Wound(comp, s, t, sec, wound, false, now, false);   // an injury at work only takes health: no concussion
                }
            }
            catch (Exception e) { Trace("DcTeams.WorkInjure: " + e.Message); }
        }

        // ------------------------------------------------------------ helpers

        static double Now()
        {
            try { return _nTime != null ? _nTime.Get() : Convert.ToDouble(_gameTime.GetValue(null, null), CultureInfo.InvariantCulture); } catch { return 0; }
        }

        static int[] Counts(object comp) { return _gTeams != null ? _gTeams.Get(comp) : _teams.GetValue(comp, null) as int[]; }

        /// <summary>The team leaves its section: a task given by hand stays with the section it was given for.</summary>
        static void Leave(Team t) { t.Task = 0; t.Doing = 0; t.Back = false; }

        /// <summary>Sinking or destroyed: nothing to do for the teams any more (the game stops damage control too).</summary>
        public static bool Out(object comp)
        {
            try
            {
                if (_gSinking != null ? _gSinking.Get(comp) : (bool)_sinking.GetValue(comp)) return true;
                var bo = _base == null ? null : _gBase != null ? _gBase.Get(comp) : _base.GetValue(comp);
                if (bo == null || _destroyed == null) return false;
                return _gDestroyed != null ? _gDestroyed.Get(bo) : (bool)_destroyed.GetValue(bo, null);
            }
            catch { return false; }
        }

        static void Set(object comp, int i, int v) { _set.Invoke(comp, new object[] { i, v }); }

        /// <summary>The ship's length, metres (ObjectBaseParameters._length); 0 when unknown.</summary>
        public static float ShipLength(object comp)
        {
            try { var obp = _obp == null ? null : _obp.GetValue(comp); if (obp != null && _length != null) return Math.Max(0f, Convert.ToSingle(_length.GetValue(obp, null))); } catch { }
            return 0f;
        }

        /// <summary>Walk between section i and the middle of the ship, with the muster time; rounded to 10 s.</summary>
        public static float TransferTime(object comp, int i)
        {
            float len = 100f;
            try { var obp = _obp.GetValue(comp); if (obp != null && _length != null) len = Convert.ToSingle(_length.GetValue(obp, null)); } catch { }
            if (len <= 0f) len = 100f;
            int count = 5;
            try { count = Math.Max(1, (int)_count.GetValue(comp)); } catch { }
            float pos = (i + 0.5f) / count;   // place of the section along the hull, 0..1
            float dist = Math.Abs(pos - 0.5f) * len;
            float t = Muster + (Speed > 0f ? dist / Speed * 60f : 0f);
            return t <= 0f ? 0f : Math.Max(10f, (float)Math.Round(t / 10f) * 10f);
        }

        /// <summary>The way of a wounded team back to the reserve: a team hit in the middle section (the reserve is there, nothing to walk) is back at once, no muster.</summary>
        public static float InjuredTime(object comp, int section)
        {
            int count = 5;
            try { count = Math.Max(1, (int)_count.GetValue(comp)); } catch { }
            if (Math.Abs((section + 0.5f) / count - 0.5f) < 0.001f) return 0f;
            return TransferTime(comp, section);
        }

        /// <summary>Walk between two places (-1 = the reserve, in the middle of the ship), with the muster time; rounded to 10 s.</summary>
        public static float TransferTime(object comp, int a, int b)
        {
            float len = 100f;
            try { var obp = _obp.GetValue(comp); if (obp != null && _length != null) len = Convert.ToSingle(_length.GetValue(obp, null)); } catch { }
            if (len <= 0f) len = 100f;
            int count = 5;
            try { count = Math.Max(1, (int)_count.GetValue(comp)); } catch { }
            Func<int, float> pos = i => i < 0 ? 0.5f : (i + 0.5f) / count;
            float dist = Math.Abs(pos(a) - pos(b)) * len;
            float t = Muster + (Speed > 0f ? dist / Speed * 60f : 0f);
            return t <= 0f ? 0f : Math.Max(10f, (float)Math.Round(t / 10f) * 10f);
        }

        static Ship Get(object comp)
        {
            Ship s;
            if (Ships.TryGetValue(comp, out s)) return s;
            s = Ships.GetOrCreateValue(comp);
            Reconcile(comp, s);
            return s;
        }

        /// <summary>
        /// Makes the teams in the reserve and in the sections match the game's counts (start of a mission, a loaded game, the
        /// game's own resets). Teams on the move, recovering or dead are kept; a team missing is added, a team too many removed.
        /// </summary>
        static void Reconcile(object comp, Ship s)
        {
            var counts = Counts(comp);
            if (counts == null) return;
            int total = Total(comp);
            // teams stay where they are as far as the counts allow (their numbers stay with them); the rest are moved
            var need = new int[6];
            int counted = 0;
            for (int loc = 0; loc < 6 && loc < counts.Length; loc++) { need[loc] = Math.Max(0, counts[loc]); counted += need[loc]; }
            var spare = new List<Team>();
            var other = new List<Team>();   // on the move, recovering, lost: in no count of the game
            foreach (var t in s.Teams)
            {
                if (t.State != St.Pool && t.State != St.InSection) { other.Add(t); continue; }
                int loc = t.State == St.Pool ? 5 : t.Section;
                if (loc >= 0 && loc < 6 && need[loc] > 0) need[loc]--; else spare.Add(t);
            }
            // strict accounting: the ship has 'total' teams. The game may put them all back into its counts itself (RepairAllDamage:
            // all in the reserve) - teams on the move / recovering / lost beyond what is left are those teams: they take the
            // places first (lost ones first), so no team is ever counted twice
            int allowed = total > 0 ? Math.Max(0, total - counted) : other.Count;
            if (other.Count > allowed)
            {
                other.Sort((a, b) => Rank(a).CompareTo(Rank(b)));
                for (int k2 = 0; k2 < other.Count - allowed; k2++) spare.Add(other[k2]);
            }
            foreach (var sp in spare) if (sp.Stun > 0.0) Trace("DC teams reconciled: a concussed team (" + sp.Stun.ToString("0", CultureInfo.InvariantCulture) + " s left, " + sp.State + ") is moved or dropped");
            double now = Now();
            int k = 0, made = 0;
            for (int loc = 5; loc >= 0; loc--)
                for (; need[loc] > 0; need[loc]--)
                {
                    Team t;
                    if (k < spare.Count) t = spare[k++];
                    else { t = new Team(); s.Teams.Add(t); made++; }
                    if (t.State != (loc == 5 ? St.Pool : St.InSection) || t.Section != (loc == 5 ? -1 : loc)) Leave(t);
                    t.State = loc == 5 ? St.Pool : St.InSection;
                    t.Section = loc == 5 ? -1 : loc;
                    if (other.Contains(t)) { t.Health = 1f; t.Fatigue = 0; }   // a lost / recovering team the game put back: whole again
                    if (loc < 5) t.Arrived = now;
                }
            int removed = spare.Count - k;
            for (; k < spare.Count; k++) s.Teams.Remove(spare[k]);
            if (made > 0 || removed > 0) Trace("DC teams reconciled: +" + made + " / -" + removed + ", now " + s.Teams.Count + " of " + total);
            if (total > 0 && s.Teams.Count > total)
                Info("DC teams: " + s.Teams.Count + " team objects for " + total + " teams (game counts " + counted + ")");
        }

        /// <summary>Which teams outside the game's counts give way first: lost, then recovering, then those on the move.</summary>
        static int Rank(Team t) { return t.State == St.Dead ? 0 : t.State == St.Injured ? 1 : 2; }

        /// <summary>The ship's number of teams (Compartments.DamageControlTeamDefaultsNumber); 0 = unknown.</summary>
        static int Total(object comp)
        {
            try { return Math.Max(0, Convert.ToInt32(_defaults.GetValue(comp, null))); } catch { return 0; }
        }

        static int[] _mine = new int[8];   // InSync's buffer (main thread; no array every physics tick)

        static bool InSync(object comp, Ship s)
        {
            var counts = Counts(comp);
            if (counts == null) return true;
            if (_mine.Length < counts.Length) _mine = new int[counts.Length];
            var mine = _mine;
            Array.Clear(mine, 0, mine.Length);
            foreach (var t in s.Teams)
            {
                if (t.State == St.Pool && counts.Length > 5) mine[5]++;
                else if (t.State == St.InSection && t.Section >= 0 && t.Section < mine.Length) mine[t.Section]++;
            }
            for (int i = 0; i < counts.Length; i++) if (mine[i] != counts[i]) return false;
            return true;
        }

        // ------------------------------------------------------------ hooks

        /// <summary>Prefix of SendDCTeamToCompartment(index): the team leaves the reserve and walks to the section.</summary>
        public static bool SendPrefix(object comp, int index)
        {
            if (!_ok || _bypass || comp == null || !IsEnabled() || !TransfersOn) return true;
            var counts = Counts(comp);
            if (counts == null || counts.Length < 6 || counts[5] < 1 || index < 0 || index > 4) return true;
            var s = Get(comp);
            var t = PickPool(s);
            if (t == null) { Reconcile(comp, s); t = PickPool(s); }
            if (t == null) return !s.Teams.Exists(x => x.State == St.Pool && x.Stun > 0.0);   // only concussed teams in the reserve: nobody goes
            Set(comp, 5, counts[5] - 1);
            t.State = St.Moving; t.Section = index; t.From = -1; t.Total = TransferTime(comp, index); t.Until = Now() + t.Total;
            return false;
        }

        /// <summary>A team to send: a rested one, else one that rests (by hand); a concussed team is out of action until the concussion has passed - never.</summary>
        static Team PickPool(Ship s) { return s.Teams.Find(x => x.State == St.Pool && Ready(x)) ?? s.Teams.Find(x => x.State == St.Pool && x.Stun <= 0.0); }

        /// <summary>A team that is not sent to rest (or the rest is over).</summary>
        public static bool Ready(Team t) { return (!AutoRest || !t.Rest) && t.Stun <= 0.0; }

        /// <summary>The teams in the reserve that Auto DC may send out: not resting.</summary>
        public static int ReadyInPool(object comp)
        {
            Ship s;
            if (!_ok || comp == null || !Ships.TryGetValue(comp, out s)) return 0;
            int n = 0;
            foreach (var t in s.Teams) if (t.State == St.Pool && Ready(t)) n++;
            return n;
        }

        /// <summary>A team in section i fights its fire (did the Fire task last tick).</summary>
        public static bool FireFought(object comp, int section)
        {
            Ship s;
            if (!_ok || comp == null || !Ships.TryGetValue(comp, out s)) return false;
            foreach (var t in s.Teams) if (t.State == St.InSection && t.Section == section && t.Doing == DcControl.TaskFire) return true;
            return false;
        }

        /// <summary>Auto DC, every few seconds: a team in a section with health under 33% or exhausted goes to the reserve to rest (AutoRest).</summary>
        /// <summary>Teams in the reserve that are ready and fresh (no fatigue).</summary>
        public static int PoolFresh(object comp)
        {
            Ship s; int n = 0;
            if (!_ok || comp == null || !Ships.TryGetValue(comp, out s)) return 0;
            foreach (var t in s.Teams) if (t.State == St.Pool && Ready(t) && FatigueLevel(t.Fatigue) == 0) n++;
            return n;
        }

        /// <summary>A fresh team that came to the section after this tired one (there, or on its way): the tired one may be relieved.</summary>
        static bool FreshAfter(Ship s, Team tired)
        {
            foreach (var o in s.Teams)
            {
                if (ReferenceEquals(o, tired) || o.Rest || FatigueLevel(o.Fatigue) != 0) continue;
                if (o.State == St.InSection && o.Section == tired.Section && o.Arrived > tired.Arrived) return true;
            }
            return false;
        }

        /// <summary>Section has a tired team (fatigue 1+) and no fresh team that came after it: a fresh one from the reserve should take over.</summary>
        public static bool NeedsRelief(object comp, int section)
        {
            Ship s;
            if (!_ok || comp == null || !Ships.TryGetValue(comp, out s)) return false;
            bool tired = false;
            foreach (var t in s.Teams)
            {
                if (t.State == St.Moving && t.Section == section && !t.Back && FatigueLevel(t.Fatigue) == 0 && !t.Rest) return false;   // one is on its way
                if (t.State == St.InSection && t.Section == section && !t.Rest && FatigueLevel(t.Fatigue) >= 1) tired = true;
            }
            if (!tired) return false;
            foreach (var t in s.Teams)
                if (t.State == St.InSection && t.Section == section && !t.Rest && FatigueLevel(t.Fatigue) == 0) return false;   // a fresh one is there already
            return true;
        }

        static readonly ConditionalWeakTable<object, StrongBox<double>> HeavyUntil = new ConditionalWeakTable<object, StrongBox<double>>();   // weak: a ship that is gone is not kept
        const double HeavyHold = 60.0;   // the critical state holds 60 s after it ends: a plugged hole must not send half the teams to rest at once and call them back

        public static void RestPull(object comp)
        {
            if (!_ok || comp == null || !AutoRest || !IsEnabled()) return;
            try
            {
                Ship s;
                if (!Ships.TryGetValue(comp, out s)) return;
                int heavy = -1;   // the ship in a bad way: no rest for fatigue, only a heavily wounded team goes (to be treated)
                foreach (var t in s.Teams.ToArray())
                {
                    if (t.State != St.InSection || t.Section < 0 || t.Section > 4) continue;
                    bool wounded = HealthOn && t.Health < RestHealth;
                    bool relieved = !wounded && FatigueLevel(t.Fatigue) >= 1 && FreshAfter(s, t);   // a fresh team took over: the tired one goes to rest at once
                    if (!wounded && !relieved && FatigueLevel(t.Fatigue) < 2) continue;
                    if (!wounded && !relieved) { if (heavy < 0) { bool h = false; try { h = Heavy(comp); } catch { } double nw = Now(); if (h) HeavyUntil.GetOrCreateValue(comp).Value = nw + HeavyHold; StrongBox<double> hu; heavy = (h || (HeavyUntil.TryGetValue(comp, out hu) && nw < hu.Value)) ? 1 : 0; } if (heavy == 1) continue; }
                    // the last team of a section whose hull is under 19% does not leave it for fatigue: the game opens its leak again once the section is empty
                    if (!wounded && !relieved)
                    {
                        bool lr = false; try { lr = DcAuto.LeakRisk(comp, t.Section); } catch { }
                        if (lr)
                        {
                            bool other = false;
                            foreach (var o in s.Teams) if (!ReferenceEquals(o, t) && o.State == St.InSection && o.Section == t.Section) { other = true; break; }
                            if (!other) continue;
                        }
                    }
                    // the last team fighting a fire does not leave it to rest for fatigue (the fire would grow unattended); a heavy wound still sends it
                    if (!wounded && !relieved && t.Doing == DcControl.TaskFire)
                    {
                        bool other = false;
                        foreach (var o in s.Teams) if (!ReferenceEquals(o, t) && o.State == St.InSection && o.Section == t.Section && o.Doing == DcControl.TaskFire) { other = true; break; }
                        if (!other) continue;
                    }
                    var counts = Counts(comp);
                    if (counts == null || counts.Length < 6 || counts[t.Section] < 1) continue;
                    int from = t.Section;
                    Set(comp, from, counts[from] - 1);
                    Leave(t);
                    t.Rest = true;
                    if (TransfersOn) { t.State = St.Moving; t.Section = -1; t.From = from; t.Total = TransferTime(comp, from); t.Until = Now() + t.Total; }
                    else { Set(comp, 5, counts[5] + 1); t.State = St.Pool; t.Section = -1; }
                    Trace("DC team to rest from section " + from + ", health " + t.Health.ToString("0.00", CultureInfo.InvariantCulture) + ", fatigue " + FatigueLevel(t.Fatigue));
                }
            }
            catch (Exception e) { Trace("DcTeams.RestPull: " + e.Message); }
        }

        /// <summary>Prefix of ReturnDCTeamToPool(index): the team leaves the section and walks back to the reserve.</summary>
        public static bool ReturnPrefix(object comp, int index)
        {
            if (!_ok || _bypass || comp == null || !IsEnabled() || !TransfersOn) return true;
            var counts = Counts(comp);
            if (counts == null || index < 0 || index > 4 || counts[index] < 1) return true;
            var s = Get(comp);
            var t = s.Teams.FindLast(x => x.State == St.InSection && x.Section == index);
            if (t == null) { Reconcile(comp, s); t = s.Teams.FindLast(x => x.State == St.InSection && x.Section == index); }
            if (t == null) return true;
            Set(comp, index, counts[index] - 1);
            Leave(t);
            t.State = St.Moving; t.Section = -1; t.From = index; t.Total = TransferTime(comp, index); t.Until = Now() + t.Total;
            return false;
        }

        /// <summary>A team working in section 'from' goes straight to section 'to' (Auto DC off; the UI's "Move to section").</summary>
        public static bool MoveToSection(object comp, int from, int to, bool auto = false, int slot = -1)
        {
            if (!_ok || comp == null || !IsEnabled() || from == to || from < 0 || from > 4 || to < 0 || to > 4) return false;
            var counts = Counts(comp);
            if (counts == null || counts[from] < 1) return false;
            var s = Get(comp);
            Team t = null;
            if (slot >= 0)
            {
                var here = s.Teams.FindAll(x => x.State == St.InSection && x.Section == from);
                if (slot < here.Count) t = here[slot];
            }
            if (t == null) t = s.Teams.FindLast(x => x.State == St.InSection && x.Section == from);
            if (t == null) return false;
            Set(comp, from, counts[from] - 1);
            Leave(t);
            t.State = St.Moving; t.From = from; t.Section = to; t.Total = TransferTime(comp, from, to); t.Until = Now() + t.Total;
            Trace("DC team moved: section " + from + " -> " + to + ", " + t.Total + " s");
            return true;
        }

        /// <summary>
        /// The UI's "Move to section -> To Reserve": the team in slot 'slot' of section 'from' goes back to the reserve - walking
        /// while transfers take time, at once otherwise (as the game's ReturnDCTeamToPool).
        /// </summary>
        public static bool ToReserve(object comp, int from, int slot)
        {
            if (!_ok || comp == null || !IsEnabled() || from < 0 || from > 4) return false;
            var counts = Counts(comp);
            if (counts == null || counts.Length < 6 || counts[from] < 1) return false;
            var s = Get(comp);
            var here = s.Teams.FindAll(x => x.State == St.InSection && x.Section == from);
            Team t = slot >= 0 && slot < here.Count ? here[slot] : (here.Count > 0 ? here[here.Count - 1] : null);
            if (t == null) return false;
            Set(comp, from, counts[from] - 1);
            Leave(t);
            if (TransfersOn)
            {
                t.State = St.Moving; t.Section = -1; t.From = from; t.Total = TransferTime(comp, from); t.Until = Now() + t.Total;
            }
            else
            {
                Set(comp, 5, counts[5] + 1);
                t.State = St.Pool; t.Section = -1;
            }
            Trace("DC team to the reserve from section " + from);
            return true;
        }

        /// <summary>Sends a team from the reserve through the game's own (patched) method: it walks there.</summary>
        public static void Send(object comp, int index)
        {
            try { _send.Invoke(comp, new object[] { index }); } catch (Exception e) { Trace("DcTeams.Send: " + e.Message); }
        }

        /// <summary>
        /// "Cancel Transfer": the team turns back. It needs as long as it has walked so far - the time spent so far less the
        /// muster time (no new muster); a team still mustering is back at once.
        /// </summary>
        public static bool CancelTransfer(object comp, object teamRef)
        {
            var t = teamRef as Team;
            if (!_ok || comp == null || t == null || t.State != St.Moving) return false;
            double now = Now();
            double spent = t.Total - Math.Max(0, t.Until - now);
            double walked = Math.Max(0, spent - Muster);
            int back = t.From;
            t.From = t.Section; t.Section = back;
            t.Total = walked; t.Until = now + walked; t.Back = true;
            Trace("DC transfer cancelled: back to " + back + " in " + walked.ToString("0", CultureInfo.InvariantCulture) + " s");
            return true;
        }

        /// <summary>Prefix of RecallAllTeams: skipped while transfers take time.</summary>
        /// <summary>Prefix of RecallAllTeams: skipped while transfers take time (the time of the recall is still set, as the game
        /// does first thing - else Compartments.OnFixedUpdate would call it again every tick).</summary>
        public static bool RecallPrefix(object comp)
        {
            if (!(_ok && IsEnabled() && TransfersOn)) return true;
            try { if (_lastRecall != null && comp != null) _lastRecall.SetValue(comp, Now()); } catch { }
            return false;
        }

        /// <summary>Prefix of Compartments.OnFixedUpdate: knock-outs, arrivals, recoveries.</summary>
        public static void Tick(object comp)
        {
            if (!_ok || comp == null) return;
            ShipMul = EngineMulOf(comp);   // read by Eff in this ship's repair calls (the same OnFixedUpdate)
            if (!IsEnabled())
            {
                // the game's own rules: only keep the team objects in step with its counts (the tab numbers them)
                if (!IsTracking()) return;
                try
                {
                    Ship sh;
                    if (Ships.TryGetValue(comp, out sh))
                    {
                        if (!InSync(comp, sh) || (Total(comp) > 0 && sh.Teams.Count > Total(comp))) Reconcile(comp, sh);
                        var tl = _gTimers.Get(comp);
                        sh.Timers = tl == null ? 0 : tl.Count;   // the game's own timers: not ours to take over when switched on
                    }
                }
                catch { }
                return;
            }
            try
            {
                if (Out(comp)) return;
                var s = Get(comp);
                double now = Now();
                var counts = Counts(comp);
                if (counts == null) return;

                // knocked out by a hit (Blastzone): the game took one from a section and queued a return timer (appended at the
                // end) - taken over. Only timers added since the last tick count, and only as far as a team of ours is missing in a
                // section; the others (queued before, e.g. while ADC was off) the game keeps and returns the team itself
                var timers = _gTimers.Get(comp);
                int nTimers = timers == null ? 0 : timers.Count;
                int fresh = nTimers - s.Timers;
                if (fresh > 0)
                {
                    int taken = 0;
                    for (int n = 0; n < fresh; n++)
                    {
                        Team hit = null;
                        for (int i = 0; i < 5 && hit == null; i++)
                        {
                            int mine = 0;
                            foreach (var t in s.Teams) if (t.State == St.InSection && t.Section == i) mine++;
                            if (i < counts.Length && mine > counts[i]) hit = s.Teams.FindLast(x => x.State == St.InSection && x.Section == i);
                        }
                        if (hit == null) break;   // no team of ours missing
                        taken++;
                        if (AnyIntegrity)
                        {
                            // the game's knock-out (integrity under 50%) is not used: the team stays, the hit is rolled for a wound below
                            Set(comp, hit.Section, counts[hit.Section] + 1);
                            counts = Counts(comp);
                            continue;
                        }
                        int from = hit.Section;
                        Leave(hit);
                        float wound = HealthOn ? WoundOf(comp, TakeHit(comp)) : 0f;
                        hit.Health -= wound;
                        Concuss(hit, HealthOn ? wound : -1f, No(s, hit));
                        if (HealthOn && hit.Health <= 0f) { hit.State = St.Dead; hit.Health = 0f; Trace("DC team " + No(s, hit) + " dead (section " + from + ")"); }
                        else
                        {
                            hit.State = St.Injured;   // wounded: walks to the reserve
                            hit.Total = InjuredTime(comp, from);
                            hit.Until = now + hit.Total;
                            Trace("DC team " + No(s, hit) + " hit (section " + from + "), health " + hit.Health.ToString("0.00", CultureInfo.InvariantCulture) + ", back in " + hit.Total + " s");
                        }
                        hit.Section = -1; hit.From = from;   // From: where it was hit (shown in its tooltip)
                    }
                    if (taken > 0) timers.RemoveRange(timers.Count - taken, taken);   // the newest ones: those just added
                }
                s.Timers = timers == null ? 0 : timers.Count;

                // hits on sections (AnyIntegrity)
                if (s.Pending.Count > 0)
                {
                    foreach (var h in s.Pending) if (AnyIntegrity) ApplySectionHit(comp, s, h.Key, h.Value, now);
                    s.Pending.Clear();
                }

                // arrivals and recoveries
                foreach (var t in s.Teams)
                {
                    if (t.State == St.Moving && t.Until <= now)
                    {
                        counts = Counts(comp);
                        t.Back = false;
                        if (t.Section >= 0 && t.Section <= 4)
                        {
                            // into the section through the game's own send (it also picks the side to drain)
                            Set(comp, 5, counts[5] + 1);
                            _bypass = true;
                            try { _send.Invoke(comp, new object[] { t.Section }); }
                            catch { Set(comp, 5, Counts(comp)[5] - 1); throw; }
                            finally { _bypass = false; }
                            t.State = St.InSection; t.Arrived = now;
                        }
                        else { Set(comp, 5, counts[5] + 1); t.State = St.Pool; t.Section = -1; }
                    }
                    else if (t.State == St.Injured && t.Until <= now)
                    {
                        counts = Counts(comp);
                        Set(comp, 5, counts[5] + 1);
                        t.State = St.Pool; t.Section = -1;
                        Trace("DC team " + No(s, t) + " back in the reserve, health " + t.Health.ToString("0.00", CultureInfo.InvariantCulture) + ", concussion left " + t.Stun.ToString("0", CultureInfo.InvariantCulture) + " s");
                    }
                }

                double dt = s.LastT < 0 ? 0 : Math.Min(5.0, Math.Max(0.0, now - s.LastT));
                s.LastT = now;
                if (dt > 0) Condition(comp, s, dt);

                int total = Total(comp);
                if (!InSync(comp, s) || (total > 0 && s.Teams.Count > total)) Reconcile(comp, s);   // the game changed the counts itself (reset, repair, load)
            }
            catch (Exception e) { Trace("DcTeams.Tick: " + e.Message); }
        }

        // ------------------------------------------------------------ saved games

        /// <summary>"state/section/left/total/0/from/stay/health/fatigue|..." per team (no ';': the game's ini reader takes it for a comment).</summary>
        public static string Save(object comp)
        {
            Ship s;
            if (!_ok || comp == null || !Ships.TryGetValue(comp, out s) || s.Teams.Count == 0) return null;
            double now = Now();
            var parts = new List<string>();
            foreach (var t in s.Teams)
                parts.Add((int)t.State + "/" + t.Section + "/" + Math.Max(0, t.Until - now).ToString("0.#", CultureInfo.InvariantCulture) + "/" +
                          t.Total.ToString("0.#", CultureInfo.InvariantCulture) + "/" + (t.Rest ? 1 : 0) + "/" + t.From + "/" +
                          (t.State == St.InSection ? Math.Max(0, now - t.Arrived) : 0).ToString("0", CultureInfo.InvariantCulture) + "/" +
                          t.Health.ToString("0.###", CultureInfo.InvariantCulture) + "/" + t.Fatigue.ToString("0", CultureInfo.InvariantCulture) + "/" + t.Stun.ToString("0", CultureInfo.InvariantCulture));
            var text = string.Join("|", parts.ToArray());
            Trace("DC teams saved: " + text);   // pairs with "DC teams loaded" - what was written is what the load must give back
            return text;
        }

        /// <summary>Puts the teams back as they were saved, and the game's counts with them (the game does not save them).</summary>
        public static void Load(object comp, string text)
        {
            if (!_ok || comp == null || string.IsNullOrEmpty(text)) return;
            try
            {
                double now = Now();
                var list = new List<Team>();
                foreach (var p in text.Split('|'))
                {
                    var f = p.Split('/');
                    if (f.Length < 5) continue;
                    int st, sec, kn; double left, total;
                    if (!int.TryParse(f[0], out st) || !int.TryParse(f[1], out sec) || !double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out left) ||
                        !double.TryParse(f[3], NumberStyles.Float, CultureInfo.InvariantCulture, out total) || !int.TryParse(f[4], out kn)) continue;
                    int from = -1;
                    if (f.Length > 5) int.TryParse(f[5], out from);
                    double stay = 0;
                    if (f.Length > 6) double.TryParse(f[6], NumberStyles.Float, CultureInfo.InvariantCulture, out stay);
                    double hp = 1, fat = 0;
                    if (f.Length > 7) double.TryParse(f[7], NumberStyles.Float, CultureInfo.InvariantCulture, out hp);
                    if (f.Length > 8) double.TryParse(f[8], NumberStyles.Float, CultureInfo.InvariantCulture, out fat);
                    double stun = 0;
                    if (f.Length > 9) double.TryParse(f[9], NumberStyles.Float, CultureInfo.InvariantCulture, out stun);
                    // a broken / hand-edited save: places out of range are the reserve
                    if (sec < -1 || sec > 4) sec = -1;
                    if (from < -1 || from > 4) from = -1;
                    var state = (St)Math.Max(0, Math.Min(4, st));
                    if (state == St.InSection && sec < 0) state = St.Pool;
                    if (state == St.Pool) sec = -1;
                    list.Add(new Team { State = state, Section = sec, From = from, Until = now + Math.Max(0, left), Total = Math.Max(0, total),
                                        Health = (float)Math.Max(0, Math.Min(1, hp)), Fatigue = Math.Max(0, fat), Stun = Math.Max(0, stun), Rest = kn == 1, Arrived = now - Math.Max(0, stay) });
                }
                if (list.Count == 0) return;
                var s = Ships.GetOrCreateValue(comp);
                s.Teams.Clear();
                s.Teams.AddRange(list);
                var counts = Counts(comp);
                if (counts == null) return;
                for (int i = 0; i < counts.Length; i++)
                {
                    int n = 0;
                    foreach (var t in list)
                        if ((i == 5 && t.State == St.Pool) || (i < 5 && t.State == St.InSection && t.Section == i)) n++;
                    Set(comp, i, n);
                }
                try { _defaults.SetValue(comp, list.Count, null); } catch { }   // the saved teams are all the ship's teams
                Trace("DC teams loaded: " + text);
            }
            catch (Exception e) { Trace("DcTeams.Load: " + e.Message); }
        }

        // ------------------------------------------------------------ read by the UI

        public struct View { public int State; public int Section; public int From; public float Left; public float Total; public float Stay; public int Number; public float Health; public float Fatigue; public float Stun; public bool Back; public object Ref; }

        /// <summary>Teams that are in no section: moving, recovering, dead (and the reserve as State Pool).</summary>
        public static List<View> Snapshot(object comp)
        {
            var list = new List<View>();
            if (!_ok || comp == null) return list;
            Ship s;
            if (!Ships.TryGetValue(comp, out s)) return list;
            double now = Now();
            for (int k = 0; k < s.Teams.Count; k++)
            {
                var t = s.Teams[k];
                list.Add(new View { State = (int)t.State, Section = t.Section, From = t.From, Left = (float)Math.Max(0, t.Until - now), Total = (float)t.Total,
                                    Stay = (float)(now - t.Arrived), Number = k + 1, Health = t.Health, Fatigue = (float)t.Fatigue, Stun = (float)t.Stun, Back = t.Back, Ref = t });
            }
            return list;
        }

        /// <summary>The teams working in a section, in the order of the section's icons (slot k = k-th of them).</summary>
        public static List<View> InSection(object comp, int section)
        {
            return Snapshot(comp).FindAll(v => v.State == (int)St.InSection && v.Section == section);
        }

        /// <summary>The team objects working in a section, in the order of the section's icons (DcControl: tasks given by hand).</summary>
        public static List<Team> SectionTeams(object comp, int section)
        {
            var list = new List<Team>();
            return SectionTeams(comp, section, list) ? list : null;
        }

        /// <summary>The same into 'into' (cleared first): no new list - for the physics tick.</summary>
        public static bool SectionTeams(object comp, int section, List<Team> into)
        {
            into.Clear();
            if (!_ok || comp == null) return false;
            var s = Get(comp);
            foreach (var t in s.Teams) if (t.State == St.InSection && t.Section == section) into.Add(t);
            return true;
        }

        /// <summary>Where a team is now: its section and its slot there (-1 when it is in no section).</summary>
        public static int SlotOf(object comp, object teamRef, out int section)
        {
            section = -1;
            var t = teamRef as Team;
            Ship s;
            if (t == null || comp == null || !Ships.TryGetValue(comp, out s) || t.State != St.InSection) return -1;
            section = t.Section;
            int k = 0;
            foreach (var x in s.Teams) { if (x == t) return k; if (x.State == St.InSection && x.Section == section) k++; }
            return -1;
        }

        public static bool Active(object comp)
        {
            Ship s;
            return _ok && comp != null && IsEnabled() && Ships.TryGetValue(comp, out s);
        }
    }
}
