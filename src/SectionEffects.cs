using System;
using System.Collections.Generic;
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace AlternativeDamageModel
{
    /// <summary>
    /// Three effects of fire and water on a ship's sections (Compartments.OnFixedUpdate prefix), for every ship with the damage model on:
    ///  1. Fire reopens leaks. The largest leak each side of a section has had is remembered ([FireAndFlooding] FireReopenLeaks); while the
    ///     section burns, a plugged leak grows back by FireReopenLeaks % of that largest leak a second at fire 100% (less at a smaller fire),
    ///     up to FireReopenLimit % of it. The game's own increases (damage) are never lowered.
    ///  2. A flooded section (75% of water or more in one of its two compartments, or 50% or more in the section as a whole - the mean of its two sides) loses its systems: each is brought down to the
    ///     severe damage level and made inoperable, and kept there while the water stays at that level (so repairs do nothing;
    ///     <see cref="Locked"/> tells the teams not to try).
    ///  3. Water limits the fire: a section's fire cannot be stronger than (100 - the section's water %) of its maximum. A stronger fire falls to that limit at
    ///     FullFloodFireDecay % of the maximum a second, and a fire at the limit stops growing.
    ///  4. Magazines (see Magazines): in a section whose fire is over 50% one roll per section sets off a random number of the magazines with integrity left
    ///     (MagazineExplosion, "Fire could set off magazines") and / or of the disabled ones, integrity 0 and not exploded (MagazineFireDisabled): the chance is
    ///     0.5% (fire 50%) .. 1% (fire 100%) per 10 s, plus 0 .. 1% by the destruction of the section's hull (the mean of its two sides, 0 intact .. 75% destroyed = the full 1%),
    ///     all of it x MagazineExplosionChance.
    ///     A hit on a disabled magazine rolls the game's own explosion check again (MagazineHitDisabled, HitOnDisabled); the game's rolls are scaled by MagazineExplosionChance too.
    ///     The explosion is the game's own secondary explosion (BaseSystem.Destroy, then ExplodeSystem; made immediate).
    /// </summary>
    static class SectionEffects
    {
        public static Func<bool> IsEnabled = () => false;
        public static Action<string> Trace = s => { };

        public static float ReopenRate;      // [FireAndFlooding] FireReopenLeaks: % of the largest leak a second at fire 100%; 0 = off
        public static float ReopenLimit = 50f;   // [FireAndFlooding] FireReopenLimit: % of the largest leak
        public const float FullLevel = 75f;     // a section is flooded (its systems go out) when one of its two compartments holds this % of water or more ...
        public const float FullSectionLevel = 50f;   // ... or the section as a whole (the mean of its two sides) holds this % or more
        public static bool FireAbove;            // [FireAndFlooding] FullFloodFireAbove: on a ship with deck levels full flooding leaves part of the fire (the superstructure is above the sea)
        public static bool SystemsOut;           // [FireAndFlooding] FullFloodSystems
        public static float FireDecay;           // [FireAndFlooding] FullFloodFireDecay: % of the maximum fire a second it falls to the limit set by the water; 0 = off

        public static bool MagazineBlast;        // [FireAndFlooding] MagazineExplosion: "Fire could set off magazines" (integrity left)
        public static bool FireDisabled;         // [FireAndFlooding] MagazineFireDisabled: "Fire could set off disabled magazines" (integrity 0, not exploded)
        public static bool HitDisabled;          // [FireAndFlooding] MagazineHitDisabled: "Hits could set off disabled magazines"
        public static float ChanceMult = 1f;     // [FireAndFlooding] MagazineExplosionChance: x the module's explosion probability, for the game's rolls, ours and the fire roll
        public static float NeighbourShare = 1f; // [FireAndFlooding] BlastNeighbourDamage / 100: the share of the blast damage of a magazine that the compartments and systems other than the hit one get (on top of the game's 0.6-0.9)
        public static float BlastMult = 1f;      // [FireAndFlooding] MagazineBlastPower: x the power of a magazine explosion, applied after all the calculations (by the ammo left, or the module's own power)
        static bool MagAny { get { return MagazineBlast || FireDisabled || HitDisabled; } }
        public static bool SecondarySize;        // [FireAndFlooding] SecondaryBlastSize
        public static bool MagazineByAmmo;       // [FireAndFlooding] MagazineBlastByAmmo
        public const float BlastCoef = 6f;           // the blast power is this x the square root of the power of all the charges left in the magazine ...
        public const float RoundCut = 1f, RoundMinShare = 0.1f;   // ... where a round counts as its warhead power minus RoundCut, but not less than this share of it: small rounds blow up less
        public const float BlastScale = 0.4f;        // ... and this share of the power goes off (the model's blasts proved too strong); "Magazine blast power" multiplies on top of it
        public const float FireShareMin = 0.05f, FireShareMax = 1f, FirePowerMin = 30f, FirePowerMax = 1000f;   // the fire a blast sets: this share of the section's maximum, linear from FirePowerMin to FirePowerMax of the blast power
        /// <summary>AppDomain data (a boxed float) the explosion effect of a magazine is chosen by: the power of the blast that is going off.
        /// Alternative Special Effects reads it (EffectsManager.spawnEffect) and picks and sizes the 3D effect; without it the game's effect is shown.</summary>
        public const string BlastChannel = "rgreat.blast.power";
        static FieldInfo _fExpPower, _fAmmoList, _fAmmoAp, _fApCount, _fApPower;
        static float _secRadius;   // splash radius of the secondary explosion being made (game units); 0 = the game's own (none)
        static FieldInfo _fBzSecond, _fBzSize;
        static object _blastSys; static float _blastPower; static bool _blastSwapped;
        static bool _scorchNext;   // the explosion going on is a magazine's and it goes off (BeforeExplode): AfterExplode leaves soot
        public static Action<string> Log = s => { };
        public const float BlastFire = 0.5f;           // a fire stronger than this share of the maximum puts the section's magazines at risk
        public const float BlastChanceMin = 0.005f;    // per 10 s at that fire
        public const float BlastChanceMax = 0.01f;     // per 10 s at fire 100%
        public const float BlastChanceHull = 0.01f;    // per 10 s added by a section whose hull is destroyed to BlastHull (linear from 0)
        public const float BlastHull = 0.75f;          // the hull destruction at which the hull part of the chance is full
        static readonly Random Rnd = new Random();
        static readonly ConditionalWeakTable<object, object> Exploded = new ConditionalWeakTable<object, object>();   // magazines that have gone up
        static FieldInfo _fSysType, _fExpStart, _fSysName, _fSysBaseObj, _fApName, _fProb, _fBoMult;
        static MethodInfo _mCheck;
        static Fld<double> _gExpStart; static Prop<bool> _gDestroyed;   // fast access in the tick (the magazines are looked at ten times a second)
        static MethodInfo _mUid;
        static MethodInfo _mDestroy;
        static PropertyInfo _pIntPct;
        static StaticNum _nMissionTime;
        static bool _blastOk, _blastTraced;

        sealed class State
        {
            public readonly List<object>[] Mags = new List<object>[5];   // the section's magazines (found once)
            public float[] MaxLeak = new float[10]; public bool[] Full = new bool[5]; public float Acc; public double LastFire; public byte[] Deck = new byte[5]; }
        const float Step = 0.1f;   // game seconds between the runs: the rates are applied for the whole time gathered, a few dozen reflection calls per ship are not paid in every physics tick
        static readonly ConditionalWeakTable<object, State> States = new ConditionalWeakTable<object, State>();

        static bool _init, _ok;
        static FieldInfo _fPort, _fStar, _fSys, _fCount, _fRate, _fScMax, _fScGrow, _fList, _fMaxInt;
        static PropertyInfo _pFloodPct, _pSev, _pCur, _pFixedDt;
        static StaticNum _nFixedDt;
        static Fld<float> _gRate, _gScMax, _gScGrow; static Prop<float> _gPct, _gSev; static Fld<Array> _gPort, _gStar, _gSys; static Fld<int> _gCount;   // fast access in the tick
        static MethodInfo _mInoperable;
        static PropertyInfo _pIsDestroyed;
        static bool _firstTraced, _sysTraced, _fireTraced;

        static void Init(object comp)
        {
            _init = true;
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            try
            {
                var asm = comp.GetType().Assembly;
                var tC = comp.GetType();
                var tF = asm.GetType("SeaPower.FloodingCompartment"); var tS = asm.GetType("SeaPower.SystemCompartment"); var tB = asm.GetType("SeaPower.BaseSystem");
                _fPort = tC.GetField("_portCompartments", all); _fStar = tC.GetField("_starboardCompartments", all);
                _fSys = tC.GetField("_systemCompartments", all); _fCount = tC.GetField("_compartmentsCount", all);
                _fRate = tF.GetField("_floodingRate", all); _pFloodPct = tF.GetProperty("CurrentFloodingPercent", all);
                _pSev = tS.GetProperty("FireSeverity", all); _fScMax = tS.GetField("_maxFireSeverity", all); _fScGrow = tS.GetField("_fireGrowRate", all);
                _fList = tS.GetField("_listOfSystems", all);
                _pCur = tB.GetProperty("CurrentIntegrity", all); _fMaxInt = tB.GetField("_maxIntegrity", all);
                _mInoperable = tB.GetMethod("MakeInoperable", all); _pIsDestroyed = tB.GetProperty("IsDestroyed", all);
                var tGt = asm.GetType("SeaPower.GameTime");
                _pFixedDt = tGt == null ? null : tGt.GetProperty("fixedDeltaTime", all);
                _ok = _fPort != null && _fStar != null && _fSys != null && _fCount != null && _fRate != null && _pFloodPct != null && _pSev != null && _fScMax != null &&
                      _fScGrow != null && _fList != null && _pCur != null && _fMaxInt != null && _mInoperable != null && _pIsDestroyed != null && _pFixedDt != null;
                if (_pFixedDt != null) _nFixedDt = new StaticNum(_pFixedDt);
                if (_ok) { _gRate = new Fld<float>(_fRate); _gPct = new Prop<float>(_pFloodPct); _gSev = new Prop<float>(_pSev); _gScMax = new Fld<float>(_fScMax); _gScGrow = new Fld<float>(_fScGrow); _gPort = new Fld<Array>(_fPort); _gStar = new Fld<Array>(_fStar); _gSys = new Fld<Array>(_fSys); _gCount = new Fld<int>(_fCount); }
                _pIntPct = tF.GetProperty("CurrentIntegrityPercent", all);
                _fSysType = tB.GetField("_systemType", all); _fExpStart = tB.GetField("_secondaryExplosionEffectStartTime", all);
                _fSysName = tB.GetField("_systemName", all); _fSysBaseObj = tB.GetField("_baseObject", all); _mDestroy = tB.GetMethod("Destroy", all);
                var pMt = tGt == null ? null : tGt.GetProperty("missionElapsedTime", all);
                if (pMt != null) _nMissionTime = new StaticNum(pMt);
                _fExpPower = tB.GetField("_explosionPower", all);
                _fProb = tB.GetField("_explosionProbability", all); _mCheck = tB.GetMethod("CheckSystemExplosion", all);
                _fBoMult = _fSysBaseObj == null ? null : _fSysBaseObj.FieldType.GetField("_systemExplosionChanceMultiplier", all);
                if (_fExpStart != null && _fExpStart.FieldType == typeof(double)) _gExpStart = new Fld<double>(_fExpStart);
                if (_pIsDestroyed != null) _gDestroyed = new Prop<bool>(_pIsDestroyed);
                _blastOk = _pIntPct != null && _fSysType != null && _fExpStart != null && _mDestroy != null && _nMissionTime != null;
                if (!_blastOk) Trace("SectionEffects: magazine explosions are off (game members not found)");
                if (!_ok) Trace("SectionEffects: game members not found; fire / flooding effects on sections are off");
            }
            catch (Exception e) { Trace("SectionEffects.Init: " + e.Message); _ok = false; }
        }

        static float F(object v) { try { return Convert.ToSingle(v); } catch { return 0f; } }

        /// <summary>True while the section's systems are out of order by flooding (repairing them is pointless).</summary>
        public static bool Locked(object comp, int section)
        {
            State s;
            return SystemsOut && comp != null && section >= 0 && section < 5 && States.TryGetValue(comp, out s) && s.Full[section];
        }

        /// <summary>
        /// True while section i burns and every hole in it that leaks is held open by the fire: not above the level the fire reopens it to
        /// (FireReopenLimit % of its largest rate). Plugging it is pointless until the fire is out (it opens again): the fire comes first.
        /// A hole above that level (fresh, larger) is still worth plugging - down to it.
        /// </summary>
        public static bool LeaksHeldByFire(object comp, int i)
        {
            long _p0 = Prof.Start();
            try { return LeaksHeldByFireCore(comp, i); }
            finally { Prof.Stop(Prof.LeakChecks, _p0); }
        }

        static bool LeaksHeldByFireCore(object comp, int i)
        {
            if (comp == null || i < 0 || i > 4 || ReopenRate <= 0f || !_ok || !IsEnabled()) return false;
            State st;
            if (!States.TryGetValue(comp, out st)) return false;
            try
            {
                var port = _fPort.GetValue(comp) as Array; var star = _fStar.GetValue(comp) as Array; var sys = _fSys.GetValue(comp) as Array;
                object sc = sys.GetValue(i);
                float sev = F(_pSev.GetValue(sc, null)), max = F(_fScMax.GetValue(sc));
                if (sev <= 0f || max <= 0f) return false;   // no fire: plug the holes
                bool any = false;
                for (int side = 0; side < 2; side++)
                {
                    float r = F(_fRate.GetValue((side == 0 ? port : star).GetValue(i)));
                    if (r <= 0f) continue;
                    any = true;
                    float cap = st.MaxLeak[i + side * 5] * ReopenLimit / 100f;
                    if (r > cap * 1.02f + 1e-5f) return false;   // a hole above the fire's level: worth plugging
                }
                return any;
            }
            catch { return false; }
        }

        public static void Tick(object comp)
        {
            _ctx = null;   // a blast context left by an exception in OnHitUnit does not live on
            if (comp == null || !IsEnabled()) return;
            if (ReopenRate <= 0f && !SystemsOut && FireDecay <= 0f) return;
            if (!_init) Init(comp);
            if (!_ok) return;
            try
            {
                float dt = (float)_nFixedDt.Get();
                if (dt <= 0f) return;
                var st = States.GetOrCreateValue(comp);
                st.Acc += dt;
                if (st.Acc < Step) return;
                dt = st.Acc; st.Acc = 0f;
                int n = Math.Min(5, _gCount.Get(comp));
                var port = _gPort.Get(comp); var star = _gStar.Get(comp); var sys = _gSys.Get(comp);
                if (port == null || star == null || sys == null) return;
                object[] portO = port as object[], starO = star as object[], sysO = sys as object[];   // arrays of classes: no Array.GetValue call per element
                bool deck = FireAbove && FireDecay > 0f && SubmergedFlooding.Covers(comp);   // a ship with deck levels
                for (int i = 0; i < n && i < port.Length && i < star.Length && i < sys.Length; i++)
                {
                    object p = portO != null ? portO[i] : port.GetValue(i), s = starO != null ? starO[i] : star.GetValue(i), sc = sysO != null ? sysO[i] : sys.GetValue(i);
                    float sev = _gSev.Get(sc), max = _gScMax.Get(sc), grow = _gScGrow.Get(sc);
                    float fire = max > 0f ? Math.Min(1f, sev / max) : 0f;

                    // 1. leaks: the largest one is remembered; a burning section opens a plugged leak again
                    for (int side = 0; side < 2; side++)
                    {
                        object fc = side == 0 ? p : s;
                        int k = i + side * 5;
                        float r = _gRate.Get(fc);
                        if (r > st.MaxLeak[k]) st.MaxLeak[k] = r;
                        float mx = st.MaxLeak[k];
                        if (ReopenRate > 0f && fire > 0f && mx > 0f)
                        {
                            float cap = mx * ReopenLimit / 100f;
                            if (r < cap)
                            {
                                float r2 = Math.Min(cap, r + mx * ReopenRate / 100f * fire * dt);
                                _gRate.Set(fc, r2);
                                if (!_firstTraced) { _firstTraced = true; Trace("SectionEffects: fire in section " + (i + 1) + " reopens a leak (largest " + mx.ToString("0.###") + ", now " + r2.ToString("0.###") + ")"); }
                            }
                        }
                    }

                    // 2. a fully flooded section loses its systems; 3. water limits the fire: it cannot be stronger than (100 - water %) of its maximum
                    float water = (_gPct.Get(p) + _gPct.Get(s)) * 0.5f;
                    float wp = _gPct.Get(p), ws = _gPct.Get(s);
                    bool full = SystemsOut && ((FullLevel > 0f && Math.Max(wp, ws) >= FullLevel) || (FullSectionLevel > 0f && water >= FullSectionLevel));
                    st.Full[i] = full;
                    if (full) SwampSystems(sc, i, water);
                    if (FireDecay > 0f && water > 0f && (sev > 0f || grow > 0f) && max > 0f)
                    {
                        float floor = deck ? DeckFloor(i, st.Deck[i]) : 0f;   // % of the maximum the fire keeps at 100% of water
                        float cap = max * Math.Max(0f, 100f - water * (100f - floor) / 100f) / 100f;
                        if (sev > cap)
                        {
                            _pSev.SetValue(sc, Math.Max(cap, sev - FireDecay / 100f * max * dt), null);
                            if (!_fireTraced) { _fireTraced = true; Trace("SectionEffects: section " + (i + 1) + " is flooded to " + water.ToString("0") + "%, its fire (" + (sev / max * 100f).ToString("0") + "%) dies down to " + (100f - water).ToString("0") + "% at " + FireDecay.ToString("0.#") + " %/s"); }
                        }
                        if (sev >= cap && grow > 0f) _gScGrow.Set(sc, 0f);   // at the limit the fire does not grow
                    }

                }
            }
            catch (Exception e) { Trace("SectionEffects.Tick: " + e.Message); }
        }

        /// <summary>
        /// What full flooding leaves of a fire (% of its maximum) on a ship with deck levels: the superstructure is above the sea, so 60%. A deck edge under the sea lowers it for each of the two sides:
        /// the end sections to 30% and 0%, the ones next to the middle to 40% and 20%; the middle one to 50% and 40%.
        /// </summary>
        static float DeckFloor(int section, int under)
        {
            if (under <= 0) return 60f;
            int last = 4;   // the game's damage model always has 5 sections
            if (section == 0 || section == last) return under >= 2 ? 0f : 30f;
            if (section == 1 || section == last - 1) return under >= 2 ? 20f : 40f;
            return under >= 2 ? 40f : 50f;
        }

        /// <summary>Which deck edges touch the sea, once per fire cycle of the ship (10 s): a touch is enough.</summary>
        static void SampleDeck(object comp, State st)
        {
            for (int i = 0; i < 5; i++)
                st.Deck[i] = (byte)((SubmergedFlooding.DeckUnder(comp, i, true) ? 1 : 0) + (SubmergedFlooding.DeckUnder(comp, i, false) ? 1 : 0));
        }

        /// <summary>
        /// [UI] What full flooding leaves of a fire now, % of its maximum ("Fire above the water", the floor of the cap of Tick): 0 when it does not apply
        /// (the option is off, no deck levels, no water). The deck edges are asked at once, not from the last fire check.
        /// </summary>
        public static float FireFloorPct(object comp, int i)
        {
            try
            {
                if (comp == null || i < 0 || i > 4 || !FireAbove || FireDecay <= 0f || !IsEnabled() || !_ok) return 0f;
                if (!SubmergedFlooding.Covers(comp)) return 0f;
                return DeckFloor(i, (SubmergedFlooding.DeckUnder(comp, i, true) ? 1 : 0) + (SubmergedFlooding.DeckUnder(comp, i, false) ? 1 : 0));
            }
            catch { return 0f; }
        }

        /// <summary>
        /// [UI] The % of the fire's maximum the water of the section holds its fire at (the cap of Tick), 100 when water does not limit it
        /// (the option is off, no water in the section). "Fire above the water" is included (FireFloorPct).
        /// </summary>
        public static float FireCapPct(object comp, int i)
        {
            try
            {
                if (comp == null || i < 0 || FireDecay <= 0f || !IsEnabled() || !_ok) return 100f;
                int n = Math.Min(5, _gCount.Get(comp));
                var p = _gPort.Get(comp); var s = _gStar.Get(comp);
                if (i >= n || p == null || s == null || i >= p.Length || i >= s.Length) return 100f;
                float water = (_gPct.Get(p.GetValue(i)) + _gPct.Get(s.GetValue(i))) * 0.5f;
                if (water <= 0f) return 100f;
                float floor = FireFloorPct(comp, i);
                return Math.Max(0f, 100f - water * (100f - floor) / 100f);
            }
            catch { return 100f; }
        }

        public const float DefaultFireCheck = 10f;   // the game's FireCheckTime when the first check of a ship is seen

        /// <summary>
        /// Postfix of Compartments.CheckFire (the game's own fire cycle of a ship, every FireCheckTime = 10 s): in every section whose fire is over BlastFire one roll sets off
        /// a random number of its magazines that have integrity left (MagazineBlast) and / or of the disabled ones (FireDisabled). The chance is given per 10 s, scaled to the
        /// time since the last check and by MagazineExplosionChance.
        /// </summary>
        public static void FireCheck(object comp)
        {
            if (!MagazineBlast && !FireDisabled && !FireAbove) return;
            try
            {
                if (comp == null || !IsEnabled()) return;
                if (!_init) Init(comp);
                if (!_ok) return;
                var st = States.GetOrCreateValue(comp);
                if (FireAbove) SampleDeck(comp, st);
                if ((!MagazineBlast && !FireDisabled) || !_blastOk) return;
                double now = _nMissionTime.Get();
                float dt = st.LastFire > 0.0 ? (float)(now - st.LastFire) : DefaultFireCheck;
                st.LastFire = now;
                if (dt <= 0f) return;
                int n = Math.Min(5, _gCount.Get(comp));
                var port = _gPort.Get(comp); var star = _gStar.Get(comp); var sys = _gSys.Get(comp);
                if (port == null || star == null || sys == null) return;
                for (int i = 0; i < n && i < port.Length && i < star.Length && i < sys.Length; i++)
                {
                    object sc = sys.GetValue(i);
                    float max = _gScMax.Get(sc), sev = _gSev.Get(sc);
                    float fire = max > 0f ? Math.Min(1f, sev / max) : 0f;
                    if (fire > BlastFire) SectionRoll(st, sc, i, fire, port.GetValue(i), star.GetValue(i), dt, now);
                }
            }
            catch (Exception e) { Trace("SectionEffects.FireCheck: " + e.Message); }
        }

        static void SectionRoll(State st, object sc, int section, float fire, object portFc, object starFc, float dt, double now)
        {
            var mags = st.Mags[section];
            if (mags == null)
            {
                mags = new List<object>();
                var list = _fList.GetValue(sc) as IEnumerable;
                if (list != null)
                    foreach (var b in list)
                    {
                        try { var type = b == null ? null : _fSysType.GetValue(b); if (type != null && type.ToString() == "WeaponMagazine") mags.Add(b); }
                        catch (Exception e) { Trace("SectionEffects.SectionRoll: " + e.Message); }
                    }
                st.Mags[section] = mags;
            }
            if (mags.Count == 0) return;
            List<object> cand = null;
            foreach (var b in mags)
            {
                object o;
                if (Exploded.TryGetValue(b, out o) || ExpStart(b) > 0.0) continue;   // gone up, or about to
                if (IsDestroyed(b) ? !FireDisabled : !MagazineBlast) continue;
                if (cand == null) cand = new List<object>();
                cand.Add(b);
            }
            if (cand == null) return;
            float hull = 1f - Math.Max(0f, Math.Min(100f, (F(_pIntPct.GetValue(portFc, null)) + F(_pIntPct.GetValue(starFc, null))) * 0.5f)) / 100f;
            float firePart = BlastChanceMin + (BlastChanceMax - BlastChanceMin) * Math.Min(1f, (fire - BlastFire) / (1f - BlastFire));
            float hullPart = BlastChanceHull * Math.Min(1f, hull / BlastHull);
            float per10 = (firePart + hullPart) * ChanceMult;   // the same multiplier as the game's roll at a hit (Magazine explosion chance)
            float p = 1f - (float)Math.Pow(1.0 - per10, dt / 10f);   // the chance for the time since the last check
            if (Rnd.NextDouble() >= p) return;
            if (MagazineByAmmo) cand.RemoveAll(m => AmmoLeft(m) <= 0f);   // the empty ones have nothing to blow up
            if (cand.Count == 0) return;
            int take = 1 + Rnd.Next(cand.Count);   // a random number (1..all) of random magazines
            for (int k = 0; k < take; k++)
            {
                int j = k + Rnd.Next(cand.Count - k);
                var b = cand[j]; cand[j] = cand[k]; cand[k] = b;
            }
            for (int k = 0; k < take; k++)
            {
                var b = cand[k];
                try
                {
                    bool disabled = IsDestroyed(b);
                    Exploded.Add(b, b);
                    if (!disabled) _mDestroy.Invoke(b, null);
                    _fExpStart.SetValue(b, now + 0.001);   // at once, like the game's own roll (ExplodeDelay)
                    Announce(b, section, disabled ? "fire, a disabled magazine" : "fire", fire, portFc, starFc, k + 1, take, ". Roll: " + (p * 100f).ToString("0.##") + "% for the " + dt.ToString("0.0#") + " s since the last check (" + (per10 * 100f).ToString("0.##") + "% per 10 s: fire part " +
                        (firePart * 100f).ToString("0.##") + "%, hull part " + (hullPart * 100f).ToString("0.##") + "%" + (ChanceMult != 1f ? ", x " + ChanceMult.ToString("0.##") + " by the magazine chance" : "") + "), " + cand.Count + " magazines at risk in the section");
                }
                catch (Exception e) { Trace("SectionEffects.SectionRoll: " + e.Message); }
            }
        }

        // reads for a game load: a magazine that is destroyed in a saved game has gone up or not, nobody knows: it is left alone (marked as gone)
        static FieldInfo _ldType; static PropertyInfo _ldDestroyed;
        /// <summary>Postfix of BaseSystem.LoadStateFromFile: a destroyed magazine of a saved game is not taken for a disabled one that fire or a hit may set off.</summary>
        public static void Loaded(object system)
        {
            try
            {
                if (_ldType == null)
                    for (var t = system.GetType(); t != null && (_ldType == null || _ldDestroyed == null); t = t.BaseType)
                    {
                        if (_ldType == null) _ldType = t.GetField("_systemType", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                        if (_ldDestroyed == null) _ldDestroyed = t.GetProperty("IsDestroyed", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    }
                if (_ldType == null || _ldDestroyed == null) return;
                var type = _ldType.GetValue(system);
                if (type == null || type.ToString() != "WeaponMagazine" || !(bool)_ldDestroyed.GetValue(system, null)) return;
                object o;
                if (!Exploded.TryGetValue(system, out o)) Exploded.Add(system, system);
            }
            catch (Exception e) { Trace("SectionEffects.Loaded: " + e.Message); }
        }

        /// <summary>Lazy start for the hooks that may come before the first tick of any ship (the game's members are looked up with the first system seen).</summary>
        static bool Ready(object system)
        {
            if (!_init) { var comps = HitLog.ShipCompsOf(system); if (comps != null) Init(comps); }
            return _blastOk;
        }

        /// <summary>The ship a system belongs to, as the game names it: "[uid] class «name»".</summary>
        static string ShipOf(object system)
        {
            try
            {
                var bo = system == null || _fSysBaseObj == null ? null : _fSysBaseObj.GetValue(system);
                if (bo == null) return "?";
                if (_mUid == null) _mUid = bo.GetType().GetMethod("getUIDAndName", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
                return _mUid == null ? "?" : _mUid.Invoke(bo, null) as string ?? "?";
            }
            catch { return "?"; }
        }

        /// <summary>The power of all the charges left in a magazine (rounds x the round's power, see RoundCut), and of the strongest one; false when it cannot be read.
        /// With a builder: what the sum is made of, one entry per kind of round.</summary>
        static bool AmmoPower(object mag, out float total, out float strongest, System.Text.StringBuilder parts = null)
        {
            total = 0f; strongest = 0f;
            if (_fAmmoList == null || _fAmmoList.DeclaringType != mag.GetType() && !_fAmmoList.DeclaringType.IsAssignableFrom(mag.GetType()))
            {
                _fAmmoList = null;
                for (var t = mag.GetType(); t != null && _fAmmoList == null; t = t.BaseType) _fAmmoList = t.GetField("_ammunitionList", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                _fAmmoAp = null;
            }
            if (_fAmmoList == null) return false;
            var list = _fAmmoList.GetValue(mag) as IEnumerable;
            if (list == null) return false;
            foreach (var a in list)
            {
                if (a == null) continue;
                if (_fAmmoAp == null)
                {
                    _fAmmoAp = a.GetType().GetField("_ap", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (_fAmmoAp == null) return false;
                }
                var ap = _fAmmoAp.GetValue(a);
                if (ap == null) continue;
                if (_fApCount == null) { _fApCount = ap.GetType().GetField("_magazineAmmoCount"); _fApPower = ap.GetType().GetField("_warheadPower"); if (_fApCount == null || _fApPower == null) return false; }
                int n = Convert.ToInt32(_fApCount.GetValue(ap)); float pw = F(_fApPower.GetValue(ap));
                if (n <= 0 || pw <= 0f) continue;
                float eff = Math.Max(pw - RoundCut, pw * RoundMinShare);   // a small round counts for much less
                total += n * eff; if (eff > strongest) strongest = eff;
                if (parts != null)
                {
                    if (_fApName == null) _fApName = ap.GetType().GetField("_ammunitionFileName");
                    string nm = _fApName == null ? "?" : _fApName.GetValue(ap) as string;
                    if (parts.Length > 0) parts.Append("; ");
                    parts.Append(nm).Append(' ').Append(n).Append(" x ").Append(pw.ToString("0.##")).Append(" -> ").Append(eff.ToString("0.##")).Append(" = ").Append((n * eff).ToString("0"));
                }
            }
            return true;
        }

        /// <summary>What is left in the magazine, as the power of its charges; 1 when it cannot be read (the magazine then is not taken for empty).</summary>
        static float AmmoLeft(object mag) { float t, s; try { return AmmoPower(mag, out t, out s) ? t : 1f; } catch { return 1f; } }

        /// <summary>
        /// Prefix of BaseSystem.ExplodeSystem: a magazine blows up with 30% of the power of all the charges left in it, but not less than its strongest charge
        /// (the game's is a fixed power of the module); the effect is the medium / the large one from a certain power; an empty magazine does not explode.
        /// False = no explosion.
        /// </summary>
        public static bool BeforeExplode(object system)
        {
            _secRadius = 0f; _curMag = null;
            bool go = BeforeMagazine(system);
            if (go && system != null && Ready(system))
            {
                try { if (IsEnabled() && IsMagazine(system)) _curMag = system; }
                catch (Exception e) { Trace("SectionEffects.BeforeExplode (magazine): " + e.Message); }
            }
            _scorchNext = go && _curMag != null;
            if (go && SecondarySize && _blastOk && _fExpPower != null && system != null)
            {
                try { if (IsEnabled()) _secRadius = BlastSize(F(_fExpPower.GetValue(system))); }
                catch (Exception e) { Trace("SectionEffects.BeforeExplode (size): " + e.Message); }
            }
            return go;
        }

        // Diameter (m) of the splash by the power of the blast, from the game's ammunition: the median impact size by warhead power
        // (power 10 -> 15 m, 30 -> 40 m, 60 -> 75 m, 100 -> 120 m; the largest is 150 m), divided by 5. Between the points it is linear; below 5 it falls to 0.
        const float SizeShare = 1f / 5f;   // the game's warhead sizes are taken at a fifth: a secondary blast is more local
        static readonly float[] SizePower = { 0f, 5f, 10f, 30f, 60f, 100f, 300f };
        static readonly float[] SizeMetres = { 0f, 5f, 15f, 40f, 75f, 120f, 150f };

        /// <summary>Splash radius in game units for a blast of this power (the same way the game turns the size of a warhead into one).</summary>
        public static float BlastSize(float power)
        {
            if (power <= 0f) return 0f;
            float d = SizeMetres[SizeMetres.Length - 1];
            for (int i = 1; i < SizePower.Length; i++)
                if (power <= SizePower[i]) { d = SizeMetres[i - 1] + (SizeMetres[i] - SizeMetres[i - 1]) * (power - SizePower[i - 1]) / (SizePower[i] - SizePower[i - 1]); break; }
            return d * SizeShare * 0.5f * 0.0148809375f;
        }

        /// <summary>Prefix of Blastzone.CreateExplosion: the secondary explosion made by ExplodeSystem gets the splash radius of its power (the game leaves it 0).</summary>
        public static void BlastPre(object blastzone)
        {
            if (blastzone == null || (_secRadius <= 0f && _curMag == null)) return;
            try
            {
                var t = blastzone.GetType();
                if (_fBzSecond == null) { _fBzSecond = t.GetField("_isSecondaryExplosion"); _fBzSize = t.GetField("_impactSizeUnity"); }
                if (_fBzSecond == null || _fBzSize == null || !(bool)_fBzSecond.GetValue(blastzone)) return;
                if (_secRadius > 0f) _fBzSize.SetValue(blastzone, _secRadius);
                if (_curMag != null && (MagazineByAmmo || NeighbourShare < 1f))
                {
                    var info = new BlastInfo { Power = F(_fExpPower.GetValue(_curMag)), Section = SectionIdx(_curMag), Neighbour = NeighbourShare, FireByPower = MagazineByAmmo };
                    Blasts.Remove(blastzone); Blasts.Add(blastzone, info);
                    if (info.Power > 0f) Log("Blast of magazine " + (_fSysName == null ? "?" : _fSysName.GetValue(_curMag)) + " (section " + (info.Section + 1) + "): power " + info.Power.ToString("0") + ", splash " + (_fBzSize.GetValue(blastzone) is float ? ((float)_fBzSize.GetValue(blastzone) / (0.5f * 0.0148809375f)).ToString("0.#") + " m across" : "?") +
                        (info.FireByPower ? ", fire " + (FireShare(info.Power) * 100f).ToString("0.#") + "% of the section's maximum in every compartment reached" : "") + (info.Neighbour < 1f ? ", damage to the other sections x" + info.Neighbour.ToString("0.##") : ""));
                }
            }
            catch (Exception e) { Trace("SectionEffects.BlastPre: " + e.Message); }
        }

        /// <summary>
        /// [Debug] Ctrl + click on a magazine in the Damage Control list: the game's own explosion of that magazine (BaseSystem.ExplodeSystem, with this mod's hooks: the blast, its
        /// damage to the ship, the fire, the effect channel), with the power of the option. False = not a magazine (or no explosion could be made).
        /// The game never explodes a live system (CheckSystemExplosion destroys it first), and neither do we: a live magazine hit by its own
        /// blast takes damage, rolls its own explosion and goes off again a moment later - logged twice everywhere.
        /// </summary>
        public static bool DebugExplode(object system)
        {
            if (system == null || !Ready(system) || !IsMagazine(system)) return false;
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var tb = _fSysType.DeclaringType;
            var mx = tb.GetMethod("ExplodeSystem", all); var fgo = tb.GetField("_secondaryExplosionEffectGO", all);
            if (mx == null) return false;
            if (fgo != null) fgo.SetValue(system, null);   // the game spawns the effect once per system
            if (_mDestroy != null && (_pIsDestroyed == null || !(bool)_pIsDestroyed.GetValue(system, null))) _mDestroy.Invoke(system, null);   // integrity 0, inoperable: the game's own way, so its own blast cannot destroy it again
            mx.Invoke(system, null);
            return true;
        }

        static bool BeforeMagazine(object system)
        {
            _blastSwapped = false;
            if (!_blastOk || _fExpPower == null || system == null) return true;
            try
            {
                if (!IsEnabled()) return true;
                var type = _fSysType.GetValue(system);
                if (type == null || type.ToString() != "WeaponMagazine") return true;
                string name = _fSysName == null ? "?" : _fSysName.GetValue(system) as string;
                string ship = ShipOf(system);
                if (MagazineByAmmo)
                {
                    float total, strongest;
                    var parts = new System.Text.StringBuilder();
                    if (!AmmoPower(system, out total, out strongest, parts)) return true;
                    if (total <= 0f) { Trace("Magazine " + name + " of " + ship + " is empty: no explosion"); return false; }   // power 0: nothing to say in the log
                    float blast = BlastCoef * (float)Math.Sqrt(total) * BlastScale;   // the built-in share of the computed power
                    if (BlastMult != 1f) blast *= BlastMult;   // the option, on top of it
                    _blastSys = system; _blastPower = F(_fExpPower.GetValue(system));
                    _fExpPower.SetValue(system, blast); _blastSwapped = true;
                    AppDomain.CurrentDomain.SetData(BlastChannel, blast);   // Alternative Special Effects picks the 3D effect by it (if it is installed)
                    Log("Magazine " + name + " of " + ship + " explodes with the power " + blast.ToString("0.#") + " (" + BlastCoef.ToString("0.#") + " x the square root of the " + total.ToString("0") +
                        " left in it, x " + BlastScale.ToString("0.##") + " built in" + (BlastMult != 1f ? ", x " + BlastMult.ToString("0.##") + " by the blast power option" : "") + "; the module's own power was " + _blastPower.ToString("0.#") + "; the strongest round " + strongest.ToString("0.#") + "). Rounds (count x power -> counted, each minus " + RoundCut + " but not under " + (RoundMinShare * 100f).ToString("0") + "%): " + parts);
                }
                else if (BlastMult != 1f || BlastScale != 1f)
                {
                    // no calculations here: the module's own power is scaled all the same
                    float own = F(_fExpPower.GetValue(system));
                    float blast = own * BlastScale;
                    if (BlastMult != 1f) blast *= BlastMult;   // the option, on top of it
                    _blastSys = system; _blastPower = own;
                    _fExpPower.SetValue(system, blast); _blastSwapped = true;
                    Log("Magazine " + name + " of " + ship + " explodes with the power " + blast.ToString("0.#") + " (the module's own power " + own.ToString("0.#") + ", x " + BlastScale.ToString("0.##") + " built in" +
                        (BlastMult != 1f ? ", x " + BlastMult.ToString("0.##") + " by the blast power option" : "") + ")");
                }
            }
            catch (Exception e) { Trace("SectionEffects.BeforeExplode: " + e.Message); }
            return true;
        }

        /// <summary>Postfix of BaseSystem.ExplodeSystem: the power of the system is the module's again, the channel is closed.</summary>
        public static void AfterExplode(object system)
        {
            _secRadius = 0f; _curMag = null;
            if (_scorchNext)
            {
                _scorchNext = false;
                try
                {
                    // the blast's power is in the system now (the ammunition-based one while it is swapped in, otherwise the module's own)
                    if (BlastScorch.On && system != null && _fExpPower != null) BlastScorch.After(HitLog.ShipCompsOf(system), SectionIdx(system), F(_fExpPower.GetValue(system)));
                }
                catch (Exception e) { Trace("SectionEffects.AfterExplode (soot): " + e.Message); }
            }
            if (AppDomain.CurrentDomain.GetData(BlastChannel) != null) Trace("SectionEffects: the explosion effect was not asked for during ExplodeSystem (no spawnEffect call, or Alternative Special Effects is not there / off)");
            AppDomain.CurrentDomain.SetData(BlastChannel, null);
            if (!_blastSwapped) return;
            _blastSwapped = false;
            try
            {
                if (ReferenceEquals(system, _blastSys)) _fExpPower.SetValue(system, _blastPower);
            }
            catch (Exception e) { Trace("SectionEffects.AfterExplode: " + e.Message); }
            _blastSys = null;
        }

        // ------------------------------------------------------------ the blast of a magazine: damage to the other sections, fire by power
        sealed class BlastInfo
        {
            public float Power, Neighbour; public int Section; public bool FireByPower;
            public readonly HashSet<object> Fired = new HashSet<object>();            // sections already set on fire by this blast
            public readonly Dictionary<object, int> SecOf = new Dictionary<object, int>();   // section of a system (cache)
        }
        static readonly ConditionalWeakTable<object, BlastInfo> Blasts = new ConditionalWeakTable<object, BlastInfo>();
        static object _curMag;                       // the magazine whose ExplodeSystem is running
        [ThreadStatic] static BlastInfo _ctx;        // the blast of a magazine being processed (Blastzone.OnHitUnit)
        [ThreadStatic] static float _probSave, _ownFrac; [ThreadStatic] static bool _probScaled, _rollMag, _ownOn, _late;
        static Func<float, float, float> _origRandom;
        static System.Random _gameRnd;

        static bool IsMagazine(object system) { try { var t = _fSysType.GetValue(system); return t != null && t.ToString() == "WeaponMagazine"; } catch { return false; } }
        static bool IsDestroyed(object system) { try { return _gDestroyed != null ? _gDestroyed.Get(system) : (bool)_pIsDestroyed.GetValue(system, null); } catch { return F(_pCur.GetValue(system, null)) <= 0f; } }
        static double ExpStart(object system) { return _gExpStart != null ? _gExpStart.Get(system) : Convert.ToDouble(_fExpStart.GetValue(system)); }

        /// <summary>The fire a blast of this power sets: the share of the section's maximum (5% at power 30, 100% at power 1000 and over, linear).</summary>
        public static float FireShare(float power)
        {
            float x = Math.Max(0f, Math.Min(1f, (power - FirePowerMin) / (FirePowerMax - FirePowerMin)));
            return FireShareMin + (FireShareMax - FireShareMin) * x;
        }

        /// <summary>The section (0-based) a system of a ship is in, -1 when it is not found. Cached per blast.</summary>
        static int SectionIdx(object system, BlastInfo info = null)
        {
            try
            {
                int v;
                if (info != null && info.SecOf.TryGetValue(system, out v)) return v;
                int section = -1;
                var comps = HitLog.ShipCompsOf(system);
                var arr = comps == null || _fSys == null ? null : _fSys.GetValue(comps) as Array;
                if (arr != null)
                    for (int i = 0; i < arr.Length && section < 0; i++)
                    {
                        var sc = arr.GetValue(i); if (sc == null) continue;
                        var list = _fList.GetValue(sc) as IEnumerable;
                        if (list != null) foreach (var b in list) if (ReferenceEquals(b, system)) { section = i; break; }
                    }
                if (info != null) info.SecOf[system] = section;
                return section;
            }
            catch { return -1; }
        }

        /// <summary>Prefix of Blastzone.OnHitUnit: a blast of a magazine is being processed.</summary>
        static WeakReference _rolledBz = new WeakReference(null); static readonly HashSet<object> _rolled = new HashSet<object>();   // disabled magazines already rolled by the blast being processed (one roll per magazine per blast, not one per collider)
        [ThreadStatic] static object _bz;
        public static void HitPre(object blastzone)
        {
            _bz = blastzone;
            BlastInfo info;
            _ctx = blastzone != null && Blasts.TryGetValue(blastzone, out info) ? info : null;
        }
        public static void HitPost() { _ctx = null; _bz = null; }

        /// <summary>Replaces Utils.RandomFloat(0.6, 0.9) of Blastzone.ProcessCompartmentHit: the game's random share of the damage that the compartments other than the hit one get, x the blast's own share.</summary>
        public static float NeighbourRoll(float a, float b)
        {
            float r = _origRandom != null ? _origRandom(a, b) : a + (b - a) * (float)Rnd.NextDouble();
            return _ctx != null && _ctx.Neighbour < 1f ? r * _ctx.Neighbour : r;
        }
        public static void SetRandom(Func<float, float, float> f) { _origRandom = f; }

        /// <summary>Replaces Utils.RandomFloat(0.2, 2) in BaseSystem.CheckSystemExplosion (the game waits 0.2-2 s between the roll and the explosion): a magazine goes up at once when one of the magazine options is on.</summary>
        public static float ExplodeDelay(float a, float b)
        {
            if (_rollMag && MagAny) return 0.001f;
            return _origRandom != null ? _origRandom(a, b) : a + (b - a) * (float)Rnd.NextDouble();
        }

        /// <summary>Replaces Globals._rnd.Next(0, 101) of the fire chance in OnHitUnit / ProcessCompartmentHit: a blast of a magazine always starts a fire (the roll is 0).</summary>
        public static int FireRoll(object rnd, int a, int b)
        {
            if (_ctx != null && _ctx.FireByPower) return a;
            var r = rnd as System.Random ?? _gameRnd ?? (_gameRnd = new System.Random());
            return r.Next(a, b);
        }

        /// <summary>Prefix of SystemCompartment.AddCompartmentFire: in a blast of a magazine every section reached gets one fire of the size set by the power.</summary>
        public static bool FirePre(object compartment, ref float severity, ref float growRate)
        {
            var info = _ctx;
            if (info == null || !info.FireByPower) return true;
            if (!info.Fired.Add(compartment)) return false;
            float share = FireShare(info.Power);
            severity = share; growRate = share;
            return true;
        }

        /// <summary>Prefix of BaseSystem.AddDamage: a system of a section other than the one the magazine is in gets its share of the blast damage.</summary>
        public static void DamagePre(object system, ref float damage)
        {
            var info = _ctx;
            if (info == null || info.Neighbour >= 1f) return;
            if (SectionIdx(system, info) != info.Section) damage *= info.Neighbour;
        }

        /// <summary>Called by Blastzone.OnHitUnit for every system the blast hit, before the game skips the destroyed ones: a hit on a disabled magazine (integrity gone, not exploded) rolls its explosion again.</summary>
        public static void HitDisabledHook(object system, float damage)
        {
            try
            {
                if (!HitDisabled || _ownOn || damage <= 0.0001f || system == null || !Ready(system) || _mCheck == null || !IsDestroyed(system) || !IsEnabled() || !IsMagazine(system)) return;
                object o;
                if (Exploded.TryGetValue(system, out o)) return;
                if (ExpStart(system) > 0.0) return;
                if (_bz != null)
                {
                    if (!ReferenceEquals(_rolledBz.Target, _bz)) { _rolled.Clear(); _rolledBz.Target = _bz; }
                    if (!_rolled.Add(system)) return;
                }
                if (MagazineByAmmo && AmmoLeft(system) <= 0f) return;
                float max = F(_fMaxInt.GetValue(system));
                if (max <= 0f) return;
                var info = _ctx;
                if (info != null && info.Neighbour < 1f && SectionIdx(system, info) != info.Section) damage *= info.Neighbour;
                _ownFrac = Math.Min(1f, damage / max); _ownOn = true;
                try { _mCheck.Invoke(system, null); } finally { _ownOn = false; }
                if (ExpStart(system) > 0.0)
                {
                    Exploded.Add(system, system);
                    _fExpStart.SetValue(system, _nMissionTime.Get() + 0.001);
                }
            }
            catch (Exception e) { _ownOn = false; Trace("SectionEffects.HitDisabledHook: " + e.Message); }
        }

        static PropertyInfo _pInop, _pInopVal;
        static bool IsInoperable(object system)
        {
            if (_pInop == null)
                for (var t = system.GetType(); t != null && _pInop == null; t = t.BaseType) _pInop = t.GetProperty("Inoperable", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (_pInop == null) return false;
            var v = _pInop.GetValue(system, null);
            if (v == null) return false;
            if (_pInopVal == null) _pInopVal = v.GetType().GetProperty("Value");
            return _pInopVal != null && (bool)_pInopVal.GetValue(v, null);
        }

        /// <summary>
        /// Prefix of BaseSystem.AddDamage: 1 = a magazine that is not destroyed yet but already out of order (a Medium level hit that switched it off without a roll, or a Severe one that did not roll).
        /// The game rolls the explosion only for a system that still works, so such a magazine would reach 0 integrity with no roll at all: LatePost makes up for it.
        /// </summary>
        public static byte LatePre(object system)
        {
            try
            {
                if (!HitDisabled || system == null || !Ready(system) || !IsEnabled() || !IsMagazine(system) || IsDestroyed(system)) return 0;   // the option "Hits could set off disabled magazines"
                return IsInoperable(system) ? (byte)1 : (byte)0;
            }
            catch (Exception e) { Trace("SectionEffects.LatePre: " + e.Message); return 0; }
        }

        /// <summary>Postfix of BaseSystem.AddDamage: the magazine that was out of order has just lost the rest of its integrity: the game's explosion roll is made now, as for a working one.</summary>
        public static void LatePost(object system, byte was)
        {
            if (was == 0) return;
            try
            {
                if (_ownOn || _mCheck == null || !IsDestroyed(system)) return;
                object o;
                if (Exploded.TryGetValue(system, out o) || ExpStart(system) > 0.0) return;
                if (MagazineByAmmo && AmmoLeft(system) <= 0f) return;
                _late = true;
                try { _mCheck.Invoke(system, null); } finally { _late = false; }
                if (ExpStart(system) > 0.0) Exploded.Add(system, system);
            }
            catch (Exception e) { _late = false; Trace("SectionEffects.LatePost: " + e.Message); }
        }

        /// <summary>Prefix of BaseSystem.CheckSystemExplosion (the game's roll): the module's probability of a magazine x MagazineExplosionChance (x the share of a hit on a disabled one).</summary>
        public static void RollPre(object system)
        {
            _rollMag = false; _probScaled = false;
            try
            {
                if ((!MagAny && ChanceMult == 1f) || system == null || !Ready(system) || _fProb == null || !IsEnabled() || !IsMagazine(system)) return;   // our magazine options all off: the game's roll is left alone
                float mult = ChanceMult * (_ownOn ? _ownFrac : 1f);
                _probSave = F(_fProb.GetValue(system)); _rollMag = true;
                if (mult != 1f) { _fProb.SetValue(system, _probSave * mult); _probScaled = true; }
            }
            catch (Exception e) { Trace("SectionEffects.RollPre: " + e.Message); }
        }

        /// <summary>Postfix of BaseSystem.CheckSystemExplosion: the probability is the module's again; the roll is logged.</summary>
        public static void RollPost(object system)
        {
            if (!_rollMag) return;
            _rollMag = false;
            try
            {
                float mult = ChanceMult * (_ownOn ? _ownFrac : 1f);
                if (_probScaled) { _fProb.SetValue(system, _probSave); _probScaled = false; }
                bool boom = ExpStart(system) > 0.0;
                bool disabledNow = !boom && IsDestroyed(system);
                string shipMult = "";
                try
                {
                    var bo = _fSysBaseObj.GetValue(system);
                    float m = bo == null || _fBoMult == null ? 1f : F(_fBoMult.GetValue(bo));
                    if (m != 1f) shipMult = ", the ship's chance multiplier after earlier explosions " + m.ToString("0.##");
                }
                catch { }
                Log("Magazine " + (_fSysName == null ? "?" : _fSysName.GetValue(system)) + " of " + ShipOf(system) + ": explosion roll (" + (_ownOn ? "a hit on a disabled magazine, " + (_ownFrac * 100f).ToString("0.#") + "% of its whole integrity" : _late ? "its integrity ran out while it was already out of order: the game skips the roll then, made here" : "the game's roll") +
                    "), chance " + (_probSave * mult).ToString("0.##") + "% (the module's " + _probSave.ToString("0.##") + "% x " + ChanceMult.ToString("0.##") + (_ownOn ? " x " + _ownFrac.ToString("0.###") : "") + shipMult + ", + the game's difficulty offset): " + (boom ? "it explodes" : disabledNow ? "no explosion, the magazine is disabled (integrity gone)" : "no explosion"));
            }
            catch (Exception e) { Trace("SectionEffects.RollPost: " + e.Message); }
        }

        static void Announce(object b, int section, string why, float fire, object portFc, object starFc, int n, int of, string extra)
        {
            string hullTxt = "";
            try
            {
                float ip = F(_pIntPct.GetValue(portFc, null)), isb = F(_pIntPct.GetValue(starFc, null));
                hullTxt = ", hull destroyed " + (100f - (ip + isb) * 0.5f).ToString("0") + "% (integrity port " + ip.ToString("0") + "% / stbd " + isb.ToString("0") + "%), water port " +
                          F(_pFloodPct.GetValue(portFc, null)).ToString("0") + "% / stbd " + F(_pFloodPct.GetValue(starFc, null)).ToString("0") + "%";
            }
            catch { }
            string msg = "Magazine " + (_fSysName == null ? "?" : _fSysName.GetValue(b)) + " of " + ShipOf(b) + " in section " + (section + 1) + (why.StartsWith("no explosion") ? " is destroyed (" : " goes up (") + why + (of > 0 ? ", " + n + " of " + of : "") + "): fire " +
                         (fire * 100f).ToString("0") + "%" + hullTxt + extra;
            if (!_blastTraced) { _blastTraced = true; Trace("SectionEffects: " + msg); }
            Log(msg);
        }

        /// <summary>The state of section i for the injuries of the teams working there: fire 0..1 of its maximum, water 0..1 (the mean of the two sides), a leak on either side.</summary>
        public static bool Readout(object comp, int section, out float fire, out float water, out bool leak)
        {
            fire = 0f; water = 0f; leak = false;
            try
            {
                if (!_init) Init(comp);
                if (!_ok || section < 0 || section >= Math.Min(5, _gCount.Get(comp))) return false;
                var p = _gPort.Get(comp).GetValue(section); var s = _gStar.Get(comp).GetValue(section); var sc = _gSys.Get(comp).GetValue(section);
                float max = _gScMax.Get(sc), sev = _gSev.Get(sc);
                fire = max > 0f ? Math.Max(0f, Math.Min(1f, sev / max)) : 0f;
                water = Math.Max(0f, Math.Min(1f, (_gPct.Get(p) + _gPct.Get(s)) * 0.005f));
                leak = _gRate.Get(p) > 0f || _gRate.Get(s) > 0f;
                return true;
            }
            catch { return false; }
        }

        /// <summary>The game's own explosion of a system (BaseSystem.ExplodeSystem): that magazine is done.</summary>
        public static void MarkExploded(object system)
        {
            try { if (system != null) { object o; if (!Exploded.TryGetValue(system, out o)) Exploded.Add(system, system); } } catch { }
        }

        /// <summary>Every system of the section is brought down to the severe damage level (19% of its integrity) and made inoperable; kept there.</summary>
        static void SwampSystems(object sc, int section, float water)
        {
            var list = _fList.GetValue(sc) as IEnumerable;
            if (list == null) return;
            foreach (var b in list)
            {
                if (b == null) continue;
                try
                {
                    float max = F(_fMaxInt.GetValue(b));
                    if (max < 1f || (bool)_pIsDestroyed.GetValue(b, null)) continue;
                    float cap = max * 0.19f;
                    float cur = F(_pCur.GetValue(b, null));
                    if (cur > cap)
                    {
                        _pCur.SetValue(b, cap, null);
                        _mInoperable.Invoke(b, null);
                        if (!_sysTraced) { _sysTraced = true; Trace("SectionEffects: section " + (section + 1) + " is flooded to " + water.ToString("0") + "%, its systems go out of order"); }
                    }
                }
                catch { }
            }
        }
    }
}
