using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace AlternativeDamageModel
{
    /// <summary>
    /// Why a value on the Damage Control tab changes - the tooltips of its arrows (made when they open, from the state now):
    ///  - Flooding (per side): holes (leak rate), who plugs / pumps (by team number), water over the deck edge from heavy list
    ///    or from trim past the limit (TrimFlooding.FloodsNow), the leak growing by itself (hull below 19% and no team), sinking;
    ///  - Fire: its own growth, hits, the water of a flooded section and the sea over it putting it out (with the rate), who fights it,
    ///    the stage and what it does (spreading, systems, hull);
    ///  - Hull (per side): fire in the section, hits, who welds, how far it can be welded.
    /// The game's rules behind it (Compartments.CheckDamageControl / Repair*, FloodingCompartment.OnFixedUpdate,
    /// SystemCompartment.OnFixedUpdate) - see DEVNOTES.
    /// </summary>
    static partial class DamageControlUi
    {
        static bool _causeInit;
        static FieldInfo _fcRate, _fcCurInt, _fcMaxInt, _fcFaster, _scGrow, _compSinking, _compDrainPort;
        static PropertyInfo _fcMinFlood, _fcMaxAllowed, _fcFloodDelta;

        static void InitCauses(object comp, object fc, object sc)
        {
            if (_causeInit) return;
            _causeInit = true;
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            try
            {
                var tF = fc.GetType(); var tS = sc.GetType(); var tC = comp.GetType();
                _fcRate = tF.GetField("_floodingRate", all); _fcCurInt = tF.GetField("_currentIntegrity", all); _fcMaxInt = tF.GetField("_maxIntegrity", all);
                _fcFaster = tF.GetField("_activateFasterFloodingForSinking", all);
                _fcMinFlood = tF.GetProperty("MinimumFlooding", all); _fcMaxAllowed = tF.GetProperty("MaxAllowedIntegrity", all); _fcFloodDelta = tF.GetProperty("FloodingDelta", all);
                _scGrow = tS.GetField("_fireGrowRate", all);
                _compSinking = tC.GetField("_isSinking", all); _compDrainPort = tC.GetField("_drainPortSide", all);
            }
            catch (Exception e) { Trace("InitCauses: " + e.Message); }
        }

        static float GetF(FieldInfo f, object o) { try { return f == null || o == null ? 0f : Convert.ToSingle(f.GetValue(o), CultureInfo.InvariantCulture); } catch { return 0f; } }
        static float GetP(PropertyInfo p, object o) { try { return p == null || o == null ? 0f : Convert.ToSingle(p.GetValue(o, null), CultureInfo.InvariantCulture); } catch { return 0f; } }
        static bool GetB(FieldInfo f, object o) { try { return f != null && o != null && (bool)f.GetValue(o); } catch { return false; } }

        static string R(float v) { return Math.Abs(v).ToString(Math.Abs(v) < 0.1f ? "0.00" : "0.0", CultureInfo.InvariantCulture); }
        static string Pc(float v) { return v.ToString(v < 10f ? "0.#" : "0", CultureInfo.InvariantCulture) + "%"; }

        static double Now()
        {
            try { return Convert.ToDouble(_gameTime.GetValue(null, null), CultureInfo.InvariantCulture); } catch { return 0; }
        }

        /// <summary>The numbers of the teams in section i doing 'task' now ("DC1, DC3"), and how many teams are in the section.</summary>
        /// <summary>Team names with the status of the teams that work slower (Wounded / Tired), for the end of a line with their speed.</summary>
        sealed class Names : List<string> { public string Mood = ""; public float Eff; }

        /// <summary>The teams' work in team-equivalents: each counts as much as its health and fatigue let it work.</summary>
        static float TeamWork(List<string> teams) { var n = teams as Names; return n != null && n.Eff > 0f ? n.Eff : teams.Count; }

        static string Tail(List<string> teams)
        {
            var n = teams as Names;
            return n == null || n.Mood.Length == 0 ? "" : " (" + n.Mood + ")";
        }

        static List<string> Doing(object comp, int i, int task, out int inSection)
        {
            var list = new Names();
            bool w = false; int lv = 0; float eff = 0f;
            inSection = 0;
            try
            {
                var counts = _compTeams.GetValue(comp, null) as int[];
                int n = counts != null && i < counts.Length ? counts[i] : 0;
                inSection = n;
                int[] forced, actual;
                DcControl.GetTeams(comp, i, n, out forced, out actual);
                var here = DcTeams.InSection(comp, i);
                for (int k = 0; k < n && k < actual.Length; k++)
                    if (actual[k] == task)
                    {
                        list.Add(k < here.Count ? Dc(here[k].Number) : Loc.T("a team"));
                        if (k >= here.Count) eff += 1f;
                        if (k < here.Count) { eff += DcTeams.TeamEff(here[k].Ref as DcTeams.Team) * (task == TaskSystems ? 1f : DcTeams.EngineMulOf(comp)); w |= DcTeams.Wounded(here[k].Health); lv = Math.Max(lv, DcTeams.FatigueLevel(here[k].Fatigue)); }
                    }
                list.Eff = eff;
                list.Mood = (w ? Loc.T("Wounded") : "") + (w && lv > 0 ? ", " : "") + (lv == 2 ? Loc.T("Exhausted") : lv == 1 ? Loc.T("Tired") : "");
            }
            catch (Exception e) { Trace("Doing: " + e.Message); }
            return list;
        }

        static string Who(List<string> teams) { return string.Join(", ", teams.ToArray()); }

        static int Coming(object comp, int i)
        {
            int n = 0;
            foreach (var v in DcTeams.Snapshot(comp)) if (v.State == (int)DcTeams.St.Moving && v.Section == i) n++;
            return n;
        }

        static void Line(StringBuilder sb, string s) { if (!string.IsNullOrEmpty(s)) sb.Append("\n• ").Append(s); }

        static string Rate(float r) { return (r >= 0 ? "+" : "−") + R(r) + "%/s"; }

        /// <summary>Who is (not) on it: "DC1 plugging" / "busy: DC2 fire" / "team coming" / "no team".</summary>
        static string OnIt(object comp, int i, List<string> doing, string verb, int inSec, List<string> busy, string busyWith, bool worse, ref bool way)
        {
            if (doing.Count > 0) return Loc.F("{0} {1}", Who(doing), Loc.T(verb)) + Tail(doing);
            if (busy != null && busy.Count > 0) return Loc.F("Busy: {0} {1} first", Who(busy), Loc.T(busyWith));
            if (inSec > 0) return null;   // a team here busy with something else does not change this value: nothing to say
            if (Coming(comp, i) > 0) { way = true; return null; }   // said once, last, outside "Raises it" / "Lowers it"
            return worse ? Loc.T("No team here") : null;   // "no team" is said only when the value is getting worse because of it
        }

        // ------------------------------------------------------------ flooding

        static string FloodCause(object comp, Col c, int i, bool port)
        {
            try
            {
                var fc = ((port ? _compPort : _compStar).GetValue(comp) as Array).GetValue(i);
                var other = ((port ? _compStar : _compPort).GetValue(comp) as Array).GetValue(i);
                var sc = (_compSys.GetValue(comp) as Array).GetValue(i);
                InitCauses(comp, fc, sc);
                float water = F(_fcFloodPct.GetValue(fc, null)), rate = port ? c.RP : c.RS;
                float leak = GetF(_fcRate, fc), leakOther = GetF(_fcRate, other);
                float integ = F(_fcIntPct.GetValue(fc, null));
                float delta = GetP(_fcFloodDelta, fc), deltaOther = GetP(_fcFloodDelta, other);   // water above the minimum
                bool sinking = GetB(_compSinking, comp);
                bool faster = GetB(_fcFaster, fc);
                int inSec;
                var plugging = Doing(comp, i, TaskLeak, out inSec);
                var pumping = Doing(comp, i, TaskPump, out inSec);
                var counter = Doing(comp, i, TaskCounter, out inSec);
                var fighting = Doing(comp, i, TaskFire, out inSec);
                float perTeam = DcControl.PumpPerTeam(comp);
                bool drainPort = true;
                try { var arr = _compDrainPort == null ? null : _compDrainPort.GetValue(comp) as bool[]; if (arr != null && i < arr.Length) drainPort = arr[i]; } catch { }

                bool way = false;
                var up = new StringBuilder(); var down = new StringBuilder();
                // ---- what raises it
                if (leak > 0f)
                {
                    // the game: water += leak rate x 0.5 x the flooding speed per second (faster while sinking)
                    float sm = SpeedEffect.Flood(comp), mul = AdmPlugin.FloodingMul(1f) * sm, inflow = mul * leak * 0.5f;
                    Line(up, Loc.F("Holes: +{0}%/s", R(inflow)) + (faster ? " (" + Loc.T("sinking: faster") + ")" : "") + (sm > 1.005f ? " (" + Loc.T("faster: ship speed") + ")" : sm < 0.995f ? " (" + Loc.T("slower: ship speed") + ")" : ""));
                    if (SpeedEffect.TooFastToPlug(comp)) Line(up, Loc.F("Ship too fast to plug holes: over {0} kn", SpeedEffect.MaxPlugKnots.ToString("0.#", CultureInfo.InvariantCulture)));
                    Line(up, OnIt(comp, i, plugging, "plugging (stops the leak)", inSec, fighting, "fire", rate > 0f, ref way));
                }
                else if (leakOther > 0f && plugging.Count > 0) Line(up, Loc.F("{0} plugging the other side", Who(plugging)));
                if (counter.Count > 0 && DcControl.CounterSide(comp, i) == (port ? 1 : -1))
                    Line(up, Loc.F("{0} counterflooding: +{1}%/s", Who(counter), R(TeamWork(counter) * perTeam * DcControl.CounterRate)) + Tail(counter));
                if (_shownListComp.Target == comp)
                {
                    float list = _shownList;
                    if (!IsSub(comp) && !SubmergedFlooding.Covers(comp) && (port ? list > 0f : list < 0f) && Math.Abs(list) > (ModelOn() ? Limits.ListFlood : 45f))
                        Line(up, Loc.F("List {0}\u00b0: water over the deck", Math.Abs(list).ToString("0", CultureInfo.InvariantCulture)));
                }
                float pitch;
                if (TrimFlooding.FloodsNow(comp, i, port, out pitch))
                    Line(up, Loc.F(pitch > 0f ? "Trim {0}\u00b0 bow down: water over the deck" : "Trim {0}\u00b0 stern down: water over the deck", Math.Abs(pitch).ToString("0.0", CultureInfo.InvariantCulture)));
                foreach (var why in SubmergedFlooding.Reasons(comp, i, port, _sectionNames)) Line(up, why);
                if (integ < 19f && inSec == 0 && leak > 0f) Line(up, Loc.F("The leak grows: hull {0}, no team", Pc(integ)));
                if (sinking) Line(up, Loc.T("The ship is sinking"));

                // ---- what lowers it (the teams' own speeds, whether or not they can beat the inflow)
                if (counter.Count > 0 && DcControl.CounterPumpSide(comp, i) == (port ? 1 : -1) && delta > 1e-4f)
                    Line(down, Loc.F("{0} pumping out: \u2212{1}%/s", Who(counter), R(TeamWork(counter) * perTeam)) + Tail(counter));
                if (pumping.Count > 0)
                {
                    bool now = drainPort == port || deltaOther <= 1e-4f;   // the game pumps one side at a time
                    // only what changes this side now: not while the other side is pumped first, not at the water's minimum
                    if (now && delta > 1e-4f) Line(down, Loc.F("{0} pumping out: \u2212{1}%/s", Who(pumping), R(TeamWork(pumping) * perTeam)) + Tail(pumping));
                }
                else Line(down, OnIt(comp, i, pumping, "pumping out", inSec, null, "", rate > 0f && delta > 1e-4f, ref way));
                if (plugging.Count > 0 && DcControl.LeakPump > 0f && delta > 1e-4f && (drainPort == port || deltaOther <= 1e-4f))
                    Line(down, Loc.F("{0} pump while plugging: \u2212{1}%/s", Who(plugging), R(TeamWork(plugging) * perTeam * DcControl.LeakPump)) + Tail(plugging));

                var sb = new StringBuilder((port ? Loc.T("Port") : Loc.T("Starboard")) + ": " + Pc(water) + ", " + Rate(rate));
                if (up.Length > 0) sb.Append("\n" + Loc.T("Raises it:")).Append(up);
                else sb.Append("\n" + Loc.T("Nothing raises it now"));
                if (down.Length > 0) sb.Append("\n" + Loc.T("Lowers it:")).Append(down);
                if (way) sb.Append("\n" + Loc.T("Team on its way"));
                return sb.ToString();
            }
            catch (Exception e) { Trace("FloodCause: " + e.Message); return Loc.G("damagecontrolflood", "Flooding"); }
        }

        // ------------------------------------------------------------ fire

        static string FireCause(object comp, Col c, int i)
        {
            try
            {
                var sc = (_compSys.GetValue(comp) as Array).GetValue(i);
                var fc = (_compPort.GetValue(comp) as Array).GetValue(i);
                var fs = (_compStar.GetValue(comp) as Array).GetValue(i);
                InitCauses(comp, fc, sc);
                float max = F(_scMaxSev.GetValue(sc));
                float fire = max > 0f ? 100f * F(_scSeverity.GetValue(sc, null)) / max : 0f;
                float grow = max > 0f ? 100f * GetF(_scGrow, sc) / max : 0f;
                float rate = c.RF;
                string stage = fire > 49.8f ? Loc.T("Severe") : fire > 24.9f ? Loc.T("Moderate") : Loc.T("Minor");
                int inSec;
                var fighting = Doing(comp, i, TaskFire, out inSec);
                var plugging = Doing(comp, i, TaskLeak, out inSec);

                bool way = false;
                var sb = new StringBuilder(Loc.F("Fire {0}", Pc(fire)) + " (" + stage + "), " + Rate(rate));
                double ago = c.FireHitT >= 0 ? Now() - c.FireHitT : -1;
                float fm = SpeedEffect.Fire(comp);
                if (grow > 0f) Line(sb, Loc.F("Grows {0}%/s by itself", R(grow)) + (fm > 1.005f ? " (" + Loc.T("faster: ship speed") + ")" : fm < 0.995f ? " (" + Loc.T("slower: ship speed") + ")" : ""));
                if (rate >= 0 && ago >= 0 && ago < 60) Line(sb, Loc.F("Hit {0} s ago", ((int)ago).ToString(CultureInfo.InvariantCulture)));
                // the water of the section and the sea over it put the fire out: "Fire put out by water" (the cap, with "Fire above the water") and "A section under the sea puts its fire out"
                float water = (F(_fcFloodPct.GetValue(fc, null)) + F(_fcFloodPct.GetValue(fs, null))) * 0.5f;
                float cap = SectionEffects.FireCapPct(comp, i), sub = SubmergedFlooding.FireDepth(comp, i);
                bool waterOut = false;
                if (fire > 0f && cap < 99.95f)
                {
                    if (fire > cap + 0.05f) { waterOut = true; Line(sb, Loc.F("Water {0} puts it out: \u2212{1}%/s", Pc(water), R(SectionEffects.FireDecay))); }
                    else Line(sb, Loc.F("Water {0} holds it at {1}", Pc(water), Pc(cap)) + (SectionEffects.FireFloorPct(comp, i) > 0f ? " (" + Loc.T("the superstructure is above the sea") + ")" : ""));
                }
                if (fire > 0f && sub > 0f) { waterOut = true; Line(sb, Loc.F("Under water {0} m: \u2212{1}%/s", R(sub), R(SubmergedFlooding.FireDecay * sub))); }
                Line(sb, OnIt(comp, i, fighting, rate >= 0 ? "fighting" : "putting out", inSec, plugging, "leak", rate > 0f, ref way));
                if (fighting.Count == 0 && !waterOut) Line(sb, Loc.T("Only DC puts it out"));
                double un = AdmPlugin.UnattendedFor(comp, i);
                if (un >= 0) Line(sb, Loc.F("Unattended {0} s: grows faster", ((int)un).ToString(CultureInfo.InvariantCulture)));
                // the game: the hull burns at every stage (in proportion to the fire); systems take damage from time to time -
                // a little while minor, more when moderate, most when severe; only a severe fire spreads
                if (fire > 0f) Line(sb, Loc.T("Damages hull and systems"));
                if (fire > 49.8f) Line(sb, Loc.T("Spreads to adjacent sections"));
                if (way) sb.Append("\n" + Loc.T("Team on its way"));
                return sb.ToString();
            }
            catch (Exception e) { Trace("FireCause: " + e.Message); return Loc.G("damagecontrolfire", "Fire"); }
        }

        // ------------------------------------------------------------ hull

        static string HullCause(object comp, Col c, int i, bool port)
        {
            try
            {
                var fc = ((port ? _compPort : _compStar).GetValue(comp) as Array).GetValue(i);
                var sc = (_compSys.GetValue(comp) as Array).GetValue(i);
                InitCauses(comp, fc, sc);
                float integ = F(_fcIntPct.GetValue(fc, null)), rate = port ? c.RIP : c.RIS;
                float maxInt = GetF(_fcMaxInt, fc);
                float allowed = maxInt > 0f ? 100f * GetP(_fcMaxAllowed, fc) / maxInt : 100f;
                float smax = F(_scMaxSev.GetValue(sc));
                float fire = smax > 0f ? 100f * F(_scSeverity.GetValue(sc, null)) / smax : 0f;
                int inSec;
                var welding = Doing(comp, i, TaskHull, out inSec);
                bool drainPort = true;
                try { var arr = _compDrainPort == null ? null : _compDrainPort.GetValue(comp) as bool[]; if (arr != null && i < arr.Length) drainPort = arr[i]; } catch { }
                double hit = port ? c.HullHitP : c.HullHitS;
                double ago = hit >= 0 ? Now() - hit : -1;

                var sb = new StringBuilder(Loc.F(port ? "Port hull {0}" : "Starboard hull {0}", Pc(integ)) + (rate >= 0 ? ", " + Loc.T("repairing") : ", " + Loc.T("falling")));
                if (rate < 0)
                {
                    if (fire > 0f) Line(sb, Loc.F("Fire {0} burns it", Pc(fire)));
                    if (ago >= 0 && ago < 60) Line(sb, Loc.F("Hit {0} s ago", ((int)ago).ToString(CultureInfo.InvariantCulture)));
                    else if (fire <= 0f) Line(sb, Loc.T("Hits"));
                }
                else if (welding.Count > 0) Line(sb, Loc.F("{0} welding", Who(welding)) + (drainPort == port ? "" : " (" + Loc.T("other side first") + ")"));
                if (allowed < 99.95f) Line(sb, Loc.F("Weldable up to {0}", Pc(allowed)));
                return sb.ToString();
            }
            catch (Exception e) { Trace("HullCause: " + e.Message); return Loc.T("Hull"); }
        }
    }
}
